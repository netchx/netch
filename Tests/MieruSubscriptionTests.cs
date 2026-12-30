using System;
using System.Linq;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Enums;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
[DoNotParallelize]
public sealed class MieruSubscriptionTests
{
    private const string Simple = "mierus://a%2Bb:p%2540@node.example?profile=Work+1&";

    [TestMethod]
    public void SimpleLinksKeepBindingOrderProfileAndLocalRemark()
    {
        var nodes = ShareLink.ParseText(Simple +
            "port=443&port=443&port=1000-1010&protocol=UDP&protocol=TCP&protocol=TCP&mtu=1400&traffic-pattern=CIA%2B#Office",
            out var skipped);
        Assert.AreEqual(0, skipped);
        CollectionAssert.AreEqual(new[] { 443, 443, 1000 }, nodes.Select(x => x.Port).ToArray());
        CollectionAssert.AreEqual(new[] { "UDP", "TCP", "TCP" }, nodes.Select(x => x.ProtoExtra.MieruTransport).ToArray());
        Assert.AreEqual("1000-1010", nodes.Last().ProtoExtra.MieruPortRange);
        Assert.AreEqual(3, nodes.Select(x => x.Id).Distinct().Count());
        Assert.AreEqual(3, nodes.Select(x => x.Remarks).Distinct().Count());
        foreach (var node in nodes)
        {
            var link = ShareLink.GetShareLink(node);
            StringAssert.Contains(link, "profile=Work%201");
            StringAssert.Contains(link, "mtu=1400");
            var again = ShareLink.ParseText(link).Single();
            Assert.AreEqual("Work 1", again.ProtoExtra.MieruProfile);
            Assert.AreEqual("CIA+", again.ProtoExtra.MieruTrafficPattern);
            Assert.AreEqual("a+b", again.Username);
            Assert.AreEqual("p%40", again.Password);
            Assert.AreEqual(node.Remarks, again.Remarks);
            Assert.AreEqual(node.ProtoExtra.MieruTransport, again.ProtoExtra.MieruTransport);
            Assert.AreEqual(node.ProtoExtra.MieruPortRange, again.ProtoExtra.MieruPortRange);
        }
    }

    [TestMethod]
    public void AmbiguousPairsAreRejectedAndBadBindingsDoNotHideGoodOnes()
    {
        foreach (var values in new[] { "port=80&port=81&protocol=TCP", "port=80&protocol=TCP&protocol=UDP",
                     "port=443&protocol=UDP&transport=TCP", "port=80&port-range=200-300", "port=80&mtu=bad",
                     "port=80&mtu=1501", "port=80&mtu=1279", "port=80&mtu=1400&mtu=1300" })
        {
            Assert.IsEmpty(ShareLink.ParseText(Simple + values, out var skipped), values);
            Assert.AreEqual(1, skipped, values);
        }
        var good = ShareLink.ParseText(Simple +
            "port=bad&protocol=TCP&port=44&protocol=unknown&port=443&protocol=UDP", out var invalid);
        Assert.AreEqual(2, invalid);
        Assert.AreEqual(443, good.Single().Port);
        var legacy = ShareLink.ParseText("mieru://user:pass@[::1]:443?transport=tcp#My%20Node").Single();
        StringAssert.Contains(ShareLink.GetShareLink(legacy), "profile=My%20Node");
        Assert.AreEqual("::1", legacy.Address);
    }

    [TestMethod]
    public void ExplicitMieruDefaultsHaveTheSameMeaningInClashAndSimpleLinks()
    {
        const string simple = Simple + "port=443&protocol=TCP&multiplexing=MULTIPLEXING_DEFAULT&handshake-mode=HANDSHAKE_DEFAULT";
        var util = new MieruUtil();
        Assert.IsTrue(util.CheckServer(util.ParseUri(simple).Single()));
        foreach (var source in new[]
                 {
                     simple,
                     """
                     proxies:
                       - {name: Test, type: mieru, server: node.example, port: 443, username: demo, password: demo,
                          transport: TCP, multiplexing: MULTIPLEXING_DEFAULT, handshake-mode: HANDSHAKE_DEFAULT}
                     """
                 })
        {
            var item = ShareLink.ParseText(source).Single();
            var saved = ShareLink.ParseText(ShareLink.GetShareLink(item)).Single();
            Assert.IsNull(saved.ProtoExtra.MieruMultiplexing);
            Assert.IsNull(saved.ProtoExtra.MieruHandshakeMode);
            Assert.IsNull(ServerEditorHelper.ValidateForSave(saved, new MieruUtil()));
        }
    }

    [TestMethod]
    public void NonDefaultMtuOnlyNeedsAnOverrideForUdp()
    {
        const string pair = Simple + "port=443&protocol=TCP&port=443&protocol=UDP&mtu=1350";
        var tcp = ShareLink.ParseText(pair, out var skipped).Single();
        Assert.AreEqual(1, skipped);
        Assert.AreEqual("TCP", tcp.ProtoExtra.MieruTransport);
        Assert.AreEqual(1350, tcp.ProtoExtra.MieruMtu);
        var settings = Netch.Global.Settings;
        var previous = settings.CustomCores;
        var custom = new CustomCore { Protocol = EConfigType.Mieru, Mode = CustomCoreMode.CliArguments, ArgumentsTemplate = "--mtu {mtu}" };
        settings.CustomCores = [custom];
        try
        {
            var issues = new NodeImportIssues();
            var nodes = ShareLink.ParseCandidates(pair, issues);
            issues.FilterByCore(nodes, new Subscription { CustomCoreId = custom.Id });
            var udp = nodes.Single(node => node.ProtoExtra.MieruTransport == "UDP");
            Assert.AreEqual("--mtu 1350", CustomCoreHelper.RenderArguments(custom.ArgumentsTemplate, udp, udp.Address, "127.0.0.1", 1080));
            Assert.ThrowsExactly<MessageException>(() => MihomoConfig.BuildProxy(udp, udp.Address));
            udp.ProtoExtra.CustomCoreId = custom.Id;
            custom.ArgumentsTemplate = "--port {port}";
            Assert.IsNotNull(ServerEditorHelper.ValidateForSave(udp, new MieruUtil()));
            custom.ArgumentsTemplate = "--config {config_file}";
            custom.ConfigTemplate = """{"mtu": {mtu|1400}}""";
            Assert.IsNull(ServerEditorHelper.ValidateForSave(udp, new MieruUtil()));
            var empty = new MieruServer { Port = 443, ProtoExtra = udp.ProtoExtra };
            Assert.AreEqual("Enter an address and a valid port.", ServerEditorHelper.ValidateForSave(empty, new MieruUtil()));
            udp.ProtoExtra.MieruMtu = null;
            Assert.AreEqual("1400", CustomCoreHelper.RenderArguments("{mtu}", udp, udp.Address, "127.0.0.1", 1080));
        }
        finally { settings.CustomCores = previous; }
    }

    // Independent protobuf fixtures with one-byte lengths. No dependency on the parser's DTOs.
    private static byte[] Field(int tag, byte[] value) => [checked((byte)(tag * 8 + 2)), checked((byte)value.Length), .. value];
    private static byte[] Text(int tag, string value) => Field(tag, Encoding.UTF8.GetBytes(value));
    private static byte[] Profile(string name, params byte[] servers) => Field(1,
        [.. Text(1, name), .. Field(2, [.. Text(1, "demo"), .. Text(2, "pw")]), .. servers]);
    private static byte[] Endpoint(string host, params byte[] bindings) => Field(3, [.. Text(2, host), .. bindings]);
    private static string Link(params byte[] data) => "mieru://" + Convert.ToBase64String(data);

    [TestMethod]
    [DataRow("--port {port} {?mieru_port_range: --mtu {mtu}}", "", false)]
    [DataRow("--port {port} {?mieru_transport: --mtu {mtu}}", "", true)]
    [DataRow("--mtu {mieru_port_range|mtu}", "", true)]
    [DataRow("--mtu {port|mtu}", "", false)]
    [DataRow("--port {port} {?mieru_port_range: --config {config_file}}", "mtu={mtu}", false)]
    [DataRow("--config {config_file}", "{?mieru_port_range: mtu={mtu}}", false)]
    [DataRow("--config {config_file}", "{?mieru_transport: mtu={MTU|1400}}", true)]
    public void NonDefaultUdpMtuRequiresAnActiveTemplateValue(string args, string config, bool supported)
    {
        var settings = Netch.Global.Settings;
        var previous = settings.CustomCores;
        var custom = new CustomCore
        {
            Protocol = EConfigType.Mieru, Mode = CustomCoreMode.CliArguments, IsProtocolDefault = true,
            ArgumentsTemplate = args, ConfigTemplate = config
        };
        settings.CustomCores = [custom];
        try
        {
            const string uri = Simple + "port=443&protocol=UDP&mtu=1350";
            var node = ShareLink.ParseCandidates(uri, new NodeImportIssues()).Single();
            var rendered = CustomCoreHelper.RenderArguments(args, node, node.Address, "127.0.0.1", 1080, "node.conf");
            if (rendered.Contains("node.conf"))
                rendered += CustomCoreHelper.RenderConfigTemplate(config, ".conf", node, node.Address, "127.0.0.1", 1080);
            Assert.AreEqual(supported, rendered.Contains("1350"));
            Assert.AreEqual(supported, ServerEditorHelper.ValidateForSave(node, new MieruUtil()) == null);
            Assert.AreEqual(supported, ShareLink.ParseText(uri).Count == 1);
        }
        finally { settings.CustomCores = previous; }
    }

    [TestMethod]
    public void FullConfigReadsOnlyProfilesAndPreservesEndpointOptions()
    {
        var tcp = Field(3, [8, 80, 16, 2]);
        var udp = Field(3, [16, 1, .. Text(3, "200-205")]);
        var link = Link([.. Profile("work", [.. Endpoint("one.example", [.. tcp, .. udp]),
            .. Field(3, [.. Text(1, "::1"), .. tcp]), 32, 248, 10, 42, 2, 8, 3, 48, 2, 58, 2, 8, 1]),
            .. Profile("home", Endpoint("two.example", tcp)), .. Text(2, "home"), 32, 56, 56, 1]);
        var nodes = ShareLink.ParseText(link, out var skipped);
        Assert.AreEqual(0, skipped);
        CollectionAssert.AreEqual(new[] { "one.example", "one.example", "::1", "two.example" }, nodes.Select(n => n.Address).ToArray());
        var extra = nodes[1].ProtoExtra;
        Assert.AreEqual("work", extra.MieruProfile);
        Assert.AreEqual("UDP", extra.MieruTransport);
        Assert.AreEqual("200-205", extra.MieruPortRange);
        Assert.AreEqual(1400, extra.MieruMtu);
        Assert.AreEqual("MULTIPLEXING_MIDDLE", extra.MieruMultiplexing);
        Assert.AreEqual("HANDSHAKE_NO_WAIT", extra.MieruHandshakeMode);
        Assert.AreEqual("CAE=", extra.MieruTrafficPattern);
        Assert.AreEqual("home", nodes.Last().Remarks);
        Assert.AreEqual("demo", nodes.Last().Username);
        Assert.AreEqual("pw", nodes.Last().Password);
        Assert.AreEqual(4, nodes.Select(n => n.Id).Distinct().Count());
    }

    [TestMethod]
    public void RepeatedEmbeddedMessagesKeepAllTrafficFieldsAndCannotEraseADialer()
    {
        var endpoint = Endpoint("node.example", Field(3, [8, 80, 16, 2]));
        var link = Link([
            .. Profile("dial", [.. endpoint, .. Field(8, [8, 1]), .. Field(8, [])]),
            .. Profile("ok", [.. Field(7, [8, 1]), .. endpoint, .. Field(7, [26, 2, 16, 42]),
                .. Field(7, []), .. Field(8, [])])
        ]);

        var node = ShareLink.ParseText(link, out var skipped).Single();
        Assert.AreEqual(1, skipped);
        Assert.AreEqual("ok", node.ProtoExtra.MieruProfile);
        var pattern = Convert.ToBase64String(new byte[] { 8, 1, 26, 2, 16, 42 });
        Assert.AreEqual(pattern, node.ProtoExtra.MieruTrafficPattern);
        Assert.AreEqual(pattern, ShareLink.ParseText(ShareLink.GetShareLink(node)).Single().ProtoExtra.MieruTrafficPattern);
    }

    [TestMethod]
    public void MalformedNestedMessagesAndUnsupportedDialersAreIsolated()
    {
        var tcp = Field(3, [8, 81, 16, 2]);
        var link = Link([.. Field(1, [10, 100]), .. Profile("dial", [.. Endpoint("proxy.example", tcp), 66, 2, 8, 1]),
            .. Profile("ok", [.. Field(3, [10, 100]), .. Endpoint("ok.example",
                [.. Field(3, [8, 128]), .. Field(3, [8, 81, 16, 9]), .. tcp])])]);
        var node = ShareLink.ParseText(link, out var skipped).Single();
        Assert.AreEqual(5, skipped);
        Assert.AreEqual("ok.example", node.Address);
        Assert.AreEqual(81, node.Port);
        Assert.IsEmpty(ShareLink.ParseText("mieru://!!!", out skipped));
        Assert.AreEqual(1, skipped);
    }
}
