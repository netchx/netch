using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
[DoNotParallelize]
public sealed class SubscriptionDocumentTests
{
    private const string Trojan = "trojan://example@first.example:443#One";
    private const string AlignedTrojan = "trojan://abc@c.example:443#Two";
    private static string MixedBase64 => ShareLink.URLSafeBase64Encode(AlignedTrojan) + "\nYWJj\n" + ShareLink.URLSafeBase64Encode(Trojan);
    private const string Vless = "vless://12345678-1234-4321-b123-123456789abc@second.example:443?";
    private const string Key = "6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    [TestMethod]
    public void EncodedQuerySeparatorsDoNotChangePasswordsPathsOrFragments()
    {
        var node = ShareLink.ParseText(Vless + "type=ws&AMP;security=tls&amp;sni=cert.example&amp;path=%2Fapi%3Fx%3D1%26amp%3By%3D2#A&amp;B").Single();
        var proxy = MihomoConfig.BuildProxy(node, node.Address);
        Assert.AreEqual(true, proxy["tls"]);
        Assert.AreEqual("cert.example", proxy["servername"]);
        Assert.AreEqual("/api?x=1&amp;y=2", node.Path);
        Assert.AreEqual("A&amp;B", node.Remarks);
        var tr = ShareLink.ParseText("trojan://a%26amp%3Bb@h.example:443?type=ws&amp;security=tls").Single();
        Assert.AreEqual("a&amp;b", tr.Password);
        Assert.IsEmpty(ShareLink.ParseText(Vless + "security=tls&amp;security=none"));
    }

    [TestMethod]
    public void WholeMixedAndSeparatelyEncodedLinesPreserveNodeOrder()
    {
        var vl = Vless + "security=tls#Two";
        var encoded = ShareLink.URLSafeBase64Encode(Trojan + "\n" + vl);
        foreach (var payload in new[]
        {
            "#profile-title: Test\n// notes\n" + Trojan + "\n" + ShareLink.URLSafeBase64Encode(vl),
            ShareLink.URLSafeBase64Encode(Trojan) + "\n" + ShareLink.URLSafeBase64Encode(vl),
            "#profile-title: Test\n" + encoded[..16] + "\r\n" + encoded[16..],
            ShareLink.URLSafeBase64Encode("\uFEFF# notes\n" + Trojan + "\n" + ShareLink.URLSafeBase64Encode(vl))
        })
        {
            var servers = ShareLink.ParseText(payload, out var skipped);
            Assert.AreEqual(0, skipped);
            CollectionAssert.AreEqual(new[] { "One", "Two" }, servers.Select(s => s.Remarks).ToArray());
        }
    }

    [TestMethod]
    public void BadBase64LinesCannotMergeCredentialsIntoAnotherRemark()
    {
        var servers = ShareLink.ParseText(MixedBase64, out var skipped);
        Assert.AreEqual(1, skipped);
        CollectionAssert.AreEqual(new[] { "Two", "One" }, servers.Select(s => s.Remarks).ToArray());
        var only = ShareLink.ParseText("YWJj\n" + ShareLink.URLSafeBase64Encode(Trojan), out skipped).Single();
        Assert.AreEqual(1, skipped);
        Assert.AreEqual("One", only.Remarks);
        foreach (var footer in new[] { "// footer", "test" })
        {
            var withFooter = ShareLink.ParseText(ShareLink.URLSafeBase64Encode(AlignedTrojan) + "\n" + footer, out skipped);
            Assert.AreEqual("Two", withFooter.Single().Remarks);
            Assert.AreEqual(footer == "test" ? 1 : 0, skipped);
        }
    }

    [TestMethod]
    public void Base64FoldingCanSplitAnIndentedUriOrItsScheme()
    {
        var text = Trojan + "\n   " + AlignedTrojan + "\r\n\t" + Vless + "type=ws#Three";
        var encoded = ShareLink.URLSafeBase64Encode(text);
        for (var i = 1; i < encoded.Length; i++)
        {
            var nodes = ShareLink.ParseText(encoded.Insert(i, "\r\n"), out var skipped);
            Assert.AreEqual(0, skipped, $"Fold at {i}");
            CollectionAssert.AreEqual(new[] { "One", "Two", "Three" }, nodes.Select(n => n.Remarks).ToArray(), $"Fold at {i}");
        }
        var start = ShareLink.URLSafeBase64Encode(Trojan + "\n   ").Length;
        var folded = encoded[..start] + "\n" + encoded[start..(start + 16)] + "\n" + encoded[(start + 16)..];
        Assert.HasCount(3, ShareLink.ParseText(folded));
    }

    [TestMethod]
    public void FoldedDocumentsKeepUriBoundariesAndEmbeddedUrls()
    {
        // Fold at the beginning of a scheme and again within that URI.
        var prefix = Trojan + "\n";
        var encoded = ShareLink.URLSafeBase64Encode(prefix + AlignedTrojan);
        var start = ShareLink.URLSafeBase64Encode(prefix).Length;
        var folded = encoded[..start] + "\n" + encoded[start..(start + 16)] + "\n" + encoded[(start + 16)..];
        var nodes = ShareLink.ParseText(folded, out var skipped);
        Assert.AreEqual(0, skipped);
        CollectionAssert.AreEqual(new[] { "One", "Two" }, nodes.Select(s => s.Remarks).ToArray());

        const string jsonPrefix = "{\"url\":\" ";
        var json = jsonPrefix + Trojan + "\"}";
        var wrapped = ShareLink.URLSafeBase64Encode(json).Insert(ShareLink.URLSafeBase64Encode(jsonPrefix).Length, "\n");
        Assert.AreEqual(json, ShareLink.UnwrapDocument(wrapped));
        Assert.IsEmpty(ShareLink.ParseText(wrapped));
        for (var i = 1; i < wrapped.IndexOf('\n'); i++)
            Assert.AreEqual(json, ShareLink.UnwrapDocument(wrapped.Insert(i, "\n")), $"JSON fold at {i}");
    }

    [TestMethod]
    public void LinkListHeadingsDoNotTurnEveryLineIntoInvalidJson()
    {
        foreach (var heading in new[] { "[US]", "{bad}" })
        {
            var body = heading + "\n  " + Trojan + "\n" + ShareLink.URLSafeBase64Encode(AlignedTrojan);
            var nodes = ShareLink.ParseText(body, out var skipped);
            Assert.AreEqual(1, skipped);
            CollectionAssert.AreEqual(new[] { "One", "Two" }, nodes.Select(s => s.Remarks).ToArray());
        }
        foreach (var label in new[] { "[Test]", "[US]", "[中国香港]" })
        {
            var separate = ShareLink.URLSafeBase64Encode(label) + "\n" + ShareLink.URLSafeBase64Encode(AlignedTrojan + "A");
            Assert.AreEqual("TwoA", ShareLink.ParseText(separate, out var ignored).Single().Remarks);
            Assert.AreEqual(1, ignored);
            var withBadLine = separate.Replace("\n", "\nYWJj\n");
            Assert.AreEqual("TwoA", ShareLink.ParseText(withBadLine, out ignored).Single().Remarks);
            Assert.AreEqual(2, ignored);
        }
        var annotated = "[US]\n# site: demo\n[West]\n" + Trojan + "-proxies";
        Assert.AreEqual("One-proxies", ShareLink.ParseText(annotated).Single().Remarks);
        foreach (var badJson in new[]
        {
            "{\"servers\": [\n" + Trojan + "\n]}", "[\n" + Trojan + "\n]", "{\"url\":\"bad\"}\n" + Trojan,
            "[US]\n{\"servers\":[\n" + Trojan + "\n]}", "[US]\n# list\n[\n" + Trojan + "\n]"
        })
        {
            var issues = new NodeImportIssues();
            Assert.IsEmpty(ShareLink.ParseText(badJson, issues));
            Assert.AreEqual(0, issues.Skipped);
            Assert.AreEqual(i18N.Translate("Invalid JSON."), issues.Summary);
        }
    }

    [TestMethod]
    public void SpacesInRemarksAndIndentedYamlArePreserved()
    {
        var links = ShareLink.ParseText(Trojan + " US West " + Vless + "security=tls#Two");
        Assert.AreEqual("One US West", links[0].Remarks);
        Assert.AreEqual("Two", links[1].Remarks);
        var yaml = "# profile-title: Example\n    proxies:\n      - {type: trojan, name: X, server: a.example, port: 443, password: example}\n    rules: [MATCH,DIRECT]";
        Assert.AreEqual("X", ShareLink.ParseText(yaml).Single().Remarks);
    }

    [TestMethod]
    public void SameLineProxiesDoNotBecomeAnotherNodesPathOrName()
    {
        var body = Vless + "type=ws&security=tls&path=/ws http://user:demo@http.example:8080\n" +
            Trojan + " US West https://user:demo@https.example:443#Two";
        var nodes = ShareLink.ParseText(body, out var skipped);
        Assert.AreEqual(0, skipped);
        Assert.HasCount(4, nodes);
        Assert.AreEqual("/ws", nodes[0].Path);
        Assert.AreEqual("http.example", nodes[1].Address);
        Assert.AreEqual("One US West", nodes[2].Remarks);
        Assert.AreEqual("Two", nodes[3].Remarks);
        Assert.AreEqual("demo", nodes[3].Password);
        Assert.AreEqual("tls", nodes[3].StreamSecurity);
        var single = ShareLink.ParseText(Trojan + " https://site.example/page?token=demo", out skipped).Single();
        Assert.AreEqual(1, skipped);
        Assert.AreEqual("One", single.Remarks);
        var mixed = ShareLink.ParseText(Trojan + " other://demo@host.example:443 tg://socks?server=relay.example&port=1080", out skipped);
        Assert.AreEqual(1, skipped);
        Assert.AreEqual("One", mixed[0].Remarks);
        Assert.AreEqual("relay.example", mixed[1].Address);
    }

    [TestMethod]
    public void XhttpRejectsExternalDependenciesFromAllImportFormats()
    {
        const string files = """
            {"downloadSettings":{"tlsSettings":{"certificates":[{"certificateFile":"missing.pem","keyFile":"private.pem"}]}}}
            """;
        const string chain = """{"downloadSettings":{"sockopt":{"dialerProxy":"hop"}}}""";
        var xhttp = Vless + "security=tls&type=xhttp&extra=";
        var native = new VLESSServer
        {
            Network = "xhttp", Password = "id", Address = "node.example", Port = 443,
            Extra = """{"downloadSettings":{"realitySettings":{"masterKeyLog":"external.log"}}}"""
        };
        foreach (var text in new[]
        {
            xhttp + Uri.EscapeDataString(files),
            xhttp + Uri.EscapeDataString(chain),
            ShareLink.GetNetchLink(native),
            """{"protocol":"vless","settings":{"address":"host.example","port":443,"id":"id"},"streamSettings":{"network":"xhttp","xhttpSettings":{"extra":EXTRA}}}""".Replace("EXTRA", files),
            """proxies: [{name: example, type: vless, server: node.example, port: 443, uuid: id, network: xhttp, xhttp-opts: {extra: EXTRA}}]""".Replace("EXTRA", chain)
        })
        {
            var issues = new NodeImportIssues();
            Assert.IsEmpty(ShareLink.ParseText(text, issues));
            Assert.AreEqual(1, issues.Skipped);
            StringAssert.Contains(issues.Summary, i18N.TranslateFormat("unsupported options {0}", 1));
        }
        Assert.HasCount(1, ShareLink.ParseText(xhttp + Uri.EscapeDataString(
            """{"downloadSettings":{"address":"cdn.example","port":443},"headers":{"keyFile":"header-value"}}""")));
    }

    [TestMethod]
    [DataRow("realm-id=&realm-id=second")]
    [DataRow("obfs-password=first&obfs-password=second")]
    [DataRow("hostname=one.example&hostname=two.example")]
    [DataRow("obfsPassword=abc&obfsPassword=ABC")]
    public void ConflictingHysteriaParametersDoNotFallBackToTheFirstValue(string query)
    {
        Assert.IsEmpty(ShareLink.ParseText("hy2://demo@hy.example:443?" + query, out var skipped));
        Assert.AreEqual(1, skipped);
    }

    [TestMethod]
    public void Sip008AndBareArraysKeepAuthPluginAndValidSiblings()
    {
        const string items = """
            [{"id":"abc","remarks":"A","method":"aes-128-gcm","server":"a.example","server_port":"443",
              "password":"p:a=1","plugin":"obfs-local","plugin_opts":"obfs=tls;obfs-host=host.example"},
             {"server":"broken.example","server_port":-1,"method":"aes-128-gcm","password":"pw"},
             {"server":"https://example.org/path","server_port":443,"method":"aes-128-gcm","password":"pw"},
             {"server":"b.example","server_port":8388,"method":"aes-256-gcm","password":"pw"}]
            """;
        foreach (var json in new[] { items, "{\"version\":1,\"servers\":" + items + "}", ShareLink.URLSafeBase64Encode(items) })
        {
            var ns = ShareLink.ParseText(json, out var skipped);
            Assert.AreEqual(2, skipped);
            Assert.HasCount(2, ns);
            Assert.AreEqual("A", ns[0].Remarks);
            var first = ShareLink.ParseText(ShareLink.GetShareLink(ns[0])).Single();
            Assert.AreEqual("p:a=1", first.Password);
            Assert.AreEqual("obfs=tls;obfs-host=host.example", first.ProtoExtra.SsPluginOptions);
            Assert.AreEqual(8388, ns[1].Port);
        }
    }

    [TestMethod]
    public void ShadowsocksPluginFlagsAreConsistentAcrossUriAndJson()
    {
        const string prefix = "ss://aes-128-gcm:test@node.example:443/?plugin=v2ray-plugin&plugin-opts=";
        const string json = """
            {"type":"shadowsocks","server":"node.example","server_port":443,"method":"aes-128-gcm",
             "password":"test","plugin":"v2ray-plugin","plugin_opts":"mode=websocket;host=cdn.example;tls=true"}
            """;
        foreach (var input in new[] { prefix + "mode%3Dwebsocket%3Bhost%3Dcdn.example%3Btls%3D1", json })
        {
            var node = ShareLink.ParseText(input).Single();
            var shared = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
            var opts = (System.Collections.Generic.Dictionary<string, object>)MihomoConfig.BuildProxy(shared, shared.Address)["plugin-opts"];
            Assert.AreEqual(true, opts["tls"]);
            Assert.AreEqual("cdn.example", opts["host"]);
        }
        foreach (var options in new[] { "tls=false", "tls;tls=0", "tls;cert=/local.crt;key=/local.key" })
            Assert.IsEmpty(ShareLink.ParseText(prefix + Uri.EscapeDataString(options)));
    }

    [TestMethod]
    public void IncompleteWireGuardEndpointsAndUnknownCiphersCannotFallbackToDefaults()
    {
        var key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(n => (byte)n).ToArray());
        var input = $$"""
            {"endpoints":[{"type":"wireguard","address":["10.0.0.1/32"],"private_key":"{{key}}",
                "peers":[{"address":"wg.example","port":443,"public_key":"{{key}}"}]}],
             "outbounds":[{"type":"vmess","uuid":"custom-id","server":"vm.example","server_port":443,"security":"INVALID"}]}
            """;
        Assert.IsEmpty(ShareLink.ParseText(input, out var skipped));
        Assert.AreEqual(2, skipped);
    }

    [TestMethod]
    public void InlineProvidersAndTopLevelProxiesCanCoexistWithoutFetchingRemoteSources()
    {
        const string yaml = """
            common: &base {type: trojan, server: a.example, port: 443, password: demo}
            proxies: [{<<: *base, name: A}]
            proxy-providers:
              remote: {type: http, url: https://invalid.example/nodes}
              others:
                type: inline
                payload:
                  - {<<: *base, name: B}
                  - {<<: *base, name: invalid, port: -1}
              filtered: {type: inline, filter: private, payload: [{<<: *base, name: ShouldNotImport}]}
            ---
            proxies:
              - {name: C, server: b.example, type: socks5, port: 1080}
            """;
        var nodes = ShareLink.ParseText(yaml, out var skipped);
        Assert.AreEqual(2, skipped);
        CollectionAssert.AreEqual(new[] { "A", "B", "C" }, nodes.Select(s => s.Remarks).ToArray());
        var inline = """{"proxy-providers":{"a":{"type":"inline","payload":[{"name":"x","type":"http","server":"p.example","port":80}]}}}""";
        Assert.IsInstanceOfType<HttpServer>(ShareLink.ParseText(inline).Single());
    }

    [TestMethod]
    public void InvalidSecurityAndUnsupportedTransportsCannotMasqueradeAsWorkingNodes()
    {
        var list = string.Join("\n", new[]
        {
            "masque://synthetic@example.org:443?publickey=public&address=10.0.0.1%2F32",
            "masque://synthetic@example.org:443?private_key=demo",
            "socks5://u:p@node.example:443?tls=true",
            Vless + "security=reality&pbk=bad",
            Vless + "security=tls&pbk=" + Key,
            Vless + "encryption=mlkem768x25519plus.bad.invalid.bad",
            Vless + "encryption=mlkem768x25519plus.native.0rtt.short",
            Vless + "type=grpc&authority=cdn.example&serviceName=demo",
            Vless + "type=grpc&mode=multi&serviceName=demo",
            Vless + "type=tcp&headerType=http&host=a.example",
            Vless + "type=tcp&headerType=unsupported",
            "ss://aes-128-gcm:demo@node.example:443/?plugin=unknown",
            Vless + "security=reality&pbk=" + Key,
            Vless + "encryption=mlkem768x25519plus.native.1rtt.100-35-100." + Key,
            "https://" + ShareLink.URLSafeBase64Encode("user:pass:word") + "@http.example:443",
            Trojan
        });
        var nodes = ShareLink.ParseText(list, out var skipped);
        Assert.AreEqual(11, skipped);
        Assert.HasCount(5, nodes);
        Assert.AreEqual("http", MihomoConfig.BuildProxy(nodes[0], nodes[0].Address)["network"]);
        Assert.AreEqual("user", nodes[3].Username);
        Assert.AreEqual("pass:word", nodes[3].Password);
        Assert.AreEqual("One", nodes[4].Remarks);
    }

    [TestMethod]
    public void MetadataFallsBackToCommentsOrResponseFilename()
    {
        using var response = new HttpResponseMessage();
        response.Content.Headers.ContentDisposition = new("attachment") { FileNameStar = "Provider.yaml" };
        var meta = new SubscriptionMetadata(response);
        Assert.AreEqual("Provider", meta.Title);
        ShareLink.ParseCandidates(ShareLink.URLSafeBase64Encode("#profile-title: First%20Node\n#profile-update-interval: 2d\n" +
            "#profile-web-page-url: file:///ignored\n#subscription-userinfo: total=75\n" + Trojan), new NodeImportIssues(), meta);
        Assert.AreEqual("First Node", meta.Title);
        Assert.AreEqual(48, meta.IntervalHours);
        Assert.AreEqual("total=75", meta.UserInfo);
        Assert.IsNull(meta.WebPageUrl);
    }

    [TestMethod]
    public async Task SubscriptionUpdatesKeepUserChoicesAndDoNotReplaceNodesWithWebPages()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)tcp.LocalEndpoint).Port}/";
        tcp.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add(url);
        listener.Start();
        var before = Netch.Global.Settings;
        Netch.Global.Settings = new Setting();
        try
        {
            var sub = new Subscription { Link = url, Remark = "127.0.0.1", UpdateIntervalHours = 6 };
            async Task<int> Refresh(string content, bool first = false)
            {
                var task = SubscriptionUtil.UpdateCoreAsync(sub, addOnSuccess: first);
                var context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5));
                context.Response.ContentType = "text/plain; charset=utf-8";
                context.Response.AddHeader("Profile-Title", "base64:" + ShareLink.URLSafeBase64Encode("示例订阅"));
                context.Response.AddHeader("Profile-Update-Interval", "12");
                context.Response.AddHeader("Profile-Web-Page-Url", "https://panel.example/home");
                context.Response.Close(Encoding.UTF8.GetBytes(content), false);
                return await task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            var body = "#profile-title: fallback\n#subscription-userinfo: upload=1; download=2; total=50; expire=1900000000\n" + Trojan;
            Assert.AreEqual(1, await Refresh(body, true));
            Assert.AreEqual("示例订阅", sub.Remark);
            Assert.AreEqual(12, sub.UpdateIntervalHours);
            Assert.AreEqual(47UL, sub.TrafficRemaining);
            Assert.AreEqual(1900000000L, sub.Expiration?.ToUnixTimeSeconds());
            Assert.AreEqual("https://panel.example/home", sub.WebPageUrl);
            var original = Netch.Global.Settings.Server.Single();
            var updated = sub.LastUpdated;
            foreach (var bad in new[]
            {
                "https://panel.example/sub/help?code=test", "https://panel.example", "https://panel.example:443/?token=demo",
                "https://panel.example:", "https://panel.example:443/?token", "https://panel.example:443/?token=demo&sni=x.example",
                "https://demo@panel.example?token=hidden", "https://demo@panel.example", Vless + "type=grpc&mode=multi"
            })
            {
                Assert.AreEqual(0, await Refresh(bad));
                Assert.IsTrue(sub.UpdateFailed);
                Assert.AreSame(original, Netch.Global.Settings.Server.Single());
                Assert.AreEqual(updated, sub.LastUpdated);
            }
            original.Group = sub.Remark = "Local";
            sub.UpdateIntervalHours = 0;
            Assert.AreEqual(2, await Refresh(body + "\nhttps://proxy.example:443"));
            Assert.AreEqual("Local", sub.Remark);
            Assert.AreEqual(0, sub.UpdateIntervalHours);
            Assert.AreEqual(original.Id, Netch.Global.Settings.Server[0].Id);
            Assert.IsFalse(sub.UpdateFailed);
            Assert.AreEqual("", sub.LastImportIssue);

            Assert.AreEqual(2, await Refresh(MixedBase64));
            Assert.IsFalse(sub.UpdateFailed);
            Assert.AreNotEqual("", sub.LastImportIssue);
            CollectionAssert.AreEqual(new[] { "Two", "One" }, Netch.Global.Settings.Server.Select(s => s.Remarks).ToArray());
            Assert.AreEqual(original.Id, Netch.Global.Settings.Server[1].Id);
        }
        finally
        {
            Netch.Global.Settings = before;
        }
    }
}
