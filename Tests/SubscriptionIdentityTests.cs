using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Models;
using Netch.Servers;
using Netch.Services;
using Netch.Utils;

namespace Tests;

[TestClass]
[DoNotParallelize]
public sealed class SubscriptionIdentityTests
{
    private const string Link = "vless://12345678-1234-4321-b123-123456789abc@node.example:443?security=tls&type=ws&path=/";

    private sealed class RefreshContext(NodeImportIssues issues) : SynchronizationContext
    {
        public int? SkippedOnFirstPost { get; private set; }

        public override void Post(SendOrPostCallback callback, object state)
        {
            SkippedOnFirstPost ??= issues.Skipped;
            base.Post(value =>
            {
                var previous = Current;
                SetSynchronizationContext(this);
                try { callback(value); }
                finally { SetSynchronizationContext(previous); }
            }, state);
        }
    }

    private static async Task WithSubscriptionAsync(Func<HttpListener, Subscription, Server, Task> run)
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)tcp.LocalEndpoint).Port}/";
        tcp.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add(url);
        listener.Start();
        var before = Netch.Global.Settings;
        var sub = new Subscription { Link = url, Remark = "Local" };
        var old = new SocksServer("n0.example", 1080) { Group = sub.Remark };
        var settings = new Setting { Subscription = [sub], Server = [old] };
        Netch.Global.Settings = settings;
        try { await run(listener, sub, old); }
        finally { Netch.Global.Settings = before; }
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [TestMethod]
    public Task BatchReportsProgressOncePerItemAndRetriesOnlyCurrentFailures() =>
        WithSubscriptionAsync(async (listener, sub, old) =>
        {
            var failed = new Subscription { Link = sub.Link + "failed", Remark = "Backup" };
            var removed = new Subscription { Link = sub.Link + "removed", Remark = "Removed" };
            Netch.Global.Settings.Subscription.Add(failed);
            var batch = new SubscriptionBatch([sub, failed, sub, removed, new Subscription { Enable = false }], false);
            var states = new List<(int, RefreshState)>();
            var notifications = 0;
            void Notify(string text, bool info) => notifications++;
            AppEvents.NotificationRequested += Notify;
            try
            {
                var work = batch.RunAsync(null, entry => states.Add((batch.Completed, entry.State)), CancellationToken.None);
                var first = await listener.GetContextAsync().WaitAsync(Timeout);
                first.Response.Close(Encoding.UTF8.GetBytes("socks5://n0.example:1080#New"), false);
                var second = await listener.GetContextAsync().WaitAsync(Timeout);
                second.Response.StatusCode = 503;
                second.Response.Close();
                await work.WaitAsync(Timeout);
                Assert.AreEqual(0, notifications);
                Assert.AreEqual(3, batch.Completed);
                Assert.AreEqual(1, batch.Failed);
                Assert.AreEqual(1, batch.Updated);
                Assert.AreEqual("HTTP 503", batch.Items[1].Error);
                Assert.AreSame(failed, batch.Items.Single(i => i.CanRetry).Subscription);
                failed.Link += "changed";
                Assert.IsFalse(batch.Items[1].CanRetry);
                CollectionAssert.AreEqual(new[] { (0, RefreshState.Updating), (1, RefreshState.Updated),
                    (1, RefreshState.Updating), (2, RefreshState.Failed), (2, RefreshState.Updating),
                    (3, RefreshState.Skipped) }, states);
            }
            finally { AppEvents.NotificationRequested -= Notify; }
        });

    [TestMethod]
    public Task MetadataOnlyRefreshKeepsLiveNodesAndTheirLatency() =>
        WithSubscriptionAsync(async (listener, sub, old) =>
        {
            async Task<bool> Update(string name, int total)
            {
                var batch = new SubscriptionBatch([sub], false);
                var task = batch.RunAsync(null, _ => { }, CancellationToken.None);
                var ctx = await listener.GetContextAsync().WaitAsync(Timeout);
                ctx.Response.AddHeader("subscription-userinfo", $"upload=0; download=0; total={total}");
                ctx.Response.Close(Encoding.UTF8.GetBytes($"socks5://n0.example:1080#A\nsocks5://n1.example:1080#{name}"), false);
                await task.WaitAsync(Timeout);
                Assert.AreEqual(1, batch.Updated);
                return batch.Items.Single().NodesChanged;
            }
            var nodes = Netch.Global.Settings.Server;
            Assert.IsTrue(await Update("B", 40));
            var a = nodes[0];
            var b = nodes[1];
            a.SetDelay(31);
            Assert.IsFalse(await Update("B", 20));
            Assert.AreEqual(20UL, sub.TrafficRemaining);
            Assert.AreSame(a, nodes[0]);
            Assert.AreSame(b, nodes[1]);
            Assert.AreEqual(31, nodes[0].Delay);
            Assert.IsTrue(await Update("C", 10));
            Assert.AreSame(a, nodes[0]);
            Assert.AreNotSame(b, nodes[1]);
            Assert.AreEqual(b.Id, nodes[1].Id);
            Assert.AreEqual("C", nodes[1].Remarks);
        });

    [TestMethod]
    public void ReconcileDoesNotResetTheListOrReplaceUnchangedRows()
    {
        var nodes = Enumerable.Range(0, 2000).Select(i => new SocksServer($"n{i}.example", 1080)).ToArray();
        var rows = new ObservableCollection<Server>(nodes);
        var changes = 0;
        rows.CollectionChanged += (_, e) =>
        {
            Assert.AreNotEqual(System.Collections.Specialized.NotifyCollectionChangedAction.Reset, e.Action);
            changes++;
        };
        NodeSortHelper.Reconcile(rows, nodes);
        Assert.AreEqual(0, changes);
        var replacement = new SocksServer("changed.example", 443) { Id = nodes[13].Id };
        var expected = nodes.Cast<Server>().ToList();
        expected[13] = replacement;
        expected.RemoveAt(20);
        expected.Insert(24, new SocksServer("added.example", 1080));
        (expected[0], expected[1]) = (expected[1], expected[0]);
        NodeSortHelper.Reconcile(rows, expected);
        CollectionAssert.AreEqual(expected, rows);
        Assert.AreEqual(4, changes);
    }

    [TestMethod]
    public Task CancelPendingAndQueuedRefreshWithoutRecordingFailure() =>
        WithSubscriptionAsync(async (listener, sub, old) =>
        {
            var settings = Netch.Global.Settings;
            using var exit = new CancellationTokenSource();
            var pending = SubscriptionUtil.UpdateServerAsync(sub, cancellationToken: exit.Token);
            var slow = await listener.GetContextAsync().WaitAsync(Timeout);
            using var queued = new CancellationTokenSource();
            var waiting = SubscriptionUtil.UpdateServerAsync(sub, cancellationToken: queued.Token);
            queued.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => waiting.WaitAsync(Timeout));
            Assert.IsFalse(pending.IsCompleted);
            exit.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => pending.WaitAsync(Timeout));
            slow.Response.Abort();
            Assert.IsFalse(sub.UpdateFailed);
            Assert.IsNull(sub.LastChecked);
            Assert.AreSame(old, settings.Server.Single());
        });

    [TestMethod]
    public Task RefreshDiscardsResponseAfterSubscriptionEditOrDeletion() =>
        WithSubscriptionAsync(async (listener, sub, old) =>
        {
            var settings = Netch.Global.Settings;
            var url = sub.Link;
            Action[] changes = [() => sub.Enable = false, () => sub.Link += "new",
                () => sub.Remark = "Moved", () => settings.Subscription.Remove(sub)];
            foreach (var change in changes)
            {
                var refresh = SubscriptionUtil.UpdateServerAsync(sub);
                var request = await listener.GetContextAsync().WaitAsync(Timeout);
                change();
                request.Response.Close(Encoding.UTF8.GetBytes(Link + "new"), false);
                Assert.AreEqual(0, await refresh.WaitAsync(Timeout));
                Assert.IsNull(sub.LastChecked);
                Assert.AreSame(old, settings.Server.Single());
                sub.Enable = true;
                sub.Link = url;
                sub.Remark = "Local";
            }
        });

    [TestMethod]
    public Task LargeRefreshParsesOffUiAndPublishesOnCallerContext() =>
        WithSubscriptionAsync(async (listener, sub, old) =>
        {
            var settings = Netch.Global.Settings;
            var issues = new NodeImportIssues();
            var ui = new RefreshContext(issues);
            var original = SynchronizationContext.Current;
            Task<int> update;
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                update = SubscriptionUtil.UpdateCoreAsync(sub, issues: issues);
            }
            finally { SynchronizationContext.SetSynchronizationContext(original); }

            var context = await listener.GetContextAsync().WaitAsync(Timeout);
            var links = Enumerable.Range(0, 2000).Select(i => $"socks5://n{i}.example:1080#Node{i}");
            var body = string.Join("\n", links.Append("unknown://bad.example:443"));
            SynchronizationContext publishedOn = null;
            void Published() => publishedOn = SynchronizationContext.Current;
            AppEvents.SubscriptionChanged += Published;
            try
            {
                context.Response.Close(Encoding.UTF8.GetBytes(body), false);
                Assert.AreEqual(2000, await update.WaitAsync(Timeout));
            }
            finally { AppEvents.SubscriptionChanged -= Published; }
            Assert.AreSame(ui, publishedOn);
            // Even the last line must have been parsed before the UI resumes.
            Assert.AreEqual(1, ui.SkippedOnFirstPost);
            Assert.AreEqual(old.Id, settings.Server[0].Id);
            Assert.IsNotNull(sub.LastUpdated);
        });

    [TestMethod]
    public async Task SharedNetchLinksAndReorderedTwinsCannotStealSceneBindings()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)tcp.LocalEndpoint).Port}/";
        tcp.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add(url);
        listener.Start();
        var before = Netch.Global.Settings;
        var settings = new Setting();
        Netch.Global.Settings = settings;
        try
        {
            var left = new Subscription { Link = url + "left", Remark = "A" };
            var right = new Subscription { Link = url + "right", Remark = "B" };
            settings.Subscription.AddRange([left, right]);
            async Task<int> Refresh(Subscription subscription, string body)
            {
                var task = SubscriptionUtil.UpdateCoreAsync(subscription);
                var context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5));
                context.Response.Close(Encoding.UTF8.GetBytes(body), false);
                return await task.WaitAsync(TimeSpan.FromSeconds(5));
            }

            var original = ShareLink.ParseText(Link + "first#Shared").Single();
            var shared = ShareLink.GetNetchLink(original);
            using var exported = JsonDocument.Parse(ShareLink.URLSafeBase64Decode(shared["Netch://".Length..]));
            Assert.IsFalse(exported.RootElement.TryGetProperty("Id", out _));
            var legacy = "Netch://" + ShareLink.URLSafeBase64Encode(
                JsonSerializer.Serialize(original, original.GetType(), Netch.Global.NewCustomJsonSerializerOptions()));
            var other = Link + "second#Shared";
            Assert.AreEqual(2, await Refresh(left, legacy + "\n" + other));
            Assert.AreEqual(1, await Refresh(right, legacy));
            var target = settings.Server[0];
            target.ProtoExtra.CustomCoreId = CustomCoreHelper.BuiltInCoreId;
            target.MuxEnabled = false;
            var scene = new Scene { ServerId = target.Id };
            Assert.AreNotEqual(original.Id, target.Id);
            Assert.AreEqual(3, settings.Server.Select(node => node.Id).Distinct().Count());
            Assert.AreSame(target, SceneService.FindServer(scene));

            Assert.AreEqual(2, await Refresh(left, other + "\n" + legacy));
            var restored = SceneService.FindServer(scene);
            Assert.IsNotNull(restored);
            Assert.AreEqual("A", restored.Group);
            Assert.AreEqual("/first", restored.Path);
            Assert.AreEqual(CustomCoreHelper.BuiltInCoreId, restored.ProtoExtra.CustomCoreId);
            Assert.AreEqual(false, restored.MuxEnabled);
            Assert.IsNull(settings.Server.Single(s => s.Path == "/second").ProtoExtra.CustomCoreId);
        }
        finally
        {
            Netch.Global.Settings = before;
        }
    }

    [TestMethod]
    public void LoadingOldDuplicateIdsPreservesTheFirstSceneTargetAndIsIdempotent()
    {
        var settings = new Setting();
        var original = ShareLink.ParseText(Link + "one").Single();
        var duplicate = ShareLink.ParseText(Link + "two").Single();
        var empty = ShareLink.ParseText(Link + "three").Single();
        duplicate.Id = original.Id;
        empty.Id = "";
        settings.Server.AddRange([original, duplicate, empty]);
        var scene = new Scene { ServerId = original.Id };
        settings.Scenes = [scene];
        Configuration.CheckSetting(settings);
        Assert.AreEqual(scene.ServerId, original.Id);
        var ids = settings.Server.Select(node => node.Id).ToArray();
        Assert.AreEqual(3, ids.Distinct().Count());
        Assert.IsFalse(ids.Any(string.IsNullOrWhiteSpace));
        Configuration.CheckSetting(settings);
        CollectionAssert.AreEqual(ids, settings.Server.Select(node => node.Id).ToArray());
    }

    [TestMethod]
    public void IdenticalDuplicatesKeepTheirOwnLocalBindingsWhenOtherNodesReorder()
    {
        const string same = Link + "left#Shared";
        const string other = Link + "right#Shared";
        var previous = ShareLink.ParseText($"{same}\n{other}\n{same}");
        var ids = previous.Select(node => node.Id).ToArray();
        previous[0].ProtoExtra.CustomCoreId = CustomCoreHelper.BuiltInCoreId;
        previous[2].MuxEnabled = false;
        var updated = ShareLink.ParseText($"{other}\n{same}\n{same}");
        SubscriptionUtil.InheritIds(previous, updated);
        CollectionAssert.AreEqual(new[] { ids[1], ids[0], ids[2] }, updated.Select(node => node.Id).ToArray());
        Assert.AreEqual(CustomCoreHelper.BuiltInCoreId, updated[1].ProtoExtra.CustomCoreId);
        Assert.IsNull(updated[2].ProtoExtra.CustomCoreId);
        Assert.AreEqual(false, updated[2].MuxEnabled);
        Assert.IsEmpty(previous);
    }

    [TestMethod]
    [DataRow(1, 2)]
    [DataRow(2, 1)]
    [DataRow(2, 3)]
    [DataRow(3, 2)]
    public void ChangedDuplicateCountDoesNotGuessWhichBindingSurvived(int before, int after)
    {
        const string same = Link + "left#Shared";
        var previous = ShareLink.ParseText(string.Join("\n", Enumerable.Repeat(same, before)));
        var updated = ShareLink.ParseText(string.Join("\n", Enumerable.Repeat(same, after)));
        var initialIds = updated.Select(node => node.Id).ToArray();
        previous[0].ProtoExtra.CustomCoreId = CustomCoreHelper.BuiltInCoreId;
        SubscriptionUtil.InheritIds(previous, updated);
        Assert.HasCount(before, previous);
        CollectionAssert.AreEqual(initialIds, updated.Select(node => node.Id).ToArray());
        Assert.IsTrue(updated.All(node => node.ProtoExtra.CustomCoreId == null));
    }

    [TestMethod]
    [DataRow("Shared")]
    [DataRow("New")]
    public void UnrelatedReplacementCannotInheritTheLastUnmatchedBinding(string newName)
    {
        var previous = ShareLink.ParseText($"{Link}first#Shared\n{Link}second#Shared");
        var removed = previous[0];
        var kept = previous[1];
        removed.ProtoExtra.CustomCoreId = CustomCoreHelper.BuiltInCoreId;
        removed.MuxEnabled = false;
        var updated = ShareLink.ParseText($"{Link}second#Shared\n{Link}third#{newName}");
        var newId = updated[1].Id;
        SubscriptionUtil.InheritIds(previous, updated);
        Assert.AreSame(removed, previous.Single());
        Assert.AreEqual(kept.Id, updated[0].Id);
        Assert.AreEqual(newId, updated[1].Id);
        Assert.IsNull(updated[1].ProtoExtra.CustomCoreId);
        Assert.IsNull(updated[1].MuxEnabled);
    }

    [TestMethod]
    public void SimultaneousCredentialRotationAndReorderingKeepDistinctRoutes()
    {
        var previous = ShareLink.ParseText($"{Link}left#Shared\n{Link}right#Shared");
        var left = previous[0];
        var right = previous[1];
        left.MuxEnabled = false;
        var rotated = Link.Replace("12345678-", "abcdef01-");
        var updated = ShareLink.ParseText($"{rotated}right#Shared\n{rotated}left#Shared");
        SubscriptionUtil.InheritIds(previous, updated);
        Assert.IsEmpty(previous);
        Assert.AreEqual(right.Id, updated[0].Id);
        Assert.AreEqual(left.Id, updated[1].Id);
        Assert.AreEqual(false, updated[1].MuxEnabled);
        Assert.AreNotEqual(left.Password, updated[1].Password);
    }

    [TestMethod]
    public void MieruProfileRenamePreservesTheBindingForEachTransport()
    {
        const string prefix = "mierus://u:p@edge.example?port=443&port=443&";
        var previous = ShareLink.ParseText(prefix + "profile=old&protocol=TCP&protocol=UDP");
        var updated = ShareLink.ParseText(prefix + "profile=new&protocol=UDP&protocol=TCP");
        var tcp = previous[0];
        var udp = previous[1];
        SubscriptionUtil.InheritIds(previous, updated);
        Assert.IsEmpty(previous);
        Assert.AreEqual(udp.Id, updated[0].Id);
        Assert.AreEqual(tcp.Id, updated[1].Id);
        Assert.AreEqual("new", updated[0].ProtoExtra.MieruProfile);
    }

    [TestMethod]
    public void MatchUniqueConnectionsBeforeRenamesAndAvoidAmbiguousFallback()
    {
        static MieruServer Node(string transport, string name) => new()
        {
            Address = "same.example", Port = 443, Remarks = name,
            ProtoExtra = { MieruTransport = transport, MieruPortRange = "443-449" }
        };
        var tcp = Node("TCP", "same");
        var udp = Node("UDP", "same");
        var moved = Node("UDP", "new");
        var unchanged = Node("TCP", "same");
        SubscriptionUtil.InheritIds([tcp, udp], [moved, unchanged]);
        Assert.AreEqual(udp.Id, moved.Id);
        Assert.AreEqual(tcp.Id, unchanged.Id);

        var previous = new List<Server> { tcp, udp };
        var unknown = Node("TCP", "same");
        unknown.Password = "rotated";
        var initial = unknown.Id;
        SubscriptionUtil.InheritIds(previous, [unknown]);
        Assert.AreEqual(initial, unknown.Id);
        Assert.HasCount(2, previous);
    }
}
