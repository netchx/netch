using System;
using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public class SubscriptionYamlTests
{
    [TestMethod]
    public void ScalarAlpnAndAlternateFieldNamesAreConvertedToCoreValues()
    {
        const string yaml = """
            base: &base {type: vmess, uuid: custom-id, server: node.example, port: 443, tls: true}
            proxies:
              - {<<: *base, name: good, alter_id: 2, packetEncoding: xudp, alpn: h2}
              - {<<: *base, name: conflict, alterId: 0, alter-id: 2}
              - {<<: *base, name: bad, alter-id: -1}
            """;
        var node = ShareLink.ParseText(yaml, out var skipped).Single();
        Assert.AreEqual(2, skipped);
        var proxy = MihomoConfig.BuildProxy(node, node.Address);
        Assert.AreEqual(2, proxy["alterId"]);
        Assert.AreEqual("xudp", proxy["packet-encoding"]);
        Assert.AreEqual("h2", node.GetAlpn().Single());
        Assert.IsEmpty(ShareLink.ParseText("vmess://custom-id@node.example:443?aid=-1"));
    }

    [TestMethod]
    public void MergeKeysRespectOverridesAndLeftToRightPrecedence()
    {
        const string yaml = """
            transport: &ws {path: /shared, headers: {Host: cdn.example}}
            base: &base {type: vless, server: primary.example, port: 443, uuid: my-id, tls: true}
            other: &other {server: secondary.example, port: 8443, servername: cert.example}
            common: &common {<<: [*base, *other], network: ws}
            list: &list
              proxies:
                - name: first
                  port: 1234
                  <<: *common
                  ws-opts: {<<: *ws, path: /node}
                - {<<: *common, name: second, ws-opts: *ws}
            <<: *list
            """;

        Assert.IsTrue(ClashProxyList.IsClashYaml(yaml));
        var nodes = ShareLink.ParseText(yaml, out var skipped);
        Assert.AreEqual(0, skipped);
        Assert.AreEqual(2, nodes.Count);
        Assert.AreEqual(1234, nodes[0].Port);
        Assert.AreEqual(443, nodes[1].Port);
        Assert.AreEqual("/node", nodes[0].Path);
        Assert.AreEqual("/shared", nodes[1].Path);
        foreach (var node in nodes)
        {
            Assert.AreEqual("primary.example", node.Address);
            Assert.AreEqual("cert.example", node.Sni);
            Assert.AreEqual("cdn.example", node.RequestHost);
            Assert.AreEqual("my-id", node.Password);
        }
    }

    [TestMethod]
    public void XhttpExtraExpandsMergedAndSharedMappingsWithoutChangingJsonKeys()
    {
        const string yaml = """
            options: &options {xPaddingBytes: 120, noGRPCHeader: true, custom_key: a, Custom_Key: b}
            header: &header {User_Agent: Demo, X: '0123'}
            proxies:
              - name: merged
                type: vless
                server: host.example
                port: 443
                uuid: test
                network: xhttp
                xhttp-opts:
                  extra:
                    <<: [*options, {noGRPCHeader: false}]
                    xPaddingBytes: 240
                    headers: {<<: *header, X: other}
                    nested: [*header, *header]
            """;
        var node = ShareLink.ParseText(yaml).Single();
        using var doc = JsonDocument.Parse(node.Extra);
        var extra = doc.RootElement;
        Assert.IsFalse(extra.TryGetProperty("<<", out _));
        Assert.AreEqual(240, extra.GetProperty("xPaddingBytes").GetInt32());
        Assert.IsTrue(extra.GetProperty("noGRPCHeader").GetBoolean());
        Assert.AreEqual("a", extra.GetProperty("custom_key").GetString());
        Assert.AreEqual("b", extra.GetProperty("Custom_Key").GetString());
        Assert.AreEqual("Demo", extra.GetProperty("headers").GetProperty("User_Agent").GetString());
        Assert.AreEqual("other", extra.GetProperty("headers").GetProperty("X").GetString());
        foreach (var item in extra.GetProperty("nested").EnumerateArray())
            Assert.AreEqual("0123", item.GetProperty("X").GetString());
    }

    [TestMethod]
    public void RecursiveAliasesSkipOnlyTheAffectedNodeAndLeaveStringExtraUntouched()
    {
        const string yaml = """
            base: &base {type: vless, server: host.example, port: 443, uuid: test, network: xhttp}
            proxies:
              - {<<: *base, name: recursive-map, xhttp-opts: {extra: &map {child: *map}}}
              - {<<: *base, name: recursive-array, xhttp-opts: {extra: {nested: &seq [*seq]}}}
              - {<<: *base, name: recursive-merge, xhttp-opts: {extra: &self {<<: *self}}}
              - {<<: *base, name: valid, xhttp-opts: {extra: '{"xPaddingBytes":"100-200"}'}}
            """;
        var node = ShareLink.ParseText(yaml, out var skipped).Single();
        Assert.AreEqual(3, skipped);
        Assert.AreEqual("valid", node.Remarks);
        Assert.AreEqual("""{"xPaddingBytes":"100-200"}""", node.Extra);
    }

    [TestMethod]
    public void BadMergesAndConflictingAliasesSkipOnlyAffectedNodes()
    {
        const string yaml = """
            base: &base {type: vless, server: node.example, port: 443, uuid: custom-id}
            proxies:
              - &loop {<<: *loop, name: loop}
              - {<<: [*base, 1], name: invalid}
              - {<<: *base, name: conflict, skip-cert-verify: true, skip_cert_verify: false}
              - {<<: *base, name: unsupported, private_option: false}
              - {<<: *base, name: interface, interface-name: custom}
              - {<<: *base, name: mark, routing-mark: 1}
              - {<<: *base, name: good, interface_name: '', routing_mark: 0, TLS: 1, skip_cert_verify: 0}
            """;

        var node = ShareLink.ParseText(yaml, out var skipped).Single();
        Assert.AreEqual(6, skipped);
        Assert.AreEqual("good", node.Remarks);
        Assert.AreEqual("tls", node.StreamSecurity);
        Assert.AreEqual(false, node.AllowInsecure);
    }

    [TestMethod]
    public void CustomIdsAreKeptForVMessAndVlessOnly()
    {
        const string yaml = """
            base: &base {server: test.example, port: 443, uuid: my-custom-id}
            proxies:
              - {<<: *base, name: vm, type: vmess, alterid: 0, cipher: auto}
              - {<<: *base, name: vl, type: vless}
              - {<<: *base, name: tuic, type: tuic, password: test}
              - {<<: *base, name: empty, type: vless, uuid: ''}
            """;

        var nodes = ShareLink.ParseText(yaml, out var skipped);
        Assert.AreEqual(2, skipped);
        Assert.AreEqual(2, nodes.Count);
        foreach (var node in nodes)
        {
            Assert.AreEqual("my-custom-id", node.Password);
            Assert.AreEqual(node.Password, ShareLink.ParseText(ShareLink.GetShareLink(node)).Single().Password);
            Assert.IsTrue(Guid.TryParse(MihomoConfig.BuildProxy(node, node.Address)["uuid"]?.ToString(), out _));
        }
    }

    [TestMethod]
    public void OptionAliasesDoNotRewriteUserDefinedHeaders()
    {
        const string yaml = """
            headers: &h {X_Custom: value}
            proxies:
              - name: http
                type: http
                server: http.example
                port: 8080
                headers: {<<: *h, X-Other: test}
            """;

        var headers = ShareLink.ParseText(yaml).Single().ProtoExtra.HttpHeaders;
        StringAssert.Contains(headers, "X_Custom: value");
        StringAssert.Contains(headers, "X-Other: test");
    }

    [TestMethod]
    public void HysteriaObfuscationCannotSilentlyChangeOrDisappear()
    {
        const string uris = """
            hy2://pw@h.example:443/?obfs=salamander
            hy2://pw@h.example:443/?obfs=unknown&obfs-password=x
            hy2://pw@h.example:443/?obfs=none&obfs-password=x
            hy2://pw@h.example:443/?obfs=gecko&obfs-password=x&obfs-min-packet-size=400&obfs-max-packet-size=50
            hy2://pw@h.example:443/?obfs=salamander&obfs-password=x&obfs-min-packet-size=12
            hy2://pw@h.example:443/?obfs_password=p%252Fq
            """;
        const string yaml = """
            base: &base {type: hysteria2, server: h.example, port: 443, password: pw}
            proxies:
              - {<<: *base, name: missing, obfs: salamander}
              - {<<: *base, name: unknown, obfs: invalid, obfs-password: x}
              - {<<: *base, name: bad, obfs: gecko, obfs-password: x, obfs-min-packet-size: 0}
              - {<<: *base, name: realm, realm-opts: {enable: true}}
              - {<<: *base, name: good, realm-opts: {enable: false}, obfs: GECKO, obfs_password: x, obfs_min_packet_size: 128}
            """;

        var legacy = ShareLink.ParseText(uris, out var badLinks).Single();
        Assert.AreEqual(5, badLinks);
        Assert.AreEqual("salamander", legacy.ProtoExtra.Obfs);
        Assert.AreEqual("p%2Fq", legacy.ProtoExtra.SalamanderPass);
        var gecko = ShareLink.ParseText(yaml, out var badYaml).Single();
        Assert.AreEqual(4, badYaml);
        Assert.AreEqual("gecko", gecko.ProtoExtra.Obfs);
        Assert.AreEqual("128", gecko.ProtoExtra.GeckoMinPacketSize);
        gecko.ProtoExtra.Obfs = "invalid";
        Assert.IsFalse(new Hysteria2Util().CheckServer(gecko));
    }
}
