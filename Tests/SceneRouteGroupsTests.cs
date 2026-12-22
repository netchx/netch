#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Models;
using Netch.Services;

namespace Tests;

[TestClass]
public sealed class SceneRouteGroupsTests
{
    [TestMethod]
    public void BuildStartsWithSceneDefaultAndPreservesEffectiveOrder()
    {
        var scene = new Scene
        {
            ServerId = "hk",
            ModeId = "Legacy.json",
            ModeIds =
            [
                " ",
                @"Game\Inherit.json",
                @"game\inherit.JSON",
                @"Web\Tunnel.json",
                @"Game\Route.json",
                @"Game\Empty.json",
                @"GAME\ROUTE.JSON"
            ],
            ModeRoutes = new()
            {
                [@"Game\Route.json"] = new(Default: new RouteTarget("jp")),
                [@"Game\Empty.json"] = new(),
                [@"Web\Tunnel.json"] = new(Tcp: new RouteTarget("unused"))
            }
        };
        var processModeIds = new HashSet<string>(StringComparer.Ordinal)
        {
            @"game\inherit.JSON",
            @"GAME\ROUTE.JSON",
            @"game\empty.json"
        };

        var groups = SceneRouteGroups.Build(scene, processModeIds);

        Assert.AreEqual(2, groups.Count);
        Assert.IsNull(groups[0].Binding);
        CollectionAssert.AreEqual(
            new[] { @"Game\Inherit.json", @"Web\Tunnel.json", @"Game\Empty.json" },
            groups[0].ModeIds.ToArray());
        Assert.AreEqual(new ModeRouteBinding(Default: new RouteTarget("jp")), groups[1].Binding);
        CollectionAssert.AreEqual(new[] { @"Game\Route.json" }, groups[1].ModeIds.ToArray());

        var emptyGroups = SceneRouteGroups.Build(new Scene(), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert.AreEqual(1, emptyGroups.Count);
        Assert.IsNull(emptyGroups[0].Binding);
        Assert.IsEmpty(emptyGroups[0].ModeIds);
    }

    [TestMethod]
    public void BuildMergesEquivalentBindingsWithoutMergingExplicitPinsIntoInheritedRoutes()
    {
        var sceneDefault = new RouteTarget("hk", "front");
        var scene = new Scene
        {
            ServerId = "hk",
            PreProxyServerId = "front",
            ModeIds = ["inherit.json", "pinned.json", "split-same.json", "default-plus-split.json", "tcp-only.json", "udp-only.json"],
            ModeRoutes = new()
            {
                ["pinned.json"] = new(Default: sceneDefault),
                ["split-same.json"] = new(Tcp: sceneDefault, Udp: new RouteTarget("hk", "front")),
                ["default-plus-split.json"] = new(Default: sceneDefault, Tcp: sceneDefault, Udp: sceneDefault),
                ["tcp-only.json"] = new(Tcp: sceneDefault),
                ["udp-only.json"] = new(Udp: sceneDefault)
            }
        };
        var processModeIds = new HashSet<string>(scene.GetEffectiveModeIds(), StringComparer.Ordinal);

        var groups = SceneRouteGroups.Build(scene, processModeIds);

        Assert.AreEqual(4, groups.Count);
        Assert.IsNull(groups[0].Binding);
        CollectionAssert.AreEqual(new[] { "inherit.json" }, groups[0].ModeIds.ToArray());
        Assert.AreEqual(new ModeRouteBinding(Default: sceneDefault), groups[1].Binding);
        CollectionAssert.AreEqual(
            new[] { "pinned.json", "split-same.json", "default-plus-split.json" },
            groups[1].ModeIds.ToArray());
        Assert.AreEqual(new ModeRouteBinding(Tcp: sceneDefault), groups[2].Binding);
        CollectionAssert.AreEqual(new[] { "tcp-only.json" }, groups[2].ModeIds.ToArray());
        Assert.AreEqual(new ModeRouteBinding(Udp: sceneDefault), groups[3].Binding);
        CollectionAssert.AreEqual(new[] { "udp-only.json" }, groups[3].ModeIds.ToArray());
    }

    [TestMethod]
    public void BuildNormalizesDefaultAndProtocolFieldInheritanceSemantics()
    {
        var sceneTcp = new RouteTarget("scene-tcp");
        var sceneUdp = new RouteTarget("scene-udp");
        var exit = new RouteTarget("exit", "front");
        var other = new RouteTarget("other");
        var scene = new Scene
        {
            ServerId = "hk",
            TcpRoute = sceneTcp,
            UdpRoute = sceneUdp,
            ModeIds = ["a.json", "b.json", "c.json", "d.json", "e.json", "f.json", "g.json"],
            ModeRoutes = new()
            {
                ["a.json"] = new(Default: exit, Tcp: other),
                ["b.json"] = new(Tcp: other, Udp: exit),
                ["c.json"] = new(Default: exit, Udp: other),
                ["d.json"] = new(Tcp: exit, Udp: other),
                ["e.json"] = new(Tcp: exit),
                ["f.json"] = new(Default: exit, Tcp: null, Udp: other),
                ["g.json"] = new(Tcp: exit, Udp: sceneUdp)
            }
        };
        var processModeIds = new HashSet<string>(scene.GetEffectiveModeIds(), StringComparer.Ordinal);

        var groups = SceneRouteGroups.Build(scene, processModeIds);

        Assert.AreEqual(5, groups.Count);
        Assert.IsNull(groups[0].Binding);
        Assert.IsEmpty(groups[0].ModeIds);
        Assert.AreEqual(new ModeRouteBinding(Tcp: other, Udp: exit), groups[1].Binding);
        CollectionAssert.AreEqual(new[] { "a.json", "b.json" }, groups[1].ModeIds.ToArray());
        Assert.AreEqual(new ModeRouteBinding(Tcp: exit, Udp: other), groups[2].Binding);
        CollectionAssert.AreEqual(new[] { "c.json", "d.json", "f.json" }, groups[2].ModeIds.ToArray());
        Assert.AreEqual(new ModeRouteBinding(Tcp: exit), groups[3].Binding);
        CollectionAssert.AreEqual(new[] { "e.json" }, groups[3].ModeIds.ToArray());
        Assert.AreEqual(new ModeRouteBinding(Tcp: exit, Udp: sceneUdp), groups[4].Binding);
        CollectionAssert.AreEqual(new[] { "g.json" }, groups[4].ModeIds.ToArray());
    }

    [TestMethod]
    public void BuildKeepsDifferentPreProxyRoutesSeparate()
    {
        var direct = new RouteTarget("jp");
        var viaFirst = new RouteTarget("jp", "front-a");
        var viaSecond = new RouteTarget("jp", "front-b");
        var scene = new Scene
        {
            ServerId = "hk",
            ModeIds = ["direct.json", "first.json", "second.json", "first-split.json"],
            ModeRoutes = new()
            {
                ["direct.json"] = new(Default: direct),
                ["first.json"] = new(Default: viaFirst),
                ["second.json"] = new(Default: viaSecond),
                ["first-split.json"] = new(Tcp: viaFirst, Udp: new RouteTarget("jp", "front-a"))
            }
        };
        var processModeIds = new HashSet<string>(scene.GetEffectiveModeIds(), StringComparer.Ordinal);

        var groups = SceneRouteGroups.Build(scene, processModeIds);

        Assert.AreEqual(4, groups.Count);
        Assert.IsNull(groups[0].Binding);
        Assert.IsEmpty(groups[0].ModeIds);
        Assert.AreEqual(new ModeRouteBinding(Default: direct), groups[1].Binding);
        CollectionAssert.AreEqual(new[] { "direct.json" }, groups[1].ModeIds.ToArray());
        Assert.AreEqual(new ModeRouteBinding(Default: viaFirst), groups[2].Binding);
        CollectionAssert.AreEqual(new[] { "first.json", "first-split.json" }, groups[2].ModeIds.ToArray());
        Assert.AreEqual(new ModeRouteBinding(Default: viaSecond), groups[3].Binding);
        CollectionAssert.AreEqual(new[] { "second.json" }, groups[3].ModeIds.ToArray());
    }

    [TestMethod]
    public void AssignOnlyUpdatesRequestedSelectedProcessModes()
    {
        var original = new ModeRouteBinding(Default: new RouteTarget("old"));
        var replacement = new ModeRouteBinding(
            Tcp: new RouteTarget("new-tcp"),
            Udp: new RouteTarget("new-udp", "new-front"));
        var proxyBinding = new ModeRouteBinding(Udp: new RouteTarget("proxy"));
        var orphanBinding = new ModeRouteBinding(Default: new RouteTarget("orphan"));
        var lastUsed = new DateTime(2026, 12, 22, 1, 2, 3, DateTimeKind.Utc);
        var scene = new Scene
        {
            Name = "Routed",
            Icon = SceneIcon.Compass,
            ModeId = @"Game\A.json",
            ModeIds = [@"Game\A.json", @"Web\Proxy.json", @"Game\B.json", @"Game\C.json"],
            HotRuleModeId = @"Game\B.json",
            ServerId = "hk",
            PreProxyServerId = "front",
            TcpRoute = new RouteTarget("scene-tcp"),
            UdpRoute = new RouteTarget("scene-udp"),
            DnsRoute = new RouteTarget("scene-dns"),
            ModeRoutes = new()
            {
                [@"Game\A.json"] = original,
                [@"Web\Proxy.json"] = proxyBinding,
                [@"Game\B.json"] = original,
                [@"Game\C.json"] = original,
                [@"Game\Unselected.json"] = orphanBinding
            },
            Hotkey = "Ctrl+Alt+1",
            PinnedToTray = true,
            LastUsed = lastUsed
        };
        var modeIdsBefore = scene.ModeIds.ToArray();
        var processModeIds = new HashSet<string>(StringComparer.Ordinal)
        {
            @"GAME\A.JSON",
            @"game\b.JSON",
            @"Game\c.json",
            @"GAME\UNSELECTED.JSON"
        };

        SceneRouteGroups.Assign(
            scene,
            [@" game\a.JSON ", @"GAME\B.JSON ", @"WEB\PROXY.JSON", @"GAME\UNSELECTED.JSON", @"Game\Missing.json"],
            replacement,
            processModeIds);

        Assert.AreEqual(replacement, scene.ModeRoutes[@"Game\A.json"]);
        Assert.AreEqual(replacement, scene.ModeRoutes[@"Game\B.json"]);
        Assert.AreEqual(proxyBinding, scene.ModeRoutes[@"Web\Proxy.json"]);
        Assert.AreEqual(original, scene.ModeRoutes[@"Game\C.json"]);
        Assert.AreEqual(orphanBinding, scene.ModeRoutes[@"Game\Unselected.json"]);
        Assert.IsFalse(scene.ModeRoutes.ContainsKey(@"Game\Missing.json"));
        Assert.AreEqual(5, scene.ModeRoutes.Count);
        Assert.AreEqual(@"Game\A.json", scene.ModeId);
        CollectionAssert.AreEqual(modeIdsBefore, scene.ModeIds.ToArray());
        Assert.AreEqual(@"Game\B.json", scene.HotRuleModeId);
        Assert.AreEqual("Routed", scene.Name);
        Assert.AreEqual(SceneIcon.Compass, scene.Icon);
        Assert.AreEqual("hk", scene.ServerId);
        Assert.AreEqual("front", scene.PreProxyServerId);
        Assert.AreEqual(new RouteTarget("scene-tcp"), scene.TcpRoute);
        Assert.AreEqual(new RouteTarget("scene-udp"), scene.UdpRoute);
        Assert.AreEqual(new RouteTarget("scene-dns"), scene.DnsRoute);
        Assert.AreEqual("Ctrl+Alt+1", scene.Hotkey);
        Assert.IsTrue(scene.PinnedToTray);
        Assert.AreEqual(lastUsed, scene.LastUsed);

        SceneRouteGroups.Assign(
            scene,
            [@"game\b.JSON", @"WEB\PROXY.JSON", @"GAME\UNSELECTED.JSON"],
            null,
            processModeIds);

        Assert.IsFalse(scene.ModeRoutes.ContainsKey(@"Game\B.json"));
        Assert.AreEqual(replacement, scene.ModeRoutes[@"Game\A.json"]);
        Assert.AreEqual(proxyBinding, scene.ModeRoutes[@"Web\Proxy.json"]);
        Assert.AreEqual(original, scene.ModeRoutes[@"Game\C.json"]);
        Assert.AreEqual(orphanBinding, scene.ModeRoutes[@"Game\Unselected.json"]);
        Assert.AreEqual(4, scene.ModeRoutes.Count);
        Assert.AreEqual(@"Game\A.json", scene.ModeId);
        CollectionAssert.AreEqual(modeIdsBefore, scene.ModeIds.ToArray());
        Assert.AreEqual(@"Game\B.json", scene.HotRuleModeId);

        var pinnedDefault = new ModeRouteBinding(Default: new RouteTarget("hk", "front"));
        SceneRouteGroups.Assign(scene, [@"GAME\A.JSON"], pinnedDefault, processModeIds);
        Assert.AreEqual(pinnedDefault, scene.ModeRoutes[@"Game\A.json"]);
    }
}
