using System;
using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public class ProtocolImport
{
    private const string Uuid = "ac7f559b-d6d0-4bdc-96b1-5e0bd260779f";
    private static readonly string CertSha256 = new('a', 64);
    private static readonly string WgKey = Convert.ToBase64String(Enumerable.Range(1, 32).Select(n => (byte)n).ToArray());

    [TestMethod]
    public void QueryParserPreservesEqualsAndPercentEncodedValues()
    {
        var query = Netch.Utils.Utils.ParseQueryString(
            $"?publickey={WgKey}&path=%2Fws%3Fed%3D2048&literal=/ws?ed=2048&pct=100%25&plugin=obfs-local%3Bobfs%3Dhttp%3Bobfs-host%3Da.com");

        Assert.AreEqual(WgKey, query["publickey"]);
        Assert.AreEqual("/ws?ed=2048", query["path"]);
        Assert.AreEqual("/ws?ed=2048", query["literal"]);
        Assert.AreEqual("100%", query["pct"]);
        Assert.AreEqual("obfs-local;obfs=http;obfs-host=a.com", query["plugin"]);
    }

    [TestMethod]
    public void Base64SubscriptionAllowsTrailingNewlinesAndWhitespace()
    {
        const string links = "socks5://user:pass@socks.example:1080#S1\nhttp://u:p@http.example:8080#H1\n";
        var encoded = ShareLink.URLSafeBase64Encode(links);
        var wrapped = encoded[..16] + "\r\n" + encoded[16..] + "\r\n";

        var parsed = ShareLink.ParseText(wrapped, out var skipped);
        Assert.AreEqual(0, skipped);
        Assert.AreEqual(2, parsed.Count);
        Assert.AreEqual("socks.example", parsed[0].Address);
        Assert.AreEqual("http.example", parsed[1].Address);
    }

    [TestMethod]
    public void ParseTextCountsSkippedAndHandlesCaseInsensitiveSchemesAndTgSocks()
    {
        const string input = """
            VLESS://ac7f559b-d6d0-4bdc-96b1-5e0bd260779f@vless.example:443?type=raw&path=%2Frawpath&security=tls&ech=ech1&echForceQuery=full&allowInsecure=true#VL
            vless://ac7f559b-d6d0-4bdc-96b1-5e0bd260779f@missingport.example?security=tls#NoPort
            tg://socks?server=tg.example&port=1080&user=u&pass=p&uot=1#TG
            https://t.me/socks?server=tme.example&port=1081&user=u2&pass=p2#TME
            unknown://host:443#Unknown
            """;

        var servers = ShareLink.ParseText(input, out var skipped);
        Assert.AreEqual(2, skipped);
        Assert.AreEqual(3, servers.Count);

        var vless = (VLESSServer)servers[0];
        Assert.AreEqual("tcp", vless.Network);
        Assert.AreEqual("/rawpath", vless.Path);
        Assert.AreEqual("ech1", vless.EchConfigList);
        Assert.AreEqual("full", vless.EchForceQuery);
        Assert.AreEqual(true, vless.AllowInsecure);

        var tg = (SocksServer)servers[1];
        Assert.AreEqual("tg.example", tg.Address);
        Assert.AreEqual(1080, tg.Port);
        Assert.AreEqual("u", tg.Username);
        Assert.AreEqual("p", tg.Password);
        Assert.AreEqual(true, tg.ProtoExtra.Uot);

        var tme = (SocksServer)servers[2];
        Assert.AreEqual("tme.example", tme.Address);
        Assert.AreEqual(1081, tme.Port);
    }

    [TestMethod]
    public void AnyTlsAndHysteria2UriRoundTripAllParameters()
    {
        var anyTlsLink = "anytls://secret@anytls.example/?sni=sni.example&fp=firefox&idle-session-check-interval=30&idle-session-timeout=45&min-idle-session=2#Any";
        var anyTls = (AnyTLSServer)ShareLink.ParseText(anyTlsLink).Single();
        Assert.AreEqual(443, anyTls.Port);
        Assert.AreEqual("firefox", anyTls.Fingerprint);
        Assert.AreEqual(30, anyTls.ProtoExtra.AnyTlsIdleSessionCheckIntervalSeconds);
        Assert.AreEqual(45, anyTls.ProtoExtra.AnyTlsIdleSessionTimeoutSeconds);
        Assert.AreEqual(2, anyTls.ProtoExtra.AnyTlsMinIdleSession);
        var anyTlsRoundTrip = (AnyTLSServer)ShareLink.ParseText(ShareLink.GetShareLink(anyTls)).Single();
        Assert.AreEqual(30, anyTlsRoundTrip.ProtoExtra.AnyTlsIdleSessionCheckIntervalSeconds);
        Assert.AreEqual(45, anyTlsRoundTrip.ProtoExtra.AnyTlsIdleSessionTimeoutSeconds);
        Assert.AreEqual(2, anyTlsRoundTrip.ProtoExtra.AnyTlsMinIdleSession);
        Assert.AreEqual("firefox", anyTlsRoundTrip.Fingerprint);

        var hy2Link = "hysteria2://auth@[2001:db8::1]:443,5000-6000/?obfs=gecko&obfs-password=gpass&obfs-min-packet-size=128&obfs-max-packet-size=512&hop-interval=15&upmbps=100&downmbps=200&fp=chrome#HY2";
        var hy2 = (Hysteria2Server)ShareLink.ParseText(hy2Link).Single();
        Assert.AreEqual("2001:db8::1", hy2.Address);
        Assert.AreEqual(443, hy2.Port);
        Assert.AreEqual("443,5000-6000", hy2.ProtoExtra.Ports);
        Assert.AreEqual("15", hy2.ProtoExtra.HopInterval);
        Assert.AreEqual(100, hy2.ProtoExtra.UpMbps);
        Assert.AreEqual(200, hy2.ProtoExtra.DownMbps);
        Assert.AreEqual("gecko", hy2.ProtoExtra.Obfs);
        Assert.AreEqual("gpass", hy2.ProtoExtra.SalamanderPass);
        Assert.AreEqual("128", hy2.ProtoExtra.GeckoMinPacketSize);
        Assert.AreEqual("512", hy2.ProtoExtra.GeckoMaxPacketSize);
        Assert.AreEqual("chrome", hy2.Fingerprint);

        var hy2RoundTrip = (Hysteria2Server)ShareLink.ParseText(ShareLink.GetShareLink(hy2)).Single();
        Assert.AreEqual("gecko", hy2RoundTrip.ProtoExtra.Obfs);
        Assert.AreEqual("128", hy2RoundTrip.ProtoExtra.GeckoMinPacketSize);
        Assert.AreEqual("512", hy2RoundTrip.ProtoExtra.GeckoMaxPacketSize);
        Assert.AreEqual("15", hy2RoundTrip.ProtoExtra.HopInterval);
        Assert.AreEqual(100, hy2RoundTrip.ProtoExtra.UpMbps);
        Assert.AreEqual(200, hy2RoundTrip.ProtoExtra.DownMbps);
    }

    [TestMethod]
    public void NaiveMasqueTuicHttpAndSocksUriSupportAllParameters()
    {
        var naive = (NaiveServer)ShareLink.ParseText(
            "naive+quic://u:p%3A1@naive.example?sni=n.example&insecure-concurrency=4&quic-congestion-control=bbr2&uot=1#N").Single();
        Assert.AreEqual(443, naive.Port);
        Assert.AreEqual("u", naive.Username);
        Assert.AreEqual("p:1", naive.Password);
        Assert.AreEqual(true, naive.ProtoExtra.NaiveQuic);
        Assert.AreEqual(4, naive.ProtoExtra.InsecureConcurrency);
        Assert.AreEqual("bbr2", naive.ProtoExtra.CongestionControl);
        Assert.AreEqual(true, naive.ProtoExtra.Uot);

        var masque = (MASQUEServer)ShareLink.ParseText(
            "masque://masque.example/custom/template?fp=safari&headers=X-Key%3Da%3Db#M").Single();
        Assert.AreEqual(443, masque.Port);
        Assert.AreEqual("/custom/template", masque.ProtoExtra.MasquePath);
        Assert.AreEqual("X-Key: a=b", masque.ProtoExtra.MasqueHeaders);
        Assert.AreEqual("a=b", ProxyHeaders.Parse(masque.ProtoExtra.MasqueHeaders)["X-Key"].Single());
        Assert.AreEqual("safari", masque.Fingerprint);
        Assert.IsFalse(ShareLink.GetShareLink(masque).Contains(":@"));

        var tuic = (TUICServer)ShareLink.ParseText(
            $"tuic://{Uuid}:pw@tuic.example:443?congestion_control=bbr&udp_relay_mode=quic&reduce_rtt=1&disable_sni=1&fp=chrome#T").Single();
        Assert.IsNull(tuic.AllowInsecure);
        Assert.AreEqual("quic", tuic.ProtoExtra.TuicUdpRelayMode);
        Assert.AreEqual(true, tuic.ProtoExtra.TuicReduceRtt);
        Assert.AreEqual(true, tuic.ProtoExtra.TuicDisableSni);
        Assert.AreEqual("chrome", tuic.Fingerprint);

        var https = (HttpServer)ShareLink.ParseText(
            "https://u:p@http.example:8443?sni=h.example&alpn=h2&fp=edge&allowInsecure=true&headers=Cookie%3A%20a%3D1#H").Single();
        Assert.AreEqual("tls", https.StreamSecurity);
        Assert.AreEqual("h.example", https.Sni);
        Assert.AreEqual("h2", https.Alpn);
        Assert.AreEqual("edge", https.Fingerprint);
        Assert.AreEqual(true, https.AllowInsecure);
        Assert.AreEqual("Cookie: a=1", https.ProtoExtra.HttpHeaders);

        var socks = (SocksServer)ShareLink.ParseText("socks5h://u:p@socks.example:1080?uot=1#S").Single();
        Assert.AreEqual(true, socks.ProtoExtra.Uot);
    }

    [TestMethod]
    public void SocksUsernameWithColonSurvivesSharing()
    {
        var node = ShareLink.ParseText("socks5://foo%3Abar:p%40ss%3A1@node.example:1080?uot=1#Proxy").Single();
        var restored = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
        Assert.AreEqual("foo:bar", restored.Username);
        Assert.AreEqual("p@ss:1", restored.Password);
        Assert.AreEqual("Proxy", restored.Remarks);
        Assert.AreEqual(true, restored.ProtoExtra.Uot);

        var ordinary = ShareLink.ParseText("socks5://user:pass@node.example:1080").Single();
        Assert.AreEqual("socks://dXNlcjpwYXNz@node.example:1080", ShareLink.GetShareLink(ordinary));
    }

    [TestMethod]
    public void LegacySocksSeparatesQueryFromBase64Credentials()
    {
        var link = "socks://" + ShareLink.URLSafeBase64Encode("user:p@ss:?#%2F@[2001:db8::1]:1080");
        var node = ShareLink.ParseText(link + "?uot=2&tls=0#Legacy%20Proxy").Single();
        var restored = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
        Assert.AreEqual("2001:db8::1", restored.Address);
        Assert.AreEqual(1080, restored.Port);
        Assert.AreEqual("user", restored.Username);
        Assert.AreEqual("p@ss:?#%2F", restored.Password);
        Assert.AreEqual("Legacy Proxy", restored.Remarks);
        Assert.AreEqual(true, SingboxController.BuildProxy(restored)["udp_over_tcp"]);
        Assert.AreEqual("p@ss:?#%2F", ShareLink.ParseText(link).Single().Password);
        var withSlash = ShareLink.ParseText(link + "/?uot=1&note=user@other.example:8080").Single();
        Assert.AreEqual("2001:db8::1", withSlash.Address);
        Assert.AreEqual(1080, withSlash.Port);
        Assert.AreEqual("p@ss:?#%2F", withSlash.Password);
        Assert.AreEqual(true, withSlash.ProtoExtra.Uot);
        foreach (var query in new[] { "tls=1", "security=tls", "uot=2&uot-version=1", "uot=1&udp-over-tcp=0" })
            Assert.IsEmpty(ShareLink.ParseText(link + "?" + query));
    }

    [TestMethod]
    public void LegacySocksKeepsQuestionMarksInPlainPasswords()
    {
        const string link = "socks5://u:p?abc@node.example:1080";
        Assert.AreEqual("p?abc", ShareLink.ParseText(link + "#Proxy").Single().Password);
        var numeric = ShareLink.ParseText("socks5://u:123?abc@node.example:1080?uot=2").Single();
        Assert.AreEqual("123?abc", numeric.Password);
        Assert.AreEqual("node.example", numeric.Address);
        Assert.AreEqual(1080, numeric.Port);
        Assert.AreEqual(true, numeric.ProtoExtra.Uot);
        var anonymous = ShareLink.ParseText("socks5://node.example:1080?note=user@other.example:8080").Single();
        Assert.AreEqual("node.example", anonymous.Address);
        Assert.AreEqual(1080, anonymous.Port);
        var node = ShareLink.ParseText(link + "?uot=2&note=user@other.example:8080#Proxy").Single();
        var restored = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
        Assert.AreEqual("node.example", restored.Address);
        Assert.AreEqual(1080, restored.Port);
        Assert.AreEqual("u", restored.Username);
        Assert.AreEqual("p?abc", restored.Password);
        Assert.AreEqual(true, restored.ProtoExtra.Uot);
        Assert.IsEmpty(ShareLink.ParseText(link + "?tls=1"));
        Assert.IsEmpty(ShareLink.ParseText("socks5://u:p?note=user@other.example:8080"));
        Assert.IsEmpty(ShareLink.ParseText("socks5://u:p/path@other.example:8080"));
    }

    [TestMethod]
    public void IncompatibleCoreCannotSilentlyDropUdpOverTcp()
    {
        var socks = ShareLink.ParseText("socks5://user:pass@node.example:1080?uot=2").Single();
        var ss = ShareLink.ParseText("ss://aes-128-gcm:test@node.example:443/?uot=2").Single();
        Assert.ThrowsExactly<MessageException>(() => MihomoConfig.BuildProxy(socks, socks.Address));
        foreach (var node in new[] { socks, ss })
        {
            Assert.AreEqual(true, SingboxController.BuildProxy(node)["udp_over_tcp"]);
            Assert.ThrowsExactly<MessageException>(() => V2rayConfigUtils.GenerateOutbound(node));
            node.ProtoExtra.Uot = false;
            Assert.IsNotNull(V2rayConfigUtils.GenerateOutbound(node));
            Assert.IsFalse(MihomoConfig.BuildProxy(node, node.Address).ContainsKey("udp-over-tcp"));
        }
    }

    [TestMethod]
    [DataRow("ss://aes-128-gcm:test@node.example:443/?")]
    [DataRow("ss://aes-128-gcm:test@node.example:443/?plugin=shadow-tls&plugin-opts=version%3D3%3Bpassword%3Dsecret&")]
    [DataRow("socks5://user:pass@node.example:1080?")]
    [DataRow("tg://socks?server=node.example&port=1080&")]
    [DataRow("https://t.me/socks?server=node.example&port=1080&")]
    public void UdpOverTcpLinksPreserveVersionTwoAndRejectConflicts(string prefix)
    {
        var node = ShareLink.ParseText(prefix + "uot=2&udp_over_tcp=true&udp-over-tcp-version=2").Single();
        var restored = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
        Assert.AreEqual(true, restored.ProtoExtra.Uot);
        if (restored is SocksServer)
            Assert.AreEqual(true, SingboxController.BuildProxy(restored)["udp_over_tcp"]);
        else
            Assert.AreEqual(2, MihomoConfig.BuildProxy(restored, restored.Address)["udp-over-tcp-version"]);

        Assert.AreEqual(false, ShareLink.ParseText(prefix + "uot=false&udpOverTcp=0").Single().ProtoExtra.Uot);
        foreach (var invalid in new[]
        {
            "uot=1&udp-over-tcp-version=1", "udp-over-tcp=true&udp_over_tcp_version=1",
            "uot=1&uotVersion=1&udpOverTcpVersion=2", "uot=1&udp_over_tcp=false", "uot=bad"
        })
        {
            Assert.IsEmpty(ShareLink.ParseText(prefix + invalid, out var skipped));
            Assert.AreEqual(1, skipped);
        }
    }

    [TestMethod]
    public void SsSsdSsrTrojanVmessAndWireGuardEdgeCasesParseCleanly()
    {
        var ssdJson = """
            {
              "airport": "Air",
              "port": 8388,
              "encryption": "aes-256-gcm",
              "password": "pw",
              "plugin": "obfs",
              "plugin_options": "obfs=http;obfs-host=cdn.example",
              "servers": [
                { "server": "s1.example", "remarks": "S1" },
                { "server": "s2.example", "port": 8389, "encryption": "none", "password": "" }
              ]
            }
            """;
        var ssdNodes = ShareLink.ParseText("ssd://" + ShareLink.ToBase64String(ssdJson)).Cast<ShadowsocksServer>().ToArray();
        Assert.AreEqual(2, ssdNodes.Length);
        Assert.AreEqual("obfs-local", ssdNodes[0].ProtoExtra.SsPlugin);
        Assert.AreEqual("Air", ssdNodes[1].Remarks);
        Assert.AreEqual(8389, ssdNodes[1].Port);

        var ssMux = (ShadowsocksServer)ShareLink.ParseText(
            "ss://YWVzLTEyOC1nY206cGFzcw@ss.example:443?plugin=v2ray-plugin%3Bmode%3Dwebsocket%3Bmux%3D1&uot=1#SS").Single();
        Assert.AreEqual(true, ssMux.ProtoExtra.Uot);

        var ssLegacy = (ShadowsocksServer)ShareLink.ParseText(
            "ss://" + ShareLink.ToBase64String("aes-128-gcm:pw@[2001:db8::1]:443") + "#HK Node 01").Single();
        Assert.AreEqual("2001:db8::1", ssLegacy.Address);
        Assert.AreEqual("HK Node 01", ssLegacy.Remarks);

        var ssrNoSlash = (ShadowsocksRServer)ShareLink.ParseText(
            "ssr://" + ShareLink.URLSafeBase64Encode("1.2.3.4:443:origin:aes-256-cfb:plain:" + ShareLink.URLSafeBase64Encode("pw") + "?remarks=" + ShareLink.URLSafeBase64Encode("R"))).Single();
        Assert.AreEqual("R", ssrNoSlash.Remarks);

        var trojan = (TrojanServer)ShareLink.ParseText(
            "trojan://pw@tr.example?peer=peer.example&security=none#TR").Single();
        Assert.AreEqual(443, trojan.Port);
        Assert.AreEqual("peer.example", trojan.Sni);
        Assert.AreEqual("none", trojan.StreamSecurity);

        var stdVmess = (VMessServer)ShareLink.ParseText(
            $"vmess://aes-128-gcm:{Uuid}@vm.example:443?aid=2&type=tcp#VM").Single();
        Assert.AreEqual("aes-128-gcm", stdVmess.ProtoExtra.VmessSecurity);
        Assert.AreEqual(2, stdVmess.ProtoExtra.AlterId);
        Assert.AreEqual(Uuid, stdVmess.Password);

        var jsonVmess = new
        {
            v = 2,
            ps = "JV",
            add = "vm2.example",
            port = 443,
            id = Uuid,
            aid = 0,
            net = "http",
            tls = "tls",
            insecure = true,
            extra = "{\"xPaddingBytes\":\"100\"}",
            ech = "AQIDBA==",
            echForceQuery = "half",
            pcs = CertSha256
        };
        var vmessFromJson = (VMessServer)ShareLink.ParseText("vmess://" + ShareLink.ToBase64String(JsonSerializer.Serialize(jsonVmess))).Single();
        Assert.AreEqual("h2", vmessFromJson.Network);
        Assert.AreEqual(true, vmessFromJson.AllowInsecure);
        Assert.AreEqual("{\"xPaddingBytes\":\"100\"}", vmessFromJson.Extra);
        Assert.AreEqual("AQIDBA==", vmessFromJson.EchConfigList);
        Assert.AreEqual("half", vmessFromJson.EchForceQuery);
        Assert.AreEqual(CertSha256, vmessFromJson.CertSha);

        var wgReservedB64 = Convert.ToBase64String(new byte[] { 10, 20, 30 });
        var wgLink = $"wg://{Uri.EscapeDataString(WgKey)}@wg.example:51820?pbk={WgKey}&psk={WgKey}&ip=10.0.0.2/32&reserved={wgReservedB64}#WG";
        var wg = (WireGuardServer)ShareLink.ParseText(wgLink).Single();
        Assert.AreEqual(WgKey, wg.ProtoExtra.WgPublicKey);
        Assert.AreEqual(WgKey, wg.ProtoExtra.WgPresharedKey);
        Assert.AreEqual("10.0.0.2/32", wg.ProtoExtra.WgInterfaceAddress);
        Assert.AreEqual("10,20,30", wg.ProtoExtra.WgReserved);
    }

    [TestMethod]
    public void ClashYamlSupportsExtendedProtocolsAndOptions()
    {
        const string yaml = """
            proxies:
              - name: VMess KCP
                type: vmess
                server: vm.example
                port: 443
                uuid: ac7f559b-d6d0-4bdc-96b1-5e0bd260779f
                alterId: 0
                cipher: auto
                network: mkcp
                mkcp-opts:
                  header: srtp
                  seed: my-seed
              - name: Trojan XHTTP
                type: trojan
                server: tr.example
                port: 443
                password: pass
                tls: false
                network: xhttp
                xhttp-opts:
                  path: /xh
                  mode: packet-up
                  extra:
                    xPaddingBytes: 100-200
              - name: HY2 PortsOnly
                type: hysteria2
                server: hy2.example
                ports: 443,8443-8445
                password: pass
                up: 100 Mbps
                down: 1 Gbps
              - name: TUIC Ext
                type: tuic
                server: tuic.example
                port: 443
                uuid: ac7f559b-d6d0-4bdc-96b1-5e0bd260779f
                password: pass
                udp-relay-mode: quic
                reduce-rtt: true
                disable-sni: true
              - name: WG Peers
                type: wireguard
                ip: 10.0.0.2/32
                private-key: __KEY__
                peers:
                  - server: wg.example
                    port: 51820
                    public-key: __KEY__
                    allowed-ips: [10.0.0.0/8]
                    reserved: AQID
              - name: Naive Node
                type: naive
                server: naive.example
                port: 443
                username: u
                password: p
                quic: true
                quic-congestion-control: bbr
                insecure-concurrency: 2
                udp-over-tcp: true
              - name: MASQUE Node
                type: masque
                server: masque.example
                port: 443
                path: /.well-known/masque/ip/{target}/{ipproto}/
                headers:
                  X-Test: val
              - name: SS QUIC
                type: ss
                server: ss.example
                port: 443
                cipher: aes-128-gcm
                password: pass
                plugin: v2ray-plugin
                plugin-opts:
                  mode: quic
            """;

        var servers = ShareLink.ParseText(yaml.Replace("__KEY__", WgKey), out var skipped);
        Assert.AreEqual(0, skipped);
        Assert.AreEqual(8, servers.Count);

        Assert.AreEqual("kcp", servers[0].Network);
        Assert.AreEqual("srtp", servers[0].HeaderType);
        Assert.AreEqual("my-seed", servers[0].Path);

        Assert.AreEqual("none", servers[1].StreamSecurity);
        Assert.AreEqual("xhttp", servers[1].Network);
        Assert.IsTrue(servers[1].Extra.Contains("xPaddingBytes"));

        Assert.AreEqual(443, servers[2].Port);
        Assert.AreEqual(100, servers[2].ProtoExtra.UpMbps);
        Assert.AreEqual(1000, servers[2].ProtoExtra.DownMbps);

        Assert.AreEqual("quic", servers[3].ProtoExtra.TuicUdpRelayMode);
        Assert.AreEqual(true, servers[3].ProtoExtra.TuicReduceRtt);
        Assert.AreEqual(true, servers[3].ProtoExtra.TuicDisableSni);

        Assert.AreEqual("wg.example", servers[4].Address);
        Assert.AreEqual(51820, servers[4].Port);
        Assert.AreEqual("1,2,3", servers[4].ProtoExtra.WgReserved);
        Assert.AreEqual("10.0.0.0/8", servers[4].ProtoExtra.WgAllowedIPs);

        Assert.AreEqual(true, servers[5].ProtoExtra.NaiveQuic);
        Assert.AreEqual("bbr", servers[5].ProtoExtra.CongestionControl);
        Assert.AreEqual(2, servers[5].ProtoExtra.InsecureConcurrency);
        Assert.AreEqual(true, servers[5].ProtoExtra.Uot);

        Assert.AreEqual("/.well-known/masque/ip/{target}/{ipproto}/", servers[6].ProtoExtra.MasquePath);
        Assert.AreEqual("X-Test: val", servers[6].ProtoExtra.MasqueHeaders);

        Assert.AreEqual("quic", servers[7].Network);
    }

    [TestMethod]
    public void WireGuardRejectsShortAddressesAndMissingExplicitPeerRoutes()
    {
        var link = $"wg://{WgKey}@wg.example:51820?peer_public_key={WgKey}&address=";
        foreach (var address in new[] { "127.1", "10.2.1/32", "010.0.0.1/24", "10.0.0.1/032", "fe80::1%251/64" })
            Assert.IsEmpty(ShareLink.ParseText(link + address));
        Assert.HasCount(1, ShareLink.ParseText(link + "10.0.0.1/24,2001:db8::1/64"));

        var yaml = $$"""
            proxies:
              - name: WG
                type: wireguard
                ip: 10.0.0.2/32
                private-key: {{WgKey}}
                peers:
                  - server: wg.example
                    port: 51820
                    public-key: {{WgKey}}
            """;
        Assert.IsEmpty(ShareLink.ParseText(yaml, out var skipped));
        Assert.AreEqual(1, skipped);
        var node = ShareLink.ParseText(yaml.Replace("peers:", "allowed-ips: [10.0.0.0/8]\n    peers:")).Single();
        Assert.AreEqual("10.0.0.0/8", node.ProtoExtra.WgAllowedIPs);
    }

    [TestMethod]
    public void ShadowsocksPluginAliasesAndMuxConcurrencySurviveSharing()
    {
        const string prefix = "ss://aes-128-gcm:test@node.example:443/?plugin=";
        static Server RoundTrip(string plugin, string options)
        {
            var node = ShareLink.ParseText(prefix + plugin + "&plugin-opts=" + Uri.EscapeDataString(options)).Single();
            return ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
        }

        var obfs = RoundTrip("obfs-local", "mode=tls;host=cdn.example");
        Assert.AreEqual("obfs=tls;obfs-host=cdn.example", obfs.ProtoExtra.SsPluginOptions);
        var proxy = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(obfs, obfs.Address));
        Assert.AreEqual("tls", proxy.GetProperty("plugin-opts").GetProperty("mode").GetString());
        Assert.AreEqual("cdn.example", proxy.GetProperty("plugin-opts").GetProperty("host").GetString());
        foreach (var mux in new[] { "0", "8" })
        {
            var ws = RoundTrip("v2ray-plugin", $"mode=websocket;mux={mux};tls");
            StringAssert.Contains(ws.ProtoExtra.SsPluginOptions, $"mux={mux}");
            var output = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(ws, ws.Address));
            Assert.AreEqual(mux != "0", output.GetProperty("plugin-opts").GetProperty("mux").GetBoolean());
        }
        foreach (var opts in new[] { "obfs=bogus", "mode=tls;obfs=http", "host=a;obfs-host=b", "obfs=http;unsupported=1" })
            Assert.IsEmpty(ShareLink.ParseText(prefix + "obfs-local&plugin-opts=" + Uri.EscapeDataString(opts)));
        Assert.IsEmpty(ShareLink.ParseText(prefix + "v2ray-plugin&plugin-opts=mux%3D-1"));
    }

    [TestMethod]
    public void ShadowTlsPluginSettingsOverrideDefaultsAndRejectConflicts()
    {
        const string link = "ss://aes-128-gcm:test@node.example:443/?plugin=shadow-tls&plugin-opts=";
        const string options = @"version=3;host=cdn.example;password=demo\;pass;skip-cert-verify=false;alpn=h2,http/1.1;client-fingerprint=chrome";
        var uri = link + Uri.EscapeDataString(options);
        var previous = Netch.Global.Settings;
        try
        {
            Netch.Global.Settings = new Setting();
            Netch.Global.Settings.V2RayConfig.CoreBasicItem.DefAllowInsecure = true;
            var node = ShareLink.ParseText(uri + "&allowInsecure=0").Single();
            var restored = ShareLink.ParseText(ShareLink.GetShareLink(ShareLink.ParseText(uri).Single())).Single();
            foreach (var server in new[] { node, restored })
            {
                Assert.AreEqual(false, server.AllowInsecure);
                Assert.AreEqual("demo;pass", server.ProtoExtra.ShadowTlsPassword);
                Assert.AreEqual("cdn.example", server.Sni);
                Assert.AreEqual("h2,http/1.1", server.Alpn);
                var proxy = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(server, server.Address));
                Assert.AreEqual("chrome", proxy.GetProperty("client-fingerprint").GetString());
                Assert.IsFalse(proxy.GetProperty("plugin-opts").TryGetProperty("skip-cert-verify", out _));
            }
            foreach (var conflict in new[] { "&insecure=1", "&sni=other.example", "&alpn=h3", "&fp=firefox",
                         "%3Bsni%3Dother.example", "%3Binsecure%3Dtrue", "%3Bunsupported%3Dx" })
                Assert.IsEmpty(ShareLink.ParseText(uri + conflict));
            Assert.IsEmpty(ShareLink.ParseText(uri.Replace("false", "bad")));
        }
        finally
        {
            Netch.Global.Settings = previous;
        }
    }

    [TestMethod]
    public void AllThirteenProtocolsRoundTripThroughShareLinks()
    {
        var ss16Key = Convert.ToBase64String(Enumerable.Range(1, 16).Select(n => (byte)n).ToArray());

        var vlessReality = new VLESSServer
        {
            Remarks = "VL Reality", Address = "vless.example", Port = 8443, Password = Uuid,
            Network = "xhttp", HeaderType = "packet-up", RequestHost = "xh.example", Path = "/xhttp",
            Extra = """{"xPaddingBytes":"100-200"}""",
            StreamSecurity = "reality", Sni = "sni.example", Fingerprint = "chrome",
            PublicKey = "6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", ShortId = "abcd1234", SpiderX = "/sp", Mldsa65Verify = "mlkey",
            ProtoExtra = { Flow = "xtls-rprx-vision-udp443", VlessEncryption = "mlkem768x25519plus.native.0rtt.6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" }
        };
        var vlRt = (VLESSServer)ShareLink.ParseText(ShareLink.GetShareLink(vlessReality)).Single();
        Assert.AreEqual("VL Reality", vlRt.Remarks);
        Assert.AreEqual(8443, vlRt.Port);
        Assert.AreEqual("xtls-rprx-vision-udp443", vlRt.ProtoExtra.Flow);
        Assert.AreEqual(vlessReality.ProtoExtra.VlessEncryption, vlRt.ProtoExtra.VlessEncryption);
        Assert.AreEqual("xhttp", vlRt.Network);
        Assert.AreEqual("packet-up", vlRt.HeaderType);
        Assert.AreEqual("xh.example", vlRt.RequestHost);
        Assert.AreEqual("/xhttp", vlRt.Path);
        Assert.IsTrue(System.Text.Json.Nodes.JsonNode.DeepEquals(
            System.Text.Json.Nodes.JsonNode.Parse("""{"xPaddingBytes":"100-200"}"""),
            System.Text.Json.Nodes.JsonNode.Parse(vlRt.Extra)));
        Assert.AreEqual("reality", vlRt.StreamSecurity);
        Assert.AreEqual("sni.example", vlRt.Sni);
        Assert.AreEqual("chrome", vlRt.Fingerprint);
        Assert.AreEqual(vlessReality.PublicKey, vlRt.PublicKey);
        Assert.AreEqual("abcd1234", vlRt.ShortId);
        Assert.AreEqual("/sp", vlRt.SpiderX);
        Assert.AreEqual("mlkey", vlRt.Mldsa65Verify);

        var vlessGrpc = new VLESSServer
        {
            Remarks = "VL gRPC", Address = "grpc.example", Port = 443, Password = Uuid,
            Network = "grpc", HeaderType = "multi", RequestHost = "auth.example", Path = "my-svc",
            StreamSecurity = "tls", Sni = "sni.example", Alpn = "h2", Fingerprint = "firefox",
            AllowInsecure = true, EchConfigList = "AQIDBA==", EchForceQuery = "full"
        };
        var grpcIssues = new NodeImportIssues();
        var grpcCandidates = ShareLink.ParseCandidates(ShareLink.GetShareLink(vlessGrpc), grpcIssues);
        var grpcRt = (VLESSServer)grpcCandidates.Single();
        Assert.AreEqual("grpc", grpcRt.Network);
        Assert.AreEqual("multi", grpcRt.HeaderType);
        Assert.AreEqual("auth.example", grpcRt.RequestHost);
        Assert.AreEqual("my-svc", grpcRt.Path);
        Assert.AreEqual("h2", grpcRt.Alpn);
        Assert.AreEqual(true, grpcRt.AllowInsecure);
        Assert.AreEqual("AQIDBA==", grpcRt.EchConfigList);
        Assert.AreEqual("full", grpcRt.EchForceQuery);
        grpcIssues.FilterByCore(grpcCandidates);
        Assert.IsEmpty(grpcCandidates);
        Assert.AreEqual(1, grpcIssues.Skipped);

        var vmess = new VMessServer
        {
            Remarks = "VM KCP", Address = "vm.example", Port = 443, Password = Uuid,
            Network = "kcp", HeaderType = "dns", RequestHost = "dns.example", Path = "seed-val",
            StreamSecurity = "tls", Sni = "sni.example", Alpn = "h2,http/1.1", Fingerprint = "safari",
            AllowInsecure = false, EchConfigList = "AQIDBA==", EchForceQuery = "half", CertSha = CertSha256,
            ProtoExtra = { AlterId = 1, VmessSecurity = "aes-128-gcm" }
        };
        var vmIssues = new NodeImportIssues();
        var vmCandidates = ShareLink.ParseCandidates(ShareLink.GetShareLink(vmess), vmIssues);
        var vmRt = (VMessServer)vmCandidates.Single();
        Assert.AreEqual(1, vmRt.ProtoExtra.AlterId);
        Assert.AreEqual("aes-128-gcm", vmRt.ProtoExtra.VmessSecurity);
        Assert.AreEqual("kcp", vmRt.Network);
        Assert.AreEqual("dns", vmRt.HeaderType);
        Assert.AreEqual("dns.example", vmRt.RequestHost);
        Assert.AreEqual("seed-val", vmRt.Path);
        Assert.AreEqual(false, vmRt.AllowInsecure);
        Assert.AreEqual("AQIDBA==", vmRt.EchConfigList);
        Assert.AreEqual("half", vmRt.EchForceQuery);
        Assert.AreEqual(CertSha256, vmRt.CertSha);
        vmIssues.FilterByCore(vmCandidates);
        Assert.IsEmpty(vmCandidates);
        Assert.AreEqual(1, vmIssues.Skipped);

        var trojan = new TrojanServer
        {
            Remarks = "TR WS", Address = "tr.example", Port = 443, Password = "p@ss:1#2",
            Network = "ws", RequestHost = "ws.example", Path = "/ws?ed=2048",
            StreamSecurity = "tls", Sni = "tr-sni.example", Alpn = "http/1.1", Fingerprint = "edge",
            AllowInsecure = true
        };
        var trRt = (TrojanServer)ShareLink.ParseText(ShareLink.GetShareLink(trojan)).Single();
        Assert.AreEqual("p@ss:1#2", trRt.Password);
        Assert.AreEqual("ws", trRt.Network);
        Assert.AreEqual("ws.example", trRt.RequestHost);
        Assert.AreEqual("/ws?ed=2048", trRt.Path);
        Assert.AreEqual("tr-sni.example", trRt.Sni);
        Assert.AreEqual("http/1.1", trRt.Alpn);
        Assert.AreEqual("edge", trRt.Fingerprint);
        Assert.AreEqual(true, trRt.AllowInsecure);

        var ss2022 = new ShadowsocksServer
        {
            Remarks = "SS 2022", Address = "ss.example", Port = 8443, Password = $"{ss16Key}:{ss16Key}",
            AllowInsecure = true,
            ProtoExtra =
            {
                SsMethod = "2022-blake3-aes-128-gcm",
                SsPlugin = "v2ray-plugin",
                SsPluginOptions = @"mode=websocket;path=/a\=b;tls",
                Uot = true
            }
        };
        var ssRt = (ShadowsocksServer)ShareLink.ParseText(ShareLink.GetShareLink(ss2022)).Single();
        Assert.AreEqual("2022-blake3-aes-128-gcm", ssRt.ProtoExtra.SsMethod);
        Assert.AreEqual($"{ss16Key}:{ss16Key}", ssRt.Password);
        Assert.AreEqual("v2ray-plugin", ssRt.ProtoExtra.SsPlugin);
        Assert.AreEqual("/a=b", ssRt.Path);
        Assert.AreEqual("tls", ssRt.StreamSecurity);
        Assert.AreEqual(true, ssRt.AllowInsecure);
        Assert.AreEqual(true, ssRt.ProtoExtra.Uot);

        ss2022.AllowInsecure = false;
        Assert.AreEqual(false, ShareLink.ParseText(ShareLink.GetShareLink(ss2022)).Single().AllowInsecure);

        var ssObfs = new ShadowsocksServer
        {
            Remarks = "SS Obfs", Address = "obfs.example", Port = 443, Password = "pw",
            ProtoExtra = { SsMethod = "aes-128-gcm", SsPlugin = "obfs-local", SsPluginOptions = "obfs=tls;obfs-host=cdn.example" }
        };
        var ssObfsRt = (ShadowsocksServer)ShareLink.ParseText(ShareLink.GetShareLink(ssObfs)).Single();
        Assert.AreEqual("obfs-local", ssObfsRt.ProtoExtra.SsPlugin);
        Assert.AreEqual("obfs=tls;obfs-host=cdn.example", ssObfsRt.ProtoExtra.SsPluginOptions);

        var ssr = new ShadowsocksRServer
        {
            Remarks = "SSR", Group = "Grp", Address = "ssr.example", Port = 443, Password = "pw",
            EncryptMethod = "aes-256-cfb", Protocol = "auth_chain_a", ProtocolParam = "10:p",
            OBFS = "http_simple", OBFSParam = "obfs.example"
        };
        var ssrRt = (ShadowsocksRServer)ShareLink.ParseText(ShareLink.GetShareLink(ssr)).Single();
        Assert.AreEqual("Grp", ssrRt.Group);
        Assert.AreEqual("auth_chain_a", ssrRt.Protocol);
        Assert.AreEqual("10:p", ssrRt.ProtocolParam);
        Assert.AreEqual("http_simple", ssrRt.OBFS);
        Assert.AreEqual("obfs.example", ssrRt.OBFSParam);

        var socksAuth = new SocksServer("socks.example", 1080, "user", "p@ss:1") { Remarks = "SAuth", ProtoExtra = { Uot = true } };
        var socksAuthRt = (SocksServer)ShareLink.ParseText(ShareLink.GetShareLink(socksAuth)).Single();
        Assert.AreEqual("user", socksAuthRt.Username);
        Assert.AreEqual("p@ss:1", socksAuthRt.Password);
        Assert.AreEqual(true, socksAuthRt.ProtoExtra.Uot);

        var socksNoAuth = new SocksServer("socks-noauth.example", 1080) { Remarks = "NoAuth" };
        var socksNoAuthLink = ShareLink.GetShareLink(socksNoAuth);
        Assert.IsFalse(socksNoAuthLink.Contains('@'));
        Assert.IsFalse(socksNoAuthLink.Contains("?"));
        var socksNoAuthRt = (SocksServer)ShareLink.ParseText(socksNoAuthLink).Single();
        Assert.AreEqual("socks-noauth.example", socksNoAuthRt.Address);
        Assert.AreEqual("", socksNoAuthRt.Username ?? "");

        var http = new HttpServer("http.example", 8443, "u", "p")
        {
            Remarks = "HTTPS", StreamSecurity = "tls", Sni = "h.example", Alpn = "h2",
            Fingerprint = "chrome", AllowInsecure = true, ProtoExtra = { HttpHeaders = "X-Key: val" }
        };
        var httpLink = ShareLink.GetShareLink(http);
        StringAssert.StartsWith(httpLink, "Netch://");
        var httpRt = (HttpServer)ShareLink.ParseText(httpLink).Single();
        Assert.AreEqual("tls", httpRt.StreamSecurity);
        Assert.AreEqual("h2", httpRt.Alpn);
        Assert.AreEqual("chrome", httpRt.Fingerprint);
        Assert.AreEqual(true, httpRt.AllowInsecure);
        Assert.AreEqual("X-Key: val", httpRt.ProtoExtra.HttpHeaders);

        var hy2 = new Hysteria2Server
        {
            Remarks = "HY2", Address = "hy2.example", Port = 443, Password = "pw",
            StreamSecurity = "tls", Sni = "hy2-sni.example", Alpn = "h3", Fingerprint = "chrome",
            AllowInsecure = true, CertSha = CertSha256,
            ProtoExtra =
            {
                Obfs = "gecko", SalamanderPass = "gpw", GeckoMinPacketSize = "128", GeckoMaxPacketSize = "512",
                Ports = "443,5000-6000", HopInterval = "15", UpMbps = 50, DownMbps = 200
            }
        };
        var hy2Rt = (Hysteria2Server)ShareLink.ParseText(ShareLink.GetShareLink(hy2)).Single();
        Assert.AreEqual("gecko", hy2Rt.ProtoExtra.Obfs);
        Assert.AreEqual("gpw", hy2Rt.ProtoExtra.SalamanderPass);
        Assert.AreEqual("128", hy2Rt.ProtoExtra.GeckoMinPacketSize);
        Assert.AreEqual("512", hy2Rt.ProtoExtra.GeckoMaxPacketSize);
        Assert.AreEqual("443,5000-6000", hy2Rt.ProtoExtra.Ports);
        Assert.AreEqual("15", hy2Rt.ProtoExtra.HopInterval);
        Assert.AreEqual(50, hy2Rt.ProtoExtra.UpMbps);
        Assert.AreEqual(200, hy2Rt.ProtoExtra.DownMbps);
        Assert.AreEqual(CertSha256, hy2Rt.CertSha);
        Assert.AreEqual(true, hy2Rt.AllowInsecure);

        var tuic = new TUICServer
        {
            Remarks = "TUIC", Address = "tuic.example", Port = 443, Username = Uuid, Password = "pw",
            Sni = "tuic-sni.example", Alpn = "h3", Fingerprint = "firefox", AllowInsecure = true,
            ProtoExtra = { CongestionControl = "bbr", TuicUdpRelayMode = "quic", TuicReduceRtt = true, TuicDisableSni = true }
        };
        var tuicRt = (TUICServer)ShareLink.ParseText(ShareLink.GetShareLink(tuic)).Single();
        Assert.AreEqual(Uuid, tuicRt.Username);
        Assert.AreEqual("bbr", tuicRt.ProtoExtra.CongestionControl);
        Assert.AreEqual("quic", tuicRt.ProtoExtra.TuicUdpRelayMode);
        Assert.AreEqual(true, tuicRt.ProtoExtra.TuicReduceRtt);
        Assert.AreEqual(true, tuicRt.ProtoExtra.TuicDisableSni);
        Assert.AreEqual("firefox", tuicRt.Fingerprint);
        Assert.AreEqual(true, tuicRt.AllowInsecure);
        Assert.AreEqual(false, ShareLink.ParseText($"tuic://{Uuid}:pw@tuic.example:443?insecure=0").Single().AllowInsecure);

        var anyTls = new AnyTLSServer
        {
            Remarks = "AnyTLS", Address = "any.example", Port = 443, Password = "p:1",
            Sni = "any-sni.example", Alpn = "h2", Fingerprint = "safari", AllowInsecure = true,
            ProtoExtra = { AnyTlsIdleSessionCheckIntervalSeconds = 30, AnyTlsIdleSessionTimeoutSeconds = 45, AnyTlsMinIdleSession = 2 }
        };
        var anyRt = (AnyTLSServer)ShareLink.ParseText(ShareLink.GetShareLink(anyTls)).Single();
        Assert.AreEqual("p:1", anyRt.Password);
        Assert.AreEqual("h2", anyRt.Alpn);
        Assert.AreEqual("safari", anyRt.Fingerprint);
        Assert.AreEqual(true, anyRt.AllowInsecure);
        Assert.AreEqual(30, anyRt.ProtoExtra.AnyTlsIdleSessionCheckIntervalSeconds);
        Assert.AreEqual(45, anyRt.ProtoExtra.AnyTlsIdleSessionTimeoutSeconds);
        Assert.AreEqual(2, anyRt.ProtoExtra.AnyTlsMinIdleSession);

        var wg = new WireGuardServer
        {
            Remarks = "WG", Address = "wg.example", Port = 51820, Password = WgKey,
            ProtoExtra =
            {
                WgPublicKey = WgKey, WgPresharedKey = WgKey,
                WgInterfaceAddress = "10.0.0.2/32,fd00::2/128", WgReserved = "1,2,3", WgMtu = 1408
            }
        };
        var wgRt = (WireGuardServer)ShareLink.ParseText(ShareLink.GetShareLink(wg)).Single();
        Assert.AreEqual(WgKey, wgRt.Password);
        Assert.AreEqual(WgKey, wgRt.ProtoExtra.WgPublicKey);
        Assert.AreEqual(WgKey, wgRt.ProtoExtra.WgPresharedKey);
        Assert.AreEqual("10.0.0.2/32,fd00::2/128", wgRt.ProtoExtra.WgInterfaceAddress);
        Assert.AreEqual("1,2,3", wgRt.ProtoExtra.WgReserved);
        Assert.AreEqual(1408, wgRt.ProtoExtra.WgMtu);

        var naive = new NaiveServer
        {
            Remarks = "Naive", Address = "naive.example", Port = 443, Username = "u", Password = "p:1@2",
            Sni = "naive-sni.example",
            ProtoExtra = { NaiveQuic = true, InsecureConcurrency = 3, CongestionControl = "bbr2", Uot = true }
        };
        var naiveLink = ShareLink.GetShareLink(naive);
        Assert.IsFalse(naiveLink.Contains("%253A"));
        var naiveRt = (NaiveServer)ShareLink.ParseText(naiveLink).Single();
        Assert.AreEqual("p:1@2", naiveRt.Password);
        Assert.AreEqual(true, naiveRt.ProtoExtra.NaiveQuic);
        Assert.AreEqual(3, naiveRt.ProtoExtra.InsecureConcurrency);
        Assert.AreEqual("bbr2", naiveRt.ProtoExtra.CongestionControl);
        Assert.AreEqual(true, naiveRt.ProtoExtra.Uot);

        foreach (var hasAuth in new[] { false, true })
        {
            var masque = new MASQUEServer
            {
                Remarks = "MASQUE", Address = "masque.example", Port = 443,
                Username = hasAuth ? "mu" : "", Password = hasAuth ? "mp:1" : "",
                Sni = "m-sni.example", Alpn = "h3", Fingerprint = "chrome", AllowInsecure = true,
                ProtoExtra = { MasquePath = "/.well-known/masque/ip/{target}/{ipproto}/", MasqueHeaders = "X-A: 1" }
            };
            var masqueRt = (MASQUEServer)ShareLink.ParseText(ShareLink.GetShareLink(masque)).Single();
            Assert.AreEqual(hasAuth ? "mu" : null, masqueRt.Username);
            Assert.AreEqual(hasAuth ? "mp:1" : "", masqueRt.Password);
            Assert.AreEqual("/.well-known/masque/ip/{target}/{ipproto}/", masqueRt.ProtoExtra.MasquePath);
            Assert.AreEqual("X-A: 1", masqueRt.ProtoExtra.MasqueHeaders);
            Assert.AreEqual(true, masqueRt.AllowInsecure);
        }
    }

    [TestMethod]
    public void MalformedUrisAndInvalidNodesAreRejected()
    {
        var invalidLines = string.Join('\n', new[]
        {
            $"vless://{Uuid}@h.example?security=tls#NoPort",
            $"vmess://auto:{Uuid}@h.example?type=tcp#NoPort",
            "ss://YWVzLTEyOC1nY206cHc@h.example#NoPort",
            "socks5://h.example#NoPort",
            $"wireguard://{Uri.EscapeDataString(WgKey)}@h.example?publickey={WgKey}&address=10.0.0.2/32#NoPort",
            $"vless://{Uuid}@h.example:0#ZeroPort",
            $"vless://{Uuid}@h.example:65536#HighPort",
            "socks5://onlyuser@socks.example:1080#PartialAuth",
            "tg://socks?server=tg.example&port=1080&user=onlyuser#TgPartial",
            "ss://dW5rbm93bjpwdw@ss.example:443#BadCipher",
            $"ss://2022-blake3-aes-128-gcm:{Uri.EscapeDataString(WgKey)}@ss.example:443#Bad2022KeyLen",
            $"wireguard://badkey@wg.example:51820?publickey={WgKey}&address=10.0.0.2/32#BadWgKey",
            $"wireguard://{Uri.EscapeDataString(WgKey)}@wg.example:51820?publickey={WgKey}#MissingWgAddr",
            $"wireguard://{Uri.EscapeDataString(WgKey)}@wg.example:51820?publickey={WgKey}&address=10.0.0.2/32&reserved=1,2,300#BadWgReserved",
            "tuic://not-a-uuid:pw@tuic.example:443#BadTuicUuid",
            $"tuic://{Guid.Empty}:pw@tuic.example:443#EmptyTuicUuid",
            "anytls://@anytls.example:443#NoPass",
            "naive+https://@naive.example:443#NoPass",
            "socks5://onlyuser:@socks.example:1080#EmptyPass",
            "vmess://!!!",
            "ssd://" + ShareLink.ToBase64String("""{"servers":[]}""")
        });

        var parsed = ShareLink.ParseText(invalidLines, out var skipped);
        Assert.AreEqual(0, parsed.Count);
        Assert.AreEqual(21, skipped);

        var percentFallback = (SocksServer)ShareLink.ParseText("socks5://u:p%ZZ@h.example:1080?x=%2#bad%GG", out var pctSkipped).Single();
        Assert.AreEqual(0, pctSkipped);
        Assert.AreEqual("p%ZZ", percentFallback.Password);

        var encodedSsKey = Convert.ToBase64String(Enumerable.Range(1, 16).Select(n => (byte)n).ToArray());
        var encodedUriText = string.Join('\n',
        [
            $"ss://2022-blake3-aes-128-gcm%3A{Uri.EscapeDataString(encodedSsKey)}@ss.example:443#SsEncodedColon",
            "socks5://user%3Apass%2550@socks.example:1080#SocksEncodedColon"
        ]);
        var encodedColonServers = ShareLink.ParseText(encodedUriText, out var encodedColonSkipped);
        Assert.AreEqual(0, encodedColonSkipped);
        Assert.AreEqual(2, encodedColonServers.Count);
        var encodedSs = encodedColonServers[0];
        Assert.AreEqual("2022-blake3-aes-128-gcm", encodedSs.ProtoExtra.SsMethod);
        Assert.AreEqual(encodedSsKey, encodedSs.Password);
        var encodedSocks = (SocksServer)encodedColonServers[1];
        Assert.AreEqual("user", encodedSocks.Username);
        Assert.AreEqual("pass%50", encodedSocks.Password);

        var defaults = ShareLink.ParseText(string.Join('\n', new[]
        {
            "http://h.example",
            "https://h.example",
            "trojan://pw@tr.example",
            "hy2://pw@hy.example",
            $"tuic://{Uuid}:pw@tuic.example:443",
            "anytls://pw@any.example",
            "naive+https://u:p@naive.example",
            "masque://masque.example"
        }), out var defaultsSkipped);
        Assert.AreEqual(0, defaultsSkipped);
        CollectionAssert.AreEqual(new[] { 80, 443, 443, 443, 443, 443, 443, 443 }, defaults.Select(s => s.Port).ToArray());

        Assert.AreEqual(Netch.Enums.EConfigType.VLESS.ToString(), ServerHelper.GetUtilByUriScheme("VLESS")!.TypeName);
        Assert.AreEqual(Netch.Enums.EConfigType.Hysteria2.ToString(), ServerHelper.GetUtilByUriScheme("HY2")!.TypeName);
        Assert.AreEqual(Netch.Enums.EConfigType.Naive.ToString(), ServerHelper.GetUtilByUriScheme("Naive+Quic")!.TypeName);
        Assert.AreEqual(Netch.Enums.EConfigType.WireGuard.ToString(), ServerHelper.GetUtilByUriScheme("WG")!.TypeName);
        Assert.AreEqual(Netch.Enums.EConfigType.HTTP.ToString(), ServerHelper.GetUtilByUriScheme("HTTPS")!.TypeName);
        Assert.AreEqual(Netch.Enums.EConfigType.AnyTLS.ToString(), ServerHelper.GetUtilByTypeName("Anytls").TypeName);
    }

    [TestMethod]
    [DoNotParallelize]
    public void UriLookupsAndImportsRespectChangesToThePublicProtocolRegistry()
    {
        var registry = ServerHelper.ServerUtilDictionary;
        var original = registry["HTTP"];
        const string links = "http://a.example\nhttps://b.example";
        try
        {
            var replacement = new HttpUtil();
            registry["HTTP"] = replacement;
            Assert.AreSame(replacement, ServerHelper.GetUtilByUriScheme("https"));
            Assert.HasCount(2, ShareLink.ParseCandidates(links, new NodeImportIssues()));

            registry.Remove("HTTP");
            Assert.IsNull(ServerHelper.GetUtilByUriScheme("HTTP"));
            Assert.IsEmpty(ShareLink.ParseCandidates(links, new NodeImportIssues()));
        }
        finally
        {
            registry["HTTP"] = original;
        }
        Assert.AreSame(original, ServerHelper.GetUtilByUriScheme("https"));
        Assert.HasCount(2, ShareLink.ParseCandidates(links, new NodeImportIssues()));
    }

    [TestMethod]
    public void AllRegisteredNamesAndUriAliasesResolveToTheirProtocol()
    {
        foreach (var util in ServerHelper.ServerUtilDictionary.Values)
        {
            Assert.AreSame(util, ServerHelper.GetUtilByTypeName(util.TypeName.ToLowerInvariant()));
            foreach (var scheme in util.UriScheme)
                Assert.AreSame(util, ServerHelper.GetUtilByUriScheme(scheme.ToUpperInvariant()), scheme);
        }

        Assert.IsNull(ServerHelper.GetUtilByUriScheme(""));
        Assert.IsNull(ServerHelper.GetUtilByUriScheme("unknown"));
        Assert.ThrowsExactly<NotSupportedException>(() => ServerHelper.GetUtilByTypeName("unknown"));
    }

    [TestMethod]
    public void ClashYamlHandlesAliasesAndRejectsIncompatibleOptions()
    {
        var yaml = $$"""
            proxies:
              - name: VLESS Aliases
                type: vless
                server: vless.example
                port: 443
                uuid: ac7f559b-d6d0-4bdc-96b1-5e0bd260779f
                tls: true
                sni: alias.example
                certificate: {{JsonSerializer.Serialize(CoreConfigAndValidation.SelfSignedPem.Value)}}
                ech-opts:
                  enable: true
                  config: AQIDBA==
                network: xhttp
                xhttp-opts:
                  path: /xh
                  mode: stream-up
                  extra: '{"xPaddingBytes":"10-20"}'
              - name: VLESS Reality SpiderX
                type: vless
                network: xhttp
                server: r.example
                port: 443
                uuid: ac7f559b-d6d0-4bdc-96b1-5e0bd260779f
                tls: true
                servername: sni.example
                reality-opts:
                  public-key: 6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
                  short-id: abcd
                  spider-x: /custom
              - name: Conflicting SNI
                type: trojan
                server: bad.example
                port: 443
                password: pw
                sni: one.example
                servername: two.example
              - name: Trojan H2 Plain
                type: trojan
                server: tr-h2.example
                port: 443
                password: pw
                tls: false
                network: h2
                h2-opts:
                  host: [h1.example, h2.example]
                  path: /h2
              - name: Trojan QUIC
                type: trojan
                server: tr-q.example
                port: 443
                password: pw
                network: quic
              - name: HY2 Units
                type: hysteria2
                server: hy.example
                port: 443
                password: pw
                up: 500 Kbps
                down: 50M
                hop-interval: 15
              - name: SS SimpleObfs
                type: ss
                server: ss1.example
                port: 443
                cipher: aes-128-gcm
                password: pw
                plugin: simple-obfs
                plugin-opts:
                  mode: http
                  host: cdn.example
              - name: SS V2Ray SkipVerify
                type: ss
                server: ss2.example
                port: 443
                cipher: aes-128-gcm
                password: pw
                plugin: v2ray-plugin
                plugin-opts:
                  mode: websocket
                  skip-cert-verify: true
              - name: Socks NoTls
                type: socks5
                server: socks-ok.example
                port: 1080
                tls: false
              - name: Socks TlsRejected
                type: socks5
                server: socks-bad.example
                port: 1080
                tls: true
              - name: WARP Masque Rejected
                type: masque
                server: warp.example
                port: 443
                private-key: warp-key
              - name: Hy2 Zero Hop Rejected
                type: hysteria2
                server: hy2zero.example
                port: 443
                password: secret
                ports: 20000-20010
                hop-interval: 0
            """;

        var servers = ShareLink.ParseText(yaml, out var skipped);
        Assert.AreEqual(4, skipped);
        Assert.AreEqual(8, servers.Count);

        var vlAlias = (VLESSServer)servers[0];
        Assert.AreEqual("alias.example", vlAlias.Sni);
        Assert.IsTrue(vlAlias.Cert.Contains("BEGIN CERTIFICATE"));
        Assert.AreEqual("AQIDBA==", vlAlias.EchConfigList);
        Assert.AreEqual("stream-up", vlAlias.HeaderType);
        Assert.AreEqual("{\"xPaddingBytes\":\"10-20\"}", vlAlias.Extra);

        var vlReality = (VLESSServer)servers[1];
        Assert.AreEqual("reality", vlReality.StreamSecurity);
        Assert.AreEqual("/custom", vlReality.SpiderX);

        var trH2 = (TrojanServer)servers[2];
        Assert.AreEqual("none", trH2.StreamSecurity);
        Assert.AreEqual("h2", trH2.Network);
        Assert.AreEqual("h1.example,h2.example", trH2.RequestHost);
        Assert.AreEqual("/h2", trH2.Path);

        Assert.AreEqual("quic", servers[3].Network);

        Assert.AreEqual(1, servers[4].ProtoExtra.UpMbps);
        Assert.AreEqual(50, servers[4].ProtoExtra.DownMbps);
        Assert.IsNull(servers[4].ProtoExtra.HopInterval);

        Assert.AreEqual("obfs-local", servers[5].ProtoExtra.SsPlugin);
        Assert.AreEqual("obfs=http;obfs-host=cdn.example", servers[5].ProtoExtra.SsPluginOptions);

        Assert.AreEqual(true, servers[6].AllowInsecure);

        Assert.AreEqual("socks-ok.example", servers[7].Address);
    }

    [TestMethod]
    public void ShadowTlsSshAndHysteria2IncrementalShareLinksAndClashImportWork()
    {
        // Hysteria2 incremental URI options (range hop-interval, hop-interval-max, bbr-profile)
        var hy2Uri = "hysteria2://pw@hy2.example:443/?sni=hy2.example&mport=10000-20000&hop-interval=15-30&bbr-profile=aggressive#hy2inc";
        var parsedHy2 = ShareLink.ParseText(hy2Uri, out var skippedHy2).Single();
        Assert.AreEqual(0, skippedHy2);
        var hy2 = (Hysteria2Server)parsedHy2;
        Assert.AreEqual("15", hy2.ProtoExtra.HopInterval);
        Assert.AreEqual("30", hy2.ProtoExtra.HopIntervalMax);
        Assert.AreEqual("aggressive", hy2.ProtoExtra.BbrProfile);
        var hy2Link = ShareLink.GetShareLink(hy2);
        var hy2RoundTrip = (Hysteria2Server)ShareLink.ParseText(hy2Link, out _).Single();
        Assert.AreEqual("15", hy2RoundTrip.ProtoExtra.HopInterval);
        Assert.AreEqual("30", hy2RoundTrip.ProtoExtra.HopIntervalMax);
        Assert.AreEqual("aggressive", hy2RoundTrip.ProtoExtra.BbrProfile);

        // ShadowTLS via SIP002 ss://...?plugin=shadow-tls;... and ss:// export round-trip
        var userInfo = ShareLink.URLSafeBase64Encode("aes-128-gcm:ss-pass");
        var stlsUri = $"ss://{userInfo}@stls.example:443/?plugin=shadow-tls%3Bversion%3D3%3Bhost%3Dcdn.example%3Bpassword%3Dstls-pass&uot=1#stls-v3";
        var parsedStls = ShareLink.ParseText(stlsUri, out var stlsSkipped);
        Assert.AreEqual(0, stlsSkipped);
        Assert.AreEqual(1, parsedStls.Count);
        var stls = (ShadowTLSServer)parsedStls[0];
        Assert.AreEqual("stls.example", stls.Address);
        Assert.AreEqual(443, stls.Port);
        Assert.AreEqual("aes-128-gcm", stls.ProtoExtra.SsMethod);
        Assert.AreEqual("ss-pass", stls.Password);
        Assert.AreEqual(3, stls.ProtoExtra.ShadowTlsVersion);
        Assert.AreEqual("stls-pass", stls.ProtoExtra.ShadowTlsPassword);
        Assert.AreEqual("cdn.example", stls.Sni);
        Assert.AreEqual(true, stls.ProtoExtra.Uot);

        var stlsShare = ShareLink.GetShareLink(stls);
        StringAssert.StartsWith(stlsShare, "ss://");
        var stlsRt = (ShadowTLSServer)ShareLink.ParseText(stlsShare, out _).Single();
        Assert.AreEqual(3, stlsRt.ProtoExtra.ShadowTlsVersion);
        Assert.AreEqual("stls-pass", stlsRt.ProtoExtra.ShadowTlsPassword);
        Assert.AreEqual("cdn.example", stlsRt.Sni);
        Assert.AreEqual(true, stlsRt.ProtoExtra.Uot);

        // ShadowTLS with extended TLS fields falls back to Netch://
        stls.Alpn = "h2";
        stls.Fingerprint = "chrome";
        var stlsNetch = ShareLink.GetShareLink(stls);
        StringAssert.StartsWith(stlsNetch, "Netch://");
        var stlsNetchRt = (ShadowTLSServer)ShareLink.ParseText(stlsNetch, out _).Single();
        Assert.AreEqual("h2", stlsNetchRt.Alpn);
        Assert.AreEqual("chrome", stlsNetchRt.Fingerprint);

        // SSH basic URI + extended Netch:// fallback
        var sshParsed = (SSHServer)ShareLink.ParseText("ssh://alice:secret@ssh.example:2222#ssh-node", out var sshSkipped).Single();
        Assert.AreEqual(0, sshSkipped);
        Assert.AreEqual("ssh.example", sshParsed.Address);
        Assert.AreEqual(2222, sshParsed.Port);
        Assert.AreEqual("alice", sshParsed.Username);
        Assert.AreEqual("secret", sshParsed.Password);
        var sshLink = ShareLink.GetShareLink(sshParsed);
        StringAssert.StartsWith(sshLink, "ssh://");

        sshParsed.ProtoExtra.SshClientVersion = "SSH-2.0-OpenSSH_9.6";
        var sshNetch = ShareLink.GetShareLink(sshParsed);
        StringAssert.StartsWith(sshNetch, "Netch://");
        var sshNetchRt = (SSHServer)ShareLink.ParseText(sshNetch, out _).Single();
        Assert.AreEqual("SSH-2.0-OpenSSH_9.6", sshNetchRt.ProtoExtra.SshClientVersion);
    }

    [TestMethod]
    public void ClashYamlParsesShadowTlsSshAndHysteria2IncrementalAndRejectsSshKeyPaths()
    {
        var yaml = """
            proxies:
              - name: stls-v2
                type: ss
                server: stls2.example
                port: 443
                cipher: 2022-blake3-aes-128-gcm
                password: AQIDBAUGBwgJCgsMDQ4PEA==
                udp-over-tcp: true
                client-fingerprint: chrome
                plugin: shadow-tls
                plugin-opts:
                  host: sni.example
                  password: stls-secret
                  version: 2
                  alpn:
                    - h2
              - name: ssh-inline-key
                type: ssh
                server: ssh1.example
                port: 22
                username: root
                private-key: |
                  -----BEGIN OPENSSH PRIVATE KEY-----
                  dGVzdA==
                  -----END OPENSSH PRIVATE KEY-----
                host-key:
                  - ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=
                host-key-algorithms:
                  - ssh-ed25519
              - name: ssh-path-rejected
                type: ssh
                server: ssh-bad.example
                port: 22
                username: root
                private-key: /home/user/.ssh/id_rsa
              - name: hy2-range
                type: hysteria2
                server: hy2r.example
                port: 443
                password: hy2pw
                ports: 20000-20100
                hop-interval: 15-30
                bbr-profile: conservative
            """;

        var servers = ShareLink.ParseText(yaml, out var skipped);
        Assert.AreEqual(1, skipped);
        Assert.AreEqual(3, servers.Count);

        var stls = (ShadowTLSServer)servers[0];
        Assert.AreEqual(2, stls.ProtoExtra.ShadowTlsVersion);
        Assert.AreEqual("stls-secret", stls.ProtoExtra.ShadowTlsPassword);
        Assert.AreEqual("sni.example", stls.Sni);
        Assert.AreEqual("h2", stls.Alpn);
        Assert.AreEqual("chrome", stls.Fingerprint);
        Assert.AreEqual(true, stls.ProtoExtra.Uot);

        var ssh = (SSHServer)servers[1];
        Assert.AreEqual("root", ssh.Username);
        StringAssert.Contains(ssh.ProtoExtra.SshPrivateKey, "-----BEGIN OPENSSH PRIVATE KEY-----");
        Assert.AreEqual("ssh-ed25519", ssh.ProtoExtra.SshHostKeyAlgorithms);

        var hy2 = (Hysteria2Server)servers[2];
        Assert.AreEqual("15", hy2.ProtoExtra.HopInterval);
        Assert.AreEqual("30", hy2.ProtoExtra.HopIntervalMax);
        Assert.AreEqual("conservative", hy2.ProtoExtra.BbrProfile);
    }

    [TestMethod]
    public void ShadowTlsRejectsInvalidShadowsocks2022PasswordInUriAndClashYaml()
    {
        var badCreds = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("2022-blake3-aes-128-gcm:not-base64"));
        var badUri = $"ss://{badCreds}@stls.example:443?plugin=shadow-tls%3Bhost%3Dcdn.example%3Bpassword%3Dsecret%3Bversion%3D3#bad-2022";
        var uriServers = ShareLink.ParseText(badUri, out var uriSkipped);
        Assert.AreEqual(0, uriServers.Count);
        Assert.AreEqual(1, uriSkipped);

        var badYaml = """
            proxies:
              - name: stls-bad-2022
                type: ss
                server: stls.example
                port: 443
                cipher: 2022-blake3-aes-256-gcm
                password: AQIDBAUGBwgJCgsMDQ4PEA==
                plugin: shadow-tls
                plugin-opts:
                  host: cdn.example
                  password: secret
                  version: 3
            """;
        var yamlServers = ShareLink.ParseText(badYaml, out var yamlSkipped);
        Assert.AreEqual(0, yamlServers.Count);
        Assert.AreEqual(1, yamlSkipped);
    }

    [TestMethod]
    public void TrustTunnelMieruShadowQuicAndAmneziaWgShareLinksRoundTrip()
    {
        // 1. TrustTunnel standard URI round-trip & Cert/ECH fallback to Netch://
        var ttUri = "trusttunnel://tt-u:tt-p%3A1@tt.example:8443?sni=edge.example&alpn=h2,http%2F1.1&fp=chrome&insecure=1&name-cert-verify=cert.example&health-check=0&quic=1&congestion-controller=bbr&bbr-profile=aggressive&max-connections=8&min-streams=2#TT-Node";
        var tt = (TrustTunnelServer)ShareLink.ParseText(ttUri, out var ttSkipped).Single();
        Assert.AreEqual(0, ttSkipped);
        Assert.AreEqual("tt.example", tt.Address);
        Assert.AreEqual(8443, tt.Port);
        Assert.AreEqual("tt-u", tt.Username);
        Assert.AreEqual("tt-p:1", tt.Password);
        Assert.AreEqual("edge.example", tt.Sni);
        Assert.AreEqual("h2,http/1.1", tt.Alpn);
        Assert.AreEqual("chrome", tt.Fingerprint);
        Assert.AreEqual(true, tt.AllowInsecure);
        Assert.AreEqual("cert.example", tt.ProtoExtra.TrustTunnelNameCertVerify);
        Assert.AreEqual(false, tt.ProtoExtra.TrustTunnelHealthCheck);
        Assert.AreEqual(true, tt.ProtoExtra.TrustTunnelQuic);
        Assert.AreEqual("bbr", tt.ProtoExtra.CongestionControl);
        Assert.AreEqual("aggressive", tt.ProtoExtra.BbrProfile);
        Assert.AreEqual(8, tt.ProtoExtra.TrustTunnelMaxConnections);
        Assert.AreEqual(2, tt.ProtoExtra.TrustTunnelMinStreams);

        var ttLink = ShareLink.GetShareLink(tt);
        StringAssert.StartsWith(ttLink, "trusttunnel://");
        var ttRt = (TrustTunnelServer)ShareLink.ParseText(ttLink, out _).Single();
        Assert.AreEqual(tt.ProtoExtra.BbrProfile, ttRt.ProtoExtra.BbrProfile);
        Assert.AreEqual(tt.ProtoExtra.TrustTunnelHealthCheck, ttRt.ProtoExtra.TrustTunnelHealthCheck);
        Assert.AreEqual(tt.ProtoExtra.TrustTunnelMaxConnections, ttRt.ProtoExtra.TrustTunnelMaxConnections);

        tt.EchConfigList = "AQIDBA==";
        var ttNetchLink = ShareLink.GetShareLink(tt);
        StringAssert.StartsWith(ttNetchLink, "Netch://");
        var ttNetchRt = (TrustTunnelServer)ShareLink.ParseText(ttNetchLink, out _).Single();
        Assert.AreEqual("AQIDBA==", ttNetchRt.EchConfigList);

        // 2. TrustTunnel official RFC 9000 varint TLV deep link (tt://?<base64url>)
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var certReq = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=tt.local", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var x509 = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var derCert = x509.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert);

        static void WriteTlv(System.Collections.Generic.List<byte> buf, ulong tag, ReadOnlySpan<byte> val)
        {
            static void WriteVarint(System.Collections.Generic.List<byte> target, ulong number)
            {
                if (number <= 63)
                {
                    target.Add((byte)number);
                }
                else if (number <= 16383)
                {
                    target.Add((byte)(0x40 | ((number >> 8) & 0x3F)));
                    target.Add((byte)(number & 0xFF));
                }
                else
                {
                    target.Add((byte)(0x80 | ((number >> 24) & 0x3F)));
                    target.Add((byte)((number >> 16) & 0xFF));
                    target.Add((byte)((number >> 8) & 0xFF));
                    target.Add((byte)(number & 0xFF));
                }
            }
            WriteVarint(buf, tag);
            WriteVarint(buf, (ulong)val.Length);
            buf.AddRange(val.ToArray());
        }

        var tlvBytes = new System.Collections.Generic.List<byte>();
        WriteTlv(tlvBytes, 0x00, [0x02]);
        WriteTlv(tlvBytes, 0x01, System.Text.Encoding.UTF8.GetBytes("tt-host.example"));
        WriteTlv(tlvBytes, 0x02, System.Text.Encoding.UTF8.GetBytes("203.0.113.10:8443"));
        WriteTlv(tlvBytes, 0x03, System.Text.Encoding.UTF8.GetBytes("custom.sni.example"));
        WriteTlv(tlvBytes, 0x05, System.Text.Encoding.UTF8.GetBytes("tlv-user"));
        WriteTlv(tlvBytes, 0x06, System.Text.Encoding.UTF8.GetBytes("tlv-pass"));
        WriteTlv(tlvBytes, 0x08, derCert);
        WriteTlv(tlvBytes, 0x09, [0x02]);
        WriteTlv(tlvBytes, 0x0C, System.Text.Encoding.UTF8.GetBytes("TT TLV"));
        WriteTlv(tlvBytes, 0x7F, System.Text.Encoding.UTF8.GetBytes("unknown-forward-compat"));

        var rawDeepLinkPayload = Convert.ToBase64String([.. tlvBytes]).Replace("+", "-").Replace("/", "_").TrimEnd('=');
        var ttTlv = (TrustTunnelServer)ShareLink.ParseText($"tt://?{rawDeepLinkPayload}", out var tlvSkipped).Single();
        Assert.AreEqual(0, tlvSkipped);
        Assert.AreEqual("203.0.113.10", ttTlv.Address);
        Assert.AreEqual(8443, ttTlv.Port);
        Assert.AreEqual("custom.sni.example", ttTlv.Sni);
        Assert.AreEqual("tlv-user", ttTlv.Username);
        Assert.AreEqual("tlv-pass", ttTlv.Password);
        Assert.AreEqual(true, ttTlv.ProtoExtra.TrustTunnelQuic);
        Assert.AreEqual("TT TLV", ttTlv.Remarks);
        Assert.IsTrue(ServerValidator.IsValidPemChain(ttTlv.Cert));

        // Subscription-only TLV (0x0E) without static endpoint skips cleanly
        var subOnlyBytes = new System.Collections.Generic.List<byte>();
        WriteTlv(subOnlyBytes, 0x00, [0x02]);
        WriteTlv(subOnlyBytes, 0x0E, System.Text.Encoding.UTF8.GetBytes("https://sub.example/tt"));
        var subOnlyPayload = Convert.ToBase64String([.. subOnlyBytes]).Replace("+", "-").Replace("/", "_").TrimEnd('=');
        Assert.AreEqual(0, ShareLink.ParseText($"tt://?{subOnlyPayload}", out var subSkipped).Count);
        Assert.AreEqual(1, subSkipped);

        // 3. Mieru single port & port-range + profile fallback + Base64 traffic-pattern
        var patternB64 = Convert.ToBase64String([8, 128, 62]); // TrafficPattern.seed = 7936
        var mieruUri = $"mierus://m-user:m-pass@mieru.example?port=2010-2020&protocol=udp&profile=Mieru%20Node&multiplexing=MULTIPLEXING_HIGH&handshake-mode=HANDSHAKE_NO_WAIT&traffic-pattern={Uri.EscapeDataString(patternB64)}";
        var mieru = (MieruServer)ShareLink.ParseText(mieruUri, out var mieruSkipped).Single();
        Assert.AreEqual(0, mieruSkipped);
        Assert.AreEqual("mieru.example", mieru.Address);
        Assert.AreEqual(2010, mieru.Port);
        Assert.AreEqual("2010-2020", mieru.ProtoExtra.MieruPortRange);
        Assert.AreEqual("UDP", mieru.ProtoExtra.MieruTransport);
        Assert.AreEqual("Mieru Node", mieru.Remarks);
        Assert.AreEqual("MULTIPLEXING_HIGH", mieru.ProtoExtra.MieruMultiplexing);
        Assert.AreEqual("HANDSHAKE_NO_WAIT", mieru.ProtoExtra.MieruHandshakeMode);
        Assert.AreEqual(patternB64, mieru.ProtoExtra.MieruTrafficPattern);

        var mieruShare = ShareLink.GetShareLink(mieru);
        StringAssert.StartsWith(mieruShare, "mierus://");
        var mieruRt = (MieruServer)ShareLink.ParseText(mieruShare, out _).Single();
        Assert.AreEqual("2010-2020", mieruRt.ProtoExtra.MieruPortRange);
        Assert.AreEqual("UDP", mieruRt.ProtoExtra.MieruTransport);
        Assert.AreEqual(patternB64, mieruRt.ProtoExtra.MieruTrafficPattern);

        // 4. ShadowQUIC round-trip
        var sqUri = "shadowquic://sq-u:sq-p@sq.example:10443?sni=cam.example&alpn=h3&quic-versions=v1,v2&udp-over-stream=1&zero-rtt=1&keep-alive-interval=10000&congestion-controller=bbr&bbr-profile=standard&up=100Mbps&down=200Mbps&cwnd=32&max-datagram-frame-size=1400&max-open-streams=1024&recv-window-conn=65536&recv-window=32768&disable-mtu-discovery=1#SQ";
        var sq = (ShadowQUICServer)ShareLink.ParseText(sqUri, out var sqSkipped).Single();
        Assert.AreEqual(0, sqSkipped);
        Assert.AreEqual("cam.example", sq.Sni);
        Assert.AreEqual("h3", sq.Alpn);
        Assert.AreEqual("v1,v2", sq.ProtoExtra.ShadowQuicVersions);
        Assert.AreEqual(true, sq.ProtoExtra.ShadowQuicUdpOverStream);
        Assert.AreEqual(true, sq.ProtoExtra.ShadowQuicZeroRtt);
        Assert.AreEqual(10000, sq.ProtoExtra.ShadowQuicKeepAliveInterval);
        Assert.AreEqual("bbr", sq.ProtoExtra.CongestionControl);
        Assert.AreEqual("standard", sq.ProtoExtra.BbrProfile);
        Assert.AreEqual(100, sq.ProtoExtra.UpMbps);
        Assert.AreEqual(200, sq.ProtoExtra.DownMbps);
        Assert.AreEqual(32, sq.ProtoExtra.ShadowQuicCwnd);
        Assert.AreEqual(1400, sq.ProtoExtra.ShadowQuicMaxDatagramFrameSize);
        Assert.AreEqual(1024, sq.ProtoExtra.ShadowQuicMaxOpenStreams);
        Assert.AreEqual(65536, sq.ProtoExtra.ShadowQuicRecvWindowConn);
        Assert.AreEqual(32768, sq.ProtoExtra.ShadowQuicRecvWindow);
        Assert.AreEqual(true, sq.ProtoExtra.ShadowQuicDisableMtuDiscovery);

        var sqRt = (ShadowQUICServer)ShareLink.ParseText(ShareLink.GetShareLink(sq), out _).Single();
        Assert.AreEqual(sq.ProtoExtra.ShadowQuicVersions, sqRt.ProtoExtra.ShadowQuicVersions);
        Assert.AreEqual(sq.ProtoExtra.UpMbps, sqRt.ProtoExtra.UpMbps);
        Assert.AreEqual(sq.ProtoExtra.ShadowQuicDisableMtuDiscovery, sqRt.ProtoExtra.ShadowQuicDisableMtuDiscovery);

        // 5. AmneziaWG round-trip (amneziawg://, awg://, and wg:// promotion)
        var awgUri = $"amneziawg://{Uri.EscapeDataString(WgKey)}@awg.example:51820?publickey={Uri.EscapeDataString(WgKey)}&address=10.0.0.2/32&version=3&jc=4&jmin=40&jmax=70&s1=15&s2=30&s3=20&s4=12&h1=100-200&h2=2&h3=3&h4=4&i1=%3Cb%200xc7%3E&header-protection-key={Uri.EscapeDataString(WgKey)}&content-padding-addition=10-50&random-trailers=1&disable-cookies=1#AWG";
        var awg = (AmneziaWGServer)ShareLink.ParseText(awgUri, out var awgSkipped).Single();
        Assert.AreEqual(0, awgSkipped);
        Assert.AreEqual(3, awg.ProtoExtra.AwgVersion);
        Assert.AreEqual(4, awg.ProtoExtra.AwgJc);
        Assert.AreEqual("100-200", awg.ProtoExtra.AwgH1);
        Assert.AreEqual("<b 0xc7>", awg.ProtoExtra.AwgI1);
        Assert.AreEqual(WgKey, awg.ProtoExtra.AwgHeaderProtectionKey);
        Assert.AreEqual("10-50", awg.ProtoExtra.AwgContentPaddingAddition);
        Assert.AreEqual(true, awg.ProtoExtra.AwgRandomTrailers);
        Assert.AreEqual(true, awg.ProtoExtra.AwgDisableCookies);

        var awgRt = (AmneziaWGServer)ShareLink.ParseText(ShareLink.GetShareLink(awg), out _).Single();
        Assert.AreEqual("100-200", awgRt.ProtoExtra.AwgH1);
        Assert.AreEqual(WgKey, awgRt.ProtoExtra.AwgHeaderProtectionKey);

        var wgPromoted = ShareLink.ParseText($"wg://{Uri.EscapeDataString(WgKey)}@wg-awg.example:51820?pbk={Uri.EscapeDataString(WgKey)}&address=10.0.0.3/32&jc=3&s1=10&s2=20&h1=1&h2=2&h3=3&h4=4#Promoted", out _).Single();
        Assert.IsInstanceOfType<AmneziaWGServer>(wgPromoted);

        var awgAlias = ShareLink.ParseText($"awg://awg2.example:51820?secret={Uri.EscapeDataString(WgKey)}&publickey={Uri.EscapeDataString(WgKey)}&address=10.0.0.4/32&jc=2&s1=5&s2=5#AwgSecret", out _).Single();
        Assert.IsInstanceOfType<AmneziaWGServer>(awgAlias);

        // 6. Query edge cases & normalization
        Assert.AreEqual(0, ShareLink.ParseText("mierus://u:p@host?port=2010&port-range=2020-2030&protocol=TCP", out var mieruConflictSkipped).Count);
        Assert.AreEqual(1, mieruConflictSkipped);

        var mieruOverride = (MieruServer)ShareLink.ParseText("mierus://u:p@host:9999?port-range=2010-2020&protocol=UDP", out _).Single();
        Assert.AreEqual(2010, mieruOverride.Port);
        Assert.AreEqual("2010-2020", mieruOverride.ProtoExtra.MieruPortRange);

        var ttAlias = (TrustTunnelServer)ShareLink.ParseText("trusttunnel://u:p@tt.example:443?quic=1&congestion_controller=BBR&bbr-profile=STANDARD", out _).Single();
        Assert.AreEqual("bbr", ttAlias.ProtoExtra.CongestionControl);
        Assert.AreEqual("standard", ttAlias.ProtoExtra.BbrProfile);

        var sqAlias = (ShadowQUICServer)ShareLink.ParseText("shadowquic://u:p@sq.example:443?quic-versions=V1,V2&congestion_controller=BBR&bbr-profile=STANDARD", out _).Single();
        Assert.AreEqual("v1,v2", sqAlias.ProtoExtra.ShadowQuicVersions);
        Assert.AreEqual("bbr", sqAlias.ProtoExtra.CongestionControl);
        Assert.AreEqual("standard", sqAlias.ProtoExtra.BbrProfile);

        var ttZeroPort = new TrustTunnelUtil().ParseUri("tt://u:p@tt.example:0").Single();
        Assert.AreEqual(0, ttZeroPort.Port);
        Assert.IsFalse(new TrustTunnelUtil().CheckServer(ttZeroPort));
        Assert.AreEqual(0, new TrustTunnelUtil().ParseUri("tt://u:p@tt.example:443?max-connections=abc").Count());

        var sqZeroPort = new ShadowQUICUtil().ParseUri("shadowquic://u:p@sq.example:0").Single();
        Assert.AreEqual(0, sqZeroPort.Port);
        Assert.IsFalse(new ShadowQUICUtil().CheckServer(sqZeroPort));
        Assert.AreEqual(0, new ShadowQUICUtil().ParseUri("shadowquic://u:p@sq.example:443?cwnd=abc").Count());
        Assert.AreEqual(0, new ShadowQUICUtil().ParseUri("shadowquic://u:p@sq.example:443?up=fast").Count());

        Assert.AreEqual(0, new AmneziaWGUtil().ParseUri($"amneziawg://{WgKey}@awg.example:51820?public-key={WgKey}&jc=bad").Count());
        Assert.AreEqual(0, new WireGuardUtil().ParseUri($"wireguard://{WgKey}@wg.example:51820?public-key={WgKey}&jc=bad").Count());

        var ttInvalidAddrTlv = new System.Collections.Generic.List<byte>();
        WriteTlv(ttInvalidAddrTlv, 0x00, [0x02]);
        WriteTlv(ttInvalidAddrTlv, 0x01, System.Text.Encoding.UTF8.GetBytes("tt-host.example"));
        WriteTlv(ttInvalidAddrTlv, 0x02, System.Text.Encoding.UTF8.GetBytes("203.0.113.10:0"));
        var ttInvalidAddrPayload = Convert.ToBase64String([.. ttInvalidAddrTlv]).Replace("+", "-").Replace("/", "_").TrimEnd('=');
        Assert.AreEqual(0, new TrustTunnelUtil().ParseUri($"tt://?{ttInvalidAddrPayload}").Count());

        var ttBracketIpv4Tlv = new System.Collections.Generic.List<byte>();
        WriteTlv(ttBracketIpv4Tlv, 0x00, [0x02]);
        WriteTlv(ttBracketIpv4Tlv, 0x02, System.Text.Encoding.UTF8.GetBytes("[1.2.3.4]:443"));
        var ttBracketIpv4Payload = Convert.ToBase64String([.. ttBracketIpv4Tlv]).Replace("+", "-").Replace("/", "_").TrimEnd('=');
        Assert.AreEqual(0, new TrustTunnelUtil().ParseUri($"tt://?{ttBracketIpv4Payload}").Count());

        var ttBadHostTlv = new System.Collections.Generic.List<byte>();
        WriteTlv(ttBadHostTlv, 0x00, [0x02]);
        WriteTlv(ttBadHostTlv, 0x01, System.Text.Encoding.UTF8.GetBytes("bad host!"));
        var ttBadHostPayload = Convert.ToBase64String([.. ttBadHostTlv]).Replace("+", "-").Replace("/", "_").TrimEnd('=');
        Assert.AreEqual(0, new TrustTunnelUtil().ParseUri($"tt://?{ttBadHostPayload}").Count());

        var pemWithCr = Convert.ToBase64String(derCert);
        var crPemText = $"-----BEGIN CERTIFICATE-----\r{pemWithCr}\r-----END CERTIFICATE-----\r";
        var ttCrPemTlv = new System.Collections.Generic.List<byte>();
        WriteTlv(ttCrPemTlv, 0x00, [0x02]);
        WriteTlv(ttCrPemTlv, 0x01, System.Text.Encoding.UTF8.GetBytes("tt-cr.example"));
        WriteTlv(ttCrPemTlv, 0x08, System.Text.Encoding.UTF8.GetBytes(crPemText));
        var ttCrPemPayload = Convert.ToBase64String([.. ttCrPemTlv]).Replace("+", "-").Replace("/", "_").TrimEnd('=');
        var ttCrPemServer = (TrustTunnelServer)new TrustTunnelUtil().ParseUri($"tt://?{ttCrPemPayload}").Single();
        Assert.IsFalse(ttCrPemServer.Cert.Contains('\r'));
        Assert.IsTrue(ServerValidator.IsValidPemChain(ttCrPemServer.Cert));

        var mieruBlankRangeLink = new MieruUtil().GetShareLink(new MieruServer
        {
            Address = "mieru.example",
            Port = 2012,
            Username = "u",
            Password = "p",
            ProtoExtra = { MieruTransport = "TCP", MieruPortRange = "   " }
        });
        StringAssert.Contains(mieruBlankRangeLink, "port=2012");
    }

    [TestMethod]
    [DataRow("anytls://secret@node.example:443")]
    [DataRow("masque://node.example:443")]
    [DataRow("trusttunnel://node.example:443")]
    [DataRow("tuic://ac7f559b-d6d0-4bdc-96b1-5e0bd260779f:secret@node.example:443")]
    public void SharedTlsUrisPreserveExplicitVerification(string uri)
    {
        var node = ShareLink.ParseText(uri).Single();
        foreach (var value in new bool?[] { null, false, true })
        {
            node.AllowInsecure = value;
            var restored = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
            Assert.AreEqual(value, restored.AllowInsecure);
        }
    }

    [TestMethod]
    public void V2rayUrisWithoutAllowInsecureKeepNullRegardlessOfGlobalDefault()
    {
        var previousSettings = Netch.Global.Settings;
        try
        {
            Netch.Global.Settings = new Setting();
            Netch.Global.Settings.V2RayConfig.CoreBasicItem.DefAllowInsecure = true;

            var vless = (VLESSServer)ShareLink.ParseText($"vless://{Uuid}@vless.example:443?security=tls#VL").Single();
            var trojan = (TrojanServer)ShareLink.ParseText("trojan://secret@trojan.example:443?security=tls#TR").Single();
            var stdVmess = (VMessServer)ShareLink.ParseText($"vmess://auto:{Uuid}@vm.example:443?security=tls#VM").Single();
            var jsonVmess = new
            {
                v = 2,
                ps = "VMJ",
                add = "vmj.example",
                port = 443,
                id = Uuid,
                aid = 0,
                net = "ws",
                tls = "tls"
            };
            var vmessJson = (VMessServer)ShareLink.ParseText("vmess://" + ShareLink.ToBase64String(JsonSerializer.Serialize(jsonVmess))).Single();

            Assert.IsNull(vless.AllowInsecure);
            Assert.IsNull(trojan.AllowInsecure);
            Assert.IsNull(stdVmess.AllowInsecure);
            Assert.IsNull(vmessJson.AllowInsecure);

            foreach (bool? allowInsecure in new bool?[] { null, false, true })
            {
                vmessJson.AllowInsecure = allowInsecure;
                var reimported = ShareLink.ParseText(ShareLink.GetShareLink(vmessJson)).Single();
                Assert.AreEqual(allowInsecure, reimported.AllowInsecure);
            }
        }
        finally
        {
            Netch.Global.Settings = previousSettings;
        }
    }
}
