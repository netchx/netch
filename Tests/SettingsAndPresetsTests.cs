#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch;
using Netch.Enums;
using Netch.Models;
using Netch.Services;
using Netch.Utils;

namespace Tests;

[TestClass]
public class SettingsAndPresetsTests
{
    [TestMethod]
    public void SubscriptionPresetsProduceValidUserAgentHeaders()
    {
        var presets = SubscriptionUserAgents.Presets;
        Assert.IsTrue(presets.Any(p => p.Value == SubscriptionUserAgents.Chrome));
        StringAssert.Contains(SubscriptionUserAgents.Chrome, "Chrome/");
        Assert.IsFalse(SubscriptionUserAgents.Chrome.Contains("Edg/", StringComparison.Ordinal));
        Assert.AreEqual(presets.Count, presets.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var preset in presets)
        {
            Assert.IsTrue(SubscriptionUserAgents.IsValid(preset.Value), preset.Name);
            using var client = WebUtil.CreateHttpClient(userAgent: preset.Value);
            Assert.AreEqual(preset.Value, client.DefaultRequestHeaders.UserAgent.ToString(), preset.Name);
        }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(" ")]
    [DataRow("Client/")]
    [DataRow("Client/1.0\r\nX-Test: header")]
    [DataRow("Client/1.0 (中文)")]
    public void InvalidCustomSubscriptionUserAgentsAreRejected(string value)
    {
        Assert.IsFalse(SubscriptionUserAgents.IsValid(value));
    }

    [TestMethod]
    public void SubscriptionSettingsPreserveLegacyOverridesAndNamedValues()
    {
        const string legacy = """
            {"Subscription":[{"Remark":"A","UserAgent":"Legacy/1.0"},{"Remark":"B"}]}
            """;
        var options = Global.NewCustomJsonSerializerOptions();
        var settings = JsonSerializer.Deserialize<Setting>(legacy, options)!;
        Configuration.CheckSetting(settings);
        Assert.AreEqual(SubscriptionUserAgents.Chrome,
            SubscriptionUserAgents.Resolve(settings.Subscription[1].UserAgent, settings.SubscriptionUserAgent));

        var favorite = new NamedUserAgent("常用", "Reader/2.0");
        settings.CustomSubscriptionUserAgents.Add(favorite);
        settings.SubscriptionUserAgent = favorite.Value;
        var restored = JsonSerializer.Deserialize<Setting>(JsonSerializer.Serialize(settings, options), options)!;
        Configuration.CheckSetting(restored);
        Assert.AreEqual(favorite, restored.CustomSubscriptionUserAgents.Single());
        restored.CustomSubscriptionUserAgents.Clear();
        Assert.AreEqual("Legacy/1.0", restored.Subscription[0].UserAgent);
        Assert.AreEqual(favorite.Value, restored.SubscriptionUserAgent);
        Assert.AreEqual(favorite.Value,
            SubscriptionUserAgents.Resolve(restored.Subscription[1].UserAgent, restored.SubscriptionUserAgent));
        Assert.AreEqual(favorite.Value, SubscriptionUserAgents.Resolve("  ", restored.SubscriptionUserAgent));
    }

    [TestMethod]
    public void StunEndpointFormatsAndParsesCleanly()
    {
        Assert.AreEqual("stun.fitauto.ru", EndpointPresetHelper.FormatStunEndpoint("stun.fitauto.ru", 3478));
        Assert.AreEqual("stun.example.com:5349", EndpointPresetHelper.FormatStunEndpoint("stun.example.com", 5349));
        Assert.AreEqual("[2001:db8::1]:5349", EndpointPresetHelper.FormatStunEndpoint("2001:db8::1", 5349));

        Assert.IsTrue(EndpointPresetHelper.TryParseStunEndpoint("stun.fitauto.ru", out var host1, out var port1));
        Assert.AreEqual("stun.fitauto.ru", host1);
        Assert.AreEqual(3478, port1);

        Assert.IsTrue(EndpointPresetHelper.TryParseStunEndpoint("stun.example.com:5349", out var host2, out var port2));
        Assert.AreEqual("stun.example.com", host2);
        Assert.AreEqual(5349, port2);

        Assert.IsFalse(EndpointPresetHelper.TryParseStunEndpoint("", out _, out _));
        Assert.IsFalse(EndpointPresetHelper.TryParseStunEndpoint("stun://stun.fitauto.ru", out _, out _));
        Assert.IsFalse(EndpointPresetHelper.TryParseStunEndpoint("stun.example.com:0", out _, out _));
        Assert.IsFalse(EndpointPresetHelper.TryParseStunEndpoint("stun.example.com:70000", out _, out _));
        Assert.IsFalse(EndpointPresetHelper.TryParseStunEndpoint("stun example.com", out _, out _));
    }

    [TestMethod]
    public void CustomPresetListSupportsAddDedupAndProtectedPresets()
    {
        var presets = new[] { "https://1.1.1.1/dns-query", "udp://223.5.5.5:53" };
        var custom = new List<string> { "https://dns.example.org/dns-query" };

        Assert.IsFalse(EndpointPresetHelper.RecordCustomValue(custom, presets, "https://1.1.1.1/dns-query"));
        Assert.IsFalse(EndpointPresetHelper.RecordCustomValue(custom, presets, "https://DNS.example.org/dns-query"));
        Assert.IsTrue(EndpointPresetHelper.RecordCustomValue(custom, presets, "https://doh.custom.test/dns-query"));

        var options = EndpointPresetHelper.BuildOptions(presets, custom, "https://doh.custom.test/dns-query");
        CollectionAssert.AreEqual(
            new[]
            {
                "https://1.1.1.1/dns-query",
                "udp://223.5.5.5:53",
                "https://dns.example.org/dns-query",
                "https://doh.custom.test/dns-query"
            },
            options);

        Assert.IsFalse(EndpointPresetHelper.IsCustomValue(custom, presets, "https://1.1.1.1/dns-query"));
        Assert.IsTrue(EndpointPresetHelper.IsCustomValue(custom, presets, "https://doh.custom.test/dns-query"));

        // Built-in presets cannot be removed; custom items can.
        Assert.IsFalse(EndpointPresetHelper.RemoveCustomValue(custom, presets, "https://1.1.1.1/dns-query"));
        Assert.IsTrue(EndpointPresetHelper.RemoveCustomValue(custom, presets, "https://DOH.custom.test/dns-query"));
        Assert.AreEqual(1, custom.Count);
    }

    [TestMethod]
    public void DnsEndpointParsesAllSupportedTransportsAndRejectsInvalidOnes()
    {
        Assert.IsTrue(DnsEndpoint.TryParse("223.5.5.5", out var bare));
        Assert.AreEqual(DnsTransport.Udp, bare.Transport);
        Assert.AreEqual(53, bare.Port);
        Assert.IsTrue(bare.IsIpAddress);
        Assert.AreEqual("udp://223.5.5.5:53", bare.Normalized);

        Assert.IsTrue(DnsEndpoint.TryParse("1.1.1.1:5353", out var barePort));
        Assert.AreEqual("udp://1.1.1.1:5353", barePort.Normalized);

        Assert.IsTrue(DnsEndpoint.TryParse("udp://119.29.29.29", out var udp));
        Assert.AreEqual(DnsTransport.Udp, udp.Transport);
        Assert.AreEqual("udp://119.29.29.29:53", udp.Normalized);

        Assert.IsTrue(DnsEndpoint.TryParse("tcp://8.8.8.8", out var tcp));
        Assert.AreEqual(DnsTransport.Tcp, tcp.Transport);
        Assert.AreEqual("tcp://8.8.8.8:53", tcp.Normalized);

        Assert.IsTrue(DnsEndpoint.TryParse("tls://dns.google", out var dot));
        Assert.AreEqual(DnsTransport.Tls, dot.Transport);
        Assert.AreEqual(853, dot.Port);
        Assert.IsFalse(dot.IsIpAddress);
        Assert.AreEqual("tls://dns.google:853", dot.Normalized);

        Assert.IsTrue(DnsEndpoint.TryParse("https://dns.alidns.com/dns-query", out var doh));
        Assert.AreEqual(DnsTransport.Https, doh.Transport);
        Assert.AreEqual("dns.alidns.com", doh.Host);
        Assert.AreEqual(443, doh.Port);
        Assert.AreEqual("/dns-query", doh.PathAndQuery);
        Assert.IsFalse(doh.IsIpAddress);
        Assert.AreEqual("https://dns.alidns.com/dns-query", doh.Normalized);

        Assert.IsTrue(DnsEndpoint.TryParse("https://[2606:4700:4700::1111]/dns-query", out var dohV6));
        Assert.AreEqual("2606:4700:4700::1111", dohV6.Host);
        Assert.IsTrue(dohV6.IsIpAddress);
        Assert.AreEqual("https://[2606:4700:4700::1111]/dns-query", dohV6.Normalized);

        Assert.IsFalse(DnsEndpoint.TryParse("http://1.1.1.1/dns-query", out _));
        Assert.IsFalse(DnsEndpoint.TryParse("dns.google", out _));
        Assert.IsFalse(DnsEndpoint.TryParse("1.1.1.1:0", out _));
        Assert.IsFalse(DnsEndpoint.TryParse("8888", out _));
        Assert.IsFalse(DnsEndpoint.TryParse("1.2", out _));
        Assert.IsFalse(DnsEndpoint.TryParse("8888:53", out _));
        Assert.IsFalse(DnsEndpoint.TryParse("udp://1.1.1.1/dns-query", out _));
        Assert.IsFalse(DnsEndpoint.TryParse("quic://dns.adguard-dns.com", out _));

        Assert.AreEqual("tcp://[::1]:65535", DnsEndpoint.NormalizeOutbound("tcp://[::1]:65535"));
        Assert.AreEqual("tcp://127.0.0.1:53", DnsEndpoint.NormalizeOutbound("tcp://127.0.0.1"));
        Assert.AreEqual("udp://[::1]:5353", DnsEndpoint.NormalizeOutbound("[::1]:5353"));
        Assert.AreEqual("udp://127.0.0.1:5353", DnsEndpoint.NormalizeOutbound("127.0.0.1:5353"));
        Assert.AreEqual("tls://127.0.0.1:10853", DnsEndpoint.NormalizeOutbound("tls://127.0.0.1:10853"));
        Assert.IsNotNull(DnsEndpoint.ParseOutbound("tls://127.0.0.1:10853"));
        Assert.AreEqual("https://[::1]:8443/dns-query", DnsEndpoint.NormalizeOutbound("https://[::1]:8443/dns-query"));
        Assert.AreEqual("223.5.5.5", DnsEndpoint.NormalizeOutbound("udp://223.5.5.5:53"));
        Assert.AreEqual("2606:4700:4700::1111", DnsEndpoint.NormalizeOutbound("2606:4700:4700::1111"));
        foreach (var invalid in new[] { "127.0.0.1:0", "tcp://[::1]:65536", "udp://8888", "tcp://localhost",
                     "tls://dns.example", "https://dns.example/dns-query" })
            Assert.IsNull(DnsEndpoint.NormalizeOutbound(invalid), invalid);

        Assert.IsTrue(DnsEndpoint.TryParseStrictIpAddress("223.5.5.5", out var strictV4));
        Assert.AreEqual("223.5.5.5", strictV4!.ToString());
        Assert.IsTrue(DnsEndpoint.TryParseStrictIpAddress("2606:4700:4700::1111", out var strictV6));
        Assert.AreEqual("2606:4700:4700::1111", strictV6!.ToString());
        Assert.IsFalse(DnsEndpoint.TryParseStrictIpAddress("8888", out _));
        Assert.IsFalse(DnsEndpoint.TryParseStrictIpAddress("1.2", out _));
        Assert.IsFalse(DnsEndpoint.TryParseStrictIpAddress("8888:53", out _));
    }

    [TestMethod]
    public void OutboundDnsPreservesPlainIpv6AndRequiresLiteralEncryptedEndpoints()
    {
        Assert.AreEqual("tcp://[::1]:53", DnsEndpoint.NormalizeOutbound("tcp://::1"));
        Assert.AreEqual("2606:4700:4700::1111", DnsEndpoint.NormalizeOutbound("udp://2606:4700:4700::1111"));
        Assert.AreEqual("tcp://[fe80::1%12]:5353", DnsEndpoint.NormalizeOutbound("tcp://[fe80::1%12]:5353"));
        Assert.AreEqual("fe80::1%12", DnsEndpoint.NormalizeOutbound("udp://[fe80::1%12]"));
        Assert.AreEqual("tls://1.1.1.1:853", DnsEndpoint.NormalizeOutbound("TLS://1.1.1.1"));
        Assert.AreEqual("https://1.1.1.1:444/DNS?Key=aB", DnsEndpoint.NormalizeOutbound("https://1.1.1.1:444/DNS?Key=aB"));
        foreach (var invalid in new[] { "tcp://127.0.0.1:", "https://1.1.1.1:/dns-query", "https://1.2/dns-query",
                     "https://8888/dns-query", "https://127.1:443/path", "tls://8888", "https://dns.example/dns-query" })
            Assert.IsNull(DnsEndpoint.NormalizeOutbound(invalid), invalid);
        Assert.IsFalse(DnsEndpoint.TryParse("https://1.2/dns-query", out _));
    }

    [TestMethod]
    public void DohPresetsKeepPathAndQueryCaseAcrossReloadAndRemoval()
    {
        const string first = "https://192.0.2.1/dns?key=abc";
        const string second = "https://192.0.2.1/dns?key=ABC";
        const string third = "https://192.0.2.1/DNS?key=abc";
        var settings = new Setting { CustomOutboundDns = [first, second, third, first] };
        Configuration.CheckSetting(settings);
        var items = settings.CustomOutboundDns;
        CollectionAssert.AreEqual(new[] { first, second, third }, items);
        CollectionAssert.AreEqual(new[] { first, second, third }, EndpointPresetHelper.BuildOptions([first], items, second));
        Assert.IsTrue(EndpointPresetHelper.IsCustomValue(items, [first], third));
        Assert.IsTrue(EndpointPresetHelper.RemoveCustomValue(items, [first], second));
        CollectionAssert.AreEqual(new[] { first, third }, items);
        Assert.IsTrue(EndpointPresetHelper.RecordCustomValue(items, [first], second));
    }

    [TestMethod]
    public void NewSettingsCheckForUpdatesDailyBeforeFirstSave()
    {
        var settings = new Setting();
        Assert.AreEqual(24, settings.AutoCheckUpdateIntervalHours);
        Assert.AreEqual(24, JsonSerializer.SerializeToElement(settings).GetProperty("AutoCheckUpdateIntervalHours").GetInt32());
    }

    [TestMethod]
    [DataRow("""{"CheckUpdateWhenOpened":false}""", 0)]
    [DataRow("""{"AutoCheckUpdateIntervalHours":0}""", 0)]
    [DataRow("""{"AutoCheckUpdateIntervalHours":12,"CheckUpdateWhenOpened":false}""", 12)]
    public void SavedUpdatePreferencesTakePrecedenceOverDailyDefault(string json, int expectedHours)
    {
        var settings = JsonSerializer.Deserialize<Setting>(json)!;
        Configuration.CheckSetting(settings);
        Assert.AreEqual(expectedHours, settings.AutoCheckUpdateIntervalHours);
    }

    [TestMethod]
    public void CheckSettingMigratesAutoUpdateIntervalAndNormalizesCustomLists()
    {
        const string customResolver = "tcp://127.0.0.1:5353";
        var enabledLegacy = new Setting
        {
            CheckUpdateWhenOpened = true,
            AutoCheckUpdateIntervalHours = -1,
            AioDNS = new AioDNSConfig
            {
                ChinaDNS = "https://dns.alidns.com/dns-query",
                OtherDNS = "tls://1.1.1.1",
                CustomChinaDns = ["https://dns.alidns.com/dns-query", "invalid-dns", "https://doh.example.cn/dns-query", "https://DOH.example.cn/dns-query"]
            },
            CustomStunServers = ["stun.fitauto.ru", "stun.custom.test:3478", "stun://bad", "stun.custom.test:5349"],
            CustomDelayTestUrls = ["http://www.gstatic.com/generate_204", "ftp://bad", "https://example.org/204"],
            CustomOutboundDns = ["223.5.5.5", "9.9.9.9", "not-an-ip", "94.140.14.14", customResolver]
        };

        Configuration.CheckSetting(enabledLegacy);

        Assert.AreEqual(Constants.DefaultAutoCheckUpdateIntervalHours, enabledLegacy.AutoCheckUpdateIntervalHours);
        Assert.IsTrue(enabledLegacy.CheckUpdateWhenOpened);
        Assert.AreEqual("https://dns.alidns.com/dns-query", enabledLegacy.AioDNS.ChinaDNS);
        Assert.AreEqual("tls://1.1.1.1:853", enabledLegacy.AioDNS.OtherDNS);
        CollectionAssert.AreEqual(new[] { "https://doh.example.cn/dns-query" }, enabledLegacy.AioDNS.CustomChinaDns);
        CollectionAssert.AreEqual(new[] { "stun.custom.test", "stun.custom.test:5349" }, enabledLegacy.CustomStunServers);
        CollectionAssert.AreEqual(new[] { "https://example.org/204" }, enabledLegacy.CustomDelayTestUrls);
        CollectionAssert.AreEqual(new[] { "94.140.14.14", customResolver }, enabledLegacy.CustomOutboundDns);

        var disabledLegacy = new Setting
        {
            CheckUpdateWhenOpened = false,
            AutoCheckUpdateIntervalHours = -1
        };
        Configuration.CheckSetting(disabledLegacy);
        Assert.AreEqual(0, disabledLegacy.AutoCheckUpdateIntervalHours);
        Assert.IsFalse(disabledLegacy.CheckUpdateWhenOpened);
    }

    [TestMethod]
    public void GitHubMirrorPresetsAreNormalizedAndUnique()
    {
        Assert.IsTrue(Constants.GitHubMirrorPresets.Count > 0);
        Assert.AreEqual(
            Constants.GitHubMirrorPresets.Count,
            Constants.GitHubMirrorPresets.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (var preset in Constants.GitHubMirrorPresets)
        {
            Assert.IsTrue(GitHubRateLimitPolicy.TryNormalizeHttpsUrl(preset, out var normalized), $"Invalid preset: {preset}");
            Assert.AreEqual(preset, normalized);
        }

        Assert.IsTrue(GitHubRateLimitPolicy.TryNormalizeHttpsUrl(" https://mirror.example/proxy/ ", out var trimmed));
        Assert.AreEqual("https://mirror.example/proxy", trimmed);
        Assert.IsFalse(GitHubRateLimitPolicy.TryNormalizeHttpsUrl("http://mirror.example", out _));
        Assert.IsFalse(GitHubRateLimitPolicy.TryNormalizeHttpsUrl("https://", out _));
        Assert.IsFalse(GitHubRateLimitPolicy.TryNormalizeHttpsUrl("", out _));
    }

    [TestMethod]
    public void CheckSettingNormalizesGitHubMirrorAndPreservesCustomEntry()
    {
        var settings = new Setting
        {
            GitHubMirror = "https://custom.mirror.example/gh/",
            CustomGitHubMirrors =
            [
                "https://edgeone.gh-proxy.org/",
                "http://insecure.example",
                "not-a-url",
                "https://backup.mirror.test/",
                "https://BACKUP.mirror.test"
            ]
        };

        Configuration.CheckSetting(settings);

        Assert.AreEqual("https://custom.mirror.example/gh", settings.GitHubMirror);
        CollectionAssert.AreEqual(
            new[] { "https://backup.mirror.test", "https://custom.mirror.example/gh" },
            settings.CustomGitHubMirrors);

        var invalidMirror = new Setting { DownloadChannel = DownloadChannel.Direct, GitHubMirror = "http://not-https.example" };
        Configuration.CheckSetting(invalidMirror);
        Assert.AreEqual(string.Empty, invalidMirror.GitHubMirror);

        var mirrorEmpty = new Setting { DownloadChannel = DownloadChannel.GitHubMirror, GitHubMirror = "" };
        Configuration.CheckSetting(mirrorEmpty);
        Assert.AreEqual(Constants.GitHubMirrorPresets[0], mirrorEmpty.GitHubMirror);

        var mirrorInvalid = new Setting { DownloadChannel = DownloadChannel.GitHubMirror, GitHubMirror = "http://not-https.example" };
        Configuration.CheckSetting(mirrorInvalid);
        Assert.AreEqual(Constants.GitHubMirrorPresets[0], mirrorInvalid.GitHubMirror);
    }
}
