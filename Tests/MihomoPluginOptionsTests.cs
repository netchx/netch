using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public sealed class MihomoPluginOptionsTests
{
    private const string Id = "12345678-1234-4321-b123-123456789abc";
    private const string Ss = "type: ss, server: node.example, port: 443, cipher: aes-128-gcm, password: demo, plugin: v2ray-plugin";

    private static JsonElement RoundTrip(Server node)
    {
        Assert.AreEqual(CoreSelector.CoreKind.Mihomo, CoreSelector.SelectCore(node));
        var link = ShareLink.GetShareLink(node);
        Assert.StartsWith("Netch://", link);
        var restored = ShareLink.ParseText(link).Single();
        Assert.ThrowsExactly<MessageException>(() => SingboxController.BuildProxy(restored));
        Assert.ThrowsExactly<MessageException>(() => V2rayConfigUtils.GenerateOutbound(restored));
        var proxy = MihomoConfig.BuildProxy(restored, restored.Address);
        var reimported = ShareLink.ParseText(JsonSerializer.Serialize(new { proxies = new[] { proxy } })).Single();
        return JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(reimported, reimported.Address));
    }

    [TestMethod]
    [DataRow("vless", "uuid: " + Id)]
    [DataRow("vmess", "uuid: " + Id + ", cipher: auto")]
    [DataRow("trojan", "password: demo")]
    public void GrpcUserAgentAndServiceNameSurviveSharing(string type, string credentials)
    {
        var node = ShareLink.ParseText($$"""
            proxies:
              - {name: Demo, type: {{type}}, {{credentials}}, server: node.example, port: 443, tls: true,
                 network: grpc, grpc-opts: {grpc-service-name: api, grpc-user-agent: 'Example/1.0 (desktop)'} }
            """).Single();
        var grpc = RoundTrip(node).GetProperty("grpc-opts");
        Assert.AreEqual("api", grpc.GetProperty("grpc-service-name").GetString());
        Assert.AreEqual("Example/1.0 (desktop)", grpc.GetProperty("grpc-user-agent").GetString());
    }

    [TestMethod]
    public void PluginHeaderMapKeepsIndependentHostCookieAndMergedNames()
    {
        var node = ShareLink.ParseText($$"""
            defaults: &headers {X_Custom: previous, Cookie: 'a=b; c=1:2'}
            proxies:
              - {name: Demo, {{Ss}}, plugin-opts: {mode: websocket, host: tls.example, path: /ws,
                 tls: true, mux: false, headers: {<<: *headers, Host: edge.example, X_Custom: current} } }
            """).Single();
        var options = RoundTrip(node).GetProperty("plugin-opts");
        Assert.AreEqual("tls.example", options.GetProperty("host").GetString());
        Assert.AreEqual("/ws", options.GetProperty("path").GetString());
        Assert.IsTrue(options.GetProperty("tls").GetBoolean());
        Assert.IsFalse(options.GetProperty("mux").GetBoolean());
        var headers = options.GetProperty("headers");
        Assert.AreEqual("edge.example", headers.GetProperty("Host").GetString());
        Assert.AreEqual("a=b; c=1:2", headers.GetProperty("Cookie").GetString());
        Assert.AreEqual("current", headers.GetProperty("X_Custom").GetString());
    }

    [TestMethod]
    public void HeaderBearingPluginsUseMihomoDefaultsWithoutChangingExistingImports()
    {
        var nodes = ShareLink.ParseText($$"""
            proxies:
              - {name: Headers, {{Ss}}, plugin-opts: {mode: websocket, headers: {User-Agent: Demo} } }
              - {name: Original, {{Ss}}, plugin-opts: {mode: websocket} }
            """);
        Assert.HasCount(2, nodes);
        var options = RoundTrip(nodes[0]).GetProperty("plugin-opts");
        Assert.AreEqual("bing.com", options.GetProperty("host").GetString());
        Assert.IsTrue(options.GetProperty("mux").GetBoolean());
        var original = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(nodes[1], nodes[1].Address))
            .GetProperty("plugin-opts");
        Assert.AreEqual(nodes[1].Address, original.GetProperty("host").GetString());
        Assert.IsFalse(original.GetProperty("mux").GetBoolean());
        Assert.IsFalse(original.TryGetProperty("headers", out _));
    }

    [TestMethod]
    public void GrpcUserAgentsCannotBeOnlyWhitespaceOrControlCharacters()
    {
        var prefix = $"vless://{Id}@node.example:443?type=grpc&grpc-user-agent=";
        Assert.IsEmpty(ShareLink.ParseText(prefix + "%0D%0A"));
        Assert.IsEmpty(ShareLink.ParseText(prefix + "%20%20"));
        var valid = ShareLink.ParseText(prefix + "Reader%201.0").Single();
        Assert.AreEqual("Reader 1.0", valid.ProtoExtra.GrpcUserAgent);
    }

    [TestMethod]
    public void PluginHostsAndPathsCannotContainControlCharacters()
    {
        var nodes = ShareLink.ParseText($$"""
            proxies:
              - {name: Host, {{Ss}}, plugin-opts: {mode: websocket, host: "tls.example\r\nx", tls: true, headers: {X: test} } }
              - {name: Path, {{Ss}}, plugin-opts: {mode: websocket, path: "/ab\nfoo", headers: {X: test} } }
              - {name: Good, {{Ss}}, plugin-opts: {mode: websocket, host: tls.example, path: "/ab?x=1", headers: {X: test} } }
            """, out var skipped);
        Assert.AreEqual(2, skipped);
        var node = nodes.Single();
        Assert.AreEqual("Good", node.Remarks);
        node.ProtoExtra.SsPluginOptions = "mode=websocket;path=/test\r\n";
        Assert.IsEmpty(ShareLink.ParseText(ShareLink.GetNetchLink(node)));
    }

    [TestMethod]
    public void MalformedOrIncompatibleHeadersOnlySkipAffectedNodes()
    {
        var nodes = ShareLink.ParseText($$"""
            proxies:
              - {name: Query, {{Ss}}, plugin-opts: {mode: quic, headers: {X: value} } }
              - {name: Key, {{Ss}}, plugin-opts: {headers: {'Bad Name': value} } }
              - {name: Value, {{Ss}}, plugin-opts: {headers: {Cookie: "a=1\r\nX-Another: value"} } }
              - {name: List, {{Ss}}, plugin-opts: {headers: {Accept: [one, two]} } }
              - {name: Duplicate, {{Ss}}, plugin-opts: {headers: {X: value, x: value} } }
              - {name: Conflict, {{Ss}}, plugin-opts: {headers: {X: value, x: other} } }
              - {name: Agent, type: vless, server: node.example, port: 443, uuid: {{Id}}, network: grpc,
                 grpc-opts: {grpc-user-agent: "demo\nInjected: 1"} }
              - {name: Kept, type: trojan, server: node.example, port: 443, password: demo}
            """, out var skipped);
        Assert.AreEqual(7, skipped);
        Assert.AreEqual("Kept", nodes.Single().Remarks);
    }
}
