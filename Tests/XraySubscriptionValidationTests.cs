using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Enums;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
[DoNotParallelize]
public sealed class XraySubscriptionValidationTests
{
    private const string Uuid = "12345678-1234-4321-b123-123456789abc";
    private static string Ss(string method) => "ss://" + ShareLink.URLSafeBase64Encode(method + ":demo") + "@h.example:443";

    [TestMethod]
    public void CustomXrayUsesCanonicalShadowsocksMethodsAndNeverDropsPlugins()
    {
        var settings = Netch.Global.Settings;
        var previous = settings.CustomCores;
        var custom = new CustomCore { Protocol = EConfigType.Shadowsocks, Mode = CustomCoreMode.XrayConfig, IsProtocolDefault = true };
        settings.CustomCores = [custom];
        try
        {
            foreach (var (source, expected) in new[] { ("AES-128-GCM", "aes-128-gcm"),
                         ("CHACHA20-POLY1305", "chacha20-ietf-poly1305"), ("XChaCha20-poly1305", "xchacha20-ietf-poly1305") })
            {
                var node = ShareLink.ParseText(Ss(source)).Single();
                Assert.AreEqual(expected, V2rayConfigUtils.GenerateOutbound(node).settings.servers.Single().method);
            }
            foreach (var link in new[] { Ss("aes-128-ctr"), Ss("none"), Ss("plain"),
                         Ss("aes-128-gcm") + "?plugin=obfs-local%3Bobfs%3Dtls%3Bobfs-host%3Dcdn.example",
                         Ss("aes-128-gcm") + "?plugin=v2ray-plugin%3Bmode%3Dwebsocket%3Bmux%3D1" })
            {
                Assert.IsEmpty(ShareLink.ParseText(link, out var skipped));
                Assert.AreEqual(1, skipped);
                var issues = new NodeImportIssues();
                var nodes = ShareLink.ParseCandidates(link, issues);
                issues.FilterByCore(nodes, new Subscription { CustomCoreId = CustomCoreHelper.BuiltInCoreId });
                Assert.HasCount(1, nodes);
                Assert.ThrowsExactly<MessageException>(() => V2rayConfigUtils.GenerateOutbound(nodes.Single()));
            }
        }
        finally { settings.CustomCores = previous; }
    }

    [TestMethod]
    public void TransportEncryptionDependsOnAddressAndFinalCore()
    {
        var settings = Netch.Global.Settings;
        var previous = settings.CustomCores;
        var custom = new CustomCore { Protocol = EConfigType.VLESS, Mode = CustomCoreMode.XrayConfig, IsProtocolDefault = true };
        settings.CustomCores = [custom];
        try
        {
            const string link = $"vless://{Uuid}@example.org:443?type=xhttp&security=none";
            Assert.IsEmpty(ShareLink.ParseText(link, out var skipped));
            Assert.AreEqual(1, skipped);
            var empty = new VLESSServer { Port = 443, Network = "xhttp", Password = Uuid };
            Assert.AreEqual("Enter an address and a valid port.", ServerEditorHelper.ValidateForSave(empty, new VLESSUtil()));
            Assert.HasCount(1, ShareLink.ParseText(link.Replace("security=none", "security=tls")));
            var local = ShareLink.ParseText(link.Replace("example.org", "127.0.0.1")).Single();
            _ = V2rayConfigUtils.GenerateOutbound(local);
            Assert.ThrowsExactly<MessageException>(() => V2rayConfigUtils.GenerateOutbound(local, serverAddress: "192.0.2.1"));
            var issues = new NodeImportIssues();
            var nodes = ShareLink.ParseCandidates(link, issues);
            issues.FilterByCore(nodes, new Subscription { CustomCoreId = CustomCoreHelper.BuiltInCoreId });
            Assert.HasCount(1, nodes);
        }
        finally { settings.CustomCores = previous; }
    }

    [TestMethod]
    public void EncryptionCheckMatchesXrayPrivateDomainsAndLiteralAddressRanges()
    {
        var vless = new VLESSServer { StreamSecurity = "none", ProtoExtra = { VlessEncryption = "none" } };
        var trojan = new TrojanServer { StreamSecurity = "none" };
        foreach (var server in new Server[] { vless, trojan })
        {
            foreach (var address in new[] { "node", "NODE-2", "a.LAN.", "router.home.arpa", "a.example", "127.0.0.2",
                         "10.2.3.4", "172.31.255.1", "192.168.1.1", "169.254.1.2", "::1", "fe80::1", "fd00::1", "::ffff:10.0.0.1" })
                Assert.IsFalse(TransportCompatibility.RequiresXrayEncryption(server, address), address);
            foreach (var address in new[] { "example.org", "x.notlan", "x.local.org", "1node", "172.32.0.1", "192.0.2.1", "2001:db8::1",
                         "127.1", "0x7f000001", "0177.0.0.1", "127.000.0.1", "fe80::1%13", "node.lan.." })
                Assert.IsTrue(TransportCompatibility.RequiresXrayEncryption(server, address), address);
        }
        vless.ProtoExtra.VlessEncryption = "mlkem768x25519plus.native.0rtt." + new string('A', 43);
        Assert.IsFalse(TransportCompatibility.RequiresXrayEncryption(vless, "example.org"));
        trojan.StreamSecurity = "tls";
        Assert.IsFalse(TransportCompatibility.RequiresXrayEncryption(trojan, "example.org"));
    }

    [TestMethod]
    [DataRow("http")]
    [DataRow("h2")]
    [DataRow("quic")]
    public void XrayRejectsRetiredTransportsWithoutChangingBuiltInSelection(string network)
    {
        var node = new VLESSServer
        {
            Address = "h.example", Port = 443, Network = network, StreamSecurity = "tls", Password = Uuid
        };
        Assert.AreNotEqual(CoreSelector.CoreKind.Xray, CoreSelector.SelectCore(node));
        Assert.ThrowsExactly<MessageException>(() => V2rayConfigUtils.GenerateOutbound(node));
        Assert.ThrowsExactly<SubscriptionParseException>(() => TransportCompatibility.Validate(node, CoreSelector.CoreKind.Xray));
    }

    [TestMethod]
    public void MissingVmessStreamSecurityDoesNotRequestZero()
    {
        var vmess = new VMessServer { Address = "h.example", Port = 443, Password = Uuid, ProtoExtra = { VmessSecurity = "auto" } };
        Assert.AreEqual("auto", V2rayConfigUtils.GenerateOutbound(vmess).settings.vnext.Single().users.Single().security);
    }
}
