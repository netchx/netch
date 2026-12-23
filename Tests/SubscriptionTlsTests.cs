using System;
using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public sealed class SubscriptionTlsTests
{
    private const string Id = "ac7f559b-d6d0-4bdc-96b1-5e0bd260779f";
    private const string Vless = $"vless://{Id}@node.example:443?";
    private static readonly string Pin = string.Concat(Enumerable.Repeat("ab", 32));

    [TestMethod]
    public void NaiveSkipsUnsupportedTlsOverridesAndKeepsVerifiedNodes()
    {
        const string prefix = "naive+https://u:p@node.example?";
        foreach (var query in new[]
        {
            "insecure=1", "allowInsecure=true", "skip-cert-verify=1", "tls=0", "security=none",
            "alpn=h2", "fp=chrome", "disable_sni=true", "certificate=bad", "cert=bad", "pinSHA256=" + Pin,
            "client_key_path=key.pem", "client_certificate_path=cert.pem", "utls=0&utls=1", "cert=&cert=bad",
            "sni=a.example&server_name=b.example", "server-name=a.example&servername=b.example"
        })
        {
            Assert.IsEmpty(ShareLink.ParseText(prefix + query, out var skipped), query);
            Assert.AreEqual(1, skipped, query);
        }

        var verified = ShareLink.ParseText(prefix + "sni=ca.example&insecure=0&insecure-concurrency=3").Single();
        Assert.AreEqual("ca.example", verified.Sni);
        Assert.AreEqual(3, verified.ProtoExtra.InsecureConcurrency);
        Assert.IsFalse(verified.AllowInsecure.Value);
        Assert.AreEqual("cert.example", ShareLink.ParseText(prefix + "server_name=cert.example").Single().Sni);
        Assert.AreEqual("a.example", ShareLink.ParseText(prefix + "sni=a.example&servername=A.example").Single().Sni);

        const string yaml = """
            proxies:
              - {type: naive, name: skip, server: host.example, port: 443, password: p, skip-cert-verify: true}
              - {type: naive, name: plain, server: host.example, port: 443, password: p, tls: false}
              - {type: naive, name: alpn, server: host.example, port: 443, password: p, alpn: [h2]}
              - {type: naive, name: fp, server: host.example, port: 443, password: p, client-fingerprint: chrome}
              - {type: naive, name: good, server: host.example, port: 443, password: p, skip-cert-verify: false}
            """;
        Assert.AreEqual("good", ShareLink.ParseText(yaml, out var rejected).Single().Remarks);
        Assert.AreEqual(4, rejected);
    }

    [TestMethod]
    public void NaiveSharesEffectiveTlsSettingsWithoutChangingLegacyNodes()
    {
        var legacy = new NaiveServer
        {
            Address = "127.0.0.1", Port = 443, Password = "pw", Sni = "cert.example",
            Cert = CoreConfigAndValidation.SelfSignedPem.Value, AllowInsecure = true, Alpn = "h2", Fingerprint = "chrome"
        };
        var imported = ShareLink.ParseText(ShareLink.GetShareLink(legacy)).Single();
        Assert.AreEqual(legacy.Cert, imported.Cert);
        Assert.AreEqual(legacy.Sni, imported.Sni);
        Assert.IsNull(imported.AllowInsecure);
        Assert.AreEqual("", imported.Alpn);
        Assert.AreEqual("", imported.Fingerprint);
        Assert.AreEqual(true, legacy.AllowInsecure);
        Assert.AreEqual("h2", legacy.Alpn);
        Assert.AreEqual("chrome", legacy.Fingerprint);
    }

    [TestMethod]
    public void UriSecurityIsNormalizedWithoutFallingBackToPlaintext()
    {
        var tls = ShareLink.ParseText(Vless + "security=TLS&servername=tls.example").Single();
        Assert.AreEqual("tls", tls.StreamSecurity);
        var proxy = MihomoConfig.BuildProxy(tls, tls.Address);
        Assert.AreEqual(true, proxy["tls"]);
        Assert.AreEqual("tls.example", proxy["servername"]);
        Assert.AreEqual("tls", ShareLink.ParseText(Vless + "tls=1").Single().StreamSecurity);

        var reality = ShareLink.ParseText(Vless + "security=ReALiTY&pbk=6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA&sid=abcd").Single();
        Assert.AreEqual("reality", reality.StreamSecurity);
        Assert.IsTrue(MihomoConfig.BuildProxy(reality, reality.Address).ContainsKey("reality-opts"));

        foreach (var link in new[]
        {
            Vless + "security=tlss",
            Vless + "security=tls&tls=0",
            "trojan://pw@node.example?security=unknown",
            "https://node.example?security=unknown",
            "anytls://pw@node.example?security=reality",
            Vless + "security=tls&insecure=1&allowInsecure=0",
            Vless + "security=none&Security=TLS",
            Vless + "security=tls&insecure=1&insecure=0",
            Vless + "security=tls&sni=a.example&servername=b.example",
            Vless + "security=tls&insecure=bad"
        })
        {
            Assert.IsEmpty(ShareLink.ParseText(link, out var skipped));
            Assert.AreEqual(1, skipped);
        }
    }

    [TestMethod]
    public void HttpsCannotBeDowngradedByTlsOptions()
    {
        foreach (var query in new[] { "tls=0", "tls=false", "security=NONE" })
        {
            Assert.IsEmpty(ShareLink.ParseText("https://user:pw@node.example:443?" + query, out var skipped));
            Assert.AreEqual(1, skipped);
        }

        foreach (var link in new[] { "https://node.example:443?sni=cert.example", "http://node.example:443?tls=1" })
        {
            var server = ShareLink.ParseText(link).Single();
            Assert.AreEqual(true, MihomoConfig.BuildProxy(server, server.Address)["tls"]);
        }
    }

    [TestMethod]
    public void CertificateNamesCannotBeLostOrOverriddenByInsecureDefaults()
    {
        static string JsonLink(string name) => "vmess://" + ShareLink.URLSafeBase64Encode(
            $$"""{"add":"node.example","port":443,"id":"{{Id}}","tls":true,"vcn":"{{name}}"}""");

        foreach (var link in new[]
        {
            Vless + "security=tls&sni=tls.example&vcn=TLS.EXAMPLE",
            Vless + "security=tls&type=ws&host=host.example&vcn=host.example",
            "trojan://pw@node.example?peer=peer.example&vcn=peer.example",
            JsonLink("node.example")
        })
        {
            var node = ShareLink.ParseText(link).Single();
            var restored = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
            Assert.AreEqual(false, restored.AllowInsecure);
            Assert.AreEqual(false, MihomoConfig.BuildProxy(restored, restored.Address)["skip-cert-verify"]);
        }

        Assert.HasCount(1, ShareLink.ParseText(Vless + "security=tls&vcn="));
        foreach (var link in new[]
        {
            Vless + $"security=tls&type=xhttp&pcs={Pin}&sni=tls.example&vcn=cert.example",
            Vless + "security=tls&vcn=node.example%2Ccert.example",
            Vless + "security=tls&vcn=node.example&insecure=1",
            Vless + "security=none&vcn=node.example",
            JsonLink("other.example")
        })
        {
            Assert.IsEmpty(ShareLink.ParseText(link, out var skipped));
            Assert.AreEqual(1, skipped);
        }
    }

    [TestMethod]
    public void NativeLinksAndEditorShareTlsValidation()
    {
        var server = new VLESSServer
        {
            Address = "node.example", Port = 443, Password = Id, StreamSecurity = "TLS", CertSha = Pin
        };
        Assert.AreEqual("tls", ShareLink.ParseText(ShareLink.GetNetchLink(server)).Single().StreamSecurity);
        server.StreamSecurity = "unknown";
        Assert.IsEmpty(ShareLink.ParseText(ShareLink.GetNetchLink(server)));
        server.StreamSecurity = "tls";
        server.CertSha = "bad";
        Assert.AreEqual("Invalid certificate SHA-256 fingerprint.", ServerValidator.Validate(server));
        Assert.IsEmpty(ShareLink.ParseText(ShareLink.GetNetchLink(server)));
        server.CertSha = null;
        server.EchConfigList = "bad!";
        Assert.AreEqual("ECH configuration must be valid Base64.", ServerValidator.Validate(server));
    }

    [TestMethod]
    [DataRow("1", true)]
    [DataRow("true", true)]
    [DataRow("\"true\"", true)]
    [DataRow("\"TLS\"", true)]
    [DataRow("0", false)]
    [DataRow("false", false)]
    [DataRow("\"false\"", false)]
    [DataRow("\"none\"", false)]
    public void VmessJsonAcceptsBooleanNumericAndStringTls(string value, bool enabled)
    {
        var link = Vmess(value);
        var server = ShareLink.ParseText(link).Single();
        Assert.AreEqual(enabled, MihomoConfig.BuildProxy(server, server.Address).ContainsKey("tls"));
        Assert.AreEqual(server.StreamSecurity, ShareLink.ParseText(ShareLink.GetShareLink(server)).Single().StreamSecurity);
    }

    private static string Vmess(string tls) => "vmess://" + ShareLink.URLSafeBase64Encode(
        $$"""{"add":"node.example","port":443,"id":"{{Id}}","tls":{{tls}}}""");

    [TestMethod]
    [DoNotParallelize]
    public void VmessCertificateFlagsOverrideGlobalDefaultsAndRejectConflicts()
    {
        static string Link(string fields) => "vmess://" + ShareLink.URLSafeBase64Encode(
            $$"""{"add":"node.example","port":443,"id":"{{Id}}","net":"ws","tls":true,{{fields}}}""");

        var settings = Netch.Global.Settings.V2RayConfig.CoreBasicItem;
        var previous = settings.DefAllowInsecure;
        try
        {
            settings.DefAllowInsecure = true;
            const string uri = $"vmess://{Id}@node.example:443?security=tls&";
            foreach (var link in new[]
            {
                Link("\"allowInsecure\":false"), Link("\"allow_insecure\":0"), Link("\"allow-insecure\":false"),
                Link("\"skip-cert-verify\":\"false\""), Link("\"skipCertVerify\":false"), Link("\"skip_cert_verify\":0"),
                Link("\"insecure\":0,\"insecure\":false"), Link("\"insecure\":\"0\",\"allowInsecure\":false"),
                uri + "skipCertVerify=false", uri + "skip_cert_verify=0", uri + "allow-insecure=false",
                uri + "skipCertVerify=0&allow-insecure=false", "https://node.example:443?skipCertVerify=0"
            })
            {
                var node = ShareLink.ParseText(link).Single();
                Assert.AreEqual(false, node.AllowInsecure);
                var restored = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
                Assert.AreEqual(false, MihomoConfig.BuildProxy(restored, restored.Address)["skip-cert-verify"]);
            }
            Assert.AreEqual(true, ShareLink.ParseText(Link("\"allowInsecure\":1")).Single().AllowInsecure);
            Assert.IsEmpty(ShareLink.ParseText(uri + "insecure=1&skipCertVerify=0"));
            Assert.IsEmpty(ShareLink.ParseText(uri + "allow-insecure=false&skip_cert_verify=true"));
            Assert.IsEmpty(ShareLink.ParseText(Link("\"allow-insecure\":true,\"skipCertVerify\":false")));
            Assert.IsEmpty(ShareLink.ParseText(Link("\"insecure\":1,\"allowInsecure\":false")));
            Assert.IsEmpty(ShareLink.ParseText(Link("\"allowInsecure\":false,\"allowinsecure\":true")));
            Assert.IsEmpty(ShareLink.ParseText(Link("\"insecure\":false,\"insecure\":1")));
            Assert.IsEmpty(ShareLink.ParseText(Link("\"skip-cert-verify\":\"invalid\"")));
        }
        finally
        {
            settings.DefAllowInsecure = previous;
        }
    }

    [TestMethod]
    public void CertificatePinsSurviveImportExportAndConfigGeneration()
    {
        var colonPin = string.Join(":", Enumerable.Repeat("ab", 32));
        var dashPin = colonPin.Replace(':', '-');
        foreach (var raw in new[]
        {
            Vless + $"security=tls&pcs={Pin}&fp=chrome&insecure=1",
            $"anytls://pw@node.example?hpkp={colonPin}&fp=chrome&insecure=1",
            $"hy2://pw@node.example?pinSHA256={dashPin}&insecure=1",
            $"proxies: [{{name: tls, type: vless, server: node.example, port: 443, uuid: {Id}, tls: true, fingerprint: '{Pin}', client-fingerprint: chrome}}]"
        })
        {
            var original = ShareLink.ParseText(raw).Single();
            var server = ShareLink.ParseText(ShareLink.GetShareLink(original)).Single();
            Assert.AreEqual(Pin, server.CertSha);
            var proxy = MihomoConfig.BuildProxy(server, server.Address);
            Assert.AreEqual(Pin, proxy["fingerprint"]);
            Assert.AreEqual(false, proxy["skip-cert-verify"]);
            if (server is not Hysteria2Server)
                Assert.AreEqual("chrome", proxy["client-fingerprint"]);
        }

        var xhttp = ShareLink.ParseText(Vless + $"security=tls&type=xhttp&pcs={Pin},{Pin}&insecure=1").Single();
        var tls = V2rayConfigUtils.GenerateClientConfig(xhttp, "127.0.0.1", 19080).outbounds[0].streamSettings.tlsSettings;
        Assert.AreEqual($"{Pin},{Pin}", tls.pinnedPeerCertSha256);
        Assert.IsNull(tls.verifyPeerCertByName);
    }

    [TestMethod]
    public void InvalidOrUnrepresentableSecuritySettingsAreSkipped()
    {
        foreach (var raw in new[]
        {
            Vmess("\"future-tls\""),
            Vless + $"security=none&pcs={Pin}",
            Vless + $"security=tls&pcs={Pin},{Pin}",
            Vless + $"security=tls&type=quic&pcs={Pin}",
            Vless + "security=tls&ech=bad!",
            $"anytls://pw@node.example?hpkp=sha256%2FQUJDRA%3D%3D&insecure=1",
            $"anytls://pw@node.example?hpkp={Pin}&pcs={new string('a', 64)}",
            $"proxies: [{{name: tls, type: vless, server: node.example, port: 443, uuid: {Id}, tls: true, fingerprint: chrome}}]"
        })
        {
            Assert.IsEmpty(ShareLink.ParseText(raw, out var skipped));
            Assert.AreEqual(1, skipped);
        }
    }

    [TestMethod]
    public void DynamicEchIsPreservedSeparatelyFromStaticConfig()
    {
        const string yaml = """
            proxies:
              - name: dynamic
                type: trojan
                server: node.example
                port: 443
                password: pw
                ech-opts: {enable: true, query-server-name: dns.example}
              - {name: disabled, type: trojan, server: node.example, port: 443, password: pw, ech-opts: {enable: false}}
            """;
        var nodes = ShareLink.ParseText(yaml);
        Assert.HasCount(2, nodes);
        Assert.IsFalse(nodes[1].EchEnabled);
        var server = ShareLink.ParseText(ShareLink.GetShareLink(nodes[0])).Single();
        Assert.IsTrue(server.EchEnabled);
        var mh = JsonSerializer.SerializeToElement(MihomoConfig.BuildProxy(server, server.Address)).GetProperty("ech-opts");
        Assert.IsTrue(mh.GetProperty("enable").GetBoolean());
        Assert.IsFalse(mh.TryGetProperty("config", out _));
        Assert.AreEqual("dns.example", mh.GetProperty("query-server-name").GetString());
        var sb = JsonSerializer.SerializeToElement(SingboxController.BuildProxy(server)).GetProperty("tls").GetProperty("ech");
        Assert.IsTrue(sb.GetProperty("enabled").GetBoolean());
        Assert.AreEqual("dns.example", sb.GetProperty("query_server_name").GetString());
        Assert.ThrowsExactly<MessageException>(() => V2rayConfigUtils.GenerateClientConfig(server, "127.0.0.1", 19080));
    }
}
