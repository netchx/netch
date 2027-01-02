#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch;
using Netch.Controllers;
using Netch.Models;
using Netch.Models.Modes;
using Netch.Models.Modes.ProcessMode;
using Netch.Models.Modes.ShareMode;
using Netch.Models.Modes.TunMode;
using Netch.Models.Modes.WebProxyMode;
using Netch.Servers;
using Netch.Services;
using Netch.Utils;

namespace Tests;

[TestClass]
[DoNotParallelize]
public sealed class ProcessDriverTests
{
    private Setting _previous = null!;
    private readonly Redirector _mode = new()
    {
        FullName = "game", Handle = [@"\\game\.exe$"], HandleIPs = ["198.51.100.9/24", "2001:db8::/64"],
        FilterDNS = false
    };
    private readonly SocksServer _socks = new("127.0.0.1", 1080) { Id = "a" };
    private readonly HotRuleOverlay _overlay = new();

    [TestInitialize]
    public void Init()
    {
        _previous = Global.Settings;
        Global.Settings = new Setting();
    }

    [TestCleanup]
    public void Cleanup() => Global.Settings = _previous;

    private WinDivertCheck Check(Server? server = null, SceneRoutePlan? plan = null, IEnumerable<HotRuleEntry>? saved = null) =>
        ProcessDriverPolicy.Inspect(server ?? _socks, ModeComposer.Compose([_mode], plan != null), plan, _overlay, saved);

    [TestMethod]
    [DataRow("{}", ProcessDriver.NF)]
    [DataRow("""{"Driver":null}""", ProcessDriver.NF)]
    [DataRow("""{"Driver":""}""", ProcessDriver.NF)]
    [DataRow("""{"Driver":"FutureDriver"}""", ProcessDriver.Unknown)]
    [DataRow("""{"Driver":7}""", ProcessDriver.Unknown)]
    public async Task DriverDefaultsAndRoundTripsInSettingsOnly(string json, ProcessDriver expected)
    {
        var root = Directory.CreateTempSubdirectory("netch-driver-");
        try
        {
            var file = Path.Combine(root.FullName, "settings.json");
            await File.WriteAllTextAsync(file, """{"OutboundDNS":"9.9.9.9","Redirector":""" + json + "}");
            var loaded = await Configuration.LoadSettingsAsync(file);
            Assert.AreEqual(expected, loaded.Redirector.Driver);
            loaded.Redirector.FilterTCP = false;
            loaded.Redirector.Driver = ProcessDriver.WinDivert;
            await Configuration.WriteSettingsAsync(loaded, file);
            var restored = await Configuration.LoadSettingsAsync(file);
            Assert.AreEqual("9.9.9.9", restored.OutboundDNS);
            Assert.IsFalse(restored.Redirector.FilterTCP);
            Assert.AreEqual(ProcessDriver.WinDivert, restored.Redirector.Driver);
            Assert.IsFalse(System.Text.Encoding.UTF8.GetString(ModeHelper.SerializeMode(_mode)).Contains("driver", StringComparison.OrdinalIgnoreCase));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task ExistingProcessDefaultsSurviveWithoutADriverField()
    {
        var root = Directory.CreateTempSubdirectory("netch-legacy-");
        try
        {
            var file = Path.Combine(root.FullName, "settings.json");
            await File.WriteAllTextAsync(file, """
                {"Redirector":{"FilterUDP":false,"FilterDNS":false,"FilterParent":true,"ICMPDelay":27}}
                """);
            Global.Settings = await Configuration.LoadSettingsAsync(file);
            var mode = new Redirector();
            ModeHelper.CompleteSceneDefaults(mode);
            Assert.AreEqual(ProcessDriver.NF, Global.Settings.Redirector.Driver);
            Assert.AreEqual(false, mode.FilterUDP);
            Assert.AreEqual(false, mode.FilterDNS);
            Assert.AreEqual(true, mode.FilterParent);
            Assert.AreEqual(27, mode.ICMPDelay);
            var http = new HttpServer("node.example", 8080);
            MainController.EnsureUdpCompatibility(http, mode);
            Assert.IsNull(ProcessDriverPolicy.GetStartError(http, ModeComposer.Compose([mode]), null));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task RefusesInvalidConfigBeforeControllerCreationAndAllowsManualNfSelection()
    {
        var settings = Global.Settings.Redirector;
        settings.Driver = ProcessDriver.WinDivert;
        _mode.FilterICMP = true;
        _mode.ICMPDelay = -1;
        _mode.FilterDNS = true;
        _mode.DNSHost = "not-an-ip";
        _mode.HandleIPs = ["192.0.2.0/33"];
        var error = await Assert.ThrowsExactlyAsync<MessageException>(() => MainController.StartAsync(_socks, _mode));
        foreach (var detail in new[] { "NF", "ICMP", "DNSHost", "192.0.2.0/33" })
            StringAssert.Contains(error.Message, detail);
        Assert.AreEqual(ProcessDriver.WinDivert, settings.Driver);
        var nf = new NFController();
        await Assert.ThrowsExactlyAsync<MessageException>(() => nf.StartAsync(_socks, _mode));
        Assert.IsNull(nf.CurrentMode);
        Assert.IsNull(MainController.Server);
        Assert.IsNull(MainController.Socks5Server);
        Assert.IsEmpty(MainController.ModeControllers);
        var controller = ModeService.GetModeControllerByType(ModeType.ProcessMode, out _, out _);
        Assert.IsInstanceOfType<WinDivertController>(controller);
        Assert.AreEqual(ModeService.GetModeFeatures(ModeType.ProcessMode), controller.Features);
        Assert.IsNull(MainController.ActiveProcessDriver);
        await controller.StopAsync();
        settings.Driver = ProcessDriver.Unknown;
        Assert.IsNotNull(ProcessDriverPolicy.GetStartError(_socks, ModeComposer.Compose([_mode]), null));
        settings.Driver = ProcessDriver.NF;
        Assert.IsNull(ProcessDriverPolicy.GetStartError(_socks, ModeComposer.Compose([_mode]), null));
        Assert.IsInstanceOfType<NFController>(ModeService.GetModeControllerByType(ModeType.ProcessMode, out _, out _));
    }

    [TestMethod]
    public void NonProcessModesKeepTheirControllers()
    {
        Global.Settings.Redirector.Driver = ProcessDriver.WinDivert;
        foreach (var mode in new Mode[] { new TunMode(), new ShareMode(), new WebProxyMode() })
            Assert.IsNull(ProcessDriverPolicy.GetStartError(_socks, ModeComposer.Compose([mode]), null));
        Assert.IsInstanceOfType<TUNController>(ModeService.GetModeControllerByType(ModeType.TunMode, out _, out _));
        Assert.IsTrue(ModeService.GetModeFeatures(ModeType.ShareMode).HasFlag(ModeFeature.SupportSocks5Auth));
        Assert.IsInstanceOfType<WebProxyController>(ModeService.GetModeControllerByType(ModeType.WebProxyMode, out _, out _));
    }

    [TestMethod]
    [DataRow(@"\\game\.exe$", "game.exe")]
    [DataRow(@"(?:^|\\)game\.exe$", "game.exe")]
    [DataRow(@"^C:\\Games\\game\.exe$", @"C:\Games\game.exe")]
    [DataRow(@"^D:\\A \(1\)\\game\+\.exe$", @"D:\A (1)\game+.exe")]
    [DataRow(@"game\.exe$", null)]
    [DataRow(@"^game\.exe$", null)]
    [DataRow(@"\\game.exe$", null)]
    [DataRow(@"\\game.*$", null)]
    [DataRow(@"\\(a|b)\.exe$", null)]
    [DataRow(@"\\sub\\game\.exe$", null)]
    [DataRow(@"^C:\\Games\\\.\.\\game\.exe$", null)]
    [DataRow(@"^C:\\Games\\game\.exe", null)]
    [DataRow(@"C:\Games\game.exe", null)]
    [DataRow("1234", null)]
    [DataRow("", null)]
    public void AcceptsOnlyExactBoundedLiterals(string pattern, string? literal) =>
        Assert.AreEqual(literal, ProcessDriverPolicy.ExactProcess(pattern));

    [TestMethod]
    public void OverridesUseNfDefaultPrecedenceWithoutMutatingSources()
    {
        var defaults = Global.Settings.Redirector;
        defaults.FilterICMP = defaults.FilterParent = true;
        defaults.ICMPDelay = 37;
        defaults.DNSHost = "[2001:db8::1]:5353";
        defaults.FilterUDP = defaults.FilterTCP = false;
        defaults.HandleOnlyDNS = false;
        defaults.DNSProxy = false;
        _mode.FilterDNS = null;
        _mode.DNSHost = "203.0.113.9";
        var inherited = ProcessFilter.Resolve(_mode, defaults);
        Assert.AreEqual(37, inherited.IcmpDelay);
        Assert.AreEqual(IPEndPoint.Parse(defaults.DNSHost), inherited.DnsEndpoint());
        var first = Check();
        Assert.IsTrue(first.RulesCompatible);
        Assert.IsFalse(first.Tcp);
        Assert.IsFalse(first.Udp);
        Assert.IsTrue(first.Icmp);
        Assert.AreEqual(37, first.IcmpDelay);
        Assert.IsTrue(first.Parent);
        Assert.AreEqual(IPEndPoint.Parse(defaults.DNSHost), first.Dns);
        Assert.IsFalse(first.DnsOnly);
        Assert.IsFalse(first.DnsProxy);

        _mode.FilterTCP = _mode.FilterUDP = _mode.FilterDNS = true;
        _mode.FilterParent = _mode.FilterICMP = false;
        _mode.HandleOnlyDNS = _mode.DNSProxy = true;
        var local = ProcessFilter.Resolve(_mode, defaults);
        Assert.AreEqual(10, local.IcmpDelay);
        Assert.AreEqual(IPEndPoint.Parse("203.0.113.9:53"), local.DnsEndpoint());
        var second = Check();
        Assert.IsTrue(second.RulesCompatible);
        Assert.IsTrue(second.Tcp);
        Assert.IsTrue(second.Udp);
        Assert.IsFalse(second.Icmp);
        Assert.AreEqual(10, second.IcmpDelay);
        Assert.IsFalse(second.Parent);
        Assert.AreEqual(IPEndPoint.Parse("203.0.113.9:53"), second.Dns);
        Assert.IsTrue(second.DnsOnly);
        Assert.IsTrue(second.DnsProxy);

        _mode.DNSHost = null;
        Assert.AreEqual($"{Constants.DefaultPrimaryDNS}:53", ProcessFilter.Resolve(_mode, defaults).DnsHost);
        Assert.IsTrue(defaults.FilterParent);
    }

    [TestMethod]
    public void HotRuleOverlayAppliesProcessAndIpEditsWithoutMutatingMode()
    {
        _mode.Bypass.Add("other");
        _mode.BypassIPs.Add("198.51.100.99");
        var initial = Check();
        Assert.IsTrue(initial.RulesCompatible);
        Assert.AreEqual("other", initial.Bypass.Single());
        CollectionAssert.AreEqual(new[] { "198.51.100.99/32" }, initial.Groups.Single().Exclude);

        _overlay.Add(HotRuleKind.HandleIp, "198.51.100.99");
        _overlay.Add(HotRuleKind.HandleProcess, @"\\extra\.exe$");
        var updated = Check();
        Assert.IsTrue(updated.RulesCompatible);
        CollectionAssert.AreEqual(new[] { @"\\game\.exe$", @"\\extra\.exe$" }, updated.Groups.Single().Programs);
        CollectionAssert.Contains(updated.Groups.Single().Include, "198.51.100.99/32");
        Assert.IsEmpty(updated.Groups.Single().Exclude!);
        Assert.HasCount(1, _mode.Handle);
        Assert.HasCount(1, _mode.BypassIPs);

        // Bypassing all active process rules leaves Groups empty and remains compatible (like NF).
        _overlay.Clear();
        _overlay.Add(HotRuleKind.BypassProcess, _mode.Handle.Single());
        var emptied = Check();
        Assert.IsTrue(emptied.RulesCompatible);
        Assert.IsEmpty(emptied.Programs);
        Assert.IsEmpty(emptied.Groups);
        CollectionAssert.Contains(emptied.Bypass, _mode.Handle.Single());

        // Invalid hot-rule IP is still rejected.
        _overlay.Add(HotRuleKind.HandleIp, "not-an-ip");
        Assert.IsFalse(Check().RulesCompatible);
    }

    [TestMethod]
    [DataRow("127.0.0.1", "127.0.0.1/32")]
    [DataRow("::1", "::1/128")]
    [DataRow("::ffff:127.0.0.1/128", "127.0.0.1/32")]
    [DataRow("0.0.0.0/0", "0.0.0.0/0")]
    [DataRow("::/0", "::/0")]
    public void LoopbackAndSlashZeroCidrsAreAllowedAndNormalizedPerGroup(string network, string canonical)
    {
        _mode.HandleIPs = [network];
        var check = Check();
        Assert.IsTrue(check.RulesCompatible);
        Assert.IsTrue(check.AllDestinations);
        CollectionAssert.AreEquivalent(new[] { "0.0.0.0/0", "::/0" }, check.Networks.Select(n => n.ToString()).ToArray());
        CollectionAssert.AreEqual(new[] { canonical }, check.Groups.Single().Include);
    }

    [TestMethod]
    [DataRow("192.0.2.0/33")]
    [DataRow("2001:db8::/129")]
    [DataRow("invalid")]
    [DataRow("")]
    public void InvalidIpCidrsAreRejected(string network)
    {
        _mode.HandleIPs = [network];
        Assert.IsFalse(Check().RulesCompatible);
        _mode.HandleIPs = ["198.51.100.0/24"];
        _mode.BypassIPs = [network];
        Assert.IsFalse(Check().RulesCompatible);
    }

    [TestMethod]
    public void LoopbackAndIntranetFlagsPassThroughAndWebProxyCompositionDisablesLoopback()
    {
        _mode.FilterIntranet = false;
        _mode.HandleIPs = ["10.0.1.1", "172.16.0.0/12", "fe80::1", "fd00::/8"];
        var lanBypass = Check();
        Assert.IsTrue(lanBypass.RulesCompatible);
        Assert.IsFalse(lanBypass.Intranet);
        Assert.IsFalse(lanBypass.Loopback);
        CollectionAssert.AreEqual(new[] { "10.0.1.1/32", "172.16.0.0/12", "fe80::1/128", "fd00::/8" }, lanBypass.Groups.Single().Include);
        CollectionAssert.AreEquivalent(new[] { "0.0.0.0/0", "::/0" }, lanBypass.Networks.Select(n => n.ToString()).ToArray());

        _mode.FilterIntranet = true;
        _mode.FilterLoopback = true;
        var withLoopback = Check();
        Assert.IsTrue(withLoopback.RulesCompatible);
        Assert.IsTrue(withLoopback.Intranet);
        Assert.IsTrue(withLoopback.Loopback);

        var web = ModeComposer.Compose([_mode, new WebProxyMode()]);
        var composed = ProcessDriverPolicy.Inspect(_socks, web, null, _overlay);
        Assert.IsTrue(composed.RulesCompatible);
        Assert.IsFalse(composed.Loopback);
        Assert.IsTrue(_mode.FilterLoopback);
    }

    [TestMethod]
    public void CanonicalCidrsArePreservedPerGroupAndSelfTargetsAreRejected()
    {
        _mode.HandleIPs = ["::ffff:198.51.100.9/120", "198.51.100.5/24", "2001:db8::5/64", "203.0.113.10"];
        _mode.BypassIPs = ["198.51.100.67", "198.51.100.0/24", "2001:db8::5"];
        var check = Check();
        Assert.IsTrue(check.RulesCompatible);
        Assert.AreEqual(@"\\game\.exe$", check.Programs.Single());
        Assert.AreEqual(IPEndPoint.Parse("127.0.0.1:1080"), check.SocksEndpoint);
        Assert.AreEqual(0, check.Groups.Single().ModeId);
        Assert.IsNull(check.Groups.Single().TcpRoute);
        Assert.IsNull(check.Groups.Single().UdpRoute);
        // Deduplicated canonical CIDRs per group without subtracting Exclude from Include.
        CollectionAssert.AreEqual(new[] { "198.51.100.0/24", "2001:db8::/64", "203.0.113.10/32" }, check.Groups.Single().Include);
        CollectionAssert.AreEqual(new[] { "198.51.100.67/32", "198.51.100.0/24", "2001:db8::5/128" }, check.Groups.Single().Exclude);

        foreach (var path in new[] { Global.NetchExecutable, Path.Combine(Global.NetchDir, "bin", "proxy.exe") })
        {
            _mode.Handle = ["^" + path.ToRegexString() + "$"];
            StringAssert.Contains(Check().TrafficConflicts.Single(), "Netch");
        }
    }

    [TestMethod]
    public void SingleProtocolIcmpAndAllDnsCombinationsAlignWithNf()
    {
        var http = new HttpServer("node.example", 8080);

        // TCP-only: allowed even with non-UDP server.
        _mode.FilterTCP = true;
        _mode.FilterUDP = false;
        _mode.FilterDNS = false;
        _mode.FilterICMP = false;
        var tcpOnly = Check(http);
        Assert.IsTrue(tcpOnly.RulesCompatible);
        Assert.IsTrue(tcpOnly.Tcp);
        Assert.IsFalse(tcpOnly.Udp);
        Assert.IsFalse(tcpOnly.Icmp);

        // UDP-only: allowed with UDP server, rejected with non-UDP server.
        _mode.FilterTCP = false;
        _mode.FilterUDP = true;
        var udpOnly = Check();
        Assert.IsTrue(udpOnly.RulesCompatible);
        Assert.IsFalse(udpOnly.Tcp);
        Assert.IsTrue(udpOnly.Udp);
        Assert.IsFalse(Check(http).RulesCompatible);

        // ICMP-only with custom delay: allowed even with non-UDP server and empty Handle.
        _mode.FilterUDP = false;
        _mode.FilterICMP = true;
        _mode.ICMPDelay = 42;
        _mode.Handle.Clear();
        var icmpOnly = Check(http);
        Assert.IsTrue(icmpOnly.RulesCompatible);
        Assert.IsTrue(icmpOnly.Icmp);
        Assert.AreEqual(42, icmpOnly.IcmpDelay);
        Assert.IsEmpty(icmpOnly.Groups);

        // Invalid ICMPDelay rejected when ICMP enabled, ignored when disabled.
        foreach (var badDelay in new[] { -1, 60001 })
        {
            _mode.ICMPDelay = badDelay;
            Assert.IsFalse(Check().RulesCompatible);
        }
        _mode.FilterICMP = false;
        Assert.IsTrue(Check().RulesCompatible);
        _mode.ICMPDelay = 10;
        _mode.Handle = [@"\\game\.exe$"];

        // All combinations of FilterUDP, HandleOnlyDNS, DNSProxy, FilterIntranet with valid DNSHost.
        foreach (var udp in new[] { false, true })
        foreach (var only in new[] { false, true })
        foreach (var proxy in new[] { false, true })
        foreach (var intranet in new[] { false, true })
        {
            _mode.FilterUDP = udp;
            _mode.FilterDNS = true;
            _mode.HandleOnlyDNS = only;
            _mode.DNSProxy = proxy;
            _mode.FilterIntranet = intranet;
            _mode.DNSHost = "[2001:db8::8]:5353";
            var ok = Check();
            Assert.IsTrue(ok.RulesCompatible, $"udp={udp} only={only} proxy={proxy} intranet={intranet}");
            Assert.AreEqual(IPEndPoint.Parse("[2001:db8::8]:5353"), ok.Dns);
            Assert.AreEqual(only, ok.DnsOnly);
            Assert.AreEqual(proxy, ok.DnsProxy);
            Assert.AreEqual(intranet, ok.Intranet);
            Assert.IsTrue(ok.DnsInScope);

            // Non-UDP server is allowed iff neither UDP nor proxied DNS is enabled.
            Assert.AreEqual(!udp && !proxy, Check(http).RulesCompatible, $"http udp={udp} proxy={proxy}");
        }

        // Invalid DNSHost values are still rejected in DnsConflicts.
        foreach (var badHost in new[] { "bad", "dns.google", "0.0.0.0", "::", "::ffff:0.0.0.0", "1.1.1.1:70000" })
        {
            _mode.DNSHost = badHost;
            var invalid = Check();
            Assert.IsFalse(invalid.RulesCompatible, badHost);
            Assert.IsNotEmpty(invalid.DnsConflicts, badHost);
            Assert.IsNull(invalid.Dns, badHost);
        }
        _mode.FilterDNS = false;
        Assert.IsTrue(Check().RulesCompatible);
        Assert.IsNull(Check().Dns);
    }

    [TestMethod]
    public void EmptyHandleAllowsNfSupportedCasesAndRejectsBlankEntries()
    {
        _mode.Handle.Clear();

        // Global DNS (HandleOnlyDNS = false) with empty Handle.
        _mode.FilterDNS = true;
        _mode.HandleOnlyDNS = false;
        _mode.DNSHost = "1.1.1.1:53";
        var globalDns = Check();
        Assert.IsTrue(globalDns.RulesCompatible);
        Assert.IsEmpty(globalDns.Groups);
        Assert.IsFalse(globalDns.DnsOnly);

        // Global ICMP with empty Handle.
        _mode.FilterDNS = false;
        _mode.FilterICMP = true;
        var icmp = Check();
        Assert.IsTrue(icmp.RulesCompatible);
        Assert.IsEmpty(icmp.Groups);
        Assert.IsTrue(icmp.Icmp);

        // Overlay / empty process mode with valid IP rules.
        _mode.FilterICMP = false;
        _mode.BypassIPs = ["198.51.100.22"];
        Assert.IsTrue(Check().RulesCompatible);

        // Blank or whitespace-only patterns in Handle or Bypass are still invalid.
        _mode.Handle = [""];
        Assert.IsFalse(Check().RulesCompatible);
        _mode.Handle = ["   "];
        Assert.IsFalse(Check().RulesCompatible);
        _mode.Handle.Clear();
        _mode.Bypass = ["   "];
        Assert.IsFalse(Check().RulesCompatible);
    }

    [TestMethod]
    public void RoutesSupportDirectSplitAndIndependentDnsWithPerGroupCidrs()
    {
        var other = new SocksServer("203.0.113.5", 1081) { Id = "b" };
        var scene = new Scene { ServerId = "a", ModeIds = ["game"] };
        SceneRoutePlan Build() => SceneRoutePlan.Build(scene, [_mode], [_socks, other]);

        var single = Check(plan: Build());
        Assert.IsTrue(single.RulesCompatible);
        Assert.AreEqual(1, single.Groups.Single().ModeId);
        Assert.AreEqual(1, single.Groups.Single().TcpRoute);
        Assert.AreEqual(1, single.Groups.Single().UdpRoute);
        Assert.IsNull(single.SocksEndpoint);

        // Split TCP/UDP routes.
        scene.UdpRoute = new("b");
        var split = Check(plan: Build());
        Assert.IsTrue(split.RulesCompatible);
        Assert.AreEqual(1, split.Groups.Single().TcpRoute);
        Assert.AreEqual(2, split.Groups.Single().UdpRoute);

        // Direct UDP route (0) and direct TCP route (0).
        scene.UdpRoute = RouteTarget.Direct;
        var directUdp = Check(plan: Build());
        Assert.IsTrue(directUdp.RulesCompatible);
        Assert.AreEqual(1, directUdp.Groups.Single().TcpRoute);
        Assert.AreEqual(0, directUdp.Groups.Single().UdpRoute);

        scene.TcpRoute = RouteTarget.Direct;
        var allDirect = Check(plan: Build());
        Assert.IsTrue(allDirect.RulesCompatible);
        Assert.AreEqual(0, allDirect.Groups.Single().TcpRoute);
        Assert.AreEqual(0, allDirect.Groups.Single().UdpRoute);

        // Independent DNS route and direct DNS route.
        scene.TcpRoute = null;
        scene.UdpRoute = null;
        _mode.FilterDNS = true;
        scene.DnsRoute = new("b");
        var separateDns = Check(plan: Build());
        Assert.IsTrue(separateDns.RulesCompatible);
        Assert.AreEqual(2, separateDns.DnsRoute);
        Assert.IsTrue(separateDns.DnsProxy);

        scene.DnsRoute = RouteTarget.Direct;
        var directDns = Check(plan: Build());
        Assert.IsTrue(directDns.RulesCompatible);
        Assert.AreEqual(0, directDns.DnsRoute);
        Assert.IsFalse(directDns.DnsProxy);

        // Invalid route plan referencing a missing or non-UDP listener is rejected.
        var badPlan = new SceneRoutePlan(
            [new(1, _socks, null, RequiresUdp: false)],
            TcpRoute: 1, UdpRoute: 1, DnsRoute: 1,
            [new(1, _mode, TcpRoute: 1, UdpRoute: 1, IsOverlay: false)]);
        _mode.FilterDNS = true;
        _mode.DNSProxy = true;
        var invalid = Check(plan: badPlan);
        Assert.IsFalse(invalid.RulesCompatible);
        Assert.IsNotEmpty(invalid.TrafficConflicts);
        Assert.IsNotEmpty(invalid.DnsConflicts);

        var missingOutbound = new SceneRoutePlan(
            [], TcpRoute: 9, UdpRoute: 0, DnsRoute: 0,
            [new(1, _mode, TcpRoute: 9, UdpRoute: 0, IsOverlay: false)]);
        _mode.FilterDNS = false;
        Assert.IsFalse(Check(plan: missingOutbound).RulesCompatible);
    }

    [TestMethod]
    public void MultiModeSceneKeepsPerGroupCidrsDirectRoutesAndSavedHotRuleSemantics()
    {
        var other = new SocksServer("192.0.2.1", 1081) { Id = "b" };
        var chat = new Redirector
        {
            FullName = "chat",
            Handle = [@"\\chat\.exe$"],
            HandleIPs = ["203.0.113.0/24"],
            BypassIPs = ["203.0.113.12"],
            FilterTCP = true,
            FilterUDP = false,
            FilterDNS = false
        };
        var savedOverlay = new Redirector
        {
            FullName = "saved",
            FilterDNS = false,
            BypassIPs = ["198.51.100.22"]
        };
        var scene = new Scene
        {
            ServerId = "a",
            ModeIds = ["game", "chat", "saved"],
            HotRuleModeId = "saved"
        };
        scene.ModeRoutes["chat"] = new(Default: new("b"));
        Mode[] modes = [_mode, chat, savedOverlay];
        var composition = ModeComposer.Compose(modes, independentProcessRoutes: true);
        var plan = SceneRoutePlan.Build(scene, modes, [_socks, other]);

        var check = ProcessDriverPolicy.Inspect(_socks, composition, plan, _overlay);
        Assert.IsTrue(check.RulesCompatible);
        Assert.HasCount(2, check.Groups);
        Assert.AreEqual(1, check.Groups[0].ModeId);
        Assert.AreEqual(1, check.Groups[0].TcpRoute);
        Assert.AreEqual(1, check.Groups[0].UdpRoute);
        CollectionAssert.AreEqual(new[] { "198.51.100.0/24", "2001:db8::/64" }, check.Groups[0].Include);
        CollectionAssert.AreEqual(new[] { "198.51.100.22/32" }, check.Groups[0].Exclude);

        Assert.AreEqual(2, check.Groups[1].ModeId);
        Assert.AreEqual(2, check.Groups[1].TcpRoute);
        Assert.AreEqual(0, check.Groups[1].UdpRoute);
        CollectionAssert.AreEqual(new[] { "203.0.113.0/24" }, check.Groups[1].Include);
        CollectionAssert.AreEqual(new[] { "203.0.113.12/32", "198.51.100.22/32" }, check.Groups[1].Exclude);

        // Saved hot-rule IP edits + live HotRuleOverlay edits match NFController.BuildGroups semantics.
        var committedBase = composition.EffectiveProcessMode!;
        HotRuleEntry[] savedEdits = [new(HotRuleKind.BypassIp, "203.0.113.99/32")];
        _overlay.Add(HotRuleKind.HandleProcess, @"\\voice\.exe$");
        _overlay.Add(HotRuleKind.HandleIp, "198.51.100.22/32");
        var reloaded = ProcessDriverPolicy.Inspect(_socks, ModeComposer.Compose([committedBase], true), plan, _overlay, savedEdits);
        Assert.IsTrue(reloaded.RulesCompatible);
        Assert.HasCount(3, reloaded.Groups);
        CollectionAssert.Contains(reloaded.Groups[0].Exclude, "203.0.113.99/32");
        CollectionAssert.Contains(reloaded.Groups[0].Include, "198.51.100.22/32");
        CollectionAssert.Contains(reloaded.Groups[1].Exclude, "203.0.113.99/32");
        Assert.AreEqual(int.MaxValue, reloaded.Groups[2].ModeId);
        Assert.AreEqual(plan.TcpRoute, reloaded.Groups[2].TcpRoute);
        Assert.AreEqual(plan.UdpRoute, reloaded.Groups[2].UdpRoute);
        CollectionAssert.AreEqual(new[] { @"\\voice\.exe$" }, reloaded.Groups[2].Programs);

        // Direct route for one mode while another stays proxied.
        scene.ModeRoutes["chat"] = new(Default: RouteTarget.Direct);
        var mixedDirect = ProcessDriverPolicy.Inspect(_socks, composition, SceneRoutePlan.Build(scene, modes, [_socks, other]), new HotRuleOverlay());
        Assert.IsTrue(mixedDirect.RulesCompatible);
        Assert.AreEqual(0, mixedDirect.Groups[1].TcpRoute);
        Assert.AreEqual(0, mixedDirect.Groups[1].UdpRoute);
    }

    [TestMethod]
    public void EndpointChecksAllowValidHostnamesAndKeepNumericPortAndAuthValidation()
    {
        var auth = new SocksServer("2001:db8:1::5", 1080, new string('用', 85), "sensitive");
        var valid = Check(auth);
        Assert.IsEmpty(valid.TrafficConflicts);
        Assert.AreEqual(IPEndPoint.Parse("[2001:db8:1::5]:1080"), valid.SocksEndpoint);

        auth.Username += "a";
        var message = string.Join(" ", Check(auth).TrafficConflicts);
        StringAssert.Contains(message, "255");
        Assert.IsFalse(message.Contains(auth.Password));

        auth.Username = "";
        Assert.IsNotEmpty(Check(auth).TrafficConflicts);

        auth.ProtoExtra.Uot = true;
        Global.Settings.LocalAddress = "::";
        Global.Settings.Socks5LocalPort = 2345;
        // SOCKS with UoT uses sing-box, which returns the wildcard as configured.
        Assert.IsNotEmpty(Check(auth).TrafficConflicts);

        auth.ProtoExtra.Uot = false;
        auth.ProtoExtra.TcpFastOpen = true;
        var local = Check(auth);
        Assert.IsEmpty(local.TrafficConflicts);
        Assert.AreEqual(IPEndPoint.Parse("[::1]:2345"), local.SocksEndpoint);

        var cli = Check(new ExternalCliServer { Port = 2346 });
        Assert.AreEqual(IPEndPoint.Parse("127.0.0.1:2346"), cli.SocksEndpoint);

        // Valid direct SOCKS5 hostnames are accepted in precheck (resolved async by WinDivertController).
        var domain = Check(new SocksServer("node.example", 1080, "user", "pass"));
        Assert.IsTrue(domain.RulesCompatible);
        Assert.IsNull(domain.SocksEndpoint);
        Assert.IsTrue(Check(new SocksServer("localhost", 1080)).RulesCompatible);

        // Invalid hostnames, ports, credentials and unspecified IPs are rejected.
        Assert.IsFalse(Check(new SocksServer("node.example", 0)).RulesCompatible);
        Assert.IsFalse(Check(new SocksServer("node.example", 1080, "user", "")).RulesCompatible);
        foreach (var badAddr in new[] { "", "   ", "bad host", "192.168.1.999", "http://node.example", "0.0.0.0", "::", "::ffff:0.0.0.0" })
            Assert.IsFalse(Check(new SocksServer(badAddr, 1080)).RulesCompatible, badAddr);
        Assert.IsTrue(Check(new SocksServer("127.0.0.1", EnvironmentChecker.WinDivertPort)).RulesCompatible);
        Assert.IsTrue(Check(new SocksServer("::1", EnvironmentChecker.WinDivertPort)).RulesCompatible);

        // Direct CheckEndpoint without allowHostname still requires a numeric address (used by ResolveListener).
        var resolveFailures = new List<string>();
        Assert.IsNull(ProcessDriverPolicy.CheckEndpoint(new SocksServer("node.example", 1080), [], resolveFailures));
        Assert.IsNotEmpty(resolveFailures);

        // Numeric SOCKS endpoint inside HandleIPs is allowed in Inspect (AllDestinations=true, self-bypassed).
        Assert.IsTrue(Check(new SocksServer("198.51.100.1", 1080)).RulesCompatible);
    }

    [TestMethod]
    public void EditorUsesNativeProcessRegexWithoutRedirectorWhenWinDivertIsSelected()
    {
        var exe = @"D:\games\game [trial].exe";
        Assert.AreEqual(@"game \[trial\]\.exe", ProcessDriverPolicy.ExecutableRule(exe));
        Global.Settings.Redirector.Driver = ProcessDriver.WinDivert;
        _mode.Handle = [ProcessDriverPolicy.ExecutableRule(exe), @"^C:\\Games\\voice\.exe$"];
        _mode.Bypass = [@"^D:\\Other\\game \[trial\]\.exe$"];
        _mode.Handle.Add(@"other.*");
        _mode.Bypass.Add("prefix");
        var rules = Check();
        CollectionAssert.AreEqual(_mode.Handle, rules.Programs.ToArray());
        CollectionAssert.AreEqual(_mode.Bypass, rules.Bypass);
        if (!File.Exists(Path.Combine(Global.NetchDir, WinDivertMatcher.Library)))
        {
            var missing = Assert.ThrowsExactly<MessageException>(() => ProcessDriverPolicy.ValidateEditorRules(_mode));
            StringAssert.Contains(missing.Message, "RouteHelper.bin");
            return;
        }
        ProcessDriverPolicy.ValidateEditorRules(_mode);
        _mode.Handle.Add("[bad");
        Assert.ThrowsExactly<MessageException>(() => ProcessDriverPolicy.ValidateEditorRules(_mode));
        _mode.Handle.RemoveAt(3);
        _mode.Bypass.Add(@"missing\");
        Assert.ThrowsExactly<MessageException>(() => ProcessDriverPolicy.ValidateEditorRules(_mode));
    }

    [TestMethod]
    public void CaptureLayerAlwaysUsesDualStackSlashZeroAndSyntheticListenerPermissions()
    {
        _mode.HandleIPs.Clear();
        _mode.Handle = [@"\\steamapps\\", "Discord", @"(^|[\\/])ChatGPT\.exe$"];
        _mode.FilterParent = true;
        var plan = Check(new SocksServer("203.0.113.42", 1080));
        Assert.IsTrue(plan.RulesCompatible);
        Assert.IsTrue(plan.AllDestinations);
        Assert.IsTrue(plan.Parent);
        CollectionAssert.AreEquivalent(new[] { "0.0.0.0/0", "::/0" }, plan.Networks.Select(n => n.ToString()).ToArray());

        // Even with custom HandleIPs and BypassIPs, capture layer remains dual-stack /0 and listener stays synthetic.
        _mode.HandleIPs = ["198.51.100.0/24"];
        _mode.BypassIPs = ["198.51.100.9"];
        _mode.FilterIntranet = false;
        _mode.FilterDNS = true;
        plan = Check();
        Assert.IsTrue(plan.RulesCompatible);
        Assert.IsTrue(plan.AllDestinations);
        Assert.IsTrue(plan.DnsInScope);
        CollectionAssert.AreEquivalent(new[] { "0.0.0.0/0", "::/0" }, plan.Networks.Select(n => n.ToString()).ToArray());
    }

    [TestMethod]
    public void UpstreamOwnershipSeparatesSocksFromApplicationDns()
    {
        _mode.FilterDNS = true;
        Assert.IsTrue(Check(new SocksServer("203.0.113.40", 53)).RulesCompatible);
        Assert.IsTrue(Check(new SocksServer("127.0.0.1", 53)).RulesCompatible);
    }

    [TestMethod]
    public void BundledProcessModesAreAllCompatibleAsShippedWithoutInventingIpLists()
    {
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository != null && !Directory.Exists(Path.Combine(repository.FullName, "Storage", "mode-v2")))
            repository = repository.Parent;
        Assert.IsNotNull(repository);
        var root = Path.Combine(repository.FullName, "Storage", "mode-v2");
        var checkedModes = 0;
        var rejected = new List<string>();
        var byFile = new Dictionary<string, WinDivertCheck>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories))
        {
            if (ModeHelper.LoadMode(file) is not Redirector mode)
                continue;
            ModeHelper.CompleteSceneDefaults(mode);
            var before = ModeHelper.SerializeMode(mode);
            var check = ProcessDriverPolicy.Inspect(_socks, ModeComposer.Compose([mode]), null, _overlay);
            if (!check.RulesCompatible)
                rejected.Add(Path.GetFileName(file));
            if (File.Exists(Path.Combine(Global.NetchDir, WinDivertMatcher.Library)))
                WinDivertMatcher.Check(check, scan: false);
            CollectionAssert.AreEqual(before, ModeHelper.SerializeMode(mode));
            byFile[Path.GetFileName(file)] = check;
            checkedModes++;
        }
        Assert.AreEqual(64, checkedModes);
        Assert.IsEmpty(rejected, string.Join(", ", rejected));
        Assert.IsTrue(byFile["Global.json"].Icmp);
        CollectionAssert.AreEqual(new[] { ".*" }, byFile["Global.json"].Programs.ToArray());
        Assert.IsTrue(byFile["COD18.json"].Icmp);
        Assert.AreEqual(100, byFile["COD18.json"].IcmpDelay);
        Assert.IsTrue(byFile["COD18.json"].Parent);
        Assert.IsTrue(byFile["Age of Empires IV.json"].Loopback);
        Assert.IsFalse(byFile["Age of Empires IV.json"].DnsOnly);
        Assert.IsNull(byFile["Age of Empires IV.json"].Dns);
        Assert.IsTrue(byFile["NVIDIA Corporation.json"].Loopback);
    }

    [TestMethod]
    public void MixedCompositionAlignsWithNfWithoutPlanAndKeepsPerGroupCidrsWithPlan()
    {
        var other = new Redirector { FullName = "voice", Handle = ["voice.exe"], FilterDNS = false };
        var merged = ModeComposer.Compose([_mode, other]);
        Assert.IsEmpty(merged.EffectiveProcessMode!.HandleIPs);
        var noPlan = ProcessDriverPolicy.Inspect(_socks, merged, null, _overlay);
        Assert.IsTrue(noPlan.RulesCompatible);
        Assert.IsEmpty(noPlan.Groups.Single().Include!);

        var scene = new Scene { ServerId = "a", ModeIds = ["game", "voice"] };
        Mode[] modes = [_mode, other];
        var independent = ModeComposer.Compose(modes, independentProcessRoutes: true);
        var plan = SceneRoutePlan.Build(scene, modes, [_socks]);
        var planned = ProcessDriverPolicy.Inspect(_socks, independent, plan, _overlay);
        Assert.IsTrue(planned.RulesCompatible);
        Assert.HasCount(2, planned.Groups);
        CollectionAssert.AreEqual(new[] { "198.51.100.0/24", "2001:db8::/64" }, planned.Groups[0].Include);
        Assert.IsEmpty(planned.Groups[1].Include!);
    }

    [TestMethod]
    public void SavedParameterAppliesOnlyToPlannedGroupsAndTcpOnlyHotRuleProcessIsAllowed()
    {
        // saved parameter does not alter single-mode (plan == null) Inspect output.
        HotRuleEntry[] saved = [new(HotRuleKind.BypassIp, "198.51.100.77/32")];
        var noPlan = Check(saved: saved);
        Assert.IsTrue(noPlan.RulesCompatible);
        Assert.IsEmpty(noPlan.Groups.Single().Exclude!);

        // Multi-mode TCP-only scene with a hot-rule HandleProcess allows non-UDP default outbound.
        var http = new HttpServer("node.example", 8080) { Id = "h" };
        var m1 = new Redirector { FullName = "m1", Handle = [@"\\m1\.exe$"], FilterTCP = true, FilterUDP = false, FilterDNS = false };
        var m2 = new Redirector { FullName = "m2", Handle = [@"\\m2\.exe$"], FilterTCP = true, FilterUDP = false, FilterDNS = false };
        var scene = new Scene { ServerId = "h", ModeIds = ["m1", "m2"] };
        Mode[] modes = [m1, m2];
        var composition = ModeComposer.Compose(modes, independentProcessRoutes: true);
        var plan = SceneRoutePlan.Build(scene, modes, [http]);
        _overlay.Add(HotRuleKind.HandleProcess, @"\\extra\.exe$");
        var check = ProcessDriverPolicy.Inspect(http, composition, plan, _overlay);
        Assert.IsTrue(check.RulesCompatible);
        Assert.IsFalse(check.Udp);
        Assert.HasCount(3, check.Groups);
        Assert.AreEqual(int.MaxValue, check.Groups[2].ModeId);
        Assert.AreEqual(plan.TcpRoute, check.Groups[2].TcpRoute);
    }

    [TestMethod]
    public void GetStartErrorSeparatesRulesFromDependenciesAndDoesNotRejectRunningProcess()
    {
        Global.Settings.Redirector.Driver = ProcessDriver.WinDivert;
        // Match a running Windows process other than the test host (NetchExecutable).
        _mode.Handle = [@"\\svchost\.exe$"];
        var composition = ModeComposer.Compose([_mode]);
        var check = ProcessDriverPolicy.Inspect(_socks, composition, null, _overlay);
        Assert.IsTrue(check.RulesCompatible, string.Join("; ",check.TrafficConflicts.Concat(check.DnsConflicts)));

        var depReason = ProcessDriverPolicy.UnavailableReason(ProcessDriver.WinDivert);
        var startError = ProcessDriverPolicy.GetStartError(_socks, composition, null);
        if (depReason == null)
        {
            Assert.IsNull(startError);
            // Invalid C++ regex is still caught by WinDivertMatcher.Check(scan: false).
            _mode.Handle = ["[bad"];
            var regexError = ProcessDriverPolicy.GetStartError(_socks, ModeComposer.Compose([_mode]), null);
            Assert.IsNotNull(regexError);
            StringAssert.Contains(regexError, "[bad");
        }
        else
        {
            Assert.IsNotNull(startError);
            StringAssert.Contains(startError, depReason);
            Assert.IsFalse(startError.Contains("Close the target application"));
        }
    }
}
