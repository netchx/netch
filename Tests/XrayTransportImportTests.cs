using System;
using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public sealed class XrayTransportImportTests
{
    private const string Id = "12345678-1234-4321-b123-123456789abc";

    private static string Outbound(string stream) =>
        "{\"protocol\":\"vless\",\"settings\":{\"address\":\"dial.example\",\"port\":443,\"id\":\"" + Id +
        "\",\"encryption\":\"none\"},\"streamSettings\":{\"security\":\"tls\"," + stream + "}}";

    private static Server Restore(Server node) => ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();

    [TestMethod]
    [DataRow("ws", "wsSettings")]
    [DataRow("httpupgrade", "httpupgradeSettings")]
    [DataRow("xhttp", "xhttpSettings")]
    [DataRow("splithttp", "splithttpSettings")]
    public void XrayTlsUsesTheDestinationAndKeepsTheExplicitRequestHost(string network, string options)
    {
        var stream = $"\"network\":\"{network}\",\"{options}\":{{\"host\":\"front.example\",\"path\":\"/api\"}}";
        var node = Restore(ShareLink.ParseText(Outbound(stream + ",\"tlsSettings\":{\"verifyPeerCertByName\":\"dial.example\"}")).Single());
        Assert.AreEqual("front.example", node.RequestHost);
        Assert.AreEqual("dial.example", node.Sni);
        Assert.AreEqual("dial.example", MihomoConfig.BuildProxy(node, "192.0.2.1")["servername"]);
        Assert.AreEqual("dial.example", V2rayConfigUtils.GenerateOutbound(node, serverAddress: "192.0.2.1").streamSettings.tlsSettings.serverName);
        var explicitName = ShareLink.ParseText(Outbound(stream + ",\"tlsSettings\":{\"serverName\":\"sni.example\"}")).Single();
        Assert.AreEqual("sni.example", explicitName.Sni);
        Assert.IsEmpty(ShareLink.ParseText(Outbound(stream + ",\"tlsSettings\":{\"verifyPeerCertByName\":\"front.example\"}")));
    }

    [TestMethod]
    public void XrayWebSocketFallbackHostDoesNotPutIpv6BracketsInTheTlsName()
    {
        var input = Outbound("\"network\":\"ws\"").Replace("dial.example", "[2001:db8::1]");
        var node = Restore(ShareLink.ParseText(input).Single());
        Assert.AreEqual("[2001:db8::1]", node.RequestHost);
        Assert.AreEqual("2001:db8::1", node.Sni);
        Assert.AreEqual("2001:db8::1", MihomoConfig.BuildProxy(node, node.Address)["servername"]);
    }

    [TestMethod]
    public void H2ClashHostRemainsSeparateFromServerName()
    {
        var input = "proxies: [{name: h2, type: vless, server: dial.example, port: 443, uuid: " + Id +
            ", network: h2, tls: true, h2-opts: {host: [front.example, other.example], path: /api}}]";
        var node = Restore(ShareLink.ParseText(input).Single());
        Assert.AreEqual("front.example,other.example", node.RequestHost);
        Assert.AreEqual("dial.example", MihomoConfig.BuildProxy(node, "192.0.2.1")["servername"]);
        var explicitName = ShareLink.ParseText(input.Replace("tls: true", "tls: true, servername: sni.example")).Single();
        Assert.AreEqual("sni.example", explicitName.Sni);
    }

    [TestMethod]
    [DataRow("h2")]
    [DataRow("xhttp")]
    public void ClashUsesBareIpv6AddressForTlsEvenWhenHostIsDifferent(string network)
    {
        var yaml = "proxies: [{name: sample, type: vless, server: '[2001:db8::1]', port: 443, uuid: " + Id +
            ", network: " + network + ", tls: true, " + network + "-opts: {host: front.example, path: /api}}]";
        var node = ShareLink.ParseText(yaml).Single();
        foreach (var item in new[] { node, Restore(node) })
        {
            Assert.AreEqual("2001:db8::1", item.Address);
            Assert.AreEqual("front.example", item.RequestHost);
            Assert.AreEqual("2001:db8::1", MihomoConfig.BuildProxy(item, item.Address)["servername"]);
        }
    }

    [TestMethod]
    [DataRow("tcp", "tcpSettings")]
    [DataRow("raw", "rawSettings")]
    public void XrayHttpCamouflageKeepsPathsAndHeaderAlternatives(string network, string settings)
    {
        var request = """
            {"version":"1.1","method":"POST","path":["/a,b","/two"],
             "headers":{"Host":"front.example,other.example","X-Test":["one,two","three"],"Cookie":"a=1; b=2"}}
            """;
        var source = Outbound($"\"network\":\"{network}\",\"{settings}\":{{\"header\":{{\"type\":\"http\",\"request\":" + request + "}}");
        var node = Restore(ShareLink.ParseText(source).Single());
        Assert.AreEqual("dial.example", node.Sni);
        Assert.AreEqual("POST", node.ProtoExtra.TcpHttpMethod);
        Assert.AreEqual("front.example,other.example", node.RequestHost);
        Assert.AreEqual("/a,b", node.Path);
        Assert.AreEqual("/two", node.ProtoExtra.TcpHttpExtraPaths);
        var proxy = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(node, node.Address)).GetProperty("http-opts");
        Assert.AreEqual("one,two", proxy.GetProperty("headers").GetProperty("X-Test")[0].GetString());
        Assert.AreEqual("a=1; b=2", proxy.GetProperty("headers").GetProperty("Cookie")[0].GetString());
        var generated = V2rayConfigUtils.GenerateOutbound(node);
        var reimport = ShareLink.ParseText(JsonSerializer.Serialize(generated, Netch.Global.NewCustomJsonSerializerOptions())).Single();
        var headers = JsonSerializer.SerializeToElement(V2rayConfigUtils.GenerateOutbound(reimport).streamSettings.tcpSettings.header.request)
            .GetProperty("headers");
        Assert.AreEqual("front.example", headers.GetProperty("Host")[0].GetString());
        Assert.AreEqual("other.example", headers.GetProperty("Host")[1].GetString());
        Assert.AreEqual("three", headers.GetProperty("X-Test")[1].GetString());
    }

    [TestMethod]
    public void XrayDirectXhttpFieldsUseNestedExtraPrecedence()
    {
        const string direct = """
            "network":"xhttp","xhttpSettings":{"path":"/a","mode":"packet-up",
            "headers":{"X-Test":"abc"},"xPaddingBytes":"100-200","noGRPCHeader":true,"xmux":{"maxConnections":3}}
            """;
        var node = Restore(ShareLink.ParseText(Outbound(direct)).Single());
        var options = JsonSerializer.SerializeToElement(V2rayConfigUtils.GenerateOutbound(node).streamSettings.xhttpSettings.extra);
        Assert.AreEqual("100-200", options.GetProperty("xPaddingBytes").GetString());
        Assert.AreEqual("abc", options.GetProperty("headers").GetProperty("X-Test").GetString());
        Assert.IsTrue(options.GetProperty("noGRPCHeader").GetBoolean());
        Assert.AreEqual(3, options.GetProperty("xmux").GetProperty("maxConnections").GetInt32());
        var mixed = Outbound(direct[..^1] + ",\"extra\":{\"xPaddingBytes\":\"20-40\",\"noGRPCHeader\":false}}");
        var stream = V2rayConfigUtils.GenerateOutbound(ShareLink.ParseText(mixed).Single()).streamSettings.xhttpSettings;
        Assert.AreEqual("/a", stream.path);
        Assert.AreEqual("packet-up", stream.mode);
        var nested = JsonSerializer.SerializeToElement(stream.extra);
        Assert.AreEqual("20-40", nested.GetProperty("xPaddingBytes").GetString());
        Assert.IsFalse(nested.GetProperty("noGRPCHeader").GetBoolean());
        Assert.IsFalse(nested.TryGetProperty("headers", out _));
        Assert.IsFalse(nested.TryGetProperty("xmux", out _));
    }

    [TestMethod]
    public void XrayExtensionTypesAndModeRestrictionsApplyToDirectAndNestedOptions()
    {
        var invalid = new[]
        {
            """ "noSSEHeader":"false" """, """ "xPaddingObfsMode":1 """, """ "serverMaxHeaderBytes":-1 """,
            """ "serverMaxHeaderBytes":2147483648 """, """ "scMaxBufferedPosts":"12" """, """ "xPaddingKey":false """,
            """ "scMaxEachPostBytes":"bad" """, """ "scMinPostsIntervalMs":"-1-" """, """ "scStreamUpServerSecs":[] """,
            """ "uplinkChunkSize":"2 - 4" """, """ "sessionIDLength":"bad" """, """ "sessionIDTable":"hex","sessionIDLength":7 """,
            """ "sessionIDTable":"非ASCII","sessionIDLength":32 """, """ "sessionIDTable":"number" """,
            """ "sessionIDPlacement":"body" """, """ "seqPlacement":"auto" """, """ "xPaddingPlacement":"path" """,
            """ "xPaddingMethod":"bad" """, """ "uplinkDataPlacement":"query" """,
            """ "uplinkDataPlacement":"header" """, """ "uplinkDataPlacement":"cookie" """, """ "uplinkHTTPMethod":"get" """
        };
        foreach (var options in invalid)
        {
            var direct = Outbound("\"network\":\"xhttp\",\"xhttpSettings\":{\"mode\":\"auto\"," + options + "}");
            var uri = "vless://" + Id + "@dial.example:443?security=tls&type=xhttp&mode=stream-up&extra=" +
                Uri.EscapeDataString("{" + options + "}");
            Assert.IsEmpty(ShareLink.ParseText(direct), options);
            Assert.IsEmpty(ShareLink.ParseText(uri), options);
        }
    }

    [TestMethod]
    public void XrayPacketUpSupportsSignedRangesSessionTablesAndExtendedOptions()
    {
        const string stream = """
            "network":"xhttp","xhttpSettings":{"mode":"packet-up","xPaddingObfsMode":true,"xPaddingPlacement":"queryInHeader",
            "xPaddingMethod":"tokenish","sessionIDPlacement":"header","sessionIDTable":"hex","sessionIDLength":"7-8",
            "seqPlacement":"cookie","uplinkDataPlacement":"header","uplinkHTTPMethod":"GET","noSSEHeader":false,
            "scMaxEachPostBytes":"-1-10","scMinPostsIntervalMs":"30-5","scStreamUpServerSecs":-1,"scMaxBufferedPosts":3000000000,
            "serverMaxHeaderBytes":4096,"xPaddingBytes":"200-100","xmux":{"maxConcurrency":"-2--1"}}
            """;
        var node = Restore(ShareLink.ParseText(Outbound(stream)).Single());
        Assert.AreEqual(CoreSelector.CoreKind.Xray, CoreSelector.SelectCore(node));
        var options = JsonSerializer.SerializeToElement(V2rayConfigUtils.GenerateOutbound(node).streamSettings.xhttpSettings.extra);
        Assert.AreEqual("GET", options.GetProperty("uplinkHTTPMethod").GetString());
        Assert.AreEqual("7-8", options.GetProperty("sessionIDLength").GetString());
        Assert.AreEqual("-1-10", options.GetProperty("scMaxEachPostBytes").GetString());
        Assert.AreEqual("200-100", options.GetProperty("xPaddingBytes").GetString());
        Assert.AreEqual("-2--1", options.GetProperty("xmux").GetProperty("maxConcurrency").GetString());

        var auto = Outbound(""" "network":"xhttp","xhttpSettings":{"mode":"","extra":{"futureExtension":1}} """);
        var unknown = ShareLink.ParseText(auto).Single();
        Assert.AreEqual("auto", unknown.HeaderType);
        StringAssert.Contains(unknown.Extra, "futureExtension");
    }

    [TestMethod]
    public void XrayPrefersMethodAndRealityPasswordWhenBothAliasesAreSet()
    {
        const string key = "6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var ws = Outbound("""
            "network":"quic","method":"ws","wsSettings":{"path":"/test"}
            """);
        var node = ShareLink.ParseText(ws).Single();
        Assert.AreEqual("ws", node.Network);
        Assert.AreEqual("/test", node.Path);
        var reality = Outbound("""
            "network":"tcp","method":"tcp","realitySettings":{
                "publicKey":"old","password":"6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}
            """).Replace("\"security\":\"tls\"", "\"security\":\"reality\"");
        Assert.AreEqual(key, ShareLink.ParseText(reality).Single().PublicKey);
    }

    [TestMethod]
    public void XhttpDownloadStreamChecksTheEffectiveTransportAndSecurity()
    {
        static string WithDownload(string settings) => Outbound(
            "\"network\":\"xhttp\",\"xhttpSettings\":{\"mode\":\"packet-up\",\"downloadSettings\":" + settings + "}");
        foreach (var invalid in new[]
                 {
                     """{"network":"h2"}""", """{"network":"h3"}""", """{"network":"tcp","method":"quic"}""",
                     """{"method":true}""", """{"port":"443"}""", """{"security":"xtls"}""",
                     """{"security":"tls","tlsSettings":{"fingerprint":"bad"}}""",
                     """{"security":"reality","realitySettings":{}}""",
                     """{"security":"reality","realitySettings":{"publicKey":"6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","shortId":"abc"}}""",
                     """{"network":"ws","security":"reality","realitySettings":{"password":"6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}}"""
                 })
        {
            var mixed = "[" + WithDownload(invalid) + "," + WithDownload("{}") + "]";
            Assert.HasCount(1, ShareLink.ParseText(mixed, out var skipped), invalid);
            Assert.AreEqual(1, skipped);
        }

        foreach (var valid in new[]
                 {
                     """{"network":"quic","method":"WS","security":"TLS","tlsSettings":{"fingerprint":"HelloChrome_120_PQ"}}""",
                     """{"network":"grpc","security":"reality","realitySettings":{"password":"6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","shortId":"aa"}}""",
                     """{"security":"none","tlsSettings":{"fingerprint":"ignored"}}"""
                 })
        {
            var node = Restore(ShareLink.ParseText(WithDownload(valid)).Single());
            var extra = JsonSerializer.SerializeToElement(V2rayConfigUtils.GenerateOutbound(node).streamSettings.xhttpSettings.extra);
            Assert.AreEqual(valid, extra.GetProperty("downloadSettings").GetRawText());
        }
    }

    [TestMethod]
    [DataRow("none", false)]
    [DataRow("unknown", false)]
    [DataRow("HelloChrome_Auto", true)]
    [DataRow("randomizednoalpn", true)]
    [DataRow("unsafe", true)]
    public void XrayChecksExplicitTlsFingerprints(string fingerprint, bool valid)
    {
        const string prefix = "vless://" + Id + "@dial.example:443?type=xhttp&security=tls&mode=packet-up&extra=%7B%22noSSEHeader%22%3Atrue%7D&fp=";
        Assert.AreEqual(valid, ShareLink.ParseText(prefix + fingerprint).Count == 1);
        Assert.IsFalse(XrayStreamOptions.IsValidFingerprint("unsafe", reality: true));
    }

    [TestMethod]
    public void StreamOneCannotUseSeparateDownloadSettingsAcrossImportFormats()
    {
        const string extra = """{"downloadSettings":{"address":"cdn.example","port":443}}""";
        var uri = "vless://" + Id + "@dial.example:443?security=tls&type=xhttp&mode=stream-one&extra=" +
            Uri.EscapeDataString(extra);
        Assert.IsEmpty(ShareLink.ParseText(uri));
        var node = ShareLink.ParseText(uri.Replace("stream-one", "packet-up")).Single();
        Assert.IsNotNull(V2rayConfigUtils.GenerateOutbound(node));
        node.HeaderType = "stream-one";
        Assert.ThrowsExactly<MessageException>(() => V2rayConfigUtils.GenerateOutbound(node));
        Assert.ThrowsExactly<MessageException>(() => MihomoConfig.BuildProxy(node, node.Address));
        Assert.IsEmpty(ShareLink.ParseText(ShareLink.GetNetchLink(node)));
    }

    [TestMethod]
    public void InvalidXraySettingsDoNotHideValidSiblings()
    {
        var inputs = new[]
        {
            """ "network":"xhttp","xhttpSettings":{"headers":{"Host":"ambiguous"}}""",
            """ "network":"xhttp","xhttpSettings":{"downloadSettings":{"sockopt":{"dialerProxy":"hop"}}}""",
            """ "network":"xhttp","xhttpSettings":{"xPaddingBytes":"bad"}""",
            """ "network":"xhttp","xhttpSettings":{"mode":"stream-one","downloadSettings":{"address":"cdn.example","port":443}}""",
            """ "network":"xhttp","xhttpSettings":{"mode":"stream-one","extra":{"DownloadSettings":{}}}""",
            """ "network":"xhttp","xhttpSettings":{"downloadSettings":"bad"}""",
            """ "network":"xhttp","xhttpSettings":{"unknownKey":1,"extra":{"noGRPCHeader":true}}""",
            """ "network":"tcp","tcpSettings":{"header":{"type":"http","request":{"version":"1.0"}}}""",
            """ "network":"tcp","tcpSettings":{"header":{"type":"http","request":{"headers":{"Cookie":"a=1\nOther: bad"}}}}""",
            """ "network":"tcp","tcpSettings":{"header":{"type":"http","request":{"path":["/a\nb"]}}}""",
            """ "network":"tcp","tcpSettings":{"header":{"type":"http","request":{"method":"GET","extra":"ignored"}}}"""
        };
        var valid = Outbound("\"network\":\"tcp\"");
        var entries = "[" + string.Join(",", inputs.Select(Outbound).Append(valid)) + "]";
        var nodes = ShareLink.ParseText(entries, out var skipped);
        Assert.HasCount(1, nodes);
        Assert.AreEqual(inputs.Length, skipped);
    }

    [TestMethod]
    [DataRow("", true, "zero")]
    [DataRow("auto", true, "zero")]
    [DataRow(null, true, "zero")]
    [DataRow("aes-128-gcm", true, "aes-128-gcm")]
    [DataRow("auto", false, "auto")]
    [DataRow(null, false, "auto")]
    public void SingBoxVmessResolvesAutoCipherOnlyWithTls(string security, bool tls, string expected)
    {
        var json = JsonSerializer.Serialize(new
        {
            type = "vmess", server = "node.example", server_port = 443, uuid = Id, security, tls = new { enabled = tls }
        }, Netch.Global.NewCustomJsonSerializerOptions());
        var node = Restore(ShareLink.ParseText(json).Single());
        Assert.AreEqual(expected, node.ProtoExtra.VmessSecurity);
        Assert.AreEqual(expected, MihomoConfig.BuildProxy(node, node.Address)["cipher"]);
    }
}
