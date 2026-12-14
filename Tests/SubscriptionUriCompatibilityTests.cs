using System;
using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public sealed class SubscriptionUriCompatibilityTests
{
    private const string Id = "12345678-1234-4321-b123-123456789abc";
    private const string Vless = "vless://" + Id + "@node.example:443?";
    private const string Vmess = "vmess://" + Id + "@node.example:443?";
    private const string Tuic = "tuic://" + Id + ":test@node.example:443?";
    private const string Hy = "hy2://demo@node.example:443?";
    private const string Any = "anytls://demo@node.example:443?";
    private const string PublicKey = "6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    private static Server RoundTrip(string link) =>
        ShareLink.ParseText(ShareLink.GetShareLink(ShareLink.ParseText(link).Single())).Single();

    private static JsonElement Mihomo(Server node) =>
        JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(node, node.Address));

    [TestMethod]
    [DataRow("trojan://pw@node.example")]
    [DataRow("anytls://pw@node.example")]
    [DataRow("naive+https://user:pw@node.example")]
    [DataRow("masque://user:pw@node.example")]
    public void OnlyOmittedPortsUseTheDefault(string link)
    {
        Assert.AreEqual(443, ShareLink.ParseText(link).Single().Port);
        Assert.AreEqual(8443, ShareLink.ParseText(link + ":8443").Single().Port);
        Assert.IsEmpty(ShareLink.ParseText(link + ":0", out var skipped));
        Assert.AreEqual(1, skipped);
    }

    [TestMethod]
    public void TuicCanReimportTheMihomoVerificationNameWithoutChangingTheTarget()
    {
        var node = ShareLink.ParseText(Tuic + "disable_sni=true&insecure=0&sni=verify.example").Single();
        var proxy = MihomoConfig.BuildProxy(node, node.Address);
        string Export() => JsonSerializer.Serialize(new { proxies = new[] { proxy } });
        var restored = RoundTrip(Export());
        Assert.IsTrue(restored.ProtoExtra.TuicDisableSni);
        Assert.AreEqual("verify.example", Mihomo(restored).GetProperty("name-cert-verify").GetString());
        proxy["name-cert-verify"] = "unrelated.example";
        Assert.IsEmpty(ShareLink.ParseText(Export()));
    }

    [TestMethod]
    public void DuplicateTransportFieldsRetainIdenticalValuesAndRejectConflicts()
    {
        var node = RoundTrip(Vless + "type=WS&type=ws&path=%2FChat&Path=/Chat&security=tls");
        Assert.AreEqual("ws", node.Network);
        Assert.AreEqual("/Chat", node.Path);
        foreach (var bad in new[]
        {
            Vless + "type=tcp&type=ws", Vmess + "type=ws&host=a.example&host=b.example",
            "trojan://pw@node.example:443?type=ws&path=/Chat&path=/chat",
            Vless + "type=grpc&serviceName=Foo&servicename=Bar",
            Vless + "type=xhttp&mode=auto&mode=stream-up",
            "socks5://user:pw@node.example:1080?uot=1&uot_version=2&uot_version=1"
        })
        {
            var good = ShareLink.ParseText(bad + "\n" + Vless + "type=ws#kept", out var skipped).Single();
            Assert.AreEqual("kept", good.Remarks);
            Assert.AreEqual(1, skipped);
        }
    }

    [TestMethod]
    public void InvalidModesCannotSilentlySelectADefaultTransport()
    {
        foreach (var protocol in new[] { Vless, Vmess, "trojan://pw@node.example:443?" })
        {
            Assert.IsEmpty(ShareLink.ParseText(protocol + "type=xhttp&mode=stream-upp"));
            Assert.IsEmpty(ShareLink.ParseText(protocol + "type=grpc&mode=oops"));
            Assert.AreEqual("none", ShareLink.ParseText(protocol + "type=xhttp&mode=NONE").Single().HeaderType);
            Assert.AreEqual("none", ShareLink.ParseText(protocol + "type=grpc&mode=%20None%20").Single().HeaderType);
        }
        Assert.AreEqual("stream-up", RoundTrip(Vless + "type=xhttp&mode=STREAM-UP").HeaderType);
        Assert.AreEqual("gun", RoundTrip(Vless + "type=grpc&mode=gun&serviceName=Chat").HeaderType);
        var qr = "vmess://" + ShareLink.URLSafeBase64Encode(
            $$"""{"add":"node.example","port":443,"id":"{{Id}}","net":"grpc","type":"oops"}""");
        Assert.IsEmpty(ShareLink.ParseText(qr));
        var placeholder = "vmess://" + ShareLink.URLSafeBase64Encode(
            $$"""{"add":"node.example","port":443,"id":"{{Id}}","net":"grpc","type":" NONE "}""");
        Assert.AreEqual("none", RoundTrip(placeholder).HeaderType);
        var native = ShareLink.ParseText(Vless + "type=xhttp").Single();
        native.HeaderType = "stream-upp";
        Assert.IsEmpty(ShareLink.ParseText(ShareLink.GetNetchLink(native)));
    }

    [TestMethod]
    public void ShadowsocksSharesUseTheSamePluginOptionsForLegacyAndSip002()
    {
        const string options = "obfs%3Dtls%3Bobfs-host%3Dcdn.example";
        var user = ShareLink.URLSafeBase64Encode("aes-128-gcm:demo");
        var legacy = ShareLink.URLSafeBase64Encode("aes-128-gcm:demo@node.example:443");
        foreach (var link in new[]
        {
            $"ss://{user}@node.example:443/?plugin=obfs-local&plugin-opts={options}#Name",
            $"ss://{legacy}/?plugin=obfs-local&plugin_opts={options}#Name",
            $"ss://{legacy}?plugin=obfs-local%3B{options}#Name"
        })
        {
            var node = RoundTrip(link);
            Assert.AreEqual("Name", node.Remarks);
            var plugin = Mihomo(node).GetProperty("plugin-opts");
            Assert.AreEqual("tls", plugin.GetProperty("mode").GetString());
            Assert.AreEqual("cdn.example", plugin.GetProperty("host").GetString());
        }
        Assert.IsEmpty(ShareLink.ParseText($"ss://{legacy}?plugin=obfs-local%3Bobfs%3Dhttp&plugin-opts={options}"));
        Assert.IsEmpty(ShareLink.ParseText($"ss://{legacy}?plugin-opts={options}"));
    }

    [TestMethod]
    public void TuicAliasesHeartbeatAndStreamSurviveSharing()
    {
        var node = RoundTrip(Tuic + "congestionControl=cubic&udpRelayMode=quic&zeroRttHandshake=true&reduce_rtt=1&disableSni=1&heartbeat=2.5s");
        var proxy = Mihomo(node);
        Assert.AreEqual("cubic", proxy.GetProperty("congestion-controller").GetString());
        Assert.AreEqual("quic", proxy.GetProperty("udp-relay-mode").GetString());
        Assert.IsTrue(proxy.GetProperty("reduce-rtt").GetBoolean());
        Assert.IsTrue(proxy.GetProperty("disable-sni").GetBoolean());
        Assert.AreEqual(2500, proxy.GetProperty("heartbeat-interval").GetInt32());
        foreach (var link in new[]
        {
            Tuic + "udp_over_stream=true&heartbeat=1m5s",
            $"proxies: [{{type: tuic, name: u, server: node.example, port: 443, uuid: {Id}, password: test, udp-over-stream: true, udp-over-stream-version: 2, heartbeat-interval: 65000}}]"
        })
        {
            var stream = RoundTrip(link);
            var mihomo = Mihomo(stream);
            Assert.IsTrue(mihomo.GetProperty("udp-over-stream").GetBoolean());
            Assert.AreEqual(2, mihomo.GetProperty("udp-over-stream-version").GetInt32());
            Assert.AreEqual(65000, mihomo.GetProperty("heartbeat-interval").GetInt32());
            var sing = SingboxController.BuildProxy(stream);
            Assert.AreEqual("65000ms", sing["heartbeat"]);
            Assert.AreEqual(true, sing["udp_over_stream"]);
            Assert.IsFalse(sing.ContainsKey("udp_relay_mode"));
        }
    }

    [TestMethod]
    public void TuicLegacyYamlKeepsMihomoDefaultsAndRejectsIncompatibleCores()
    {
        const string yaml = "proxies: [{type: tuic, name: u, server: node.example, port: 443, uuid: " + Id +
            ", password: test, udp-over-stream: true}]";
        var legacy = RoundTrip(yaml);
        Assert.AreEqual(1, legacy.ProtoExtra.TuicUdpOverStreamVersion);
        var proxy = Mihomo(legacy);
        Assert.AreEqual(1, proxy.GetProperty("udp-over-stream-version").GetInt32());
        Assert.IsFalse(proxy.TryGetProperty("udp-relay-mode", out _));
        Assert.ThrowsExactly<MessageException>(() => SingboxController.BuildProxy(legacy));
    }

    [TestMethod]
    public void HysteriaAliasesMapToTheSameCoreFields()
    {
        var node = RoundTrip(Hy + "hostname=cdn.example&obfs=gecko&obfsPassword=a%252Fb&minPacketSize=333&maxPacketSize=999");
        var proxy = Mihomo(node);
        Assert.AreEqual("cdn.example", proxy.GetProperty("sni").GetString());
        Assert.AreEqual("a%2Fb", proxy.GetProperty("obfs-password").GetString());
        Assert.AreEqual(333, proxy.GetProperty("obfs-min-packet-size").GetInt32());
        Assert.AreEqual(999, proxy.GetProperty("obfs-max-packet-size").GetInt32());
        var plain = Mihomo(RoundTrip(Hy + "obfs=plain&ech=1"));
        Assert.IsFalse(plain.TryGetProperty("obfs", out _));
        Assert.IsTrue(plain.GetProperty("ech-opts").GetProperty("enable").GetBoolean());
        Assert.IsFalse(Mihomo(RoundTrip(Hy + "ech=0")).TryGetProperty("ech-opts", out _));
    }

    [TestMethod]
    public void AnyTlsDurationsUseWholeSecondsAndSessionCountsStayNumeric()
    {
        foreach (var link in new[]
        {
            Any + "idle_session_timeout=2m&idleSessionCheckInterval=1m30s&minIdleSession=2",
            "proxies: [{type: anytls, name: a, server: node.example, port: 443, password: demo, idle-session-timeout: 120000ms, idle-session-check-interval: 1.5m, min-idle-session: 2}]"
        })
        {
            var extra = RoundTrip(link).ProtoExtra;
            Assert.AreEqual(120, extra.AnyTlsIdleSessionTimeoutSeconds);
            Assert.AreEqual(90, extra.AnyTlsIdleSessionCheckIntervalSeconds);
            Assert.AreEqual(2, extra.AnyTlsMinIdleSession);
        }
    }

    [TestMethod]
    public void KcpLinkAndJsonPreserveMtuTtiAndRepresentableFinalMasks()
    {
        const string fm = """{"udp":[{"type":"header-srtp"},{"type":"mkcp-aes128gcm","settings":{"password":"demo"}}]}""";
        var json = JsonSerializer.Serialize(new { add = "node.example", port = 443, id = Id, net = "mkcp", mtu = 1234, tti = "37", fm });
        foreach (var link in new[] { Vmess + "type=kcp&mtu=1234&tti=37&fm=" + Uri.EscapeDataString(fm), "vmess://" + ShareLink.URLSafeBase64Encode(json) })
        {
            var options = Mihomo(RoundTrip(link)).GetProperty("mkcp-opts");
            Assert.AreEqual(1234, options.GetProperty("mtu").GetInt32());
            Assert.AreEqual(37, options.GetProperty("tti").GetInt32());
            Assert.AreEqual("demo", options.GetProperty("seed").GetString());
            Assert.AreEqual("srtp", options.GetProperty("header").GetString());
        }
        Assert.IsEmpty(ShareLink.ParseText(Vmess + "type=kcp&seed=different&fm=" + Uri.EscapeDataString(fm)));
    }

    [TestMethod]
    public void RealityHybridIsStoredSeparatelyFromThePublicKey()
    {
        foreach (var link in new[]
        {
            Vless + $"security=reality&pbk={PublicKey}&support-x25519mlkem768=true",
            Vmess + $"security=reality&pbk={PublicKey}&support-x25519mlkem768=1",
            $"proxies: [{{type: vless, uuid: {Id}, name: r, server: node.example, port: 443, tls: true, reality-opts: {{public-key: {PublicKey}, support-x25519mlkem768: true}}}}]"
        })
        {
            var options = Mihomo(RoundTrip(link)).GetProperty("reality-opts");
            Assert.IsTrue(options.GetProperty("support-x25519mlkem768").GetBoolean());
            Assert.AreEqual(PublicKey, options.GetProperty("public-key").GetString());
        }
    }

    [TestMethod]
    [DataRow(Vless + "security=tls&pbk=" + PublicKey)]
    [DataRow(Vless + "security=none&support-x25519mlkem768=1")]
    [DataRow(Vmess + "type=kcp&mtu=-1")]
    [DataRow(Vmess + "type=kcp&tti=bad")]
    [DataRow(Vmess + "type=kcp&fm=%7B%22unmapped%22%3Atrue%7D")]
    [DataRow(Hy + "hostname=a.example&sni=b.example")]
    [DataRow(Hy + "realm=https%3A%2F%2Frelay.example")]
    [DataRow(Hy + "realm-id=test")]
    [DataRow(Hy + "realm_token=test")]
    [DataRow(Hy + "obfs=gecko&obfs-password=x&minPacketSize=100&obfs-min-packet-size=300")]
    [DataRow(Any + "idle-session-timeout=100ms")]
    [DataRow(Any + "min-idle-session=2m")]
    [DataRow(Tuic + "udpRelayMode=bad")]
    [DataRow(Tuic + "udpOverStream=true&udpRelayMode=quic")]
    [DataRow(Tuic + "udpOverStream=true&udpOverStreamVersion=3")]
    [DataRow(Tuic + "udpRelayMode=quic&udp_relay_mode=native")]
    [DataRow(Tuic + "heartbeat=bad")]
    public void InvalidAliasesDoNotProduceDefaultSettings(string link)
    {
        Assert.IsEmpty(ShareLink.ParseText(link, out var skipped));
        Assert.AreEqual(1, skipped);
    }
}
