#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Servers;
using Netch.Services;
using Netch.Utils;

namespace Tests;

[TestClass]
public sealed class MihomoRoutesTests
{
    private const string Uuid = "12345678-1234-4321-b123-123456789abc";

    [TestMethod]
    public void AllListenerBindsMustSucceedAndRetriesStartFresh()
    {
        const string main = "Mixed(http+socks)[netch] proxy listening at: 127.0.0.1:2801";
        const string first = "SOCKS[route-1] proxy listening at: 127.0.0.1:10001";
        const string second = "SOCKS[route-2] proxy listening at: 127.0.0.1:10002";
        var attempt = new MihomoController.ListenerStartup([1, 2]);
        Assert.IsFalse(attempt.Observe(main));
        Assert.IsFalse(attempt.Observe(first));
        Assert.IsFalse(attempt.Observe(first));
        Assert.IsFalse(attempt.Observe("Listener route-2 listen err: listen udp: bind failed"));
        var retry = new MihomoController.ListenerStartup([1, 2]);
        Assert.IsFalse(retry.Observe(second));
        Assert.IsFalse(retry.Observe(first));
        Assert.IsTrue(retry.Observe(main));
        Assert.IsTrue(new MihomoController.ListenerStartup([]).Observe(main));
    }

    [TestMethod]
    public void AnyTlsChainKeepsEachPortAndOnlyResolvesTheFront()
    {
        var front = new AnyTLSServer { Address = "gateway.example", Port = 41002, Sni = "front.example", Password = "sample" };
        var exit = new AnyTLSServer { Address = "gateway.example", Port = 41001, Sni = "exit.example", Password = "sample" };
        var route = new SceneOutbound(1, exit, front, true);
        var probe = CoreDelayTester.BuildRouteProbe(route, "192.0.2.10", 42000, false);
        var config = MihomoConfig.BuildRoutes(new([route], 1, 1, 1, []),
            new Dictionary<int, string> { [1] = "192.0.2.10" }, "127.0.0.1", 42000,
            new Dictionary<int, ushort> { [1] = 42001 });
        foreach (var document in new[] { probe, config })
        {
            var json = JsonSerializer.SerializeToElement(document);
            var proxies = json.GetProperty("proxies").EnumerateArray().ToArray();
            var first = proxies.Single(p => p.GetProperty("port").GetInt32() == 41002);
            var last = proxies.Single(p => p.GetProperty("port").GetInt32() == 41001);
            Assert.AreEqual("192.0.2.10", first.GetProperty("server").GetString());
            Assert.AreEqual("gateway.example", last.GetProperty("server").GetString());
            Assert.AreEqual("exit.example", last.GetProperty("sni").GetString());
            Assert.AreEqual(first.GetProperty("name").GetString(), last.GetProperty("dialer-proxy").GetString());
        }
    }

    [TestMethod]
    public void BuildRoutesPreservesChainedDomainSniAndReusesFront()
    {
        var sample = ChainedSample();
        var config = MihomoConfig.BuildRoutes(sample.Plan, sample.FirstHops, "127.0.0.1", 42000, sample.Ports);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(config, Netch.Global.NewCustomJsonSerializerOptions()));
        var root = document.RootElement;

        Assert.AreEqual("rule", root.GetProperty("mode").GetString());
        Assert.IsTrue(root.GetProperty("ipv6").GetBoolean());
        Assert.IsFalse(root.GetProperty("profile").GetProperty("store-selected").GetBoolean());
        Assert.IsFalse(root.GetProperty("profile").GetProperty("store-fake-ip").GetBoolean());

        var proxies = root.GetProperty("proxies").EnumerateArray().ToArray();
        Assert.HasCount(4, proxies);
        var proxyNames = proxies.Select(proxy => proxy.GetProperty("name").GetString()).ToArray();
        Assert.AreEqual(4, proxyNames.Distinct(StringComparer.Ordinal).Count());

        JsonElement SingleProxy(string server) =>
            proxies.Single(proxy => proxy.GetProperty("server").GetString() == server);

        var front = SingleProxy("203.0.113.10");
        var frontName = front.GetProperty("name").GetString();
        Assert.AreEqual("socks5", front.GetProperty("type").GetString());
        Assert.IsFalse(front.TryGetProperty("dialer-proxy", out _));

        var trojan = SingleProxy("exit.example");
        Assert.AreEqual("secret", trojan.GetProperty("password").GetString());
        Assert.AreEqual("sni.exit.example", trojan.GetProperty("sni").GetString());
        Assert.AreEqual(frontName, trojan.GetProperty("dialer-proxy").GetString());

        var vless = SingleProxy("vless.example");
        Assert.AreEqual("vless.example", vless.GetProperty("servername").GetString());
        Assert.AreEqual(frontName, vless.GetProperty("dialer-proxy").GetString());

        var direct = SingleProxy("203.0.113.30");
        Assert.IsFalse(direct.TryGetProperty("dialer-proxy", out _));

        var listeners = root.GetProperty("listeners").EnumerateArray().ToArray();
        Assert.HasCount(4, listeners);
        JsonElement SingleListener(string name) =>
            listeners.Single(listener => listener.GetProperty("name").GetString() == name);

        var main = SingleListener("netch");
        Assert.AreEqual("mixed", main.GetProperty("type").GetString());
        Assert.AreEqual("127.0.0.1", main.GetProperty("listen").GetString());
        Assert.AreEqual(42000, main.GetProperty("port").GetInt32());
        Assert.IsTrue(main.GetProperty("udp").GetBoolean());
        Assert.IsFalse(main.TryGetProperty("proxy", out _));

        var routeOne = SingleListener("route-1");
        Assert.AreEqual("socks", routeOne.GetProperty("type").GetString());
        Assert.AreEqual("127.0.0.1", routeOne.GetProperty("listen").GetString());
        Assert.AreEqual(42001, routeOne.GetProperty("port").GetInt32());
        Assert.IsFalse(routeOne.GetProperty("udp").GetBoolean());
        Assert.AreEqual(trojan.GetProperty("name").GetString(), routeOne.GetProperty("proxy").GetString());

        var routeTwo = SingleListener("route-2");
        Assert.AreEqual(42002, routeTwo.GetProperty("port").GetInt32());
        Assert.IsTrue(routeTwo.GetProperty("udp").GetBoolean());
        Assert.AreEqual(vless.GetProperty("name").GetString(), routeTwo.GetProperty("proxy").GetString());

        var routeThree = SingleListener("route-3");
        Assert.AreEqual(42003, routeThree.GetProperty("port").GetInt32());
        Assert.IsTrue(routeThree.GetProperty("udp").GetBoolean());
        Assert.AreEqual(direct.GetProperty("name").GetString(), routeThree.GetProperty("proxy").GetString());

        var rules = root.GetProperty("rules").EnumerateArray().Select(rule => rule.GetString()).ToArray();
        CollectionAssert.AreEqual(new[]
        {
            $"AND,((IN-NAME,netch),(NETWORK,TCP)),{trojan.GetProperty("name").GetString()}",
            $"AND,((IN-NAME,netch),(NETWORK,UDP)),{vless.GetProperty("name").GetString()}",
            "MATCH,REJECT"
        }, rules);
    }

    [TestMethod]
    public void BuildRoutesReusesDirectFirstHopAsSharedFront()
    {
        var front = new SocksServer("front.example", 1080) { Id = "front" };
        var exitOne = new TrojanServer
        {
            Id = "exit-one", Address = "exit-one.example", Port = 443, Password = "pw", StreamSecurity = "tls"
        };
        var exitTwo = new TrojanServer
        {
            Id = "exit-two", Address = "exit-two.example", Port = 443, Password = "pw", StreamSecurity = "tls"
        };
        var plan = new SceneRoutePlan(
            [
                new SceneOutbound(1, exitOne, front, false),
                new SceneOutbound(2, front, null, false),
                new SceneOutbound(3, exitTwo, front, true)
            ],
            TcpRoute: 2,
            UdpRoute: 1,
            DnsRoute: 0,
            Processes: Array.Empty<ProcessRoute>());
        var firstHops = new Dictionary<int, string>
        {
            [1] = "203.0.113.10",
            [2] = "203.0.113.10",
            [3] = "203.0.113.10"
        };
        var ports = new Dictionary<int, ushort> { [1] = 42101, [2] = 42102, [3] = 42103 };

        var config = MihomoConfig.BuildRoutes(plan, firstHops, "0.0.0.0", 42100, ports);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(config, Netch.Global.NewCustomJsonSerializerOptions()));
        var root = document.RootElement;
        var proxies = root.GetProperty("proxies").EnumerateArray().ToArray();
        Assert.HasCount(3, proxies);
        Assert.AreEqual(3, proxies.Select(proxy => proxy.GetProperty("name").GetString()).Distinct(StringComparer.Ordinal).Count());

        var frontProxy = proxies.Single(proxy => proxy.GetProperty("server").GetString() == "203.0.113.10");
        var frontName = frontProxy.GetProperty("name").GetString();
        Assert.AreEqual(frontName, proxies.Single(proxy => proxy.GetProperty("server").GetString() == "exit-one.example")
            .GetProperty("dialer-proxy").GetString());
        Assert.AreEqual(frontName, proxies.Single(proxy => proxy.GetProperty("server").GetString() == "exit-two.example")
            .GetProperty("dialer-proxy").GetString());

        var routeTwo = root.GetProperty("listeners").EnumerateArray()
            .Single(listener => listener.GetProperty("name").GetString() == "route-2");
        Assert.AreEqual(frontName, routeTwo.GetProperty("proxy").GetString());

        var rules = root.GetProperty("rules").EnumerateArray().Select(rule => rule.GetString()).ToArray();
        Assert.AreEqual($"AND,((IN-NAME,netch),(NETWORK,TCP)),{frontName}", rules[0]);
        Assert.AreEqual($"AND,((IN-NAME,netch),(NETWORK,UDP)),{proxies.Single(proxy =>
            proxy.GetProperty("server").GetString() == "exit-one.example").GetProperty("name").GetString()}", rules[1]);
    }

    [TestMethod]
    public void BuildRoutesMapsZeroTargetsToDirect()
    {
        var direct = new SocksServer("direct.example", 1080) { Id = "direct" };
        var plan = new SceneRoutePlan(
            [new SceneOutbound(4, direct, null, false)],
            TcpRoute: 0,
            UdpRoute: 0,
            DnsRoute: 0,
            Processes: Array.Empty<ProcessRoute>());
        var config = MihomoConfig.BuildRoutes(
            plan,
            new Dictionary<int, string> { [4] = "203.0.113.40" },
            "127.0.0.1",
            42200,
            new Dictionary<int, ushort> { [4] = 42201 });

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(config, Netch.Global.NewCustomJsonSerializerOptions()));
        var rules = document.RootElement.GetProperty("rules").EnumerateArray().Select(rule => rule.GetString()).ToArray();
        CollectionAssert.AreEqual(new[]
        {
            "AND,((IN-NAME,netch),(NETWORK,TCP)),DIRECT",
            "AND,((IN-NAME,netch),(NETWORK,UDP)),DIRECT",
            "MATCH,REJECT"
        }, rules);
    }

    [TestMethod]
    public void FirstHopSelectionDeduplicatesFrontAndSkipsChainedExits()
    {
        var front = new SocksServer("front.example", 1080) { Id = "front" };
        var exitOne = new TrojanServer { Id = "exit-one", Address = "one.example", Port = 443, Password = "pw", StreamSecurity = "tls" };
        var exitTwo = new TrojanServer { Id = "exit-two", Address = "two.example", Port = 443, Password = "pw", StreamSecurity = "tls" };
        var direct = new SocksServer("direct.example", 1080) { Id = "direct" };
        var outbounds = new[]
        {
            new SceneOutbound(1, exitOne, front, false),
            new SceneOutbound(2, exitTwo, front, true),
            new SceneOutbound(3, direct, null, true)
        };

        var firstHops = MihomoConfig.GetFirstHopServers(outbounds);

        Assert.HasCount(2, firstHops);
        Assert.AreSame(front, firstHops[0]);
        Assert.AreSame(direct, firstHops[1]);
    }

    [TestMethod]
    public void RoutePlanValidationRejectsInvalidReferencesAndPorts()
    {
        var node = new SocksServer("node.example", 1080) { Id = "node" };
        var other = new SocksServer("other.example", 1080) { Id = "other" };
        var validOutbound = new SceneOutbound(1, node, null, false);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => MihomoConfig.ValidateRoutePlan(
            new SceneRoutePlan([new SceneOutbound(0, node, null, false)], 0, 0, 0, Array.Empty<ProcessRoute>())));
        Assert.ThrowsExactly<ArgumentException>(() => MihomoConfig.ValidateRoutePlan(
            new SceneRoutePlan(
                [validOutbound, new SceneOutbound(1, other, null, false)],
                1, 0, 0, Array.Empty<ProcessRoute>())));
        Assert.ThrowsExactly<ArgumentException>(() => MihomoConfig.ValidateRoutePlan(
            new SceneRoutePlan([new SceneOutbound(1, node, node, false)], 1, 0, 0, Array.Empty<ProcessRoute>())));
        Assert.ThrowsExactly<ArgumentException>(() => MihomoConfig.ValidateRoutePlan(
            new SceneRoutePlan([validOutbound], 2, 0, 0, Array.Empty<ProcessRoute>())));
        Assert.ThrowsExactly<ArgumentException>(() => MihomoConfig.ValidateRoutePlan(
            new SceneRoutePlan([validOutbound], 1, 2, 0, Array.Empty<ProcessRoute>())));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => MihomoConfig.ValidateRoutePlan(
            new SceneRoutePlan([validOutbound], 1, 0, -1, Array.Empty<ProcessRoute>())));

        var plan = new SceneRoutePlan([validOutbound], 1, 0, 0, Array.Empty<ProcessRoute>());
        var badProcess = new ProcessRoute(1, new Netch.Models.Modes.ProcessMode.Redirector(), 1, 2, false);
        Assert.ThrowsExactly<ArgumentException>(() => MihomoConfig.ValidateRoutePlan(plan with { Processes = [badProcess] }));
        var firstHops = new Dictionary<int, string> { [1] = "203.0.113.50" };
        Assert.ThrowsExactly<ArgumentException>(() => MihomoConfig.BuildRoutes(
            plan, firstHops, "127.0.0.1", 43000, new Dictionary<int, ushort> { [1] = 43000 }));
        Assert.ThrowsExactly<ArgumentException>(() => MihomoConfig.BuildRoutes(
            plan, new Dictionary<int, string>(), "127.0.0.1", 43000, new Dictionary<int, ushort> { [1] = 43001 }));
        Assert.ThrowsExactly<ArgumentException>(() => MihomoConfig.BuildRoutes(
            plan, firstHops, "127.0.0.1", 43000, new Dictionary<int, ushort>()));
    }

    [TestMethod]
    public void PortAllocatorReservesDistinctAvailableTcpAndUdpPorts()
    {
        var excluded = AllocateAvailablePort();
        var leases = MihomoPortAllocator.Reserve(4, excluded);
        var ports = leases.Select(lease => lease.Port).ToArray();
        try
        {
            Assert.HasCount(4, leases);
            Assert.AreEqual(4, ports.Distinct().Count());
            Assert.IsFalse(ports.Contains(excluded));
            foreach (var lease in leases)
            {
                Assert.AreNotEqual((ushort)0, lease.Port);
                using var tcp = CreateTcpSocket();
                Assert.ThrowsExactly<SocketException>(() => tcp.Bind(new IPEndPoint(IPAddress.Loopback, lease.Port)));
                using var udp = CreateUdpSocket();
                Assert.ThrowsExactly<SocketException>(() => udp.Bind(new IPEndPoint(IPAddress.Loopback, lease.Port)));
            }

            foreach (var lease in leases)
                lease.Dispose();

            foreach (var port in ports)
            {
                using var tcp = CreateTcpSocket();
                using var udp = CreateUdpSocket();
                tcp.Bind(new IPEndPoint(IPAddress.Loopback, port));
                udp.Bind(new IPEndPoint(IPAddress.Loopback, port));
                Assert.IsTrue(tcp.IsBound);
                Assert.IsTrue(udp.IsBound);
            }
        }
        finally
        {
            foreach (var lease in leases)
                lease.Dispose();
        }
    }

    [TestMethod]
    public async Task GeneratedRouteConfigPassesBundledMihomoCheck()
    {
        var repoRoot = FindRepoRoot();
        if (repoRoot == null)
            return;
        var mihomoExe = Path.Combine(repoRoot, "Other", "release", "mihomo.exe");
        if (!File.Exists(mihomoExe))
            return;

        var sample = ChainedSample();
        var config = MihomoConfig.BuildRoutes(sample.Plan, sample.FirstHops, "127.0.0.1", 42000, sample.Ports);
        var temp = Directory.CreateTempSubdirectory("netch-mihomo-routes-");
        try
        {
            var configPath = Path.Combine(temp.FullName, "config.json");
            await File.WriteAllTextAsync(
                configPath,
                JsonSerializer.Serialize(config, Netch.Global.NewCustomJsonSerializerOptions()),
                new UTF8Encoding(false));
            await CoreSchemaCheck.RunAsync(
                mihomoExe,
                $"-t -d \"{temp.FullName}\" -f \"{configPath}\"",
                "mihomo route config");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static (
        SceneRoutePlan Plan,
        Dictionary<int, string> FirstHops,
        Dictionary<int, ushort> Ports) ChainedSample()
    {
        var front = new SocksServer("front.example", 1080) { Id = "front" };
        var trojan = new TrojanServer
        {
            Id = "trojan-exit",
            Address = "exit.example",
            Port = 443,
            Password = "secret",
            StreamSecurity = "tls",
            Sni = "sni.exit.example"
        };
        var vless = new VLESSServer
        {
            Id = "vless-exit",
            Address = "vless.example",
            Port = 443,
            Password = Uuid,
            Network = "tcp",
            StreamSecurity = "tls",
            MuxEnabled = false
        };
        var direct = new SocksServer("direct.example", 1080) { Id = "direct" };
        var plan = new SceneRoutePlan(
            [
                new SceneOutbound(1, trojan, front, false),
                new SceneOutbound(2, vless, front, true),
                new SceneOutbound(3, direct, null, true)
            ],
            TcpRoute: 1,
            UdpRoute: 2,
            DnsRoute: 0,
            Processes: Array.Empty<ProcessRoute>());
        return (
            plan,
            new Dictionary<int, string>
            {
                [1] = "203.0.113.10",
                [2] = "203.0.113.10",
                [3] = "203.0.113.30"
            },
            new Dictionary<int, ushort>
            {
                [1] = 42001,
                [2] = 42002,
                [3] = 42003
            });
    }

    private static ushort AllocateAvailablePort()
    {
        using var tcp = CreateTcpSocket();
        tcp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = (ushort)((IPEndPoint)tcp.LocalEndPoint!).Port;
        using var udp = CreateUdpSocket();
        udp.Bind(new IPEndPoint(IPAddress.Loopback, port));
        return port;
    }

    private static Socket CreateTcpSocket() =>
        new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };

    private static Socket CreateUdpSocket() =>
        new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };

    private static string? FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Netch.sln")))
                return directory.FullName;
            directory = directory.Parent;
        }
        return null;
    }
}
