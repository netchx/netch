using System.Net;
using Netch.Enums;
using Netch.Models;
using Netch.Servers;
using Netch.Services;

namespace Netch.Utils;

public static class SubscriptionUtil
{
    private static readonly AsyncSemaphore UpdateLock = new(1);

    public static Task UpdateServersAsync(string? proxyServer = default)
    {
        return Task.WhenAll(Global.Settings.Subscription.Select(item => UpdateServerAsync(item, proxyServer)));
    }

    public static Task<int> UpdateServerAsync(Subscription item, string? proxyServer = null,
        CancellationToken cancellationToken = default) =>
        UpdateCoreAsync(item, proxyServer, cancellationToken: cancellationToken);

    public static Task<int> ImportAsync(Subscription item, string? proposedUserAgent, bool addOnSuccess,
        Func<IReadOnlyList<Server>, Task>? prepareNew = null, NodeImportIssues? issues = null) =>
        UpdateCoreAsync(item, proposedUserAgent: proposedUserAgent, addOnSuccess: addOnSuccess,
            prepareNew: prepareNew, persist: Configuration.WriteSettingsAsync, issues: issues);

    // Override the assembly default so UI callbacks and publication stay on the caller.
    [Fody.ConfigureAwait(true)]
    internal static async Task<int> UpdateCoreAsync(Subscription item, string? proxyServer = null,
        string? proposedUserAgent = null, bool addOnSuccess = false,
        Func<IReadOnlyList<Server>, Task>? prepareNew = null, Func<Setting, Task>? persist = null,
        NodeImportIssues? issues = null, CancellationToken cancellationToken = default)
    {
        var link = item.Link;
        var originalAgent = item.UserAgent;
        var group = item.Remark;
        // A new, unpublished draft may wait for the user's core selection. It does not
        // compete with refreshes. The configuration lock still serializes URL and group checks.
        using var update = addOnSuccess ? null : await UpdateLock.EnterAsync(cancellationToken);
        var requestedAgent = proposedUserAgent ?? originalAgent;
        var userAgent = SubscriptionUserAgents.Resolve(requestedAgent, Global.Settings.SubscriptionUserAgent);
        var checkedAt = DateTimeOffset.UtcNow;
        issues ??= new NodeImportIssues();
        var readingNodes = true;
        bool IsCurrent() => item.Enable && item.Remark == group && item.Link == link && item.UserAgent == originalAgent &&
            userAgent == SubscriptionUserAgents.Resolve(requestedAgent, Global.Settings.SubscriptionUserAgent) &&
            (addOnSuccess ? !Global.Settings.Subscription.Any(s => s.Link == link) : Global.Settings.Subscription.Contains(item));
        try
        {
            if (!IsCurrent())
                return 0;

            // Only the network request and document parsing run here. Resume on the caller's
            // context for the wizard and for access to the live subscription and node lists.
            var (servers, metadata) = await Task.Run(
                () => LoadCandidatesAsync(link, userAgent, proxyServer, issues, cancellationToken), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (addOnSuccess && prepareNew != null && IsCurrent())
                await prepareNew(servers);

            var (remaining, expiration) = metadata.ReadUsage();
            // Match against current local overrides under the same lock as publishing the result.
            await using (await Configuration.BeginChangeAsync(cancellationToken))
            {
                if (!IsCurrent())
                    return 0;
                var settings = Global.Settings;
                var groupName = await PrepareGroupAsync(settings, servers, item, metadata, addOnSuccess, issues, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsCurrent())
                    return 0;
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
                    if (!IsCurrent())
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (readingNodes || persist == null)
        {
            await using (await Configuration.BeginChangeAsync(cancellationToken))
            {
                if (!IsCurrent())
                    return 0;
                cancellationToken.ThrowIfCancellationRequested();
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
            if (!cancellationToken.IsCancellationRequested)
                AppEvents.RaiseSubscriptionChanged();
        }
    }

    private static async Task<(List<Server> Servers, SubscriptionMetadata Metadata)> LoadCandidatesAsync(
        string link, string userAgent, string? proxyServer, NodeImportIssues issues, CancellationToken cancellationToken)
    {
        using var client = WebUtil.CreateHttpClient(userAgent: userAgent, proxyServer: proxyServer);
        using var response = await client.GetAsync(link, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            issues.DocumentError("Incomplete subscription response.");
            throw new InvalidDataException(issues.Summary);
        }
        var metadata = new SubscriptionMetadata(response);
        var servers = ShareLink.ParseCandidates(await response.Content.ReadAsStringAsync(cancellationToken), issues, metadata);
        if (servers.Count == 0)
            throw new InvalidDataException(issues.Summary.Length > 0 ? issues.Summary :
                i18N.Translate("The subscription contains no supported nodes. Try a different User-Agent."));
        return (servers, metadata);
    }

    // Called under the configuration lock, after rechecking the subscription.
    private static async Task<string> PrepareGroupAsync(Setting settings, List<Server> servers, Subscription item,
        SubscriptionMetadata metadata, bool addOnSuccess, NodeImportIssues issues, CancellationToken cancellationToken)
    {
        var group = item.Remark;
        var groupName = NodeGroupHelper.NormalizeGroup(group);
        List<Server>? previous = null;
        if (addOnSuccess)
        {
            var automaticName = string.IsNullOrWhiteSpace(group) ||
                string.Equals(group, new Uri(item.Link).Host, StringComparison.OrdinalIgnoreCase);
            groupName = NodeGroupHelper.MakeUniqueGroupName(automaticName ? metadata.Title ?? group : group);
        }
        else
        {
            previous = settings.Server.Where(server => server.IsSub &&
                NodeGroupHelper.GroupEquals(server.Group, groupName)).ToList();
        }

        // Keep core preferences stable under the configuration lock. The worker only
        // modifies private lists and new nodes, never the collection displayed by WinUI.
        var subscription = item.ShallowCopy();
        await Task.Run(() =>
        {
            if (previous != null)
                InheritIds(previous, servers);
            foreach (var server in servers)
            {
                server.Group = groupName;
                server.IsSub = true;
            }
            issues.FilterByCore(servers, subscription, cancellationToken);
        }, cancellationToken);
        return groupName;
    }

    /// <summary>
    ///     Carry local scene IDs and overrides across refreshes without relying on subscription order.
    /// </summary>
    public static void InheritIds(List<Server> previous, IReadOnlyList<Server> updated)
    {
        static (EConfigType, string, int) Endpoint(Server server) =>
            (server.ConfigType, server.Address?.ToUpperInvariant() ?? "", server.Port);

        var oldByEndpoint = previous.ToLookup(Endpoint);
        var matched = new HashSet<Server>();
        foreach (var group in updated.GroupBy(Endpoint))
        {
            var old = oldByEndpoint[group.Key];
            if (!old.Any()) continue;
            // Only a unique endpoint can safely survive both a rename and a transport change.
            if (old.Count() == 1 && group.Count() == 1)
                Transfer(old.Single(), group.Single());
            else
                MatchSharedEndpoint(old, group, Transfer);
        }
        previous.RemoveAll(matched.Contains);

        void Transfer(Server source, Server target)
        {
            target.Id = source.Id;
            target.ProtoExtra.CustomCoreId = source.ProtoExtra.CustomCoreId;
            target.MuxEnabled ??= source.MuxEnabled;
            matched.Add(source);
        }
    }

    private static void MatchSharedEndpoint(IEnumerable<Server> previous, IEnumerable<Server> updated,
        Action<Server, Server> transfer)
    {
        // Capture remote values once, before any local overrides are applied.
        var old = previous.ToHashSet();
        var current = updated.ToHashSet();
        var routes = old.Union(current).ToDictionary(node => node, TransportSettings);

        // Identical duplicates keep list order only if their count is unchanged.
        Match(previous, updated, n => (n.Remarks, n.Username, n.Password, routes[n]), allowDuplicates: true);
        Match(old, current, n => (n.Username, n.Password, routes[n]));
        // Providers can rotate credentials for every route at once.
        if (old.Count == current.Count)
            Match(old, current, n => (n.Remarks, routes[n]));
        // A name alone must be unique in the original lists, not just among unmatched rows.
        Match(previous.Where(HasName), updated.Where(HasName), n => n.Remarks);

        static bool HasName(Server node) => !string.IsNullOrWhiteSpace(node.Remarks);

        void Match<TKey>(IEnumerable<Server> sources, IEnumerable<Server> targets, Func<Server, TKey> key,
            bool allowDuplicates = false)
        {
            if (old.Count == 0 || current.Count == 0) return;
            var existing = sources.ToLookup(key);
            foreach (var candidates in targets.ToLookup(key))
            {
                var prior = existing[candidates.Key];
                if (!allowDuplicates && candidates.Count() != 1 || prior.Count() != candidates.Count()) continue;
                foreach (var (source, target) in prior.Zip(candidates))
                {
                    if (!old.Contains(source) || !current.Contains(target)) continue;
                    transfer(source, target);
                    old.Remove(source);
                    current.Remove(target);
                }
            }
        }
    }

    // Exclude the local core selection and Mieru display name from route identity.
    private static object TransportSettings(Server server) => new
    {
        server.Network, server.HeaderType, server.RequestHost, server.Path,
        server.StreamSecurity, server.Sni, server.Alpn, server.Fingerprint, server.AllowInsecure, server.Cert,
        server.CertSha, server.PublicKey, server.ShortId, server.SpiderX, server.Mldsa65Verify, server.Extra,
        server.EchEnabled, server.EchConfigList, server.EchForceQuery, server.EchQueryServerName,
        Options = server.ProtoExtra with { CustomCoreId = null, MieruProfile = null },
        Ssr = server is ShadowsocksRServer ssr
            ? (ssr.EncryptMethod, ssr.Protocol, ssr.ProtocolParam, ssr.OBFS, ssr.OBFSParam) : default
    };
}
