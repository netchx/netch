using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Enums;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Tests;

[TestClass]
[DoNotParallelize]
public sealed class NodeImportIssuesTests
{
    private sealed class Capture : ILogEventSink
    {
        public readonly List<string> Lines = [];
        public void Emit(LogEvent logEvent) => Lines.Add(logEvent.RenderMessage() + logEvent.Exception);
    }

    [TestMethod]
    public void PartialImportsShowShortReasonsAndLogOnlySafeContext()
    {
        var previous = Log.Logger;
        var language = i18N.LangCode;
        var capture = new Capture();
        using var logger = new LoggerConfiguration().WriteTo.Sink(capture).CreateLogger();
        try
        {
            Log.Logger = logger;
            i18N.Load("zh-CN");
            var issues = new NodeImportIssues();
            var servers = ShareLink.ParseText("""
                proxies:
                 - {type: ss, name: hidden-name, server: secret.example, port: 443, cipher: 2022-blake3-aes-128-gcm, password: secret-key}
                 - {type: trojan, name: test, server: secret.example, port: 443}
                 - {type: vless, name: test, server: secret.example, port: 443, uuid: secret-id, encryption: bogus}
                 - {type: trojan, name: good, server: node.example, port: 443, password: secret-value}
                """, issues);
            Assert.AreEqual("good", servers.Single().Remarks);
            Assert.AreEqual(3, issues.Skipped);
            Assert.AreEqual("跳过 3 个（参数有误 2、缺少参数 1）。", issues.Summary);

            var links = new NodeImportIssues();
            var raw = "\uFEFFtrojan://secret-password@node.example:443#good\n\nvless://secret-id@secret.example:443?security=secret-mode\nsecret-token://bad";
            var node = ShareLink.ParseText(ShareLink.URLSafeBase64Encode(raw), links).Single();
            Assert.AreEqual("good", node.Remarks);
            Assert.AreEqual(2, links.Skipped);
            StringAssert.Contains(links.Summary, "协议不支持");
            var log = string.Join("\n", capture.Lines);
            StringAssert.Contains(log, "YAML proxy");
            StringAssert.Contains(log, "#2");
            StringAssert.Contains(log, "password");
            StringAssert.Contains(log, "URI line");
            StringAssert.Contains(log, "#3");
            StringAssert.Contains(log, "security");
            StringAssert.Contains(log, "VLESS");
            Assert.IsFalse(log.Contains("secret", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(log.Contains("hidden-name", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Log.Logger = previous;
            i18N.Load(language);
        }
    }

    [TestMethod]
    [DataRow("proxies: [invalid")]
    [DataRow("proxies: []")]
    [DataRow("proxy-providers: {remote: {type: http}}")]
    [DataRow("<html>unsupported</html>")]
    [DataRow("{\"outbounds\": []}")]
    [DataRow("")]
    public void DocumentErrorsDoNotInventSkippedNodeCounts(string text)
    {
        var issues = new NodeImportIssues();
        Assert.IsEmpty(ShareLink.ParseText(text, issues));
        Assert.AreEqual(0, issues.Skipped);
        Assert.IsFalse(string.IsNullOrWhiteSpace(issues.Summary));
    }

    [TestMethod]
    public void SsdCountsEachRejectedEntryWithoutCountingTheContainerTwice()
    {
        const string bad = """
            {"server":"a.example","encryption":"bad"},
            {"server":"b.example","port":98765},
            1
            """;
        foreach (var good in new[] { "", ",{\"server\":\"good.example\"}" })
        {
            var json = $$"""
                {"encryption":"aes-256-gcm","password":"test","port":443,"servers":[{{bad}}{{good}}]}
                """;
            var nodes = ShareLink.ParseText("ssd://" + ShareLink.ToBase64String(json), out var skipped);
            Assert.AreEqual(3, skipped);
            Assert.AreEqual(good.Length == 0 ? 0 : 1, nodes.Count);
        }
    }

    [TestMethod]
    public void CoreValidationUsesTheFinalSelectionIncludingUnpublishedSubscriptions()
    {
        var settings = Netch.Global.Settings;
        var sing = new CustomCore { Protocol = EConfigType.VLESS, Mode = CustomCoreMode.SingboxConfig, IsProtocolDefault = true };
        var previous = settings.CustomCores;
        settings.CustomCores = [sing];
        try
        {
            var link = "vless://test@node.example:443?security=tls&pcs=" + new string('a', 64);
            Assert.IsEmpty(ShareLink.ParseText(link));
            var issues = new NodeImportIssues();
            var nodes = ShareLink.ParseCandidates(link, issues);
            var draft = new Subscription { CustomCoreId = CustomCoreHelper.BuiltInCoreId };
            issues.FilterByCore(nodes, draft);
            Assert.HasCount(1, nodes);
            Assert.AreEqual(0, issues.Skipped);

            sing.IsProtocolDefault = false;
            var fresh = ShareLink.ParseCandidates(link + "\ntrojan://pw@node.example:443", issues);
            fresh[0].ProtoExtra.CustomCoreId = sing.Id;
            issues.FilterByCore(fresh, draft);
            Assert.AreEqual(EConfigType.Trojan, fresh.Single().ConfigType);
            Assert.AreEqual(1, issues.Skipped);
        }
        finally
        {
            settings.CustomCores = previous;
        }
    }

    [TestMethod]
    public void EditorKeepsApplicableOverridesAndClearsThemWhenChangingTransport()
    {
        var server = new VMessServer { Network = "ws", StreamSecurity = "tls", EchEnabled = true, EchQueryServerName = "ech.example" };
        var extra = server.ProtoExtra;
        extra.WsHeaders = "User-Agent: Demo";
        extra.WsEarlyData = 1024;
        extra.WsEarlyDataHeader = "X-Data";
        ServerEditorHelper.PrepareForSave(server);
        Assert.AreEqual("ech.example", server.EchQueryServerName);
        Assert.AreEqual("X-Data", extra.WsEarlyDataHeader);
        server.Network = "tcp";
        server.StreamSecurity = "none";
        ServerEditorHelper.PrepareForSave(server);
        Assert.IsNull(extra.WsHeaders);
        Assert.IsNull(extra.WsEarlyData);
        Assert.IsNull(extra.WsEarlyDataHeader);
        Assert.IsFalse(server.EchEnabled);
        Assert.IsNull(server.EchQueryServerName);
    }
}
