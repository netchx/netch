using Netch.Models;
using Netch.Services;

namespace Netch.Utils;

public static class SubscriptionUtil
{
    private static readonly AsyncSemaphore UpdateLock = new(1);

    public static Task UpdateServersAsync(string? proxyServer = default)
    {
        return Task.WhenAll(Global.Settings.Subscription.Select(item => UpdateServerAsync(item, proxyServer)));
    }

    public static Task<int> UpdateServerAsync(Subscription item, string? proxyServer = null) =>
        UpdateCoreAsync(item, proxyServer);

    public static Task<int> ImportAsync(Subscription item, string? proposedUserAgent, bool addOnSuccess,
        Func<IReadOnlyList<Server>, Task>? prepareNew = null, NodeImportIssues? issues = null) =>
        UpdateCoreAsync(item, proposedUserAgent: proposedUserAgent, addOnSuccess: addOnSuccess,
            prepareNew: prepareNew, persist: Configuration.WriteSettingsAsync, issues: issues);

    internal static async Task<int> UpdateCoreAsync(Subscription item, string? proxyServer = null,
        string? proposedUserAgent = null, bool addOnSuccess = false,
        Func<IReadOnlyList<Server>, Task>? prepareNew = null, Func<Setting, Task>? persist = null,
        NodeImportIssues? issues = null)
    {
        var link = item.Link;
        var originalAgent = item.UserAgent;
        // A new, unpublished draft may wait for the user's core selection. It does not
        // compete with refreshes. The configuration lock still serializes URL and group checks.
        using var update = addOnSuccess ? null : await UpdateLock.EnterAsync();
        var requestedAgent = proposedUserAgent ?? originalAgent;
        var userAgent = SubscriptionUserAgents.Resolve(requestedAgent, Global.Settings.SubscriptionUserAgent);
        var checkedAt = DateTimeOffset.UtcNow;
        issues ??= new NodeImportIssues();
        var readingNodes = true;
        bool IsCurrent() => item.Enable && item.Link == link && item.UserAgent == originalAgent &&
            userAgent == SubscriptionUserAgents.Resolve(requestedAgent, Global.Settings.SubscriptionUserAgent) &&
            (addOnSuccess ? !Global.Settings.Subscription.Any(s => s.Link == link) : Global.Settings.Subscription.Contains(item));
        try
        {
            if (!IsCurrent())
                return 0;

            using var client = WebUtil.CreateHttpClient(userAgent: userAgent, proxyServer: proxyServer);
            using var response = await client.GetAsync(link);
            response.EnsureSuccessStatusCode();
            var metadata = new SubscriptionMetadata(response);
            var servers = ShareLink.ParseCandidates(await response.Content.ReadAsStringAsync(), issues, metadata);
            if (servers.Count == 0)
                throw new InvalidDataException(issues.Summary.Length > 0 ? issues.Summary :
                    i18N.Translate("The subscription contains no supported nodes. Try a different User-Agent."));

            if (addOnSuccess && prepareNew != null && IsCurrent())
                await prepareNew(servers);

            var group = item.Remark;
            var groupName = NodeGroupHelper.NormalizeGroup(group);
            if (!addOnSuccess)
            {
                var previous = Global.Settings.Server.Where(server => server.IsSub && NodeGroupHelper.GroupEquals(server.Group, groupName)).ToList();
                InheritIds(previous, servers);
            }

            var (remaining, expiration) = ReadSubscriptionInfo(metadata.UserInfo);
            // Recheck after matching node IDs. Serialize the commit with subscription and default UA edits.
            await using (await Configuration.BeginChangeAsync())
            {
                if (!IsCurrent() || item.Remark != group)
                    return 0;
                var settings = Global.Settings;
                if (addOnSuccess)
                {
                    var automaticName = string.IsNullOrWhiteSpace(group) ||
                        string.Equals(group, new Uri(link).Host, StringComparison.OrdinalIgnoreCase);
                    groupName = NodeGroupHelper.MakeUniqueGroupName(automaticName ? metadata.Title ?? group : group);
                }
                foreach (var server in servers)
                {
                    server.Group = groupName;
                    server.IsSub = true;
                }

                issues.FilterByCore(servers, item);
                if (servers.Count == 0)
                    throw new InvalidDataException(issues.Summary);
                readingNodes = false;

                var updatedAt = DateTimeOffset.UtcNow;
                void Apply(Setting target, Subscription subscription)
                {
                    if (addOnSuccess)
                    {
                        subscription.Remark = groupName;
                        if (subscription.UpdateIntervalHours == 6 && metadata.IntervalHours is { } suggested)
                            subscription.UpdateIntervalHours = suggested;
                        target.Subscription.Add(subscription);
                    }
                    else
                        target.Server.RemoveAll(server => server.IsSub && NodeGroupHelper.GroupEquals(server.Group, groupName));
                    target.Server.AddRange(servers);
                    subscription.UserAgent = requestedAgent;
                    subscription.LastChecked = checkedAt;
                    subscription.LastUpdated = updatedAt;
                    subscription.UpdateFailed = false;
                    subscription.LastImportIssue = issues.Summary;
                    subscription.TrafficRemaining = remaining;
                    subscription.Expiration = expiration;
                    subscription.WebPageUrl = metadata.WebPageUrl;
                }

                // The wizard must not publish nodes or change the live subscription until the file is replaced.
                if (persist != null)
                {
                    var draft = item.ShallowCopy();
                    var snapshot = settings.ShallowCopy();
                    snapshot.Subscription = settings.Subscription.Select(s => s == item ? draft : s).ToList();
                    snapshot.Server = [.. settings.Server];
                    Apply(snapshot, draft);
                    await persist(snapshot);
                    // A deletion from the Nodes page can be waiting for its own save.
                    if (!IsCurrent() || item.Remark != group)
                        return 0;
                }
                Apply(settings, item);
            }

            var message = i18N.TranslateFormat("Update {1} server(s) from {0}", item.Remark, servers.Count);
            if (issues.Skipped > 0)
                message += "\n" + issues.Summary;
            AppEvents.Notify(message);
            return servers.Count;
        }
        catch (Exception e) when (readingNodes || persist == null)
        {
            await using (await Configuration.BeginChangeAsync())
            {
                if (!IsCurrent())
                    return 0;
                if (requestedAgent == originalAgent)
                {
                    item.LastChecked = checkedAt;
                    item.UpdateFailed = true;
                    item.LastImportIssue = readingNodes ? issues.Summary : string.Empty;
                }
            }
            AppEvents.Notify($"{i18N.TranslateFormat("Update servers failed from {0}", item.Remark)}\n{e.Message}", false);
            Log.Warning(e, "Update servers failed");
            return 0;
        }
        finally
        {
            AppEvents.RaiseSubscriptionChanged();
        }
    }

    private static (ulong? Remaining, DateTimeOffset? Expiration) ReadSubscriptionInfo(string? userInfo)
    {
        if (string.IsNullOrWhiteSpace(userInfo))
            return default;

        var info = userInfo.Split(';')
            .Select(part => part.Split('=', 2, StringSplitOptions.TrimEntries))
            .Where(part => part.Length == 2).ToLookup(part => part[0], part => part[1], StringComparer.OrdinalIgnoreCase);
        ulong? remaining = null;
        if (ulong.TryParse(info["total"].FirstOrDefault(), out var total) && total > 0)
        {
            ulong.TryParse(info["upload"].FirstOrDefault(), out var upload);
            ulong.TryParse(info["download"].FirstOrDefault(), out var download);
            remaining = upload <= total && download <= total - upload ? total - upload - download : 0;
        }
        DateTimeOffset? expiration = null;
        if (long.TryParse(info["expire"].FirstOrDefault(), out var expires) && expires is > 0 and <= 253402300799)
            expiration = DateTimeOffset.FromUnixTimeSeconds(expires);
        return (remaining, expiration);
    }

    /// <summary>
    ///     Carries node ids over a subscription update so scenes keep their node: first match on
    ///     protocol, address, port and name, then on protocol, address and port alone.
    /// </summary>
    public static void InheritIds(List<Server> previous, IReadOnlyList<Server> updated)
    {
        var unmatched = updated.ToList();
        foreach (var byName in new[] { true, false })
        {
            foreach (var server in unmatched.ToList())
            {
                var match = previous.FirstOrDefault(old => old.ConfigType == server.ConfigType
                                                           && old.Port == server.Port
                                                           && string.Equals(old.Address, server.Address, StringComparison.OrdinalIgnoreCase)
                                                           && (!byName || old.Remarks == server.Remarks));
                if (match == null)
                    continue;

                server.Id = match.Id;
                server.ProtoExtra.CustomCoreId = match.ProtoExtra.CustomCoreId;
                server.MuxEnabled ??= match.MuxEnabled;
                previous.Remove(match);
                unmatched.Remove(server);
            }
        }
    }
}
