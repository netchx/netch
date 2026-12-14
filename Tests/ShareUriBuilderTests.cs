using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public sealed class ShareUriBuilderTests
{
    [TestMethod]
    [DataRow("trojan://p%3A%2540%2B%23%26@[2001:db8::1]:443?security=tls&type=ws&path=%2Fa%3Fb%3Dc%26d%3D%252F")]
    [DataRow("trusttunnel://u%3Aname:p%3A%2540%2B%23%26@[2001:db8::1]:443?health-check=0")]
    [DataRow("anytls://p%3A%2540%2B%23%26@[2001:db8::1]:443?min-idle-session=0")]
    public void RoundTripEscapesEachUriComponentExactlyOnce(string source)
    {
        var original = ShareLink.ParseText(source + "#Room%20%231%20%2525").Single();
        var link = ShareLink.GetShareLink(original);
        StringAssert.Contains(link, "p%3A%2540%2B%23%26@[2001:db8::1]:443?");
        StringAssert.EndsWith(link, "#Room%20%231%20%2525");
        var parsed = ShareLink.ParseText(link).Single();
        Assert.AreEqual("p:%40+#&", parsed.Password);
        Assert.AreEqual(original.Username, parsed.Username);
        Assert.AreEqual(original.Path, parsed.Path);
        Assert.AreEqual(original.ProtoExtra.AnyTlsMinIdleSession, parsed.ProtoExtra.AnyTlsMinIdleSession);
        Assert.AreEqual(original.ProtoExtra.TrustTunnelHealthCheck, parsed.ProtoExtra.TrustTunnelHealthCheck);
    }

    [TestMethod]
    [DataRow("raw")]
    [DataRow("TCP")]
    public void StoredTransportAliasesKeepHttpCamouflageWhenShared(string network)
    {
        var original = new VLESSServer
        {
            Address = "node.example", Port = 443, Password = "12345678-1234-4321-b123-123456789abc",
            Network = network, HeaderType = "http", RequestHost = "front.example", Path = "/a",
            StreamSecurity = "tls", ProtoExtra = { TcpHttpMethod = "POST" }
        };
        var stored = ShareLink.ParseText(ShareLink.GetNetchLink(original)).Single();
        var restored = ShareLink.ParseText(ShareLink.GetShareLink(stored)).Single();
        Assert.AreEqual("tcp", restored.Network);
        Assert.AreEqual("http", restored.HeaderType);
        Assert.AreEqual("POST", restored.ProtoExtra.TcpHttpMethod);
        Assert.AreEqual("front.example", restored.RequestHost);
        Assert.AreEqual("/a", restored.Path);
    }

    [TestMethod]
    public void UnknownTransportDoesNotTurnIntoTcpOnExport()
    {
        var node = ShareLink.ParseText("trojan://demo@node.example:443").Single();
        node.Network = "unsupported";
        var link = ShareLink.GetShareLink(node);
        StringAssert.Contains(link, "type=unsupported");
        Assert.IsEmpty(ShareLink.ParseText(link));
    }

    [TestMethod]
    [DataRow("vless://12345678-1234-4321-b123-123456789abc")]
    [DataRow("trojan://demo")]
    public void RealityKeepsAlpnWithoutTlsVerificationFlags(string prefix)
    {
        var node = ShareLink.ParseText(prefix + "@node.example:443?security=reality&pbk=6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
            "&alpn=h2%2Chttp%2F1.1&fp=chrome&sni=front.example").Single();
        node.AllowInsecure = true;
        var link = ShareLink.GetShareLink(node);
        var query = Netch.Utils.Utils.ParseQueryString(new System.Uri(link).Query);
        Assert.AreEqual("h2,http/1.1", query["alpn"]);
        Assert.IsNull(query["insecure"]);
        Assert.IsNull(query["allowInsecure"]);

        var restored = ShareLink.ParseText(link).Single();
        var proxy = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(restored, restored.Address));
        CollectionAssert.AreEqual(new[] { "h2", "http/1.1" },
            proxy.GetProperty("alpn").EnumerateArray().Select(value => value.GetString()).ToArray());
    }

    [TestMethod]
    [DataRow("vless://ac7f559b-d6d0-4bdc-96b1-5e0bd260779f@node.example:443?security=tls", "allowInsecure")]
    [DataRow("hy2://demo@node.example:443?", "allowInsecure")]
    [DataRow("tuic://ac7f559b-d6d0-4bdc-96b1-5e0bd260779f:demo@node.example:443?", "allow_insecure")]
    public void ExplicitVerificationKeepsTheProtocolSpecificAliases(string source, string alias)
    {
        var node = ShareLink.ParseText(source).Single();
        node.AllowInsecure = false;
        var link = ShareLink.GetShareLink(node);
        var query = Netch.Utils.Utils.ParseQueryString(new System.Uri(link).Query);
        Assert.AreEqual("0", query["insecure"]);
        Assert.AreEqual("0", query[alias]);
        Assert.AreEqual(false, ShareLink.ParseText(link).Single().AllowInsecure);
    }
}
