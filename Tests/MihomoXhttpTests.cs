using System;
using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public sealed class MihomoXhttpTests
{
    private const string Id = "12345678-1234-4321-b123-123456789abc";
    private const string Profile = """
        headers: &headers {X_Trace: t, Cookie: 'a=b; c=d'}
        reuse: &reuse {max-connections: 3, h-keep-alive-period: 15}
        proxies:
          - type: vless
            name: Test
            server: node.example
            port: 443
            uuid: 12345678-1234-4321-b123-123456789abc
            tls: true
            network: xhttp
            xhttp-opts:
              path: /api
              host: web.example
              mode: packet-up
              headers: {<<: *headers, X_Trace: client}
              no-grpc-header: true
              x-padding-bytes: 100-300
              reuse-settings:
                <<: *reuse
                c-max-reuse-times: 10-15
                h-max-request-times: 100
                h-max-reusable-secs: 1800-3600
        """;

    [TestMethod]
    public void NativeXhttpSurvivesSharingAndBothCoreBuilders()
    {
        var node = ShareLink.ParseText(Profile).Single();
        var restored = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
        var mihomo = MihomoConfig.BuildProxy(restored, restored.Address);
        var reimport = ShareLink.ParseText(JsonSerializer.Serialize(new { proxies = new[] { mihomo } })).Single();
        foreach (var item in new[] { node, restored, reimport })
        {
            Assert.AreEqual(CoreSelector.CoreKind.Mihomo, CoreSelector.SelectCore(item));
            var proxy = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(item, "192.0.2.1"));
            Assert.AreEqual("node.example", proxy.GetProperty("servername").GetString());
            var options = proxy.GetProperty("xhttp-opts");
            Assert.AreEqual("web.example", options.GetProperty("host").GetString());
            Assert.AreEqual("/api", options.GetProperty("path").GetString());
            Assert.AreEqual("packet-up", options.GetProperty("mode").GetString());
            Assert.AreEqual("client", options.GetProperty("headers").GetProperty("X_Trace").GetString());
            Assert.AreEqual("a=b; c=d", options.GetProperty("headers").GetProperty("Cookie").GetString());
            Assert.IsTrue(options.GetProperty("no-grpc-header").GetBoolean());
            Assert.AreEqual("100-300", options.GetProperty("x-padding-bytes").GetString());
            var reuse = options.GetProperty("reuse-settings");
            Assert.AreEqual("3", reuse.GetProperty("max-connections").GetString());
            Assert.AreEqual(15, reuse.GetProperty("h-keep-alive-period").GetInt32());
            Assert.AreEqual("10-15", reuse.GetProperty("c-max-reuse-times").GetString());
            Assert.AreEqual("100", reuse.GetProperty("h-max-request-times").GetString());
            Assert.AreEqual("1800-3600", reuse.GetProperty("h-max-reusable-secs").GetString());
            var xray = V2rayConfigUtils.GenerateOutbound(item).streamSettings.xhttpSettings;
            var extra = JsonSerializer.SerializeToElement(xray.extra);
            Assert.AreEqual("100-300", extra.GetProperty("xPaddingBytes").GetString());
            Assert.IsTrue(extra.GetProperty("noGRPCHeader").GetBoolean());
            Assert.AreEqual("3", extra.GetProperty("xmux").GetProperty("maxConnections").GetString());
            Assert.ThrowsExactly<MessageException>(() => SingboxController.BuildProxy(item));
        }
    }

    [TestMethod]
    public void RebuildingEditedXhttpNodesKeepsPreviousOutputsIndependent()
    {
        var node = ShareLink.ParseText(Profile).Single();
        var original = node.Extra;
        var first = MihomoConfig.BuildProxy(node, node.Address);
        var second = MihomoConfig.BuildProxy(node, node.Address);
        Assert.AreNotSame(first["xhttp-opts"], second["xhttp-opts"]);
        Assert.AreEqual(original, node.Extra);

        node.Path = "/edited";
        node.RequestHost = "new.example";
        node.HeaderType = "stream-up";
        node.Extra = """{"noGRPCHeader":false}""";
        var edited = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(node, node.Address)["xhttp-opts"]);
        var previous = JsonSerializer.SerializeToElement(first["xhttp-opts"]);
        Assert.AreEqual("/api", previous.GetProperty("path").GetString());
        Assert.AreEqual("web.example", previous.GetProperty("host").GetString());
        Assert.AreEqual("packet-up", previous.GetProperty("mode").GetString());
        Assert.IsTrue(previous.GetProperty("no-grpc-header").GetBoolean());
        Assert.AreEqual("/edited", edited.GetProperty("path").GetString());
        Assert.AreEqual("new.example", edited.GetProperty("host").GetString());
        Assert.AreEqual("stream-up", edited.GetProperty("mode").GetString());
        Assert.IsFalse(edited.GetProperty("no-grpc-header").GetBoolean());
    }

    [TestMethod]
    public void XrayKeepsOpaqueExtensionKeysAndRejectsRepeatedProperties()
    {
        var node = ShareLink.ParseText(Profile).Single();
        node.Extra = """{"Future":{"x":1,"X":2},"future":false,"uplinkHTTPMethod":"GET"}""";
        Assert.AreEqual(CoreSelector.CoreKind.Xray, CoreSelector.SelectCore(node));
        var outbound = V2rayConfigUtils.GenerateOutbound(node);
        node.HeaderType = "stream-up";
        Assert.ThrowsExactly<MessageException>(() => V2rayConfigUtils.GenerateOutbound(node));
        node.Extra = """{"Future":{"x":1,"x":2}}""";
        Assert.ThrowsExactly<MessageException>(() => V2rayConfigUtils.GenerateOutbound(node));

        var extra = JsonSerializer.SerializeToElement(outbound.streamSettings.xhttpSettings.extra);
        Assert.AreEqual(1, extra.GetProperty("Future").GetProperty("x").GetInt32());
        Assert.AreEqual(2, extra.GetProperty("Future").GetProperty("X").GetInt32());
        Assert.IsFalse(extra.GetProperty("future").GetBoolean());
    }

    [TestMethod]
    public void RequestHostDoesNotReplaceTheTlsNameWhenThereAreNoOtherExtensions()
    {
        var node = ShareLink.ParseText("proxies: [{type: vless, name: a, server: dial.example, port: 443, uuid: " + Id +
            ", tls: true, network: xhttp, xhttp-opts: {host: web.example}}]").Single();
        var restored = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
        Assert.AreEqual("web.example", restored.RequestHost);
        Assert.AreEqual("dial.example", MihomoConfig.BuildProxy(restored, "192.0.2.1")["servername"]);
    }

    [TestMethod]
    public void NativeOptionsMergeWithExtraWithoutLosingXrayExtensions()
    {
        var mixed = Profile + "\n      extra: {noGRPCHeader: true, xmux: {maxConnections: 3}, scMaxEachPostBytes: 10000}";
        var node = ShareLink.ParseText(mixed).Single();
        Assert.AreEqual(CoreSelector.CoreKind.Xray, CoreSelector.SelectCore(node));
        var restored = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
        var extra = JsonSerializer.SerializeToElement(V2rayConfigUtils.GenerateOutbound(restored).streamSettings.xhttpSettings.extra);
        Assert.AreEqual(10000, extra.GetProperty("scMaxEachPostBytes").GetInt32());
        Assert.AreEqual(15, extra.GetProperty("xmux").GetProperty("hKeepAlivePeriod").GetInt32());
        Assert.ThrowsExactly<MessageException>(() => MihomoConfig.BuildProxy(restored, restored.Address));
        Assert.IsEmpty(ShareLink.ParseText(Profile + "\n      extra: {noGRPCHeader: false}"));
        Assert.IsEmpty(ShareLink.ParseText(Profile + "\n      extra: {headers: {x_trace: other}}"));
    }

    [TestMethod]
    public void NativeAndMixedCaseExtraRangesMergeByValueAndKeepHeaderNames()
    {
        var yaml = Profile.Replace("100-300", "'0100 - 0300'") +
            "\n      extra: {XPaddingBytes: ' 100 - 300 ', NoGrpcHeader: true, Headers: {X_Client: demo}, XMUX: {MaxConnections: '003', HKeepAlivePeriod: 15}}";
        var node = ShareLink.ParseText(yaml).Single();
        var restored = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
        Assert.AreEqual(CoreSelector.CoreKind.Mihomo, CoreSelector.SelectCore(restored));
        var options = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(restored, restored.Address)).GetProperty("xhttp-opts");
        Assert.AreEqual("100-300", options.GetProperty("x-padding-bytes").GetString());
        Assert.AreEqual("demo", options.GetProperty("headers").GetProperty("X_Client").GetString());
        Assert.AreEqual("client", options.GetProperty("headers").GetProperty("X_Trace").GetString());
        Assert.IsTrue(options.GetProperty("no-grpc-header").GetBoolean());
        Assert.AreEqual("3", options.GetProperty("reuse-settings").GetProperty("max-connections").GetString());
        var xray = JsonSerializer.SerializeToElement(V2rayConfigUtils.GenerateOutbound(restored).streamSettings.xhttpSettings.extra);
        Assert.AreEqual("100-300", xray.GetProperty("XPaddingBytes").GetString());
        Assert.AreEqual("3", xray.GetProperty("XMUX").GetProperty("MaxConnections").GetString());
    }

    [TestMethod]
    public void LeadingZeroRangesRespectCoreSpecificLimits()
    {
        var native = ShareLink.ParseText(Profile.Replace("100-300", "'00 - 010'")).Single();
        Assert.AreEqual(CoreSelector.CoreKind.Mihomo, CoreSelector.SelectCore(native));
        var options = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(native, native.Address)).GetProperty("xhttp-opts");
        Assert.AreEqual("0-10", options.GetProperty("x-padding-bytes").GetString());
        Assert.ThrowsExactly<MessageException>(() => V2rayConfigUtils.GenerateOutbound(native));
        var zero = ShareLink.ParseText(Profile + "\n        max-concurrency: '00-00'").Single();
        Assert.IsNotNull(V2rayConfigUtils.GenerateOutbound(zero));
    }

    [TestMethod]
    public void CoreSpecificReuseLimitsDoNotSilentlyDisappear()
    {
        var both = ShareLink.ParseText(Profile + "\n        max-concurrency: 8").Single();
        var proxy = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(both, both.Address));
        Assert.AreEqual("8", proxy.GetProperty("xhttp-opts").GetProperty("reuse-settings").GetProperty("max-concurrency").GetString());
        Assert.ThrowsExactly<MessageException>(() => V2rayConfigUtils.GenerateOutbound(both));
        var xray = ShareLink.ParseText("vless://" + Id + "@node.example:443?type=xhttp&security=tls&extra=" +
            Uri.EscapeDataString("""{"xmux":{"maxConcurrency":-1}}""")).Single();
        Assert.AreEqual(CoreSelector.CoreKind.Xray, CoreSelector.SelectCore(xray));
        Assert.ThrowsExactly<MessageException>(() => MihomoConfig.BuildProxy(xray, xray.Address));
    }

    [TestMethod]
    [DataRow("x-padding-bytes: 80-50")]
    [DataRow("x-padding-bytes: nope")]
    [DataRow("headers: {Cookie: [bad]}")]
    [DataRow("headers: {Host: other.example}")]
    [DataRow("headers: {X: \"demo\\nInjected: bad\"}")]
    [DataRow("no-grpc-header: invalid")]
    [DataRow("reuse-settings: {unsupported: 1}")]
    [DataRow("reuse-settings: {max-connections: -1}")]
    [DataRow("reuse-settings: {h-keep-alive-period: bad}")]
    [DataRow("download-settings: {certificate: /missing.pem}")]
    [DataRow("headers: {X: demo}, extra: {downloadSettings: {sockopt: {dialerProxy: other}}}")]
    [DataRow("headers: {X: demo}, extra: {Headers: {Host: other.example}}")]
    [DataRow("headers: {X: demo}, extra: {Headers: {x: other}}")]
    [DataRow("x-padding-bytes: 80, extra: {XPaddingBytes: 81}")]
    [DataRow("reuse-settings: {max-connections: 3}, extra: {XMUX: {MaxConnections: 8}}")]
    public void InvalidNativeXhttpSkipsOnlyThatNode(string options)
    {
        var yaml = "proxies:\n  - {name: bad, type: vless, server: node.example, port: 443, uuid: " + Id +
            ", network: xhttp, xhttp-opts: {" + options + "}}\n  - {name: good, type: socks5, server: node.example, port: 1080}";
        Assert.AreEqual("good", ShareLink.ParseText(yaml, out var skipped).Single().Remarks);
        Assert.AreEqual(1, skipped);
    }

    [TestMethod]
    [DataRow("{\"xPaddingBytes\":true}")]
    [DataRow("{\"xPaddingBytes\":\"bad\"}")]
    [DataRow("{\"noGRPCHeader\":\"yes\"}")]
    [DataRow("{\"headers\":{\"X-Test\":[1]}}")]
    [DataRow("{\"xmux\":{\"hKeepAlivePeriod\":\"10\"}}")]
    [DataRow("{\"xmux\":{\"maxConnections\":4,\"maxConcurrency\":8}}")]
    [DataRow("{\"XPaddingBytes\":false}")]
    [DataRow("{\"xPaddingBytes\":\"00-10\"}")]
    [DataRow("{\"xPaddingBytes\":\"1 - 2\"}")]
    [DataRow("{\"xmux\":{\"maxConcurrency\":\"1 - 2\"}}")]
    [DataRow("{\"xmux\":{\"maxConnections\":\" -1 \"}}")]
    [DataRow("{\"Xmux\":{\"MaxConnections\":4,\"MaxConcurrency\":8}}")]
    [DataRow("{\"xmux\":{\"maxConnections\":2,\"MaxConnections\":3}}")]
    [DataRow("{\"xPaddingBytes\":100,\"XpaddingBytes\":200}")]
    [DataRow("{\"noGRPCHeader\":true,\"NoGrpcHeader\":false}")]
    [DataRow("{\"Headers\":{\"HOST\":\"other.example\"}}")]
    public void InvalidVmessXhttpObjectDoesNotReachXray(string options)
    {
        var qr = $$"""{"add":"node.example","port":443,"id":"{{Id}}","net":"xhttp","tls":"tls","extra":{{options}}}""";
        Assert.IsEmpty(ShareLink.ParseText("vmess://" + ShareLink.URLSafeBase64Encode(qr)));
    }
}
