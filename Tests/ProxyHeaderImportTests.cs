using System;
using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public sealed class ProxyHeaderImportTests
{
    private const string Cookie = "a=b; c=d|e; X-Fake: literal";

    private static Server Restore(Server node) => ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();

    [TestMethod]
    public void HttpImportsPreserveSingleHeaderBoundariesAcrossAllCores()
    {
        foreach (var text in new[]
        {
            $"proxies: [{{type: http, name: h, server: proxy.example, port: 8080, headers: {{Cookie: '{Cookie}'}}}}]",
            "http://proxy.example:8080?headers=" + Uri.EscapeDataString("Cookie: " + Cookie),
            JsonSerializer.Serialize(new { type = "http", server = "proxy.example", server_port = 8080, headers = new { Cookie } }),
            JsonSerializer.Serialize(new { protocol = "http", settings = new { address = "proxy.example", port = 8080, headers = new { Cookie } } })
        })
        {
            var node = ShareLink.ParseText(text).Single();
            foreach (var item in new[] { node, Restore(node) })
            {
                var mh = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(item, item.Address)).GetProperty("headers");
                Assert.AreEqual(Cookie, mh.EnumerateObject().Single().Value.GetString());
                var sb = JsonSerializer.SerializeToElement(SingboxController.BuildProxy(item)).GetProperty("headers");
                Assert.AreEqual(Cookie, sb.GetProperty("Cookie").EnumerateArray().Single().GetString());
                var xr = V2rayConfigUtils.GenerateOutbound(item);
                Assert.AreEqual(Cookie, xr.settings.headers.Single().Value);
                var restored = ShareLink.ParseText(JsonSerializer.Serialize(xr, Netch.Global.NewCustomJsonSerializerOptions())).Single();
                Assert.AreEqual(Cookie, ProxyHeaders.Parse(restored.ProtoExtra.HttpHeaders)["Cookie"].Single());
            }
        }
    }

    [TestMethod]
    public void MasqueImportsKeepLiteralSemicolonsAndPipes()
    {
        foreach (var text in new[]
        {
            "masque://u:p@proxy.example:443?headers=" + Uri.EscapeDataString("Cookie=" + Cookie),
            $"proxies: [{{type: masque, name: m, server: proxy.example, port: 443, username: u, password: p, headers: {{Cookie: '{Cookie}'}}}}]",
            JsonSerializer.Serialize(new
            {
                type = "masque-client", server = "proxy.example", server_port = 443,
                username = "u", password = "p", tls = new { enabled = true }, headers = new { Cookie }
            })
        })
        {
            var node = Restore(ShareLink.ParseText(text).Single());
            var headers = JsonSerializer.SerializeToElement(SingboxController.BuildProxy(node)).GetProperty("headers");
            Assert.AreEqual(Cookie, headers.GetProperty("Cookie")[0].GetString());
            var masque = V2rayConfigUtils.GenerateOutbound(node).streamSettings.masqueSettings;
            Assert.AreEqual(Cookie, masque.headers["Cookie"]);
            Assert.IsFalse(masque.headers.ContainsKey("X-Fake"));
        }
    }

    [TestMethod]
    public void LegacyMasqueHeaderSeparatorsRoundTripWithoutSplittingCookiePairs()
    {
        var legacy = ShareLink.ParseText("masque://u:p@proxy.example:443/").Single();
        legacy.ProtoExtra.MasqueHeaders = "X-A: one;Cookie: a=1; b=2|X-B: two;bad name: literal|tail";
        foreach (var item in new[] { legacy, Restore(legacy) })
        {
            var headers = ProxyHeaders.Parse(item.ProtoExtra.MasqueHeaders);
            Assert.HasCount(3, headers);
            Assert.AreEqual("one", headers["X-A"].Single());
            Assert.AreEqual("a=1; b=2", headers["Cookie"].Single());
            Assert.AreEqual("two;bad name: literal|tail", headers["X-B"].Single());
        }
        var multiple = ProxyHeaders.Parse("X-A: one|X-A: two;X-B: three");
        CollectionAssert.AreEqual(new[] { "one", "two" }, multiple["X-A"]);
        Assert.AreEqual("three", multiple["X-B"].Single());
    }

    [TestMethod]
    public void EditingAStoredProxyKeepsLegacyHeadersAndNewCookieValuesSeparate()
    {
        foreach (var uri in new[] { "masque://u:p@proxy.example:443/", "http://proxy.example:8080" })
        {
            var node = ShareLink.ParseText(uri).Single();
            var extra = node.ProtoExtra;
            string EditAndSave(string value)
            {
                var text = ProxyHeaders.ExpandLegacyLines(value).Trim();
                if (node is HttpServer) extra.HttpHeaders = text;
                else extra.MasqueHeaders = text;
                ServerEditorHelper.PrepareForSave(node);
                return node is HttpServer ? extra.HttpHeaders : extra.MasqueHeaders;
            }
            var legacy = ProxyHeaders.Parse(EditAndSave("X-A: one;Cookie: a=1; b=2|X-B: two"));
            Assert.HasCount(3, legacy);
            Assert.AreEqual("a=1; b=2", legacy["Cookie"].Single());
            var modern = ProxyHeaders.Parse(EditAndSave($"Cookie: {Cookie}\n"));
            Assert.AreEqual(Cookie, modern.Single().Value.Single());
        }
    }

    [TestMethod]
    public void XrayProxyHeadersBelongToSettingsAndPreserveFlatAndNestedCredentials()
    {
        foreach (var settings in new[]
        {
            "\"address\":\"proxy.example\",\"port\":8080,\"user\":\"a\",\"pass\":\"b\"",
            "\"servers\":[{\"address\":\"proxy.example\",\"port\":8080,\"users\":[{\"user\":\"a\",\"pass\":\"b\"}]}]"
        })
        {
            var text = "{\"protocol\":\"http\",\"settings\":{" + settings + ",\"headers\":{\"X-Key\":\"value {literal}\"}}}";
            var node = ShareLink.ParseText(text).Single();
            var xr = V2rayConfigUtils.GenerateOutbound(node).settings;
            Assert.AreEqual("value {literal}", xr.headers["X-Key"]);
            Assert.AreEqual("a", xr.servers.Single().users.Single().user);
            Assert.AreEqual("b", xr.servers.Single().users.Single().pass);
        }
        var legacy = new HttpServer("proxy.example", 8080) { ProtoExtra = { HttpHeaders = "X-A: one;X-B: two|X-C: three" } };
        Assert.HasCount(3, V2rayConfigUtils.GenerateOutbound(legacy).settings.headers);
        legacy.ProtoExtra.HttpHeaders = "X-A: one\nX-A: two";
        Assert.ThrowsExactly<MessageException>(() => V2rayConfigUtils.GenerateOutbound(legacy));
        legacy.ProtoExtra.HttpHeaders = "X-A: {{ .Source }}";
        Assert.ThrowsExactly<MessageException>(() => V2rayConfigUtils.GenerateOutbound(legacy));
    }

    [TestMethod]
    public void MalformedProxyHeadersDoNotBecomeAdditionalHeaders()
    {
        var nodes = ShareLink.ParseText("""
            proxies:
              - {type: http, name: bad-key, server: a.example, port: 80, headers: {"X: key": test}}
              - {type: http, name: bad-value, server: a.example, port: 80, headers: {Cookie: "a=b\nInjected: 1"}}
              - {type: masque, name: bad-masque, server: a.example, port: 443, headers: {Cookie: "a=b\r\nInjected: 1"}}
              - {type: http, name: kept, server: a.example, port: 80}
            """, out var skipped);
        Assert.AreEqual("kept", nodes.Single().Remarks);
        Assert.AreEqual(3, skipped);
        foreach (var text in new[]
        {
            "https://proxy.example:443?headers=X%3A%20a%00b",
            "masque://user:password@proxy.example:443?headers=X%3A%20a%07b",
            """{"type":"http","server":"proxy.example","server_port":80,"headers":{"Cookie":"bad\nX: 1"}}""",
            """{"protocol":"http","settings":{"address":"proxy.example","port":80,"headers":{"X":"{{.Target}}"}}}""",
            """{"protocol":"http","settings":{"address":"proxy.example","port":80,"headers":{"X":["a","b"]}}}"""
        })
        {
            Assert.IsEmpty(ShareLink.ParseText(text, out skipped));
            Assert.AreEqual(1, skipped);
        }
    }
}
