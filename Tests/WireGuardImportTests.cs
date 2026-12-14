using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public class WireGuardImportTests
{
    private static readonly string Key = Convert.ToBase64String(Enumerable.Repeat((byte)255, 32).ToArray());
    private static readonly string Public = Convert.ToBase64String(Enumerable.Range(1, 32).Select(x => (byte)x).ToArray());
    private static readonly string Shared = Convert.ToBase64String(Enumerable.Repeat((byte)251, 32).ToArray());
    private static readonly string Link = $"wg://{Uri.EscapeDataString(Key)}@wg.example:51820?address=10.0.0.1/32&peer_public_key={Public}";
    private static readonly string Conf = $"""
        # Exported by a WireGuard client
        [Interface]
        PrivateKey = {Key}
        Address = 10.0.0.1/32
        Address = fd00::1/128
        MTU = 1380

        [Peer]
        PublicKey = {Public}
        PresharedKey = {Shared}
        Endpoint = [2001:db8::1]:51820
        AllowedIPs = 10.0.0.0/8, 192.0.2.0/24
        AllowedIPs = 2001:db8::/32
        PersistentKeepalive = 25  # seconds
        """;

    [TestMethod]
    public void NativeConfigurationPreservesPeerInAllThreeCoreFormats()
    {
        var server = ShareLink.ParseText(ShareLink.URLSafeBase64Encode(Conf)).Single();
        Assert.IsInstanceOfType<WireGuardServer>(server);
        Assert.AreEqual("2001:db8::1", server.Address);
        Assert.AreEqual("10.0.0.1/32,fd00::1/128", server.ProtoExtra.WgInterfaceAddress);
        Assert.AreEqual(Key, server.Password);
        Assert.AreEqual(1380, server.ProtoExtra.WgMtu);
        var restored = ShareLink.ParseText(ShareLink.GetShareLink(server)).Single();
        var prefixes = new[] { "10.0.0.0/8", "192.0.2.0/24", "2001:db8::/32" };
        var mihomo = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(restored, "192.0.2.1"));
        var peer = mihomo.GetProperty("peers")[0];
        Assert.AreEqual("192.0.2.1", peer.GetProperty("server").GetString());
        Assert.AreEqual(51820, peer.GetProperty("port").GetInt32());
        Assert.AreEqual(Public, peer.GetProperty("public-key").GetString());
        Assert.AreEqual(Shared, peer.GetProperty("pre-shared-key").GetString());
        CollectionAssert.AreEqual(prefixes, peer.GetProperty("allowed-ips").Deserialize<string[]>());
        Assert.AreEqual(25, mihomo.GetProperty("persistent-keepalive").GetInt32());

        var sing = JsonSerializer.SerializeToElement(SingboxController.BuildProxy(restored)).GetProperty("peers")[0];
        CollectionAssert.AreEqual(prefixes, sing.GetProperty("allowed_ips").Deserialize<string[]>());
        Assert.AreEqual(Shared, sing.GetProperty("pre_shared_key").GetString());
        Assert.AreEqual(25, sing.GetProperty("persistent_keepalive_interval").GetInt32());

        restored.ProtoExtra.WgInterfaceAddress = "10.0.0.1, fd00::1/128";
        var xraySettings = V2rayConfigUtils.GenerateOutbound(restored).settings;
        CollectionAssert.AreEqual(new[] { "10.0.0.1/32", "fd00::1/128" }, (List<string>)xraySettings.address);
        var xray = xraySettings.peers.Single();
        CollectionAssert.AreEqual(prefixes, xray.allowedIPs);
        Assert.AreEqual(Shared, xray.preSharedKey);
        Assert.AreEqual(25, xray.keepAlive);
        Assert.AreEqual("[2001:db8::1]:51820", xray.endpoint);
    }

    [TestMethod]
    public void ParseAliasesAndNodeScopedDnsWithoutLosingPresharedKey()
    {
        var raw = Link.Replace(Uri.EscapeDataString(Key), Key) +
            $"&preshared_key={Shared}&allowed_ips=10.0.0.0%2F8&persistent_keepalive_interval=25&dns=10.0.0.2&reserved=AQID";
        var server = ShareLink.ParseText(raw).Single();
        var restored = ShareLink.ParseText(ShareLink.GetShareLink(server)).Single();
        Assert.AreEqual(Key, restored.Password);
        Assert.AreEqual(Shared, restored.ProtoExtra.WgPresharedKey);
        Assert.AreEqual("10.0.0.0/8", restored.ProtoExtra.WgAllowedIPs);
        Assert.AreEqual(25, restored.ProtoExtra.WgPersistentKeepalive);
        var cfg = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(restored, restored.Address));
        Assert.IsTrue(cfg.GetProperty("remote-dns-resolve").GetBoolean());
        Assert.AreEqual("10.0.0.2", cfg.GetProperty("dns")[0].GetString());
        Assert.AreEqual(3, cfg.GetProperty("peers")[0].GetProperty("reserved")[2].GetInt32());
        Assert.ThrowsExactly<MessageException>(() => SingboxController.BuildProxy(restored));
        Assert.ThrowsExactly<MessageException>(() => V2rayConfigUtils.GenerateOutbound(restored));
    }

    [TestMethod]
    public void WireGuardLinksHonorExplicitRemoteDnsFlags()
    {
        foreach (var link in new[] { Link, Link.Replace("wg://", "awg://") + "&jc=5&jmin=50&jmax=100" })
        {
            var dns = link + "&dns=10.0.0.2";
            var disabled = ShareLink.ParseText(dns + "&remote-dns-resolve=false&remoteDnsResolve=0").Single();
            var restored = ShareLink.ParseText(ShareLink.GetShareLink(disabled)).Single();
            foreach (var server in new[] { disabled, restored })
            {
                var proxy = MihomoConfig.BuildProxy(server, server.Address);
                Assert.IsFalse(proxy.ContainsKey("remote-dns-resolve"));
                Assert.IsFalse(proxy.ContainsKey("dns"));
            }

            var enabled = ShareLink.ParseText(dns + "&remote_dns_resolve=1&remote-dns-resolve=true").Single();
            Assert.AreEqual("10.0.0.2", enabled.ProtoExtra.WgDns);
            Assert.IsEmpty(ShareLink.ParseText(link + "&remote-dns-resolve=1"));
            Assert.IsEmpty(ShareLink.ParseText(dns + "&remote-dns-resolve=invalid"));
            Assert.IsEmpty(ShareLink.ParseText(dns + "&remote-dns-resolve=false&remote_dns_resolve=1"));
        }
    }

    [TestMethod]
    public void NativeAmneziaAndClashWireGuardSharePeerOptions()
    {
        var awg = ShareLink.ParseText(Conf.Replace("MTU = 1380", "Jc = 5\nJmin = 50\nJmax = 100\nDNS = 10.0.0.2")).Single();
        Assert.IsInstanceOfType<AmneziaWGServer>(awg);
        var restored = ShareLink.ParseText(ShareLink.GetShareLink(awg)).Single();
        Assert.AreEqual(5, restored.ProtoExtra.AwgJc);
        Assert.AreEqual(25, restored.ProtoExtra.WgPersistentKeepalive);
        Assert.AreEqual("10.0.0.2", restored.ProtoExtra.WgDns);
        Assert.AreEqual(Shared, restored.ProtoExtra.WgPresharedKey);
        var v3 = ShareLink.ParseText(Conf.Replace("MTU = 1380", $"HeaderProtectionKey = {Public}")).Single();
        Assert.AreEqual(3, v3.ProtoExtra.AwgVersion);
        Assert.AreEqual(Public, v3.ProtoExtra.AwgHeaderProtectionKey);
        var input = $$"""
            proxies:
              - name: WG
                type: wireguard
                private-key: {{Key}}
                ip: 10.0.0.1
                remote-dns-resolve: true
                dns: [10.0.0.2]
                persistent-keepalive: 20
                peers:
                  - server: demo.example
                    port: 51820
                    public-key: {{Public}}
                    allowed-ips: [10.0.0.0/8]
            """;
        var yaml = ShareLink.ParseText(input).Single();
        Assert.AreEqual("10.0.0.0/8", yaml.ProtoExtra.WgAllowedIPs);
        Assert.AreEqual(20, yaml.ProtoExtra.WgPersistentKeepalive);
        Assert.AreEqual("10.0.0.2", yaml.ProtoExtra.WgDns);
        Assert.IsEmpty(ShareLink.ParseText(input.Replace("[10.0.0.0/8]", "[]")));
    }

    [TestMethod]
    public void UnsafeOrInvalidSettingsRejectOneNodeInsteadOfExpandingItsRoutes()
    {
        foreach (var input in new[]
        {
            Link + "&allowedips=", Link + "&allowedips=10.0.0.1/33", Link + "&allowedips=0/0",
            Link + "&fm=%7B%22udp%22%3Atrue%7D", Link + "&keepalive=70000", Link + "&dns=not-an-ip",
            Link + "&publickey=" + Shared, Link + "&psk=" + Public + "&preshared_key=" + Shared,
            Link + "&version=2&header-protection-key=" + Shared, Link + "&random-trailers=invalid",
            Conf + "\n[Peer]\nPublicKey = " + Public, Conf.Replace("AllowedIPs", "Unrecognized"),
            Conf.Replace("Address = 10.0.0.1/32", "PostUp = unsupported"), Conf.Replace("[2001:db8::1]:51820", "missing-port")
        })
        {
            Assert.IsEmpty(ShareLink.ParseText(input, out var skipped));
            Assert.AreEqual(1, skipped);
        }
    }
}
