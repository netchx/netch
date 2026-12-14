using System;
using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Controllers;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public class SubscriptionTransportTests
{
    private const string Uuid = "12345678-1234-4321-b123-123456789abc";
    private const string Vless = "vless://" + Uuid + "@node.example:443?";
    private const string Proxy = "proxies:\n  - {name: demo, server: node.example, port: 443, uuid: " + Uuid + ", ";

    private static JsonElement Mihomo(Server server) =>
        JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(server, server.Address));

    [TestMethod]
    public void WebSocketHeadersEarlyDataAndUdpSurviveBothCoresAndReshare()
    {
        var node = ShareLink.ParseText(Proxy +
            "type: vless, network: ws, tfo: true, mptcp: true, udp: false, packet-encoding: packetaddr, " +
            "ws-opts: {path: '/ws?token=ab%2Fcd&v=2', headers: {host: cdn.example, User-Agent: Demo, Cookie: 'a=1; b=2'}, " +
            "max-early-data: 1234, early-data-header-name: X-Data}}").Single();
        var shared = ShareLink.GetShareLink(node);
        Assert.StartsWith("Netch://", shared);
        var restored = ShareLink.ParseText(shared).Single();
        var config = Mihomo(restored);
        Assert.IsFalse(config.GetProperty("udp").GetBoolean());
        Assert.IsTrue(config.GetProperty("tfo").GetBoolean());
        Assert.IsTrue(config.GetProperty("mptcp").GetBoolean());
        Assert.AreEqual("packet", config.GetProperty("packet-encoding").GetString());
        var ws = config.GetProperty("ws-opts");
        Assert.AreEqual("/ws?token=ab%2Fcd&v=2", ws.GetProperty("path").GetString());
        Assert.AreEqual(1234, ws.GetProperty("max-early-data").GetInt32());
        Assert.AreEqual("X-Data", ws.GetProperty("early-data-header-name").GetString());
        var headers = ws.GetProperty("headers");
        Assert.AreEqual("cdn.example", headers.GetProperty("Host").GetString());
        Assert.AreEqual("Demo", headers.GetProperty("User-Agent").GetString());
        Assert.AreEqual("a=1; b=2", headers.GetProperty("Cookie").GetString());
        var outbound = JsonSerializer.SerializeToElement(SingboxController.BuildProxy(restored));
        Assert.AreEqual("tcp", outbound.GetProperty("network").GetString());
        Assert.IsTrue(outbound.GetProperty("tcp_fast_open").GetBoolean());
        Assert.IsTrue(outbound.GetProperty("tcp_multi_path").GetBoolean());
        Assert.AreEqual("packetaddr", outbound.GetProperty("packet_encoding").GetString());
        var transport = outbound.GetProperty("transport");
        Assert.AreEqual(1234, transport.GetProperty("max_early_data").GetInt32());
        Assert.AreEqual("X-Data", transport.GetProperty("early_data_header_name").GetString());
        Assert.AreEqual("a=1; b=2", transport.GetProperty("headers").GetProperty("Cookie").GetString());
        Assert.ThrowsExactly<MessageException>(() =>
            MainController.EnsureUdpCompatibility(restored, new Netch.Models.Modes.TunMode.TunMode()));
    }

    [TestMethod]
    [DataRow("path=%2Fws%3Fa%3D1%26ed%3D512%26b%3D2", "Sec-WebSocket-Protocol")]
    [DataRow("path=%2Fws%3Fa%3D1%26b%3D2&ed=512&eh=X-Early", "X-Early")]
    public void WebSocketUriPreservesUnrelatedQueryParameters(string query, string expectedHeader)
    {
        var node = ShareLink.ParseText(Vless + "type=ws&packetEncoding=packet&" + query).Single();
        var shared = ShareLink.GetShareLink(node);
        Assert.StartsWith("vless://", shared);
        var config = Mihomo(ShareLink.ParseText(shared).Single());
        Assert.AreEqual("packet", config.GetProperty("packet-encoding").GetString());
        var ws = config.GetProperty("ws-opts");
        Assert.AreEqual("/ws?a=1&b=2", ws.GetProperty("path").GetString());
        Assert.AreEqual(512, ws.GetProperty("max-early-data").GetInt32());
        Assert.AreEqual(expectedHeader, ws.GetProperty("early-data-header-name").GetString());
    }

    [TestMethod]
    public void WebSocketClashPathDataIsDifferentFromUriHeaderData()
    {
        var node = ShareLink.ParseText(Proxy + "type: vless, network: ws, ws-opts: {max-early-data: 512}}").Single();
        var fresh = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
        var ws = Mihomo(fresh).GetProperty("ws-opts");
        Assert.AreEqual(512, ws.GetProperty("max-early-data").GetInt32());
        Assert.IsFalse(ws.TryGetProperty("early-data-header-name", out _));
        var sing = JsonSerializer.SerializeToElement(SingboxController.BuildProxy(fresh)).GetProperty("transport");
        Assert.IsFalse(sing.TryGetProperty("early_data_header_name", out _));
        var upgrade = ShareLink.ParseText(Vless + "type=httpupgrade&ed=2048").Single();
        var opts = Mihomo(ShareLink.ParseText(ShareLink.GetShareLink(upgrade)).Single()).GetProperty("ws-opts");
        Assert.IsTrue(opts.GetProperty("v2ray-http-upgrade").GetBoolean());
        Assert.IsTrue(opts.GetProperty("v2ray-http-upgrade-fast-open").GetBoolean());
        Assert.ThrowsExactly<MessageException>(() => SingboxController.BuildProxy(upgrade));
    }

    [TestMethod]
    public void VMessPacketModesAndKcpRemainPerNode()
    {
        var node = ShareLink.ParseText(Proxy + "type: vmess, xudp: true, network: mkcp, " +
            "mkcp-opts: {seed: demo, mtu: 1201, tti: 35, congestion: true, uplink-capacity: 13, read-buffer: 4096}}").Single();
        var restored = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
        var config = Mihomo(restored);
        Assert.AreEqual("xudp", config.GetProperty("packet-encoding").GetString());
        var kcp = config.GetProperty("mkcp-opts");
        Assert.AreEqual("demo", kcp.GetProperty("seed").GetString());
        Assert.AreEqual(1201, kcp.GetProperty("mtu").GetInt32());
        Assert.AreEqual(35, kcp.GetProperty("tti").GetInt32());
        Assert.AreEqual(13, kcp.GetProperty("uplink-capacity").GetInt32());
        Assert.AreEqual(4096, kcp.GetProperty("read-buffer").GetInt32());
        Assert.IsTrue(kcp.GetProperty("congestion").GetBoolean());
        Assert.IsNull(restored.ProtoExtra.Kcp.DownlinkCapacity);
        Assert.AreEqual(Netch.Global.Settings.V2RayConfig.KcpItem.DownlinkCapacity, kcp.GetProperty("downlink-capacity").GetInt32());
        var off = ShareLink.ParseText(Proxy + "type: vmess, xudp: false}").Single();
        Assert.IsFalse(Mihomo(off).GetProperty("xudp").GetBoolean());
        var json = JsonSerializer.Serialize(new { add = "node.example", port = 443, id = Uuid, net = "ws", ed = 256, eh = "X-Test", packetEncoding = "packet" });
        var vm = Mihomo(ShareLink.ParseText("vmess://" + ShareLink.ToBase64String(json)).Single());
        Assert.AreEqual("packet", vm.GetProperty("packet-encoding").GetString());
        Assert.AreEqual(256, vm.GetProperty("ws-opts").GetProperty("max-early-data").GetInt32());
    }

    [TestMethod]
    [DoNotParallelize]
    public void KcpUsesGlobalMiBButPreservesNodeBytesAndXrayUnits()
    {
        var config = Netch.Global.Settings.V2RayConfig;
        var previous = config.KcpItem;
        try
        {
            config.KcpItem = new KcpItem { WriteBufferSize = 3 };
            var node = ShareLink.ParseText(Proxy + "type: vmess, network: mkcp}").Single();
            var options = Mihomo(node).GetProperty("mkcp-opts");
            Assert.AreEqual(2 * 1024 * 1024, options.GetProperty("read-buffer").GetInt32());
            Assert.AreEqual(3 * 1024 * 1024, options.GetProperty("write-buffer").GetInt32());
            var xray = V2rayConfigUtils.GenerateOutbound(node).streamSettings.kcpSettings;
            Assert.AreEqual(2, xray.readBufferSize);
            Assert.AreEqual(3, xray.writeBufferSize);

            var partial = ShareLink.ParseText(Proxy + "type: vmess, network: mkcp, mkcp-opts: {read-buffer: 4096}}").Single();
            config.KcpItem.WriteBufferSize = 4095;
            options = Mihomo(partial).GetProperty("mkcp-opts");
            Assert.AreEqual(4096, options.GetProperty("read-buffer").GetInt32());
            Assert.AreEqual(4095L * 1024 * 1024, options.GetProperty("write-buffer").GetInt64());
            config.KcpItem.WriteBufferSize = 4096;
            Assert.ThrowsExactly<MessageException>(() => Mihomo(partial));
            config.KcpItem.WriteBufferSize = 0;
            Assert.AreEqual(0, Mihomo(partial).GetProperty("mkcp-opts").GetProperty("write-buffer").GetInt32());
            config.KcpItem.Tti = 1001;
            Assert.ThrowsExactly<MessageException>(() => Mihomo(partial));
            var overridden = ShareLink.ParseText(Proxy + "type: vmess, network: mkcp, mkcp-opts: {tti: 1000, write-buffer: 0}}").Single();
            Assert.AreEqual(1000, Mihomo(overridden).GetProperty("mkcp-opts").GetProperty("tti").GetInt32());
        }
        finally
        {
            config.KcpItem = previous;
        }
    }

    [TestMethod]
    public void DisabledXudpUsesSingboxWhenVlessRequiresNativePackets()
    {
        var node = ShareLink.ParseText(Proxy + "type: vless, xudp: false}").Single();
        Assert.AreEqual(CoreSelector.CoreKind.Singbox, CoreSelector.SelectCore(node));
        Assert.AreEqual("", SingboxController.BuildProxy(node)["packet_encoding"]);
        Assert.ThrowsExactly<MessageException>(() => Mihomo(node));
        Assert.ThrowsExactly<MessageException>(() => V2rayConfigUtils.GenerateOutbound(node));
    }

    [TestMethod]
    [DataRow(Vless + "type=ws&ed=-1")]
    [DataRow(Vless + "type=ws&path=%2Fa%3Fed%3D128&ed=100")]
    [DataRow(Vless + "type=ws&ed=512&eh=bad%0Aname")]
    [DataRow(Vless + "type=bad-transport")]
    [DataRow(Vless + "type=quic&packetEncoding=packet")]
    [DataRow(Vless + "packetEncoding=unknown")]
    [DataRow(Vless + "type=xhttp&packetEncoding=none")]
    [DataRow(Vless + "type=grpc&authority=authority.example&packetEncoding=none")]
    [DataRow(Vless + "type=kcp&xudp=0")]
    [DataRow(Vless + "type=mkcp")]
    [DataRow("trojan://test@node.example:443?type=mkcp")]
    [DataRow(Vless + "type=ws&ed=512&ed=0")]
    [DataRow(Vless + "packetEncoding=packet&packet-encoding=xudp")]
    [DataRow(Vless + "packet_addr=true&packetAddr=false")]
    [DataRow(Vless + "security=reality&pbk=pubkey&spx=%2Fcustom")]
    [DataRow(Vless + "security=reality&pbk=pubkey&pqv=pq")]
    [DataRow(Proxy + "type: vmess, packet-addr: true, xudp: true}")]
    [DataRow(Proxy + "type: vmess, network: mkcp, mkcp-opts: {tti: 1001}}")]
    [DataRow(Proxy + "type: vmess, network: ws, ws-opts: {headers: {'Bad Header': bad}}}")]
    public void InvalidOrUnsupportedOptionsSkipTheNode(string body)
    {
        Assert.IsEmpty(ShareLink.ParseText(body, out var skipped));
        Assert.AreEqual(1, skipped);
    }
}
