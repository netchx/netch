using System;
using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Enums;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public sealed class JsonProxyImportTests
{
    private const string Id = "12345678-1234-4321-b123-123456789abc";
    private const string Key = "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=";
    private const string PublicKey = "ISIjJCUmJygpKissLS4vMDEyMzQ1Njc4OTo7PD0+P0A=";

    [TestMethod]
    public void MixedArraysDispatchPerEntryAndIsolateMalformedSip008Strings()
    {
        const string servers = """
            {"server":"broken.example","server_port":443,"method":"aes-128-gcm","password":"test","remarks":"\uD800"},
            {"server":"sip.example","server_port":443,"method":"aes-128-gcm","password":"test","remarks":"SIP"}
            """;
        var sip = ShareLink.ParseText("{\"version\":\"1\",\"servers\":[" + servers + "]}", out var failed);
        Assert.AreEqual(1, failed);
        Assert.AreEqual("SIP", sip.Single().Remarks);

        var mixed = ShareLink.ParseText($$$"""
            [
              {"type":"shadowsocks","server":"sing.example","server_port":443,"method":"aes-128-gcm","password":"demo"},
              {{{servers}}},
              {"outbo\uD800":[]},
              {"protocol":"http","settings":{"address":"xray.example","port":8080}}
            ]
            """, out failed);
        Assert.AreEqual(2, failed);
        CollectionAssert.AreEqual(new[] { "sing.example", "sip.example", "xray.example" }, mixed.Select(n => n.Address).ToArray());
    }

    [TestMethod]
    public void SingBoxTrojanUsesTheExplicitTlsSwitch()
    {
        var nodes = ShareLink.ParseText("""
            [
              {"type":"trojan","server":"plain.example","server_port":80,"password":"test"},
              {"type":"trojan","server":"disabled.example","server_port":80,"password":"test","tls":{"enabled":false,"server_name":"unused.example"}},
              {"type":"trojan","server":"unset.example","server_port":80,"password":"test","tls":{"server_name":"unused.example"}},
              {"type":"trojan","server":"tls.example","server_port":443,"password":"test","tls":{"enabled":true}}
            ]
            """, out var failed);
        Assert.AreEqual(0, failed);
        Assert.HasCount(4, nodes);
        foreach (var node in nodes.Take(3))
        {
            Assert.AreEqual("none", node.StreamSecurity);
            Assert.IsNull(SingboxController.BuildProxy(node)["tls"]);
            Assert.AreEqual("none", ShareLink.ParseText(ShareLink.GetShareLink(node)).Single().StreamSecurity);
        }
        Assert.AreEqual("tls", nodes[3].StreamSecurity);
    }

    [TestMethod]
    [DataRow("origin.example", "origin.example")]
    [DataRow("192.0.2.9", "192.0.2.9")]
    [DataRow("[2001:db8::9]", "2001:db8::9")]
    public void SingBoxWsHostDoesNotOverrideDefaultTlsName(string address, string expected)
    {
        var text = JsonSerializer.Serialize(new
        {
            type = "vless", server = address, server_port = 443, uuid = Id,
            tls = new { enabled = true },
            transport = new { type = "ws", headers = new { Host = "ws.example" } }
        });
        var node = ShareLink.ParseText(text).Single();
        var restored = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
        Assert.AreEqual(expected, restored.Sni);
        Assert.AreEqual("ws.example", restored.RequestHost);
        var mihomo = MihomoConfig.BuildProxy(restored, "192.0.2.99");
        Assert.AreEqual(expected, mihomo["servername"]);
        var singBox = SingboxController.BuildProxy(restored, serverAddress: "192.0.2.99");
        var imported = ShareLink.ParseText(JsonSerializer.Serialize(singBox)).Single();
        Assert.AreEqual(expected, imported.Sni);
        Assert.AreEqual("ws.example", imported.RequestHost);
    }

    [TestMethod]
    [DoNotParallelize]
    public void TuicWithoutSniKeepsCertificateVerificationAcrossSharingAndDialOverrides()
    {
        var settings = Netch.Global.Settings.V2RayConfig.CoreBasicItem;
        var previous = settings.DefAllowInsecure;
        try
        {
            settings.DefAllowInsecure = true;
            var nodes = ShareLink.ParseText("""
                [
                  {"type":"tuic","server":"tuic.example","server_port":443,"uuid":"12345678-1234-4321-b123-123456789abc","password":"demo","tls":{"enabled":true,"disable_sni":true}},
                  {"type":"tuic","server":"192.0.2.2","server_port":443,"uuid":"12345678-1234-4321-b123-123456789abc","password":"demo","tls":{"enabled":true,"disable_sni":true,"server_name":"cert.example","insecure":false}},
                  {"type":"tuic","server":"192.0.2.3","server_port":443,"uuid":"12345678-1234-4321-b123-123456789abc","password":"demo","tls":{"enabled":true,"disable_sni":true}}
                ]
                """);
            Assert.HasCount(3, nodes);
            var expected = new[] { "tuic.example", "cert.example", "192.0.2.3" };
            for (var i = 0; i < nodes.Count; i++)
            {
                var restored = ShareLink.ParseText(ShareLink.GetShareLink(nodes[i])).Single();
                var proxy = MihomoConfig.BuildProxy(restored, "192.0.2.99");
                Assert.AreEqual(true, proxy["disable-sni"]);
                Assert.AreEqual(false, proxy["skip-cert-verify"]);
                Assert.AreEqual(expected[i], proxy["name-cert-verify"]);
            }

            var node = nodes[0];
            node.AllowInsecure = null;
            Assert.IsFalse(MihomoConfig.BuildProxy(node, node.Address).ContainsKey("name-cert-verify"));
            settings.DefAllowInsecure = false;
            Assert.AreEqual(node.Address, MihomoConfig.BuildProxy(node, node.Address)["name-cert-verify"]);
            node.AllowInsecure = true;
            Assert.IsFalse(MihomoConfig.BuildProxy(node, node.Address).ContainsKey("name-cert-verify"));

            node.CertSha = new string('a', 64);
            var pinned = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
            var withPin = MihomoConfig.BuildProxy(pinned, pinned.Address);
            Assert.AreEqual(node.CertSha, withPin["fingerprint"]);
            Assert.AreEqual(false, withPin["skip-cert-verify"]);
            Assert.AreEqual(node.Address, withPin["name-cert-verify"]);
            node.ProtoExtra.TuicDisableSni = false;
            Assert.IsFalse(MihomoConfig.BuildProxy(node, node.Address).ContainsKey("name-cert-verify"));
        }
        finally
        {
            settings.DefAllowInsecure = previous;
        }
    }

    [TestMethod]
    public void NaiveRejectsUnsupportedTlsOverridesInsteadOfDroppingThem()
    {
        var nodes = ShareLink.ParseText("""
            [
              {"type":"naive","server":"bad.example","server_port":443,"password":"pw","tls":{"enabled":true,"insecure":true}},
              {"type":"naive","server":"bad.example","server_port":443,"password":"pw","tls":{"enabled":true,"alpn":["h2"]}},
              {"type":"naive","server":"bad.example","server_port":443,"password":"pw","tls":{"enabled":true,"utls":{"enabled":true}}},
              {"type":"naive","server":"bad.example","server_port":443,"password":"pw","tls":{"enabled":false}},
              {"type":"naive","server":"good.example","server_port":443,"password":"pw","tls":{"enabled":true,"server_name":"cert.example","insecure":false}}
            ]
            """, out var skipped);
        Assert.AreEqual(4, skipped);
        Assert.AreEqual("cert.example", nodes.Single().Sni);
    }

    [TestMethod]
    public void SingBoxExtractsOnlyProxyOutboundsAndKeepsTlsWebSocketParameters()
    {
        var nodes = ShareLink.ParseText("""
            {
              "inbounds": [{"type":"http","listen":"0.0.0.0","listen_port":8080}],
              "outbounds":[
                {"type":"selector","outbounds":["web","direct"]},
                {"type":"urltest","outbounds":["web"]},
                {"type":"vless","tag":"web","server":"web.example","server_port":443,
                 "uuid":"12345678-1234-4321-b123-123456789abc","packet_encoding":"packetaddr",
                 "tls":{"enabled":true,"server_name":"sni.example","insecure":false,"alpn":["h2","http/1.1"],
                        "utls":{"enabled":true,"fingerprint":"chrome"}},
                 "transport":{"type":"ws","path":"/a%2Fb?x=y","headers":{"Host":"cdn.example","Cookie":"a=1; b=2"},
                              "max_early_data":1234,"early_data_header_name":"X-Early"}},
                {"type":"direct"},{"type":"block"},{"type":"dns"}
              ],
              "route":{"final":"direct"},
              "dns":{"servers":[{"type":"udp","server":"192.0.2.1"}]}
            }
            """, out var skipped);
        Assert.AreEqual(0, skipped);
        var node = nodes.Single();
        Assert.AreEqual("web", node.Remarks);
        Assert.AreEqual("sni.example", node.Sni);
        Assert.AreEqual(false, node.AllowInsecure);
        Assert.AreEqual("h2,http/1.1", node.Alpn);
        Assert.AreEqual("chrome", node.Fingerprint);
        var restored = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
        var proxy = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(restored, restored.Address));
        Assert.AreEqual("packet", proxy.GetProperty("packet-encoding").GetString());
        var ws = proxy.GetProperty("ws-opts");
        Assert.AreEqual("/a%2Fb?x=y", ws.GetProperty("path").GetString());
        Assert.AreEqual("cdn.example", ws.GetProperty("headers").GetProperty("Host").GetString());
        Assert.AreEqual("a=1; b=2", ws.GetProperty("headers").GetProperty("Cookie").GetString());
        Assert.AreEqual(1234, ws.GetProperty("max-early-data").GetInt32());
    }

    [TestMethod]
    public void SingleOutboundAndMixedSingBoxArrayKeepNativeProtocolOptions()
    {
        const string trojan = """{"type":"trojan","tag":"single","server":"one.example","server_port":443,"password":"demo","tls":{"enabled":true}}""";
        Assert.IsInstanceOfType<TrojanServer>(ShareLink.ParseText(ShareLink.URLSafeBase64Encode(trojan)).Single());
        var nodes = ShareLink.ParseText("""
            [
                {"type":"selector","tag":"ignored","outbounds":["a","b"]},
                {"type":"vmess","server":"vm.example","server_port":"8443","uuid":"id","alter_id":2,"security":"aes-128-gcm","transport":{"type":"grpc","service_name":"svc"}},
                {"type":"shadowsocks","server":"ss.example","server_port":443,"method":"aes-128-gcm","password":"test","plugin":"obfs-local","plugin_opts":"obfs=tls;obfs-host=cdn.example"},
                {"type":"http","server":"http.example","server_port":8080,"username":"demo","password":"test","headers":{"X-Foo":["one","two"]}},
                {"type":"socks","server":"socks.example","server_port":1080,"version":"5","udp_over_tcp":{"enabled":true,"version":2}},
                {"type":"hysteria2","server":"hy2.example","server_ports":["443:443","5000:6000"],"password":"demo","up_mbps":50,"hop_interval":"10s","obfs":{"type":"salamander","password":"obfs"},"tls":{"enabled":true}},
                {"type":"tuic","server":"tuic.example","server_port":443,"uuid":"12345678-1234-4321-b123-123456789abc","password":"demo","congestion_control":"cubic","zero_rtt_handshake":true,"heartbeat":"10s","tls":{"enabled":true,"disable_sni":true}},
                {"type":"anytls","server":"any.example","server_port":443,"password":"demo","idle_session_timeout":"2m","min_idle_session":0,"tls":{"enabled":true,"ech":{"enabled":true}}},
                {"type":"ssh","server":"ssh.example","server_port":22,"user":"user","password":"demo"}
            ]
            """, out var skipped);
        Assert.AreEqual(0, skipped);
        Assert.HasCount(8, nodes);
        Assert.AreEqual(2, nodes[0].ProtoExtra.AlterId);
        Assert.AreEqual("svc", nodes[0].Path);
        Assert.AreEqual("obfs=tls;obfs-host=cdn.example", nodes[1].ProtoExtra.SsPluginOptions);
        Assert.AreEqual("X-Foo: one\nX-Foo: two", nodes[2].ProtoExtra.HttpHeaders);
        Assert.AreEqual(true, nodes[3].ProtoExtra.Uot);
        Assert.AreEqual(443, nodes[4].Port);
        Assert.AreEqual("obfs", nodes[4].ProtoExtra.SalamanderPass);
        Assert.AreEqual("10", nodes[4].ProtoExtra.HopInterval);
        Assert.AreEqual(true, nodes[5].ProtoExtra.TuicDisableSni);
        Assert.AreEqual(10000, nodes[5].ProtoExtra.TuicHeartbeatMs);
        Assert.AreEqual(120, nodes[6].ProtoExtra.AnyTlsIdleSessionTimeoutSeconds);
        Assert.IsTrue(nodes[6].EchEnabled);
        Assert.AreEqual("user", nodes[7].Username);
    }

    [TestMethod]
    public void XraySupportsConfigsOutboundArraysAndBothVnextAndFlatCredentials()
    {
        var nodes = ShareLink.ParseText("""
            [
              {"routing":{"rules":[]},"outbounds":[
                {"protocol":"vless","tag":"reality","settings":{"vnext":[{"address":"one.example","port":443,"users":[{"id":"12345678-1234-4321-b123-123456789abc","encryption":"none","flow":"xtls-rprx-vision","level":0}]}]},
                 "streamSettings":{"network":"raw","security":"reality","realitySettings":{"serverName":"sni.example","fingerprint":"chrome","password":"6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","shortId":"ab"}}},
                {"protocol":"blackhole"},{"protocol":"freedom"}
              ]},
              {"protocol":"vmess","settings":{"address":"server.example","port":443,"id":"vmess-id","security":"auto"},
               "streamSettings":{"network":"kcp","kcpSettings":{"mtu":1222,"tti":32},"finalmask":{"udp":[{"type":"mkcp-aes128gcm","settings":{"password":"test"}}]}}},
              {"outbounds":[
                {"protocol":"trojan","settings":{"servers":[{"address":"tls.example","port":443,"password":"pw"}]},
                 "streamSettings":{"network":"ws","security":"tls","tlsSettings":{"serverName":"sni.example","alpn":["http/1.1"]},"wsSettings":{"path":"/ws","headers":{"Host":"cdn.example","User-Agent":"test"}}}},
                {"protocol":"socks","settings":{"servers":[{"address":"s.example","port":1080,"users":[{"user":"alice","pass":"pass"}]}]}},
                {"protocol":"http","settings":{"address":"h.example","port":8080}},
                {"protocol":"shadowsocks","settings":{"servers":[{"address":"ss.example","port":8443,"method":"aes-128-gcm","password":"demo"}]}}
              ]}
            ]
            """, out var skipped);
        Assert.AreEqual(0, skipped);
        Assert.HasCount(6, nodes);
        Assert.AreEqual("reality", nodes[0].StreamSecurity);
        Assert.AreEqual("ab", nodes[0].ShortId);
        Assert.AreEqual("xtls-rprx-vision", nodes[0].ProtoExtra.Flow);
        Assert.AreEqual(Id, nodes[0].Password);
        Assert.AreEqual(1222, nodes[1].ProtoExtra.Kcp.Mtu);
        Assert.AreEqual("test", nodes[1].Path);
        Assert.AreEqual("tls", nodes[2].StreamSecurity);
        Assert.AreEqual("cdn.example", nodes[2].RequestHost);
        Assert.AreEqual("User-Agent: test", nodes[2].ProtoExtra.WsHeaders);
        Assert.AreEqual("alice", nodes[3].Username);
        Assert.AreEqual(EConfigType.HTTP, nodes[4].ConfigType);
        Assert.AreEqual("aes-128-gcm", nodes[5].ProtoExtra.SsMethod);
    }

    [TestMethod]
    public void WireGuardSinglePeersWorkInBothFormats()
    {
        var raw = JsonSerializer.Serialize(new
        {
            endpoints = new[] { new {
                type = "wireguard", address = new[]{"10.0.0.1/32"}, private_key = Key,
                peers = new[] { new {address = "wg.example",port = 51820,public_key = PublicKey,pre_shared_key = Key,
                    reserved = new[]{1,2,3}, allowed_ips = new[]{"0.0.0.0/0","::/0"}, persistent_keepalive_interval = 25} }
            }},
            outbounds = new[] {new {
                protocol = "wireguard", settings = new { address = new[]{"10.0.0.2/32"}, secretKey = Key,
                    peers = new[] {new {endpoint = "[2001:db8::1]:51820", publicKey = PublicKey}} }
            }}
        });
        var nodes = ShareLink.ParseText(raw, out var skipped).Cast<WireGuardServer>().ToArray();
        Assert.AreEqual(0, skipped);
        Assert.HasCount(2, nodes);
        Assert.AreEqual("2001:db8::1", nodes.Single(s => s.ProtoExtra.WgInterfaceAddress == "10.0.0.2/32").Address);
        var peer = nodes.Single(s => s.Address == "wg.example");
        Assert.AreEqual("1,2,3", peer.ProtoExtra.WgReserved);
        Assert.AreEqual(25, peer.ProtoExtra.WgPersistentKeepalive);
        Assert.AreEqual(Key, peer.ProtoExtra.WgPresharedKey);
    }

    [TestMethod]
    public void GeneratedConfigsRoundTripThroughNativeNodes()
    {
        var original = new VLESSServer
        {
            Address = "edge.example", Port = 443, Password = Id, Network = "xhttp",
            StreamSecurity = "tls", Sni = "s.example", Path = "/demo", HeaderType = "packet-up",
            Extra = """{"xPaddingBytes":"120-240"}"""
        };
        var outbound = V2rayConfigUtils.GenerateClientConfig(original, "127.0.0.1", 1080);
        var xray = JsonSerializer.Serialize(outbound, Netch.Global.NewCustomJsonSerializerOptions());
        var xhttp = ShareLink.ParseText(xray).Single();
        Assert.AreEqual("xhttp", xhttp.Network);
        Assert.AreEqual("/demo", xhttp.Path);
        Assert.AreEqual("packet-up", xhttp.HeaderType);
        Assert.AreEqual("s.example", xhttp.Sni);
        StringAssert.Contains(xhttp.Extra, "xPaddingBytes");
        Assert.AreEqual(CoreSelector.CoreKind.Xray, CoreSelector.SelectCore(xhttp));

        var hy2 = new Hysteria2Server
        {
            Address = "edge.example", Port = 443, Password = "pw", StreamSecurity = "tls",
            ProtoExtra = { Obfs = "salamander", SalamanderPass = "pass", Ports = "443,5000-5100", HopInterval = "15" }
        };
        var sb = ShareLink.ParseText(JsonSerializer.Serialize(SingboxController.BuildProxy(hy2))).Single();
        Assert.AreEqual("salamander", sb.ProtoExtra.Obfs);
        Assert.AreEqual("pass", sb.ProtoExtra.SalamanderPass);
        Assert.AreEqual("15", sb.ProtoExtra.HopInterval);
        var xr = ShareLink.ParseText(JsonSerializer.Serialize(V2rayConfigUtils.GenerateOutbound(hy2),
            Netch.Global.NewCustomJsonSerializerOptions())).Single();
        Assert.AreEqual("pass", xr.ProtoExtra.SalamanderPass);
        Assert.AreEqual(hy2.ProtoExtra.Ports, xr.ProtoExtra.Ports);
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("\"\"")]
    public void ExplicitlyEmptyAllowedIpsNeverBecomesAGlobalRoute(string allowed)
    {
        var input = """
            {"type":"wireguard","private_key":"PRIVATE","address":["10.0.0.1/32"],"peers":[
              {"address":"wg.example","port":443,"public_key":"PUBLIC","allowed_ips":ALLOWED}
            ]}
            """.Replace("ALLOWED", allowed).Replace("PRIVATE", Key).Replace("PUBLIC", PublicKey);
        Assert.IsEmpty(ShareLink.ParseText(input, out var skipped));
        Assert.AreEqual(1, skipped);
    }

    [TestMethod]
    public void UnsupportedOrDamagedJsonNodesAreIsolatedWithoutApplyingExternalConfiguration()
    {
        var nodes = ShareLink.ParseText("""
            {"outbounds":[
              {"type":"trojan","tag":"bad","server":"one.example","server_port":443,"password":"test","detour":"another"},
              {"type":"trojan","server":"two.example","server_port":443,"password":"test","tls":{"enabled":true,"certificate_path":"cert.pem"}},
              {"type":"trojan","server":"three.example","server_port":443,"password":"test","tls":{"enabled":true,"certificate_public_key_sha256":["key"]}},
              {"type":"wireguard","address":["10.0.0.1/32"],"private_key":"key","peers":[{},{}]},
              {"type":"http","server":"host.example","server_port":"bad"},
              {"type":"http","server":"host.example","server_port":8080,"serverPort":8081},
              {"protocol":"socks","settings":{"servers":[{"address":"host.example","port":1080}]},"proxySettings":{"tag":"other"}},
              {"protocol":"unknown","settings":{}},
              {"type":"trojan","server":"good.example","server_port":443,"password":"test","tls":{"enabled":true}}
            ]}
            """, out var skipped);
        Assert.AreEqual(8, skipped);
        Assert.AreEqual("good.example", nodes.Single().Address);
    }
}
