using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public sealed class SubscriptionLinkVariantsTests
{
    private const string Id = "12345678-1234-4321-b123-123456789abc";

    private static string Qr(string fields) => "vmess://" + ShareLink.URLSafeBase64Encode(
        $$"""{"add":"node.example","port":443,"id":"{{Id}}",{{fields}}}""");

    private static Server RoundTrip(Server node) => ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();

    [TestMethod]
    public void SingBoxSshUsesItsOwnDefaultsWithoutRelaxingOtherProtocols()
    {
        var nodes = ShareLink.ParseText("""
            {"outbounds":[
              {"type":"ssh","server":"ssh.example","password":"demo"},
              {"type":"ssh","server":"ssh.example","server_port":0,"user":"","password":"demo"},
              {"type":"ssh","server":"ssh.example","server_port":2222,"user":"alice","password":"demo"},
              {"type":"ssh","server":"ssh.example","server_port":-1,"password":"demo"},
              {"type":"ssh","server":"ssh.example","server_port":70000,"password":"demo"},
              {"type":"ssh","server":"ssh.example"},
              {"type":"http","server":"http.example"}
            ]}
            """, out var skipped);
        Assert.AreEqual(4, skipped);
        Assert.HasCount(3, nodes);
        foreach (var ssh in nodes.Take(2).Select(RoundTrip))
        {
            Assert.AreEqual(22, ssh.Port);
            Assert.AreEqual("root", ssh.Username);
            Assert.AreEqual("root", SingboxController.BuildProxy(ssh)["user"]);
            Assert.AreEqual(22, MihomoConfig.BuildProxy(ssh, ssh.Address)["port"]);
        }
        Assert.AreEqual(2222, nodes[2].Port);
        Assert.AreEqual("alice", nodes[2].Username);
    }

    [TestMethod]
    [DataRow("node.example:443", "node.example", 443)]
    [DataRow("192.0.2.1:8443", "192.0.2.1", 8443)]
    [DataRow("[2001:db8::1]:8443", "2001:db8::1", 8443)]
    public void VlessDecodesOnlyTheEndpoint(string endpoint, string host, int port)
    {
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(endpoint));
        foreach (var address in new[] { endpoint, base64, Uri.EscapeDataString(base64), ShareLink.URLSafeBase64Encode(endpoint) })
        {
            var node = ShareLink.ParseText($"vless://{Id}@{address}/?type=ws&path=%2Fapi%252Fv2&security=tls&sni=tls.example#East%20West").Single();
            var restored = RoundTrip(node);
            Assert.AreEqual(host, restored.Address);
            Assert.AreEqual(port, restored.Port);
            Assert.AreEqual(Id, restored.Password);
            Assert.AreEqual("/api%2Fv2", restored.Path);
            Assert.AreEqual("East West", restored.Remarks);
            Assert.AreEqual("tls.example", MihomoConfig.BuildProxy(restored, restored.Address)["servername"]);
        }
    }

    [TestMethod]
    public void VlessRejectsNonEndpointPayloadsAndKeepsSecurityChecks()
    {
        foreach (var endpoint in new[]
        {
            "node.example", "node.example:0", "node.example:65536", "node.example:443/path",
            "other@node.example:443", "node.example:443?security=none", "node.example:443#name", "node.example\n:443"
        })
            Assert.IsEmpty(ShareLink.ParseText($"vless://{Id}@{ShareLink.URLSafeBase64Encode(endpoint)}?security=tls"));
        var valid = $"vless://{Id}@{ShareLink.URLSafeBase64Encode("node.example:443")}?security=tls";
        Assert.IsEmpty(ShareLink.ParseText(valid + "&tls=0"));
        Assert.IsEmpty(ShareLink.ParseText(valid + "&type=xhttp&mode=unknown"));
    }

    [TestMethod]
    public void VmessQrArraysAndPacketAliasesSurviveBothShareFormats()
    {
        var link = Qr("""
            "net":"ws","tls":"tls","alpn":["h2","http/1.1"],"packet-encoding":"packet","packetEncoding":"packetaddr"
            """);
        var node = ShareLink.ParseText(link).Single();
        foreach (var restored in new[] { RoundTrip(node), ShareLink.ParseText(new VMessUtil().GetShareLink(node)).Single() })
        {
            var proxy = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(restored, restored.Address));
            Assert.AreEqual("packet", proxy.GetProperty("packet-encoding").GetString());
            Assert.AreEqual("h2", proxy.GetProperty("alpn")[0].GetString());
            Assert.AreEqual("http/1.1", proxy.GetProperty("alpn")[1].GetString());
        }
        Assert.AreEqual("xudp", ShareLink.ParseText(Qr("\"packet_encoding\":\"xudp\"")).Single().ProtoExtra.PacketEncoding);
    }

    [TestMethod]
    public void VmessQrAcceptsXhttpExtraAsObjectOrStringAndExportsStrings()
    {
        const string extra = """{"xPaddingBytes":"100-200","noGRPCHeader":true,"headers":{"X-Test":"a;b"}}""";
        foreach (var raw in new[] { extra, JsonSerializer.Serialize(extra) })
        {
            var node = ShareLink.ParseText(Qr("\"net\":\"xhttp\",\"tls\":true,\"alpn\":\"h2\",\"extra\":" + raw)).Single();
            var exported = new VMessUtil().GetShareLink(node);
            using var json = JsonDocument.Parse(ShareLink.URLSafeBase64Decode(exported["vmess://".Length..]));
            Assert.AreEqual(JsonValueKind.String, json.RootElement.GetProperty("extra").ValueKind);
            Assert.AreEqual("h2", json.RootElement.GetProperty("alpn").GetString());
            var outbound = V2rayConfigUtils.GenerateOutbound(RoundTrip(node));
            var settings = JsonSerializer.SerializeToElement(outbound.streamSettings.xhttpSettings.extra);
            Assert.AreEqual("100-200", settings.GetProperty("xPaddingBytes").GetString());
            Assert.IsTrue(settings.GetProperty("noGRPCHeader").GetBoolean());
            Assert.AreEqual("a;b", settings.GetProperty("headers").GetProperty("X-Test").GetString());
        }
    }

    [TestMethod]
    public void VmessQrHttpMethodSurvivesSharing()
    {
        var link = Qr("""
            "net":"raw","type":"HTTP","method":"POST","host":"cdn.example","path":"/api"
            """);
        var node = RoundTrip(ShareLink.ParseText(link).Single());
        var proxy = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(node, node.Address));
        Assert.AreEqual("POST", proxy.GetProperty("http-opts").GetProperty("method").GetString());
    }

    [TestMethod]
    [DataRow("vless", "grpc-user-agent")]
    [DataRow("vmess", "grpc_user_agent")]
    [DataRow("trojan", "grpcUserAgent")]
    public void TransportUriOptionsRequireTheirOwnTransport(string protocol, string key)
    {
        var prefix = $"{protocol}://{Id}@node.example:443?security=tls&";
        var link = prefix + $"type=grpc&serviceName=Chat&{key}=Reader%2F1%20%252F";
        var node = RoundTrip(ShareLink.ParseText(link).Single());
        var grpc = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(node, node.Address)).GetProperty("grpc-opts");
        Assert.AreEqual("Reader/1 %2F", grpc.GetProperty("grpc-user-agent").GetString());
        Assert.AreEqual("Chat", grpc.GetProperty("grpc-service-name").GetString());
        Assert.IsEmpty(ShareLink.ParseText(link + "&grpc-user-agent=Other"));
        Assert.IsEmpty(ShareLink.ParseText(prefix + $"type=ws&{key}=Reader"));
        Assert.IsEmpty(ShareLink.ParseText(prefix + "type=ws&method=POST"));
        Assert.IsEmpty(ShareLink.ParseText(prefix + "type=grpc&method=POST"));
    }

    [TestMethod]
    public void VmessQrKeepsLegacyStringsAndEquivalentRepeatedFields()
    {
        var legacy = Qr("""
            "net":"ws","alpn":"h2","alpn":["h2"],"extra":"text"
            """);
        var restored = RoundTrip(ShareLink.ParseText(legacy).Single());
        Assert.AreEqual("text", restored.Extra);
        Assert.AreEqual("h2", restored.Alpn);
        Assert.HasCount(1, ShareLink.ParseText(Qr("\"net\":\"ws\",\"extra\":{}")));
        Assert.HasCount(1, ShareLink.ParseText(Qr("\"net\":\"splithttp\",\"extra\":{\"noGRPCHeader\":true},\"extra\":{\"noGRPCHeader\":true}")));
    }

    [TestMethod]
    [DataRow("\"alpn\":[\"h2\",42]")]
    [DataRow("\"alpn\":[null]")]
    [DataRow("\"alpn\":[\"h2\\r\\nhttp/1.1\"]")]
    [DataRow("\"alpn\":[\"h2,http/1.1\"]")]
    [DataRow("\"net\":\"xhttp\",\"extra\":[]")]
    [DataRow("\"net\":\"ws\",\"extra\":{\"noGRPCHeader\":true}")]
    [DataRow("\"net\":\"xhttp\",\"extra\":{\"noGRPCHeader\":true},\"extra\":{}")]
    [DataRow("\"alpn\":[\"h2\"],\"alpn\":\"http/1.1\"")]
    [DataRow("\"net\":\"xhttp\",\"extra\":{\"downloadSettings\":{\"sockopt\":{\"dialerProxy\":\"other\"}}}")]
    [DataRow("\"packet-encoding\":\"packet\",\"packetEncoding\":\"xudp\"")]
    [DataRow("\"packet-encoding\":\"xudp\",\"packet-encoding\":\"none\"")]
    [DataRow("\"net\":\"ws\",\"method\":\"POST\"")]
    public void InvalidVmessQrOptionsAreIsolated(string fields)
    {
        var valid = Qr("\"net\":\"ws\",\"tls\":true,\"alpn\":\"h2\",\"insecure\":false");
        var nodes = ShareLink.ParseText(Qr(fields) + "\n" + valid, out var skipped);
        Assert.AreEqual(1, skipped);
        Assert.AreEqual(false, nodes.Single().AllowInsecure);
    }
}
