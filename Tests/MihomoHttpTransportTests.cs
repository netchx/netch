using System;
using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Controllers;
using Netch.JsonConverter;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public sealed class MihomoHttpTransportTests
{
    private const string Id = "12345678-1234-4321-b123-123456789abc";
    private const string Vless = "vless://" + Id + "@dial.example:443?";

    private static JsonElement Proxy(Server node) =>
        JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(node, "192.0.2.1"));

    [TestMethod]
    [DataRow("vless")]
    [DataRow("vmess")]
    public void ClashHttpCamouflageKeepsIndependentHostPathsAndHeaderAlternatives(string type)
    {
        var yaml = $$"""
            common: &common
              User-Agent: [first, second]
              Cookie: 'a=1; b=2'
            proxies:
              - name: test
                server: dial.example
                type: {{type}}
                uuid: {{Id}}
                port: 443
                tls: true
                network: http
                http-opts:
                  method: POST
                  path: [/a, "/b,c", "/d?x=1&y=2"]
                  headers:
                    <<: *common
                    host: [one.example, two.example]
                    X_Trace: "abc:def"
            """;
        var node = ShareLink.ParseText(yaml).Single();
        Assert.AreEqual("tcp", node.Network);
        Assert.AreEqual("http", node.HeaderType);
        Assert.AreEqual("/a", node.Path);
        Assert.AreEqual("one.example,two.example", node.RequestHost);
        Assert.AreEqual("dial.example", node.Sni);
        var link = ShareLink.GetShareLink(node);
        StringAssert.StartsWith(link, "Netch://");
        var restored = ShareLink.ParseText(link).Single();
        var proxy = Proxy(restored);
        Assert.AreEqual("http", proxy.GetProperty("network").GetString());
        Assert.AreEqual("dial.example", proxy.GetProperty("servername").GetString());
        var options = proxy.GetProperty("http-opts");
        Assert.AreEqual("POST", options.GetProperty("method").GetString());
        CollectionAssert.AreEqual(new[] { "/a", "/b,c", "/d?x=1&y=2" }, options.GetProperty("path").Deserialize<string[]>());
        var headers = options.GetProperty("headers");
        CollectionAssert.AreEqual(new[] { "one.example", "two.example" }, headers.GetProperty("Host").Deserialize<string[]>());
        CollectionAssert.AreEqual(new[] { "first", "second" }, headers.GetProperty("User-Agent").Deserialize<string[]>());
        Assert.AreEqual("a=1; b=2", headers.GetProperty("Cookie")[0].GetString());
        Assert.AreEqual("abc:def", headers.GetProperty("X_Trace")[0].GetString());
        Assert.ThrowsExactly<MessageException>(() => SingboxController.BuildProxy(restored));
        var xray = JsonSerializer.SerializeToElement(V2rayConfigUtils.GenerateOutbound(restored).streamSettings.tcpSettings.header.request);
        Assert.AreEqual("POST", xray.GetProperty("method").GetString());
        Assert.IsTrue(JsonElement.DeepEquals(options.GetProperty("path"), xray.GetProperty("path")));
        foreach (var header in headers.EnumerateObject())
            Assert.IsTrue(JsonElement.DeepEquals(header.Value, xray.GetProperty("headers").GetProperty(header.Name)));
    }

    [TestMethod]
    public void LoadingOldSettingsSplitsLegacyPathsWithoutSplittingNewImports()
    {
        var legacy = new VLESSServer
        {
            Address = "dial.example", Port = 443, Password = Id, Network = "tcp", HeaderType = "http", Path = "/a,/b,/c"
        };
        var current = ShareLink.ParseText(Vless + "type=tcp&headerType=http&path=%2Fa%2Cb").Single();
        var settings = new Setting { Server = [legacy, current] };
        var json = Netch.Global.NewCustomJsonSerializerOptions();
        json.Converters.Add(new ServerConverterWithTypeDiscriminator());
        settings = JsonSerializer.Deserialize<Setting>(JsonSerializer.Serialize(settings, json), json);
        Configuration.CheckSetting(settings);
        Configuration.CheckSetting(settings);
        legacy = (VLESSServer)settings.Server[0];
        current = settings.Server[1];
        Assert.AreEqual("/a", legacy.Path);
        Assert.AreEqual("/b\n/c", legacy.ProtoExtra.TcpHttpExtraPaths);
        var req = V2rayConfigUtils.GenerateOutbound(legacy).streamSettings.tcpSettings.header.request;
        CollectionAssert.AreEqual(new[] { "/a", "/b", "/c" }, JsonSerializer.SerializeToElement(req).GetProperty("path").Deserialize<string[]>());
        Assert.AreEqual("/a,b", current.Path);
        Assert.AreEqual("", current.ProtoExtra.TcpHttpExtraPaths);
    }

    [TestMethod]
    [DataRow("/a,b")]
    [DataRow("/a\"b")]
    [DataRow("/c\\new")]
    [DataRow("/中文?x=1&y=2")]
    public void XrayUsesLiteralHttpPathsAndSeparatesTheTlsName(string path)
    {
        var link = Vless + "type=tcp&headerType=http&security=tls&host=front.example&path=" + Uri.EscapeDataString(path);
        var node = ShareLink.ParseText(link).Single();
        node.Sni = "";
        node.ProtoExtra.TcpHttpHeaders = "user-agent: Custom/1.0\nConnection: close\nX-Trace: a\"b";
        var stream = V2rayConfigUtils.GenerateOutbound(node).streamSettings;
        Assert.AreEqual("dial.example", stream.tlsSettings.serverName);
        var request = JsonSerializer.SerializeToElement(stream.tcpSettings.header.request);
        Assert.AreEqual("GET", request.GetProperty("method").GetString());
        Assert.AreEqual(path, request.GetProperty("path").EnumerateArray().Single().GetString());
        var headers = request.GetProperty("headers");
        Assert.AreEqual("Custom/1.0", headers.GetProperty("user-agent")[0].GetString());
        Assert.IsFalse(headers.TryGetProperty("User-Agent", out _));
        Assert.AreEqual("a\"b", headers.GetProperty("X-Trace")[0].GetString());
        Assert.AreEqual("close", headers.GetProperty("Connection")[0].GetString());
        Assert.AreEqual("front.example", headers.GetProperty("Host")[0].GetString());
        Assert.IsTrue(headers.TryGetProperty("Accept-Encoding", out _));
    }

    [TestMethod]
    [DataRow("vless", "tcp")]
    [DataRow("vmess", "raw")]
    public void TcpUriKeepsItsMethodWithoutChangingHttp2Links(string type, string network)
    {
        var raw = $"{type}://{Id}@dial.example:443?type={network}&headerType=HTTP&method=POST&host=front.example&path=%2Fa%252Fb&security=tls&sni=tls.example";
        var node = ShareLink.ParseText(raw).Single();
        var link = ShareLink.GetShareLink(node);
        if (type == "vless")
            StringAssert.Contains(link, "method=POST");
        var restored = ShareLink.ParseText(link).Single();
        var proxy = Proxy(restored);
        Assert.AreEqual("tls.example", proxy.GetProperty("servername").GetString());
        var options = proxy.GetProperty("http-opts");
        Assert.AreEqual("POST", options.GetProperty("method").GetString());
        Assert.AreEqual("front.example", options.GetProperty("headers").GetProperty("Host")[0].GetString());
        Assert.AreEqual("/a%2Fb", options.GetProperty("path")[0].GetString());
        var http2 = Proxy(ShareLink.ParseText(Vless + "type=http&security=tls&host=front.example").Single());
        Assert.AreEqual("h2", http2.GetProperty("network").GetString());
        Assert.IsFalse(http2.TryGetProperty("http-opts", out _));
    }

    [TestMethod]
    public void CamouflageChecksCertificateNameAgainstTlsServerAndRejectsMalformedOptions()
    {
        const string prefix = Vless + "security=tls&type=tcp&headerType=http&host=front.example&";
        var verified = ShareLink.ParseText(prefix + "vcn=dial.example").Single();
        Assert.AreEqual("dial.example", Proxy(verified).GetProperty("servername").GetString());
        Assert.AreEqual("dial.example", V2rayConfigUtils.GenerateOutbound(verified).streamSettings.tlsSettings.serverName);
        Assert.AreEqual("dial.example", ShareLink.ParseText(ShareLink.GetShareLink(verified)).Single().Sni);
        Assert.IsEmpty(ShareLink.ParseText(prefix + "vcn=front.example"));
        Assert.IsEmpty(ShareLink.ParseText(prefix + "method=GET&method=POST"));
        Assert.IsEmpty(ShareLink.ParseText(prefix + "method=GET%20POST"));
        Assert.IsEmpty(ShareLink.ParseText(prefix + "path=/a%0Ab"));
        var nodes = ShareLink.ParseText($$"""
            base: &base
              type: vless
              network: http
              server: dial.example
              port: 443
              uuid: {{Id}}
            proxies:
              - {<<: *base, name: bad, http-opts: {method: "GET\nX-Test: abc"} }
              - {<<: *base, name: bad, http-opts: {headers: {'not valid': [x]} } }
              - {<<: *base, name: bad, http-opts: {headers: {Cookie: "a\nb: c"} } }
              - {<<: *base, name: bad, http-opts: {path: ["/a\n/b"]} }
              - {<<: *base, name: bad, http-opts: {unsupported: value} }
              - {<<: *base, name: good, http-opts: {path: /api, headers: {Host: a.example} } }
            """, out var skipped);
        Assert.AreEqual(5, skipped);
        Assert.AreEqual("good", nodes.Single().Remarks);
        Assert.AreEqual("/api", nodes.Single().Path);
    }

    [TestMethod]
    [DataRow("method=%0A")]
    [DataRow("method=%20%20")]
    [DataRow("host=%0D%0Acdn.example")]
    [DataRow("host=cdn.example%09")]
    [DataRow("host=cdn.example%2C%0Dother.example")]
    public void CamouflageRejectsControlsBeforeTrimmingHostAlternatives(string query)
    {
        const string prefix = Vless + "type=tcp&headerType=http&";
        var nodes = ShareLink.ParseText(prefix + query + "\n" + prefix + "host=one.example,%20two.example", out var skipped);
        Assert.AreEqual(1, skipped);
        var headers = Proxy(nodes.Single()).GetProperty("http-opts").GetProperty("headers");
        CollectionAssert.AreEqual(new[] { "one.example", "two.example" }, headers.GetProperty("Host").Deserialize<string[]>());
    }
}
