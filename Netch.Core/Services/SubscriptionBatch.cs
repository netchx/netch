using Netch.Models;
using Netch.Utils;

namespace Netch.Services;

public enum RefreshState { Waiting, Updating, Updated, Failed, Skipped }

public sealed class SubscriptionRefresh(Subscription subscription)
{
    public Subscription Subscription { get; } = subscription;
    public RefreshState State { get; internal set; }
    public bool NodesChanged { get; internal set; }
    public int NodeCount { get; internal set; }
    public string? Error { get; internal set; }
    internal string Link { get; } = subscription.Link;

    public bool CanRetry => State == RefreshState.Failed && Subscription.UpdateFailed &&
        Subscription.Enable && Subscription.Link == Link && Global.Settings.Subscription.Contains(Subscription);
}

public sealed class SubscriptionBatch(IEnumerable<Subscription> subscriptions, bool viaProxy)
{
    public bool ViaProxy { get; } = viaProxy;
    public IReadOnlyList<SubscriptionRefresh> Items { get; } = subscriptions.Where(s => s.Enable)
        .Distinct().Select(s => new SubscriptionRefresh(s)).ToArray();
    public int Completed { get; private set; }
    public int Failed => Items.Count(i => i.State == RefreshState.Failed);
    public int Updated => Items.Count(i => i.State == RefreshState.Updated);

    [Fody.ConfigureAwait(true)]
    public async Task RunAsync(string? proxy, Action<SubscriptionRefresh> changed, CancellationToken token)
    {
        foreach (var entry in Items)
        {
            token.ThrowIfCancellationRequested();
            entry.State = RefreshState.Updating;
            changed(entry);
            if (entry.Subscription.Link == entry.Link)
                entry.NodeCount = await SubscriptionUtil.UpdateCoreAsync(entry.Subscription, proxy,
                    cancellationToken: token, refresh: entry);
            if (entry.State == RefreshState.Updating)
                entry.State = RefreshState.Skipped;
            Completed++;
            changed(entry);
        }
    }
}
