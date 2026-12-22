#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Models;
using Netch.Servers;
using Netch.Services;
using Netch.Utils;

namespace Tests;

[TestClass]
[DoNotParallelize]
public sealed class SceneRouteBindingsTests
{
    private Setting _savedSettings = null!;

    [TestInitialize]
    public void SaveSettings() => _savedSettings = Netch.Global.Settings;

    [TestCleanup]
    public void RestoreSettings() => Netch.Global.Settings = _savedSettings;

    [TestMethod]
    public void ResolveRouteFollowsProtocolAndModeInheritanceOrder()
    {
        var modeBinding = new ModeRouteBinding(
            Default: new RouteTarget("mode-default"),
            Tcp: new RouteTarget("mode-tcp", "mode-front"));
        var scene = new Scene
        {
            ServerId = "hk",
            PreProxyServerId = "front",
            TcpRoute = new RouteTarget("scene-tcp"),
            UdpRoute = new RouteTarget("scene-udp"),
            ModeRoutes = new Dictionary<string, ModeRouteBinding>
            {
                [@"Game\Steam.json"] = modeBinding,
                [@"Game\Discord.json"] = new(Default: new RouteTarget("discord-default"))
            }
        };

        Assert.AreEqual(new RouteTarget("mode-tcp", "mode-front"), scene.ResolveRoute(@"game\steam.JSON", false));
        Assert.AreEqual(new RouteTarget("mode-default"), scene.ResolveRoute(@"Game\Steam.json", true));
        Assert.AreEqual(new RouteTarget("discord-default"), scene.ResolveRoute(@"Game\Discord.json", false));
        Assert.AreEqual(new RouteTarget("discord-default"), scene.ResolveRoute(@"Game\Discord.json", true));
        Assert.AreEqual(new RouteTarget("scene-udp"), scene.ResolveRoute("missing.json", true));
        Assert.AreEqual(new RouteTarget("scene-tcp"), scene.ResolveRoute(null, false));
        Assert.AreEqual(new RouteTarget("scene-udp"), scene.ResolveRoute(null, true));

        scene.TcpRoute = null;
        scene.UdpRoute = null;
        Assert.AreEqual(new RouteTarget("hk", "front"), scene.ResolveRoute("missing.json", true));
        Assert.AreEqual(new RouteTarget("mode-default"), scene.ResolveRoute(@"Game\Steam.json", true));

        var direct = new Scene { ServerId = string.Empty };
        Assert.AreEqual(RouteTarget.Direct, direct.ResolveRoute(null, false));
        Assert.IsTrue(direct.ResolveRoute(null, true).IsDirect);
        Assert.IsTrue(new RouteTarget(string.Empty, "front").IsDirect);
    }

    [TestMethod]
    public void LegacyAndDuplicateCaseJsonNormalizeWithoutSerializingComputedProperties()
    {
        const string legacyJson = """{"Id":"s1","Name":"Legacy","ModeId":"Game\\Steam.json","ServerId":"hk"}""";
        var legacy = JsonSerializer.Deserialize<Scene>(legacyJson)!;
        legacy.NormalizeModes();
        Assert.IsNotNull(legacy.ModeRoutes);
        Assert.IsEmpty(legacy.ModeRoutes);
        Assert.IsNull(legacy.PreProxyServerId);
        Assert.IsNull(legacy.TcpRoute);
        Assert.IsNull(legacy.UdpRoute);
        Assert.IsNull(legacy.DnsRoute);
        Assert.IsFalse(legacy.HasCustomRoutes);
        Assert.AreEqual(new RouteTarget("hk"), legacy.ResolveRoute(null, false));

        const string duplicateCaseJson = """
            {
              "ServerId": "hk",
              "ModeRoutes": {
                "Game\\Steam.json": { "Tcp": { "ServerId": "jp" } },
                "game\\steam.json": { "Udp": { "ServerId": "" } }
              }
            }
            """;
        var normalized = JsonSerializer.Deserialize<Scene>(duplicateCaseJson)!;
        Assert.AreEqual(1, normalized.ModeRoutes.Count);
        Assert.IsTrue(normalized.ModeRoutes.ContainsKey(@"GAME\STEAM.JSON"));
        Assert.IsTrue(normalized.ModeRoutes[@"Game\Steam.json"].Udp!.IsDirect);
        Assert.IsNull(normalized.ModeRoutes[@"Game\Steam.json"].Tcp);

        normalized.ModeRoutes[@" Game\Steam.json "] = new(Default: new RouteTarget("mode"));
        normalized.NormalizeModes();
        Assert.AreEqual(1, normalized.ModeRoutes.Count);
        Assert.IsTrue(normalized.ModeRoutes.ContainsKey(@"Game\Steam.json"));
        Assert.AreEqual(new RouteTarget("mode"), normalized.ModeRoutes[@"Game\Steam.json"].Default);

        var scene = new Scene
        {
            ServerId = "hk",
            PreProxyServerId = "front",
            TcpRoute = new RouteTarget("tcp", "tcp-front"),
            UdpRoute = RouteTarget.Direct,
            DnsRoute = new RouteTarget("dns"),
            ModeRoutes = new Dictionary<string, ModeRouteBinding>
            {
                [@"Game\Steam.json"] = new(Default: new RouteTarget("mode-default"), Udp: new RouteTarget("mode-udp"))
            }
        };
        var options = Netch.Global.NewCustomJsonSerializerOptions();
        var sceneJson = JsonSerializer.Serialize(scene, options);
        Assert.IsFalse(sceneJson.Contains("\"HasCustomRoutes\"", StringComparison.Ordinal));
        Assert.IsTrue(sceneJson.Contains("\"ModeRoutes\"", StringComparison.Ordinal));
        Assert.IsTrue(sceneJson.Contains("\"TcpRoute\"", StringComparison.Ordinal));
        var routeJson = JsonSerializer.Serialize(RouteTarget.Direct, options);
        Assert.IsFalse(routeJson.Contains("\"IsDirect\"", StringComparison.Ordinal));
        Assert.IsFalse(routeJson.Contains("\"Direct\"", StringComparison.Ordinal));

        var roundTrip = JsonSerializer.Deserialize<Scene>(sceneJson, options)!;
        Assert.IsTrue(scene.HasSameRoutes(roundTrip));
        Assert.IsTrue(roundTrip.HasCustomRoutes);
        Assert.AreEqual(RouteTarget.Direct, roundTrip.UdpRoute);
        Assert.AreEqual(new RouteTarget("mode-udp"), roundTrip.ResolveRoute(@"GAME\STEAM.JSON", true));
    }

    [TestMethod]
    public void DuplicateApplyEditsAndRouteComparisonKeepIndependentBindings()
    {
        var binding = new ModeRouteBinding(Default: new RouteTarget("mode"), Tcp: new RouteTarget("tcp", "front"));
        var source = new Scene
        {
            Name = "Source",
            ServerId = "hk",
            PreProxyServerId = "front",
            TcpRoute = new RouteTarget("tcp"),
            UdpRoute = RouteTarget.Direct,
            DnsRoute = new RouteTarget("dns"),
            ModeIds = [@"Game\A.json"]
        };
        source.ModeRoutes[@"Game\A.json"] = binding;

        var copy = source.Duplicate("Copy");
        Assert.IsTrue(source.HasSameRoutes(copy));
        Assert.AreEqual("Copy", copy.Name);
        Assert.AreEqual("front", copy.PreProxyServerId);
        Assert.AreEqual(source.TcpRoute, copy.TcpRoute);
        Assert.AreEqual(source.UdpRoute, copy.UdpRoute);
        Assert.AreEqual(source.DnsRoute, copy.DnsRoute);
        Assert.AreEqual(binding, copy.ModeRoutes[@"game\a.JSON"]);

        copy.ModeRoutes[@"game\a.JSON"] = new(Tcp: new RouteTarget("copy-tcp"));
        Assert.AreEqual(binding, source.ModeRoutes[@"Game\A.json"]);
        Assert.IsFalse(source.HasSameRoutes(copy));

        copy = source.Duplicate("Same routes");
        copy.Name = "Renamed";
        copy.ModeIds = [@"Game\B.json"];
        Assert.IsTrue(source.HasSameRoutes(copy));
        copy.ServerId = "jp";
        Assert.IsFalse(source.HasSameRoutes(copy));
        copy.ServerId = source.ServerId;
        copy.PreProxyServerId = "other-front";
        Assert.IsFalse(source.HasSameRoutes(copy));
        copy.PreProxyServerId = source.PreProxyServerId;
        copy.ModeRoutes[@"Game\A.json"] = binding with { Default = new RouteTarget("other-mode") };
        Assert.IsFalse(source.HasSameRoutes(copy));

        var caseInsensitive = new Scene { ServerId = "hk", ModeRoutes = new() { [@"game\a.JSON"] = binding } };
        var sameBinding = new Scene { ServerId = "hk", ModeRoutes = new() { [@"Game\A.json"] = binding } };
        Assert.IsTrue(caseInsensitive.HasSameRoutes(sameBinding));

        var draft = source.Duplicate("Draft");
        draft.PreProxyServerId = "new-front";
        draft.TcpRoute = new RouteTarget("new-tcp");
        draft.UdpRoute = new RouteTarget("new-udp");
        draft.DnsRoute = new RouteTarget("new-dns");
        draft.ModeRoutes[@"Game\A.json"] = new(Default: new RouteTarget("new-mode"));
        source.ApplyEdits(draft);
        Assert.IsTrue(source.HasSameRoutes(draft));
        Assert.AreEqual("new-front", source.PreProxyServerId);
        Assert.AreEqual(new RouteTarget("new-mode"), source.ModeRoutes[@"GAME\A.JSON"].Default);
        draft.ModeRoutes[@"Game\A.json"] = new(Default: new RouteTarget("changed-later"));
        Assert.AreEqual(new RouteTarget("new-mode"), source.ModeRoutes[@"GAME\A.JSON"].Default);
    }

    [TestMethod]
    public void CustomRoutesReferencesAndInvalidBindingsArePreserved()
    {
        var plain = new Scene { ServerId = "hk" };
        Assert.IsFalse(plain.HasCustomRoutes);
        CollectionAssert.AreEquivalent(new[] { "hk" }, plain.GetReferencedServerIds().ToArray());

        var front = new Scene { ServerId = "hk", PreProxyServerId = "front" };
        Assert.IsTrue(front.HasCustomRoutes);
        CollectionAssert.AreEquivalent(new[] { "hk", "front" }, front.GetReferencedServerIds().ToArray());

        var direct = new Scene
        {
            ServerId = "hk",
            TcpRoute = RouteTarget.Direct,
            ModeRoutes = new() { [@"Game\Direct.json"] = new(Tcp: RouteTarget.Direct) }
        };
        Assert.IsTrue(direct.HasCustomRoutes);
        CollectionAssert.AreEquivalent(new[] { "hk" }, direct.GetReferencedServerIds().ToArray());

        var emptyBinding = new Scene
        {
            ServerId = "hk",
            ModeRoutes = new() { [@"Game\Missing.json"] = new() }
        };
        Assert.IsFalse(emptyBinding.HasCustomRoutes);
        emptyBinding.SetModeIds([@"Game\Other.json"]);
        Assert.IsTrue(emptyBinding.ModeRoutes.ContainsKey(@"game\missing.JSON"));
        Assert.IsTrue(emptyBinding.HasSameRoutes(new Scene { ServerId = "hk" }));

        var routed = new Scene
        {
            ServerId = "hk",
            PreProxyServerId = "front",
            TcpRoute = new RouteTarget("tcp", "tcp-front"),
            UdpRoute = RouteTarget.Direct,
            DnsRoute = new RouteTarget("dns", "dns-front"),
            ModeRoutes = new()
            {
                [@"Game\A.json"] = new(
                    Default: new RouteTarget("mode-default", "mode-front"),
                    Tcp: new RouteTarget("tcp"),
                    Udp: RouteTarget.Direct),
                [@"Game\Missing.json"] = new(Default: new RouteTarget("missing-mode-node", "missing-mode-front"))
            }
        };
        Assert.IsTrue(routed.HasCustomRoutes);
        CollectionAssert.AreEquivalent(
            new[]
            {
                "hk", "front", "tcp", "tcp-front", "dns", "dns-front",
                "mode-default", "mode-front", "missing-mode-node", "missing-mode-front"
            },
            routed.GetReferencedServerIds().ToArray());
        routed.SetModeIds([@"Game\A.json"]);
        Assert.IsTrue(routed.ModeRoutes.ContainsKey(@"Game\Missing.json"));
    }

    [TestMethod]
    public void ModeRenameMovesBindingsAndCanBeRolledBack()
    {
        var binding = new ModeRouteBinding(Default: new RouteTarget("mode"), Tcp: new RouteTarget("tcp", "front"));
        var scene = new Scene
        {
            ServerId = "hk",
            ModeIds = [@"Game\Old.json"],
            HotRuleModeId = @"Game\Old.json"
        };
        scene.ModeRoutes[@"game\old.JSON"] = binding;
        scene.ModeRoutes[@"Game\Orphan.json"] = new(Tcp: new RouteTarget("orphan"));

        Assert.IsTrue(scene.ReplaceModeId(@"GAME\OLD.JSON", @"Custom\New.json"));
        Assert.IsTrue(scene.UsesMode(@"Custom\New.json"));
        Assert.IsFalse(scene.UsesMode(@"Game\Old.json"));
        Assert.AreEqual(@"Custom\New.json", scene.HotRuleModeId);
        Assert.IsFalse(scene.ModeRoutes.ContainsKey(@"Game\Old.json"));
        Assert.AreEqual(binding, scene.ModeRoutes[@"custom\new.JSON"]);
        Assert.IsTrue(scene.ModeRoutes.ContainsKey(@"game\orphan.JSON"));

        Assert.IsTrue(scene.ReplaceModeId(@"GAME\ORPHAN.JSON", @"Custom\Orphan2.json"));
        Assert.IsTrue(scene.ModeRoutes.ContainsKey(@"custom\orphan2.JSON"));
        Assert.IsFalse(scene.ModeRoutes.ContainsKey(@"Game\Orphan.json"));
        Assert.IsFalse(scene.ReplaceModeId(@"Missing.json", @"Custom\Other.json"));

        var snapshotModes = scene.GetEffectiveModeIds().ToArray();
        var snapshotOverlay = scene.HotRuleModeId;
        var snapshotRoutes = new Dictionary<string, ModeRouteBinding>(scene.ModeRoutes, StringComparer.OrdinalIgnoreCase);
        Assert.IsTrue(scene.ReplaceModeId(@"Custom\New.json", @"Custom\Renamed.json"));
        Assert.IsTrue(scene.ModeRoutes.ContainsKey(@"Custom\Renamed.json"));
        Assert.IsFalse(scene.ModeRoutes.ContainsKey(@"Custom\New.json"));

        scene.SetModeIds(snapshotModes);
        scene.HotRuleModeId = snapshotOverlay;
        scene.ModeRoutes = snapshotRoutes;
        Assert.IsTrue(scene.ModeRoutes.ContainsKey(@"Custom\New.json"));
        Assert.IsFalse(scene.ModeRoutes.ContainsKey(@"Custom\Renamed.json"));
        Assert.AreEqual(binding, scene.ModeRoutes[@"custom\new.JSON"]);

        var orphanOnly = new Scene { ServerId = "hk", ModeIds = [@"Game\A.json"] };
        orphanOnly.ModeRoutes[@"Game\B.json"] = new(Tcp: new RouteTarget("orphan"));
        Assert.IsTrue(orphanOnly.ReplaceModeId(@"Game\B.json", @"Game\C.json"));
        Assert.IsTrue(orphanOnly.UsesMode(@"Game\A.json"));
        Assert.IsTrue(orphanOnly.ModeRoutes.ContainsKey(@"Game\C.json"));
        Assert.IsFalse(orphanOnly.ModeRoutes.ContainsKey(@"Game\B.json"));
    }

    [TestMethod]
    public void NodeAndGroupCountsIncludeSceneAndModeRouteReferences()
    {
        var hk = new SocksServer { Id = "hk", Remarks = "HK" };
        var front = new SocksServer { Id = "front", Remarks = "Front" };
        var tcp = new SocksServer { Id = "tcp", Remarks = "TCP" };
        var modeNode = new SocksServer { Id = "mode-node", Remarks = "Mode" };
        var modeFront = new SocksServer { Id = "mode-front", Remarks = "Mode front" };

        var first = new Scene
        {
            ServerId = "hk",
            PreProxyServerId = "front",
            TcpRoute = new RouteTarget("tcp"),
            ModeRoutes = new()
            {
                [@"Game\A.json"] = new(Default: new RouteTarget("mode-node", "mode-front")),
                [@"Game\Orphan.json"] = new()
            }
        };
        first.SetModeIds([@"Game\A.json"]);
        var second = new Scene
        {
            ServerId = "hk",
            ModeRoutes = new()
            {
                [@"game\a.JSON"] = new(Default: new RouteTarget("mode-node"))
            }
        };
        second.SetModeIds([@"Game\B.json"]);
        var scenes = new[] { first, second };

        Assert.AreEqual(2, NodeGroupHelper.CountAffectedScenes([hk], scenes));
        Assert.AreEqual(1, NodeGroupHelper.CountAffectedScenes([front], scenes));
        Assert.AreEqual(1, NodeGroupHelper.CountAffectedScenes([tcp], scenes));
        Assert.AreEqual(2, NodeGroupHelper.CountAffectedScenes([modeNode], scenes));
        Assert.AreEqual(1, NodeGroupHelper.CountAffectedScenes([modeFront], scenes));
        Assert.AreEqual(1, NodeGroupHelper.CountAffectedScenes([front, tcp], scenes));

        Netch.Global.Settings = new Setting { Scenes = [first, second] };
        first.UdpRoute = new("hk");
        var nodeCounts = SceneService.CountNodeReferences();
        Assert.AreEqual(2, nodeCounts["hk"]);
        Assert.AreEqual(2, nodeCounts["mode-node"]);
        Assert.AreEqual(1, nodeCounts["mode-front"]);
        var counts = SceneService.CountModeReferences();
        Assert.AreEqual(2, counts[@"GAME\A.JSON"]);
        Assert.AreEqual(1, counts[@"game\b.JSON"]);
        Assert.AreEqual(1, counts[@"Game\Orphan.json"]);
        Assert.AreEqual(3, counts.Count);
        Assert.IsTrue(SceneService.ReferencesMode(first, @"GAME\ORPHAN.JSON"));
        Assert.IsFalse(first.UsesMode(@"Game\Orphan.json"));
        Assert.IsTrue(SceneService.ReferencesMode(second, @"Game\A.json"));
    }
}
