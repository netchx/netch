using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Models;
using Netch.Utils;

namespace Tests;

[TestClass]
public sealed class SubscriptionSourceTests
{
    [TestMethod]
    public void ProviderMergesKeepDistinctNamesAndHonorExplicitReplacements()
    {
        const string yaml = """
            base: &base {type: trojan, server: host.example, port: 443, password: demo}
            defaults: &defaults
              Alpha_1: {type: inline, payload: [{<<: *base, name: inherited}]}
              other: {type: inline, payload: [{<<: *base, name: replaced}]}
            proxies:
            proxy-providers:
              <<: *defaults
              other: {type: inline, override: {}, payload: [{<<: *base, name: current}]}
              alpha_1: {type: inline, override: null, payload: [{<<: *base, name: lower}]}
              Alpha-1: {type: inline, payload: [{<<: *base, name: dash}]}
              edited: {type: inline, override: {udp: false}, payload: [{<<: *base, name: unsupported}]}
            """;

        var servers = ShareLink.ParseText(yaml, out var skipped);
        Assert.AreEqual(1, skipped);
        CollectionAssert.AreEquivalent(new[] { "inherited", "current", "lower", "dash" },
            servers.Select(s => s.Remarks).ToArray());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("~")]
    [DataRow("null")]
    [DataRow("NULL")]
    [DataRow("!!null null")]
    public void EmptyProviderPlaceholderDoesNotHideInlineNodes(string value)
    {
        const string list = "proxies: [{name: kept, type: trojan, server: a.example, port: 443, password: demo}]";
        var nodes = ShareLink.ParseText($"{list}\nproxy-providers: {value}\n---\nproxies: {value}", out var skipped);
        Assert.AreEqual(0, skipped);
        Assert.AreEqual("kept", nodes.Single().Remarks);
    }

    [TestMethod]
    public void InvalidClashContainersDoNotHideSiblingListsOrOtherDocuments()
    {
        const string yaml = """
            proxies: [{name: A, server: one.example, type: trojan, password: demo, port: 443}]
            proxy-providers: []
            ---
            proxies: broken
            proxy-providers:
              remote: {type: http, url: https://invalid.example/nodes}
              local: {type: inline, payload: [{name: B, server: two.example, type: socks5, port: 1080}]}
            ---
            proxies: [{name: C, server: three.example, type: http, port: 8080}]
            proxy-providers: &providers {<<: *providers}
            """;
        var servers = ShareLink.ParseText(yaml, out var skipped);
        Assert.AreEqual(3, skipped);
        CollectionAssert.AreEqual(new[] { "A", "B", "C" }, servers.Select(s => s.Remarks).ToArray());
    }

    [TestMethod]
    public void MalformedClashDocumentsDoNotExposeEmbeddedLinks()
    {
        const string link = "trojan://example@node.example:443?sni=tls.example#One";
        foreach (var input in new[] { "proxies: [{type: socks5", "proxies: [\n" + link, "{\"proxies\":[\n" + link })
        {
            var issues = new NodeImportIssues();
            Assert.IsFalse(ClashProxyList.IsClashYaml(input));
            Assert.IsEmpty(ShareLink.ParseText(input, issues));
            Assert.AreEqual(0, issues.Skipped);
            Assert.AreEqual(i18N.Translate("Invalid YAML."), issues.Summary);
        }
        Assert.HasCount(2, ShareLink.ParseText(link + "-proxies\n" + link));
    }

    [TestMethod]
    public void LinkChangeClearsOnlyResponseStateAndCanRollBack()
    {
        var checkedAt = DateTimeOffset.UtcNow;
        var sub = new Subscription
        {
            Link = "https://previous.example/sub",
            Remark = "Local", UserAgent = "Reader/1.0", CustomCoreId = "local-core", UpdateIntervalHours = 4,
            LastChecked = checkedAt, LastUpdated = checkedAt.AddHours(-2), Expiration = checkedAt.AddDays(2),
            TrafficRemaining = 150, WebPageUrl = "https://previous.example/billing",
            UpdateFailed = true, LastImportIssue = "Previous result"
        };
        Assert.IsNull(sub.ChangeLink(sub.Link));
        Assert.IsTrue(sub.UpdateFailed);
        var undo = sub.ChangeLink("https://next.example/sub");
        Assert.IsNotNull(undo);
        Assert.AreEqual("https://next.example/sub", sub.Link);
        Assert.IsNull(sub.WebPageUrl);
        Assert.IsNull(sub.TrafficRemaining);
        Assert.IsNull(sub.LastChecked);
        Assert.IsNull(sub.LastUpdated);
        Assert.IsNull(sub.Expiration);
        Assert.IsFalse(sub.UpdateFailed);
        Assert.AreEqual("", sub.LastImportIssue);
        Assert.AreEqual(("Local", "Reader/1.0", "local-core", 4),
            (sub.Remark, sub.UserAgent, sub.CustomCoreId, sub.UpdateIntervalHours));
        undo();
        Assert.AreEqual("https://previous.example/sub", sub.Link);
        Assert.AreEqual("https://previous.example/billing", sub.WebPageUrl);
        Assert.AreEqual(150UL, sub.TrafficRemaining);
        Assert.AreEqual(checkedAt, sub.LastChecked);
        Assert.AreEqual(checkedAt.AddHours(-2), sub.LastUpdated);
        Assert.AreEqual(checkedAt.AddDays(2), sub.Expiration);
        Assert.IsTrue(sub.UpdateFailed);
        Assert.AreEqual("Previous result", sub.LastImportIssue);
    }
}
