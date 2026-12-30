using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch;
using Netch.Enums;
using Netch.Interfaces;
using Netch.JsonConverter;
using Netch.Models;
using Netch.Models.Modes;
using Netch.Models.Modes.WebProxyMode;
using Netch.Servers;
using Netch.Services;
using Netch.Utils;

namespace Tests;

[TestClass]
public sealed class TrimCompatibilityTests
{
    [TestMethod]
    public void RegistryCoversEveryProtocolImplementation()
    {
        var implementations = typeof(Server).Assembly.GetExportedTypes()
            .Where(t => !t.IsAbstract && typeof(IServerUtil).IsAssignableFrom(t)).ToArray();
        CollectionAssert.AreEquivalent(implementations, ServerHelper.ServerUtilDictionary.Values.Select(u => u.GetType()).ToArray());
        CollectionAssert.AreEquivalent(Enum.GetNames<EConfigType>(), ServerHelper.ServerUtilDictionary.Keys.ToArray());
    }

    [TestMethod]
    public async Task SettingsPreserveTheOldContractAndSceneBindings()
    {
        var settings = new Setting
        {
            Server = ServerEditorHelper.GetOrderedProtocols().Select(ServerEditorHelper.CreateDefault).ToList(),
            Subscription = [new() { Remark = "订阅", Link = "https://example.org/", UpdateIntervalHours = 8 }],
            DelayTestMode = DelayTestMode.ICMPing
        };
        foreach (var node in settings.Server)
        {
            node.Address = "node.example";
            node.Port = 443;
            node.Remarks = $"节点 {node.ConfigType}";
            node.ProtoExtra.TcpFastOpen = true;
        }
        var id = settings.Server[0].Id;
        settings.Scenes = [new Scene { ServerId = id, ModeId = "Game.json", ModeRoutes = { ["Game.json"] = new(Tcp: new(id)) } }];
        var old = Global.NewCustomJsonSerializerOptions();
        old.Converters.Add(new ServerConverterWithTypeDiscriminator());
        old.Converters.Add(new JsonStringEnumConverter());
        var expected = JsonSerializer.SerializeToElement(settings, old);
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(temp.FullName, "settings.json");
            await Configuration.WriteSettingsAsync(settings, path);
            using var actual = JsonDocument.Parse(File.ReadAllBytes(path));
            Assert.IsTrue(JsonElement.DeepEquals(expected, actual.RootElement));
            File.WriteAllText(path, expected.GetRawText());
            var loaded = await Configuration.LoadSettingsAsync(path);
            Assert.AreEqual(DelayTestMode.ICMPing, loaded.DelayTestMode);
            Assert.AreEqual(id, loaded.Scenes.Single().ModeRoutes["game.json"].Tcp.ServerId);
            Assert.AreEqual(8, loaded.Subscription.Single().UpdateIntervalHours);
            CollectionAssert.AreEqual(settings.Server.Select(n => n.GetType()).ToArray(), loaded.Server.Select(n => n.GetType()).ToArray());
            Assert.IsTrue(loaded.Server.All(n => n.ProtoExtra.TcpFastOpen == true));
        }
        finally { temp.Delete(true); }
    }

    [TestMethod]
    public void ShareLinksKeepNumericProtocolIdsAndExcludeLocalIds()
    {
        var server = new SocksServer("node.example", 1080) { Remarks = "例子", ProtoExtra = { CustomCoreId = "local" } };
        var link = ShareLink.GetNetchLink(server);
        using var doc = JsonDocument.Parse(ShareLink.DecodeBase64Bytes(link["Netch://".Length..]));
        Assert.AreEqual((int)EConfigType.SOCKS, doc.RootElement.GetProperty("ConfigType").GetInt32());
        Assert.IsFalse(doc.RootElement.TryGetProperty("Id", out _));
        Assert.IsFalse(doc.RootElement.GetProperty("ProtoExtra").TryGetProperty("CustomCoreId", out _));
        var loaded = ShareLink.ParseText(link).Single();
        Assert.AreNotEqual(server.Id, loaded.Id);
        Assert.AreEqual(server.Remarks, loaded.Remarks);
    }

    [TestMethod]
    public void ModeFilesKeepPropertyNamesEnumNamesAndExplicitNulls()
    {
        Mode mode = new WebProxyMode { PacPreset = PacRulePreset.CustomRulesOnly, Handle = ["example.org"] };
        var old = Global.NewCustomJsonSerializerOptions();
        old.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        old.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        old.Converters.Add(new JsonStringEnumConverter());
        var expected = JsonSerializer.SerializeToUtf8Bytes(mode, mode.GetType(), old);
        CollectionAssert.AreEqual(expected, ModeHelper.SerializeMode(mode));
    }

    [TestMethod]
    public void LegacyRuleManifestsKeepCaseInsensitiveKeysAndMissingFieldDefaults()
    {
        var manifest = JsonSerializer.Deserialize("""{"Blobs":{"Game.json":"abc"}}""", CoreJson.Local.ModeRuleManifest);
        Assert.AreEqual("abc", manifest.Blobs["game.json"]);
        Assert.IsEmpty(manifest.MixedLineEndings);
        Assert.IsEmpty(JsonSerializer.Deserialize("{}", CoreJson.Local.ModeRuleManifest).Blobs);
    }

    [TestMethod]
    [DataRow("202612221000", "202612301000")]
    [DataRow("202612301000", "202612221000")]
    [DataRow("202612301000", "unknown")]
    [DataRow("unknown", "202612301000")]
    public void PacFileAliasesKeepTheNewestValidVersion(string first, string second)
    {
        var versions = PacRuleService.RestoreVersions(new()
        {
            ["GFW.TXT"] = first, ["gfw.txt"] = second, ["direct-list.txt"] = "202612151000"
        });
        Assert.HasCount(2, versions);
        Assert.AreEqual("202612301000", versions["Gfw.txt"]);
        Assert.IsTrue(PacRuleService.IsRollback(versions["gfw.txt"], "202612251000"));
        Assert.AreEqual("202612151000", versions["DIRECT-LIST.TXT"]);
    }

    [TestMethod]
    public void AmbiguousRulePathsCannotBecomeAReplacementBaseline()
    {
        var manifest = JsonSerializer.Deserialize("""
            {"Blobs":{"Game.json":"one","GAME.JSON":"two","game.JSON":"one","Other.json":"ok","Empty.json":null}}
            """, CoreJson.Local.ModeRuleManifest);
        Assert.HasCount(3, manifest.Blobs);
        Assert.AreEqual("ok", manifest.Blobs["other.json"]);
        Assert.AreEqual("", manifest.Blobs["game.json"]);
        Assert.AreEqual("", manifest.Blobs["empty.json"]);
        var local = new ModeRuleBlobs("edited"u8.ToArray());
        Assert.IsFalse(manifest.Matches(local, manifest.Blobs["game.json"]));
        manifest.RecordBaseline("game.json", local);
        Assert.IsTrue(manifest.Matches(local, manifest.Blobs["Game.json"]));
    }

    [TestMethod]
    public void CacheDropsOnlyAmbiguousOrNullEntriesAndKeepsThrottling()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(temp.FullName, "cache.json");
            File.WriteAllText(path, """
                {
                  "LastAutoCheckUtc":"2026-12-02T12:00:00Z",
                  "ApiResponses":{"url":{"Body":"a"},"URL":{"Body":"b"},"other":{"Body":"ok"},"empty":null},
                  "CoreLatest":{"Mihomo":{},"mihomo":{},"Xray":{"Version":"saved"}},
                  "CoreHistory":{"a":{},"A":{},"b":{}}
                }
                """);
            var cache = new UpdateCacheStore(path);
            var restored = cache.Load();
            Assert.AreEqual(12, restored.LastAutoCheckUtc.Value.Hour);
            Assert.HasCount(1, restored.ApiResponses);
            Assert.AreEqual("ok", restored.ApiResponses["OTHER"].Body);
            Assert.HasCount(1, restored.CoreLatest);
            Assert.AreEqual("saved", restored.CoreLatest["xray"].Version);
            Assert.HasCount(1, restored.CoreHistory);
            Assert.IsTrue(restored.CoreHistory.ContainsKey("B"));
            cache.Save(restored);
            Assert.IsFalse(cache.Load().ApiResponses.ContainsKey("url"));
        }
        finally { temp.Delete(true); }
    }

    [TestMethod]
    public void OldFeedEntriesAndMigrationJournalsUseTheirOriginalDefaults()
    {
        var entry = JsonSerializer.Deserialize(
            """{"envelope":{"keyId":"k","payload":"p","signature":"s"},"address":"a","etag":null}""",
            SignedUpdateJson.Default.Entry);
        Assert.AreEqual(0L, entry.Revision);
        var journal = JsonSerializer.Deserialize("""{"Paths":{},"Created":[],"HadManifest":true}""",
            CoreJson.Local.UpgradeState);
        Assert.IsTrue(journal.HadManifest);
        Assert.IsFalse(journal.Archived);
        Assert.IsFalse(journal.Committed);
    }

    [TestMethod]
    [DataRow("""{"keyId":"a","payload":"b","signature":"c","unknown":1}""")]
    [DataRow("""{"keyId":"a","keyId":"b","payload":"b","signature":"c"}""")]
    [DataRow("""{"keyId":"a","payload":"b","signature":null}""")]
    [DataRow("""{"keyId":"a","payload":"b"}""")]
    public void SignedUpdatesStillRequireTheExactEnvelope(string json)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, SignedUpdateJson.Default.SignedEnvelope));
    }
}
