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

    public static async Task<int> UpdateServerAsync(Subscription item, string? proxyServer = null,
        string? proposedUserAgent = null, bool addOnSuccess = false)
    {
        var link = item.Link;
        var originalAgent = item.UserAgent;
        using var update = await UpdateLock.EnterAsync();
        var requestedAgent = proposedUserAgent ?? originalAgent;
        var userAgent = SubscriptionUserAgents.Resolve(requestedAgent, Global.Settings.SubscriptionUserAgent);
        var checkedAt = DateTimeOffset.UtcNow;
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
            var servers = ShareLink.ParseText(await response.Content.ReadAsStringAsync(), out var skipped);
            if (servers.Count == 0)
                throw new InvalidDataException(i18N.Translate("The subscription contains no supported nodes. Try a different User-Agent."));

            var group = item.Remark;
            var groupName = NodeGroupHelper.NormalizeGroup(group);
            if (!addOnSuccess)
            {
                var previous = Global.Settings.Server.Where(server => server.IsSub && NodeGroupHelper.GroupEquals(server.Group, groupName)).ToList();
                InheritIds(previous, servers);
            }

            var (remaining, expiration) = ReadSubscriptionInfo(response);
            // Recheck after matching node IDs. Serialize the commit with subscription and default UA edits.
            await using (await Configuration.BeginChangeAsync())
            {
                if (!IsCurrent() || item.Remark != group)
                    return 0;
                if (addOnSuccess)
                {
                    groupName = item.Remark = NodeGroupHelper.MakeUniqueGroupName(group);
                    Global.Settings.Subscription.Add(item);
                }
                else
                    Global.Settings.Server.RemoveAll(server => server.IsSub && NodeGroupHelper.GroupEquals(server.Group, groupName));
                foreach (var server in servers)
                {
                    server.Group = groupName;
                    server.IsSub = true;
                }
                Global.Settings.Server.AddRange(servers);
                item.UserAgent = requestedAgent;
                item.LastChecked = checkedAt;
                item.LastUpdated = DateTimeOffset.UtcNow;
                item.UpdateFailed = false;
                item.TrafficRemaining = remaining;
                item.Expiration = expiration;
            }

            var message = i18N.TranslateFormat("Update {1} server(s) from {0}", item.Remark, servers.Count);
            if (skipped > 0)
                message += "\n" + i18N.TranslateFormat("Skipped {0} invalid or unsupported nodes.", skipped);
            AppEvents.Notify(message);
            return servers.Count;
        }
        catch (Exception e)
        {
            await using (await Configuration.BeginChangeAsync())
            {
                if (!IsCurrent())
                    return 0;
                if (requestedAgent == originalAgent)
                {
                    item.LastChecked = checkedAt;
                    item.UpdateFailed = true;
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

    private static (ulong? Remaining, DateTimeOffset? Expiration) ReadSubscriptionInfo(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("subscription-userinfo", out var values))
            return default;

        var info = values.SelectMany(value => value.Split(';'))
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
