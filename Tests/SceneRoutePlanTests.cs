#nullable enable
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Controllers;
using Netch.Models;
using Netch.Models.Modes.ProcessMode;
using Netch.Models.Modes.TunMode;
using Netch.Servers;
using Netch.Services;

namespace Tests;

[TestClass]
[DoNotParallelize]
public class SceneRoutePlanTests
{
    private Setting _previous = null!;
    private readonly SocksServer _hk = new("hk.example", 1080) { Id = "hk", Remarks = "HK" };
    private readonly SocksServer _jp = new("jp.example", 1080) { Id = "jp", Remarks = "JP" };
    private readonly HttpServer _http = new("http.example", 8080) { Id = "web", Remarks = "HTTP" };
    private readonly Scene _scene = new() { ServerId = "hk", ModeIds = ["game", "chat"] };
    private readonly Redirector _game = new() { FullName = "game", Handle = ["app"], HandleIPs = ["192.0.2.0/24"] };
    private readonly Redirector _chat = new() { FullName = "chat", Handle = ["app", "chat"] };

    [TestInitialize]
    public void Init()
    {
        _previous = Netch.Global.Settings;
        Netch.Global.Settings = new Setting();
    }

    [TestCleanup]
    public void Cleanup() => Netch.Global.Settings = _previous;

    private SceneRoutePlan Build() => SceneRoutePlan.Build(_scene, [_game, _chat], [_hk, _jp, _http]);

    [TestMethod]
    public void DormantBindingsDoNotBlockActiveRoutesOrLoseStoredReferences()
    {
        _scene.ModeRoutes["not-selected"] = new(new("missing"));
        _scene.ModeRoutes["game"] = new(new("old"), new("hk"), new("jp"));
        var plan = Build();
        Assert.HasCount(2, plan.Outbounds);
        var groups = SceneRouteGroups.Build(_scene, ["game", "chat"]);
        var active = _scene.GetReferencedServerIds(groups.Select(g => g.Binding));
        CollectionAssert.AreEquivalent(new[] { "hk", "jp" }, active.ToArray());
        CollectionAssert.AreEquivalent(new[] { "hk", "jp", "missing", "old" }, _scene.GetReferencedServerIds().ToArray());
        _scene.ModeRoutes["chat"] = new(new("missing"));
        Assert.ThrowsExactly<MessageException>(() => Build());
    }

    [TestMethod]
    public void DisabledDnsFilterCannotEnableDnsProxyForAnotherMode()
    {
        _game.FilterDNS = true;
        _game.DNSProxy = false;
        _chat.FilterDNS = false;
        _chat.DNSProxy = true;
        _scene.UdpRoute = RouteTarget.Direct;
        Assert.AreEqual(0, Build().DnsRoute);
        _chat.FilterDNS = true;
        Assert.ThrowsExactly<MessageException>(() => Build());
        _scene.DnsRoute = new("jp");
        Assert.AreEqual("jp", Build().Outbounds.Single(o => o.RequiresUdp).Server.Id);
    }

    [TestMethod]
    public void MissingExitIsNotAnExplicitDirectRule()
    {
        var incomplete = System.Text.Json.JsonSerializer.Deserialize<RouteTarget>("{}")!;
        Assert.IsFalse(incomplete.IsDirect);
        _scene.UdpRoute = incomplete;
        Assert.ThrowsExactly<MessageException>(() => Build());
    }

    [TestMethod]
    public void SwitchingDriversRetainsDirectRoutesAndRejectsInvalidPerModeNetworks()
    {
        _scene.ModeRoutes["game"] = new(Tcp: RouteTarget.Direct, Udp: new("jp"));
        _scene.ModeRoutes["chat"] = new(Tcp: new("hk"), Udp: RouteTarget.Direct);
        var legacy = Build();
        Assert.AreEqual(ProcessDriver.NF, Netch.Global.Settings.Redirector.Driver);

        Netch.Global.Settings.Redirector.Driver = ProcessDriver.WinDivert;
        WinDivertCheck Inspect() => ProcessDriverPolicy.Inspect(_hk,
            ModeComposer.Compose([_game, _chat], independentProcessRoutes: true), Build(), new HotRuleOverlay());
        var check = Inspect();
        Assert.IsTrue(check.RulesCompatible);
        Assert.HasCount(2, check.Groups);
        Assert.AreEqual(0, check.Groups[0].TcpRoute);
        Assert.AreEqual(legacy.Processes[0].UdpRoute, check.Groups[0].UdpRoute);
        Assert.AreEqual(legacy.Processes[1].TcpRoute, check.Groups[1].TcpRoute);
        Assert.AreEqual(0, check.Groups[1].UdpRoute);
        _chat.BypassIPs.Add("2001:db8::/129");
        Assert.IsFalse(Inspect().RulesCompatible);
        _chat.BypassIPs.Clear();
        Assert.IsTrue(Inspect().RulesCompatible);
    }

    [TestMethod]
    public void ReusesOnlyIdenticalPathsAndKeepsIpScopes()
    {
        _scene.ModeRoutes["game"] = new(Tcp: new("jp"), Udp: new("jp", "hk"));
        _scene.ModeRoutes["chat"] = new(Tcp: RouteTarget.Direct, Udp: new("jp", "hk"));
        var plan = Build();
        Assert.HasCount(1, ModeComposer.Compose([_game, _chat]).Warnings);
        Assert.IsEmpty(ModeComposer.Compose([_game, _chat], independentProcessRoutes: true).Warnings);
        Assert.AreEqual(3, plan.Outbounds.Count);
        Assert.AreEqual(plan.UdpRoute, plan.DnsRoute);
        Assert.AreNotEqual(plan.Processes[0].TcpRoute, plan.Processes[0].UdpRoute);
        Assert.AreEqual(plan.Processes[0].UdpRoute, plan.Processes[1].UdpRoute);
        Assert.AreEqual(0, plan.Processes[1].TcpRoute);
        var groups = NFController.BuildGroups(plan, ["app", "chat", "temp"], [new(HotRuleKind.BypassIp, "203.0.113.5")]);
        Assert.AreEqual(3, groups.Count);
        CollectionAssert.AreEqual(new[] { "192.0.2.0/24" }, groups[0].HandleIps);
        Assert.AreEqual(0, groups[1].HandleIps.Count);
        Assert.IsTrue(groups.All(g => g.BypassIps.Contains("203.0.113.5")));
        Assert.AreEqual(plan.TcpRoute, groups[2].Tcp);
        Assert.IsTrue(groups[0].Names.Contains("app") && groups[1].Names.Contains("app"));
    }

    [TestMethod]
    public void HotOverrideWinsEvenIfOtherModeAlreadyHasTheSameIpRule()
    {
        const string target = "192.0.2.99/32";
        _game.BypassIPs = [target];
        _chat.HandleIPs = [target];
        _scene.ModeRoutes["chat"] = new(new("jp"));
        var plan = Build();
        var saved = new HotRuleEntry(HotRuleKind.HandleIp, target);
        var groups = NFController.BuildGroups(plan, ["app", "chat"], [saved]);
        Assert.IsFalse(groups[0].BypassIps.Contains(target));
        Assert.IsTrue(groups.All(g => g.HandleIps.Contains(target)));
        groups = NFController.BuildGroups(plan, ["app", "chat"], [saved, new(HotRuleKind.BypassIp, target)]);
        Assert.IsTrue(groups.All(g => g.BypassIps.Contains(target) && !g.HandleIps.Contains(target)));
    }

    [TestMethod]
    public void HotProcessesNeedAnAvailableUdpListenerEvenWhenAllModesOverrideIt()
    {
        _game.FilterDNS = _chat.FilterDNS = false;
        _scene.ModeRoutes["game"] = _scene.ModeRoutes["chat"] = new(Udp: new("jp"));
        var plan = Build();
        Assert.IsTrue(plan.Outbounds.Single(o => o.Server == _hk).RequiresUdp);
        Assert.IsTrue(plan.CanHandleNewProcess("new"));
        _scene.ServerId = "web";
        plan = Build();
        Assert.IsFalse(plan.CanHandleNewProcess("new"));
        Assert.IsTrue(plan.CanHandleNewProcess("app"));
        _scene.UdpRoute = RouteTarget.Direct;
        Assert.IsTrue(Build().CanHandleNewProcess("new"));
    }

    [TestMethod]
    public void HttpTcpMayCoexistWithSeparateUdpAndDns()
    {
        _scene.ServerId = "web";
        _scene.UdpRoute = new("jp");
        _scene.DnsRoute = new("hk");
        var plan = Build();
        Assert.AreNotEqual(plan.TcpRoute, plan.UdpRoute);
        Assert.AreNotEqual(plan.DnsRoute, plan.UdpRoute);
        Assert.IsFalse(plan.Outbounds.Single(o => o.Server == _http).RequiresUdp);
        _scene.UdpRoute = RouteTarget.Direct;
        Assert.AreEqual(0, Build().Processes[0].UdpRoute);
        _scene.DnsRoute = null;
        Assert.ThrowsExactly<MessageException>(() => Build());
        _scene.DnsRoute = RouteTarget.Direct;
        Assert.AreEqual(0, Build().DnsRoute);
    }

    [TestMethod]
    public void RejectsDanglingSelfIncompatibleAndUnsupportedRoutes()
    {
        _scene.UdpRoute = new("missing");
        Assert.ThrowsExactly<MessageException>(() => Build());
        _scene.UdpRoute = new("hk", "hk");
        Assert.ThrowsExactly<MessageException>(() => Build());
        _scene.UdpRoute = new("jp", "web");
        Assert.ThrowsExactly<MessageException>(() => Build());
        _scene.UdpRoute = new("web");
        Assert.ThrowsExactly<MessageException>(() => Build());
        _scene.UdpRoute = new("jp");
        _jp.ProtoExtra.Uot = true;
        Assert.ThrowsExactly<MessageException>(() => Build());
    }

    [TestMethod]
    public void TcpOverQuicAlsoNeedsDatagramFront()
    {
        _scene.TcpRoute = new("quic", "web");
        var hy = new Hysteria2Server { Id = "quic", Address = "hy.example", Port = 443 };
        Assert.ThrowsExactly<MessageException>(() =>
            SceneRoutePlan.Build(_scene, [_game, _chat], [_hk, hy, _http]));
    }

    [TestMethod]
    public void DisabledProtocolsStayDirectAndTunCannotLoopBackIntoItself()
    {
        _game.FilterUDP = false;
        _chat.FilterTCP = false;
        _scene.PreProxyServerId = "jp";
        var plan = Build();
        Assert.AreEqual(0, plan.Processes[0].UdpRoute);
        Assert.AreEqual(0, plan.Processes[1].TcpRoute);
        _scene.SetModeIds(["tun"]);
        _scene.UdpRoute = RouteTarget.Direct;
        Assert.ThrowsExactly<MessageException>(() =>
            SceneRoutePlan.Build(_scene, [new TunMode { FullName = "tun" }], [_hk, _jp]));
    }
}
