using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Enums;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
[DoNotParallelize]
public sealed class SubscriptionProfileValidationTests
{
    private const string Hy = "hy2://demo@node.example:443?";
    private const string Gecko = Hy + "obfs=gecko&obfs-password=demo&";
    private const string Tt = "tt://u:p@node.example:443?";
    private const string Sq = "shadowquic://u:p@node.example:443?";

    private static string Ssd(string json) => "ssd://" + ShareLink.URLSafeBase64Encode(json);
    private static string Ssr(string protocol = "origin", string cipher = "aes-256-cfb", string obfs = "plain") =>
        "ssr://" + ShareLink.URLSafeBase64Encode($"node.example:443:{protocol}:{cipher}:{obfs}:ZGVtbw/?remarks=RGVtbw");

    [TestMethod]
    public void SsdOnlyInheritsOmittedPortsAndIsolatesUnreadableStrings()
    {
        var nodes = ShareLink.ParseText(Ssd("""
            {"port":443,"encryption":"aes-128-gcm","password":"demo","servers":[
              {"server":"first.example"},
              {"server":"bad.example","remarks":"\uD800"},
              {"server":"bad.example","port":"broken"},
              {"server":"bad.example","port":0},
              {"server":"bad.example","port":-1},
              {"server":"bad.example","port":null},
              {"server":"bad.example","port":65536},
              {"server":"bad.example","port":443.5},
              {"server":"bad.example","password":false},
              {"server":"https://bad.example/path"},
              {"server":"bad.example","plugin_options":"mode=tls"},
              {"server":"second.example","port":"8443"}
            ]}
            """), out var skipped);
        Assert.AreEqual(10, skipped);
        CollectionAssert.AreEqual(new[] { "first.example", "second.example" }, nodes.Select(n => n.Address).ToArray());
        Assert.AreEqual(443, nodes[0].Port);
        Assert.AreEqual(8443, nodes[1].Port);

        var explicitPort = ShareLink.ParseText(Ssd("""
            {"port":"bad","password":"demo","encryption":"aes-128-gcm","servers":[
              {"server":"bad.example"},{"server":"valid.example","port":1234}
            ]}
            """), out skipped).Single();
        Assert.AreEqual(1, skipped);
        Assert.AreEqual(1234, explicitPort.Port);
    }

    [TestMethod]
    public void SsrChecksTheFinalCoreAndPreservesCustomValues()
    {
        var settings = Netch.Global.Settings;
        var oldCores = settings.CustomCores;
        var custom = new CustomCore { Protocol = EConfigType.ShadowsocksR, Mode = CustomCoreMode.MihomoConfig };
        settings.CustomCores = [custom];
        try
        {
            foreach (var protocol in new[] { "verify_deflate", "auth_chain_c", "auth_chain_d", "auth_chain_e",
                         "auth_chain_f", "auth_akarin_rand", "auth_akarin_spec_a" })
            {
                Assert.IsFalse(Netch.Constants.SsrProtocols.Contains(protocol));
                Assert.IsEmpty(ShareLink.ParseText(Ssr(protocol)));
            }
            foreach (var cipher in new[] { "rc4", "salsa20", "table", "aes-128-gcm" })
            {
                Assert.IsFalse(Netch.Constants.SsrEncryptMethods.Contains(cipher));
                Assert.IsEmpty(ShareLink.ParseText(Ssr(cipher: cipher)));
            }
            Assert.IsEmpty(ShareLink.ParseText(Ssr(obfs: "unknown")));
            var ok = ShareLink.ParseText(Ssr("auth_chain_b", "rc4-md5", "tls1.2_ticket_auth")).Single();
            Assert.AreEqual("auth_chain_b", MihomoConfig.BuildProxy(ok, ok.Address)["protocol"]);

            var draft = new Subscription { CustomCoreId = custom.Id };
            var issues = new NodeImportIssues();
            var nodes = ShareLink.ParseCandidates(Ssr("auth_chain_f"), issues);
            Assert.IsFalse(new ShadowsocksRUtil().CheckServer(nodes.Single()));
            Assert.IsNotNull(ServerValidator.Validate(nodes.Single()));
            Assert.ThrowsExactly<MessageException>(() => MihomoConfig.BuildProxy(nodes.Single(), "192.0.2.1"));
            issues.FilterByCore(nodes, draft);
            Assert.AreEqual(0, issues.Skipped);
            var retained = nodes.Single();
            retained.ProtoExtra.CustomCoreId = custom.Id;
            Assert.IsTrue(new ShadowsocksRUtil().CheckServer(retained));
            Assert.IsNull(ServerValidator.Validate(retained));
            Assert.AreEqual("auth_chain_f", MihomoConfig.BuildProxy(retained, retained.Address)["protocol"]);
            custom.IsProtocolDefault = true;
            Assert.HasCount(1, ShareLink.ParseText(Ssr("auth_chain_f")));
            var builtIn = ShareLink.ParseCandidates(Ssr("auth_chain_f"), issues);
            issues.FilterByCore(builtIn, new Subscription { CustomCoreId = CustomCoreHelper.BuiltInCoreId });
            Assert.IsEmpty(builtIn);
            Assert.AreEqual(1, issues.Skipped);
        }
        finally
        {
            settings.CustomCores = oldCores;
        }
    }

    [TestMethod]
    public void GeckoUsesBothImplicitPacketSizeBounds()
    {
        foreach (var bad in new[] { "minPacketSize=1201", "maxPacketSize=511", "maxPacketSize=2049",
                     "minPacketSize=1500&maxPacketSize=65535", "minPacketSize=513&maxPacketSize=512" })
            Assert.IsEmpty(ShareLink.ParseText(Gecko + bad));
        foreach (var good in new[] { "minPacketSize=1200", "maxPacketSize=512", "maxPacketSize=2048",
                     "minPacketSize=100&maxPacketSize=200", "minPacketSize=1500&maxPacketSize=2048" })
        {
            var node = ShareLink.ParseText(Gecko + good).Single();
            Assert.IsNull(ServerEditorHelper.ValidateForSave(node, new Hysteria2Util()));
            Assert.HasCount(1, ShareLink.ParseText(ShareLink.GetShareLink(node)));
        }
    }

    [TestMethod]
    public void HopIntervalAliasesAgreeInSecondsOrFail()
    {
        const string prefix = Hy + "mport=4000-5000&";
        foreach (var bad in new[] { "hop-interval=10-15&hop-interval-max=60", "hopInterval=10&hop_interval=20",
                     "hop_interval_max=30&hopIntervalMax=40", "hop-interval=15-", "hop-interval=10ss" })
            Assert.IsEmpty(ShareLink.ParseText(prefix + bad));
        var node = ShareLink.ParseText(prefix + "hop-interval=10s-15s&hopInterval=10&hop-interval-max=15").Single();
        Assert.AreEqual("10", node.ProtoExtra.HopInterval);
        Assert.AreEqual("15", node.ProtoExtra.HopIntervalMax);
        var duplicate = ShareLink.ParseText(prefix + "hop-interval=10s&hop-interval=10-15&hopIntervalMax=15s").Single();
        Assert.AreEqual("10", duplicate.ProtoExtra.HopInterval);
        Assert.AreEqual("15", duplicate.ProtoExtra.HopIntervalMax);
        Assert.IsEmpty(ShareLink.ParseText(prefix + "hop-interval=10s&hop-interval=12"));
        Assert.IsEmpty(ShareLink.ParseText(prefix + "mport=3000-3500"));
        Assert.IsEmpty(ShareLink.ParseText("hy2://demo@node.example:3000-3100?mport=4000-5000"));
        Assert.HasCount(1, ShareLink.ParseText(prefix + "mport=4000:5000"));
        Assert.IsEmpty(ShareLink.ParseText("""
            proxies: [{name: bad, type: hysteria2, server: node.example, port: 443, password: demo,
                       ports: 4000-5000, hop-interval: 10-15, hop-interval-max: 60}]
            """));
    }

    [TestMethod]
    public void TransportAliasesCompareParsedValuesAndPreserveCamelCaseOptions()
    {
        var sq = ShareLink.ParseText(Sq + "sni=EDGE.example&servername=edge.example&quicVersions=V1,V2&quic-versions=v1,v2" +
            "&up=50Mbps&up_mbps=50&down=1%20Gbps&downmbps=1000&maxOpenStreams=005&max-open-streams=5" +
            "&congestionControl=BBR&congestion-controller=bbr&bbrProfile=STANDARD&recvWindow=32768&keepAliveInterval=10000").Single();
        var sqAgain = ShareLink.ParseText(ShareLink.GetShareLink(sq)).Single();
        Assert.AreEqual("EDGE.example", sqAgain.Sni);
        Assert.AreEqual("v1,v2", sqAgain.ProtoExtra.ShadowQuicVersions);
        Assert.AreEqual(50, sqAgain.ProtoExtra.UpMbps);
        Assert.AreEqual(1000, sqAgain.ProtoExtra.DownMbps);
        Assert.AreEqual(5, sqAgain.ProtoExtra.ShadowQuicMaxOpenStreams);
        Assert.AreEqual("bbr", sqAgain.ProtoExtra.CongestionControl);
        Assert.AreEqual("standard", sqAgain.ProtoExtra.BbrProfile);
        Assert.AreEqual(32768, sqAgain.ProtoExtra.ShadowQuicRecvWindow);
        Assert.AreEqual(10000, sqAgain.ProtoExtra.ShadowQuicKeepAliveInterval);

        var tt = ShareLink.ParseText(Tt + "quic=1&nameCertVerify=cert.example&congestion-controller=BBR&congestion_control=bbr" +
            "&bbrProfile=conservative&maxConnections=5&minStreams=2").Single();
        var ttProxy = MihomoConfig.BuildProxy(ShareLink.ParseText(ShareLink.GetShareLink(tt)).Single(), tt.Address);
        Assert.AreEqual("cert.example", ttProxy["name-cert-verify"]);
        Assert.AreEqual(5, ttProxy["max-connections"]);
        Assert.AreEqual(2, ttProxy["min-streams"]);
        Assert.AreEqual("bbr", ttProxy["congestion-controller"]);
        Assert.AreEqual("conservative", ttProxy["bbr-profile"]);

        var hy = ShareLink.ParseText(Gecko + "obfsMinPacketSize=0512&minPacketSize=512&obfsMaxPacketSize=1300" +
            "&up=100Mbps&up=100&upMbps=100&bbrProfile=STANDARD&bbr_profile=standard").Single();
        Assert.AreEqual("512", hy.ProtoExtra.GeckoMinPacketSize);
        Assert.AreEqual("1300", hy.ProtoExtra.GeckoMaxPacketSize);
        Assert.AreEqual(100, hy.ProtoExtra.UpMbps);
        Assert.AreEqual("standard", hy.ProtoExtra.BbrProfile);
    }

    [TestMethod]
    public void ConflictingTransportAliasesCannotSilentlyOverrideEarlierValues()
    {
        foreach (var bad in new[]
        {
            Tt + "max-connections=1&maxConnections=3", Tt + "nameCertVerify=a.example&name_cert_verify=b.example",
            Sq + "sni=a.example&servername=b.example", Sq + "up=50Mbps&upmbps=100", Sq + "quicVersions=v2&quic-versions=v1",
            Sq + "recvWindow=bad", Sq + "bbrProfile=standard&bbr-profile=aggressive", Sq + "maxOpenStreams=5&max_open_streams=3",
            Hy + "up=50&upmbps=100", Hy + "bbrProfile=aggressive&bbr_profile=standard",
            Gecko + "obfsMinPacketSize=1024&obfs-min-packet-size=512", Gecko + "obfsMaxPacketSize=2049",
            Gecko + "obfsPassword=DEMO"
        })
            Assert.IsEmpty(ShareLink.ParseText(bad), bad);
    }

    [TestMethod]
    public void InvalidTransportFlagsDoNotBecomeDefaults()
    {
        foreach (var bad in new[]
        {
            Tt + "quic=bad", Tt + "quic=0&quic=1", Tt + "health-check", Tt + "health_check=bad",
            Tt + "healthCheck=true&health-check=false", Tt + "health-check=1&health-check=false",
            Tt + "max_connections=2&max-connections=3", Sq + "zero-rtt=2", Sq + "disable-mtu-discovery=",
            Sq + "udp-over-stream=bad", Sq + "zero-rtt=1&zero_rtt=false", Sq + "disableMtuDiscovery=1&disable-mtu-discovery=0",
            Sq + "udp-over-stream=1&udp_over_stream=0", Sq + "zero-rtt=1&zero-rtt=0"
        })
        {
            var retained = ShareLink.ParseText(bad + "\n" + Tt + "quic=1#Keep", out var skipped).Single();
            Assert.AreEqual("Keep", retained.Remarks);
            Assert.AreEqual(1, skipped);
        }
        var tt = ShareLink.ParseText(Tt + "quic=1&quic=true&health-check=0&health_check=false").Single();
        var ttProxy = MihomoConfig.BuildProxy(ShareLink.ParseText(ShareLink.GetShareLink(tt)).Single(), tt.Address);
        Assert.AreEqual(true, ttProxy["quic"]);
        Assert.AreEqual(false, ttProxy["health-check"]);
        var sq = ShareLink.ParseText(Sq + "udp-over-stream=true&zeroRtt=true&zero_rtt=1&disable_mtu_discovery=true").Single();
        var sqProxy = MihomoConfig.BuildProxy(ShareLink.ParseText(ShareLink.GetShareLink(sq)).Single(), sq.Address);
        Assert.AreEqual(true, sqProxy["udp-over-stream"]);
        Assert.AreEqual(true, sqProxy["zero-rtt"]);
        Assert.AreEqual(true, sqProxy["disable-mtu-discovery"]);
    }
}
