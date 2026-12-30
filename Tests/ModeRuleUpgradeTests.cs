using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Models;
using Netch.Models.Modes.ProcessMode;
using Netch.Models.Modes.ShareMode;
using Netch.Models.Modes.TunMode;
using Netch.Services;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public class ModeRuleUpgradeTests
{
    [TestMethod]
    public void BundledModesLoadFromJsonWithTheExpectedPresets()
    {
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository != null && !Directory.Exists(Path.Combine(repository.FullName, "Storage", "mode-v2")))
            repository = repository.Parent;
        Assert.IsNotNull(repository);

        var newRoot = Path.Combine(repository.FullName, "Storage", "mode-v2");
        var files = Directory.GetFiles(newRoot, "*.*", SearchOption.AllDirectories);
        Assert.IsNotEmpty(files);
        foreach (var file in files)
        {
            Assert.AreEqual(".json", Path.GetExtension(file));
            Assert.IsNotNull(ModeHelper.LoadMode(file, newRoot), file);
        }

        foreach (var name in new[] { "Bypass LAN.json", "Bypass LAN and China.json" })
        {
            var tun = (TunMode)ModeHelper.LoadMode(Path.Combine(newRoot, name), newRoot);
            CollectionAssert.AreEqual(new[] { "0.0.0.0/0", "::/0" }, tun.Handle.ToArray());
            CollectionAssert.Contains(tun.Bypass, "192.168.0.0/16");
        }
        Assert.AreEqual("--preset uu", ReadShare("pcap2socks-UU.json").Argument);
        Assert.AreEqual("--preset tencent", ReadShare("pcap2socks-Tencent.json").Argument);

        ShareMode ReadShare(string name) => (ShareMode)ModeHelper.LoadMode(Path.Combine(newRoot, name), newRoot);
    }

    [TestMethod]
    public void JsonModeAcceptsNamesAndNumbersAndRejectsInvalidTypes()
    {
        using var fixture = new UpgradeFixture();
        var path = fixture.Mode("test.json");
        foreach (var token in new[] { "1", "\"ShareMode\"" })
        {
            fixture.PutMode("test.json", $"{{\"type\":{token}}}");
            Assert.IsInstanceOfType<ShareMode>(ModeHelper.LoadMode(path, fixture.ModeRoot));
        }
        foreach (var token in new[] { "null", "999", "\"unknown\"" })
        {
            fixture.PutMode("test.json", $"{{\"type\":{token}}}");
            Assert.ThrowsExactly<JsonException>(() => ModeHelper.LoadMode(path, fixture.ModeRoot));
        }
    }

    [TestMethod]
    public void RuleBlobsTreatOptionalFinalNewlineAsEquivalent()
    {
        using var fixture = new UpgradeFixture();
        fixture.PutMode("eof.txt", "rule");
        var withoutNewline = ModeRuleSource.ReadBlobs(fixture.Mode("eof.txt"));

        fixture.PutMode("eof.txt", "rule\n");
        var withNewline = ModeRuleSource.ReadBlobs(fixture.Mode("eof.txt"));
        Assert.IsTrue(withoutNewline.Matches(withNewline.Raw));
        Assert.IsTrue(withNewline.Matches(withoutNewline.Raw));

        fixture.PutMode("eof.txt", "other");
        var changed = ModeRuleSource.ReadBlobs(fixture.Mode("eof.txt"));
        Assert.IsFalse(changed.Matches(withoutNewline.Raw));

        fixture.PutMode("eof.txt", "rule\r\n");
        var crlf = ModeRuleSource.ReadBlobs(fixture.Mode("eof.txt"));
        Assert.IsTrue(crlf.Matches(withoutNewline.Raw));
        Assert.IsTrue(withoutNewline.Matches(crlf.Raw));

        fixture.PutMode("eof.txt", "rule\n\n");
        var extraBlankLine = ModeRuleSource.ReadBlobs(fixture.Mode("eof.txt"));
        Assert.IsFalse(extraBlankLine.Matches(withNewline.Raw));
        Assert.IsFalse(withNewline.Matches(extraBlankLine.Raw));
    }

    [TestMethod]
    public void MixedEndingBaselineSurvivesReloadWithoutHidingActualEdits()
    {
        var mixed = new ModeRuleBlobs("规则\r\nrule\nlast"u8.ToArray());
        var lf = new ModeRuleBlobs("规则\nrule\nlast\n"u8.ToArray());
        var crlf = new ModeRuleBlobs("规则\r\nrule\r\nlast"u8.ToArray());
        Assert.IsTrue(lf.CouldMatchMixedEndings("规则\r\nrule\nlast"u8.Length));
        Assert.IsFalse(lf.CouldMatchMixedEndings(1000));
        Assert.IsTrue(mixed.Matches(crlf.Raw));
        Assert.IsTrue(crlf.Matches(lf.Raw));
        Assert.IsTrue(mixed.HasMixedEndings);
        Assert.IsFalse(crlf.HasMixedEndings);
        Assert.IsFalse(lf.HasMixedEndings);

        var manifest = new ModeRuleManifest();
        manifest.RecordBaseline("rules.txt", mixed);
        manifest = JsonSerializer.Deserialize<ModeRuleManifest>(JsonSerializer.Serialize(manifest));
        var sha = manifest.Blobs["rules.txt"];
        Assert.AreEqual(mixed.Raw, sha);
        Assert.IsTrue(manifest.Matches(lf, sha));
        Assert.IsTrue(manifest.Matches(crlf, sha));
        Assert.IsFalse(manifest.Matches(new ModeRuleBlobs("规则\nrule\nlast\n\n"u8.ToArray()), sha));
        Assert.IsFalse(manifest.Matches(new ModeRuleBlobs("规则\nlast\nrule"u8.ToArray()), sha));
        Assert.IsFalse(manifest.Matches(new ModeRuleBlobs(null), sha));
    }

    [TestMethod]
    public async Task UpgradePreservesLocalRulesCollisionsReferencesAndIncludes()
    {
        using var fixture = new UpgradeFixture();
        fixture.PutMode(@"Game\Steam.txt", "# Steam,0\nlocal\\.exe\n!excluded\\.exe\n");
        fixture.PutMode(@"Game\Steam.json", """{"type":"ProcessMode","remark":{"en":"Existing JSON"},"handle":["other.exe"]}""");
        fixture.PutMode(@"Custom\Overlay.txt", "# Overlay,0\n#include <Game\\Steam.h>\n");
        var scene = new Scene { ModeIds = [@"Game\Steam.txt", @"Custom\Overlay.txt", @"Game\Steam.json"], HotRuleModeId = @"Game\Steam.txt" };
        var settings = fixture.LegacySettings(scene);
        settings.StartupSceneId = scene.Id;

        var aliases = await fixture.Upgrade(settings);
        Assert.IsNotNull(aliases);
        const string target = @"Game\Steam (legacy).json";
        Assert.AreEqual(target, aliases[@"Game\Steam.txt"]);
        Assert.AreEqual(target, scene.HotRuleModeId);
        CollectionAssert.AreEqual(new[] { target, @"Custom\Overlay.txt", @"Game\Steam.json" }, scene.ModeIds);
        Assert.AreEqual(scene.Id, settings.StartupSceneId);
        Assert.AreEqual(ModeRuleSource.Directory, settings.ModeRepositoryPath);
        Assert.AreEqual(1, fixture.Saves);
        Assert.IsFalse(File.Exists(fixture.Mode(@"Game\Steam.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(fixture.Root, "data", "mode-v2-migration", "original", @"Game\Steam.txt")));
        Assert.AreEqual("other.exe", ((Redirector)ModeHelper.LoadMode(fixture.Mode(@"Game\Steam.json"))).Handle.Single());
        Assert.IsNull(((Redirector)ModeHelper.LoadMode(fixture.Mode(target))).FilterTCP);
        var overlay = (Redirector)ModeHelper.LoadMode(fixture.Mode(@"Custom\Overlay.txt"), fixture.ModeRoot, aliases);
        Assert.AreEqual(@"local\.exe", overlay.Handle.Single());
        Assert.AreEqual(@"excluded\.exe", overlay.Bypass.Single());
        await fixture.Upgrade(settings);
        Assert.AreEqual(1, fixture.Saves);
        Assert.AreEqual(3, Directory.GetFiles(fixture.ModeRoot, "*.*", SearchOption.AllDirectories)
            .Count(file => Path.GetFileName(file) != ModeService.ManifestFileName));
    }

    [TestMethod]
    public async Task FailedSettingsWriteRollsBackAndCanRetry()
    {
        using var fixture = new UpgradeFixture();
        fixture.PutMode(@"Game\Steam.txt", "# Steam,0\nsteam\n");
        fixture.PutLegacyBaseline();
        var scene = new Scene { ModeId = @"Game\Steam.txt", HotRuleModeId = @"Game\Steam.txt" };
        var binding = new ModeRouteBinding(Udp: new RouteTarget("exit", "front"));
        scene.ModeRoutes[scene.ModeId] = binding;
        var settings = fixture.LegacySettings(scene);
        var before = File.ReadAllText(fixture.Mode(ModeService.ManifestFileName));

        Assert.IsNull(await fixture.Upgrade(settings, () => throw new IOException("Simulated settings write failure")));
        Assert.AreEqual(@"Game\Steam.txt", scene.ModeId);
        Assert.AreEqual(@"Game\Steam.txt", scene.HotRuleModeId);
        Assert.AreEqual(binding, scene.ModeRoutes.Single().Value);
        Assert.AreEqual(scene.ModeId, scene.ModeRoutes.Single().Key);
        Assert.AreEqual(ModeRuleSource.LegacyDirectory, settings.ModeRepositoryPath);
        Assert.AreEqual(before, File.ReadAllText(fixture.Mode(ModeService.ManifestFileName)));
        Assert.IsTrue(File.Exists(fixture.Mode(@"Game\Steam.txt")));
        Assert.IsFalse(File.Exists(fixture.Mode(@"Game\Steam.json")));

        Assert.IsNotNull(await fixture.Upgrade(settings));
        Assert.AreEqual(@"Game\Steam.json", scene.ModeId);
        Assert.AreEqual(binding, scene.ModeRoutes[scene.ModeId]);
        var manifest = JsonSerializer.Deserialize<ModeRuleManifest>(File.ReadAllText(fixture.Mode(ModeService.ManifestFileName)));
        Assert.IsNotNull(manifest);
        Assert.AreEqual(ModeRuleSource.Key, manifest.Source);
        Assert.AreEqual(ModeRuleSource.ReadBlobs(fixture.Mode(@"Game\Steam.json")).Raw, manifest.Blobs[@"Game\Steam.json"]);
    }

    [TestMethod]
    public async Task LockedLegacyManifestLeavesTheLegacyInstallationUsable()
    {
        using var fixture = new UpgradeFixture();
        fixture.PutMode(@"Game\Steam.txt", "# Steam,0\nsteam\n");
        fixture.PutLegacyBaseline();
        var scene = new Scene { ModeId = @"Game\Steam.txt" };
        var settings = fixture.LegacySettings(scene);
        using (File.Open(fixture.Mode(ModeService.ManifestFileName), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.IsNull(await fixture.Upgrade(settings));
            Assert.AreEqual(@"Game\Steam.txt", scene.ModeId);
            Assert.AreEqual(ModeRuleSource.LegacyDirectory, settings.ModeRepositoryPath);
            Assert.IsTrue(File.Exists(fixture.Mode(@"Game\Steam.txt")));
            Assert.IsFalse(File.Exists(fixture.Mode(@"Game\Steam.json")));
        }

        Assert.IsNotNull(await fixture.Upgrade(settings));
        Assert.AreEqual(@"Game\Steam.json", scene.ModeId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SamePathJsonUsesCanonicalBaseline(bool localEdited)
    {
        using var fixture = new UpgradeFixture();
        const string legacy = "{\r\n  \"type\": \"ProcessMode\", \"handle\": [\"old.exe\"]\r\n}";
        fixture.PutMode("Global.json", localEdited ? legacy.Replace("old.exe", "custom.exe", StringComparison.Ordinal) : legacy);
        fixture.PutMode(ModeService.ManifestFileName, JsonSerializer.Serialize(new ModeRuleManifest
        {
            Source = "netchx/netch/v2/Storage/mode",
            Blobs = { ["Global.json"] = ModeRuleSource.GitBlobId(System.Text.Encoding.UTF8.GetBytes(legacy)) }
        }));
        var settings = fixture.LegacySettings(new Scene { ModeId = "Global.json" });

        Assert.IsNotNull(await fixture.Upgrade(settings));
        var manifest = JsonSerializer.Deserialize<ModeRuleManifest>(File.ReadAllText(fixture.Mode(ModeService.ManifestFileName)));
        Assert.IsNotNull(manifest);
        var expected = localEdited ? "published-global-blob" : ModeRuleSource.ReadBlobs(fixture.Mode("Global.json")).Normalized;
        Assert.AreEqual(expected, manifest.Blobs["Global.json"]);
        var mode = (Redirector)ModeHelper.LoadMode(fixture.Mode("Global.json"));
        Assert.AreEqual(localEdited ? "custom.exe" : "old.exe", mode.Handle.Single());
    }

    [TestMethod]
    public async Task CommittedUpgradeResumesInterruptedArchiving()
    {
        using var fixture = new UpgradeFixture();
        fixture.PutMode(@"Game\Steam.txt", "# Steam,0\nsteam\n");
        var scene = new Scene { ModeId = @"Game\Steam.txt" };
        var settings = fixture.LegacySettings(scene);
        FileStream fileLock = null;
        try
        {
            await Assert.ThrowsAsync<IOException>(async () => await fixture.Upgrade(settings, () =>
            {
                fileLock = File.Open(fixture.Mode(@"Game\Steam.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
                return Task.CompletedTask;
            }));
            Assert.IsTrue(settings.ModeRulesMigrated);
            Assert.AreEqual(@"Game\Steam.json", scene.ModeId);
            Assert.IsTrue(File.Exists(fixture.Mode(@"Game\Steam.txt")));
        }
        finally
        {
            fileLock?.Dispose();
        }

        Assert.IsNotNull(await fixture.Upgrade(settings));
        Assert.IsFalse(File.Exists(fixture.Mode(@"Game\Steam.txt")));
        Assert.AreEqual(0, fixture.Saves);
    }

    [TestMethod]
    public async Task PreMigrationSettingsBackupCanBeLoadedAfterArchiving()
    {
        using var fixture = new UpgradeFixture();
        fixture.PutMode(@"Game\Steam.txt", "# Steam,0\nsteam\n");
        var legacy = fixture.LegacySettings(new Scene { ModeId = @"Game\Steam.txt", HotRuleModeId = @"Game\Steam.txt" });
        Assert.IsNotNull(await fixture.Upgrade(legacy));
        var recovered = fixture.LegacySettings(new Scene { ModeId = @"Game\Steam.txt", HotRuleModeId = @"Game\Steam.txt" });

        Assert.IsNotNull(await fixture.Upgrade(recovered));
        Assert.AreEqual(ModeRuleSource.Directory, recovered.ModeRepositoryPath);
        Assert.AreEqual(@"Game\Steam.json", recovered.Scenes.Single().HotRuleModeId);
        Assert.IsFalse(File.Exists(fixture.Mode(@"Game\Steam.txt")));
        Assert.IsTrue(File.Exists(fixture.Mode(@"Game\Steam.json")));
        Assert.AreEqual(2, fixture.Saves);
    }

    [TestMethod]
    public async Task FreshAndCustomSourcesKeepTheirConfiguration()
    {
        using var fixture = new UpgradeFixture();
        Assert.IsNotNull(await fixture.Upgrade(new Setting()));
        fixture.PutMode(@"Game\Steam.txt", "# Steam,0\nsteam\n");
        var settings = fixture.LegacySettings(new Scene { ModeId = @"Game\Steam.txt" });
        settings.ModeBranch = "custom-branch";
        Assert.IsNull(await fixture.Upgrade(settings));
        Assert.AreEqual("custom-branch", settings.ModeBranch);
        Assert.AreEqual(ModeRuleSource.LegacyDirectory, settings.ModeRepositoryPath);
        Assert.IsTrue(File.Exists(fixture.Mode(@"Game\Steam.txt")));
        Assert.AreEqual(0, fixture.Saves);
    }

    [TestMethod]
    public async Task LegacyProfileAndSelectionAreResolvedBeforePathsChange()
    {
        using var fixture = new UpgradeFixture();
        fixture.PutMode(@"Game\Steam.txt", "# Steam,0\nsteam\n");
        var node = new SocksServer { Remarks = "Node" };
        var settings = new Setting
        {
            Server = [node],
            Profiles = [new Profile { ProfileName = "Games", ServerRemark = "Node", ModeRemark = "Steam" }],
            StartWhenOpened = true,
            ModeComboBoxSelectedIndex = 0
        };

        Assert.IsNotNull(await fixture.Upgrade(settings));
        var scene = settings.Scenes.Single();
        Assert.AreEqual(scene.Id, settings.StartupSceneId);
        Assert.AreEqual(node.Id, scene.ServerId);
        Assert.AreEqual("Games", scene.Name);
        Assert.AreEqual(@"Game\Steam.json", scene.ModeId);
    }

    private sealed class UpgradeFixture : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("netch-mode-upgrade-");
        public string Root => _dir.FullName;
        public string ModeRoot => Path.Combine(Root, "mode");
        public int Saves { get; private set; }

        public UpgradeFixture()
        {
            Directory.CreateDirectory(ModeRoot);
            Directory.CreateDirectory(Path.Combine(Root, "bin"));
            var bundle = new ModeRuleUpgrade.Bundle(
                new ModeRuleManifest
                {
                    Source = ModeRuleSource.Key,
                    Blobs = { [@"Game\Steam.json"] = "release-blob", ["Global.json"] = "published-global-blob" }
                },
                new Dictionary<string, string> { [@"Game\Steam.txt"] = @"Game\Steam.json" });
            File.WriteAllText(Path.Combine(Root, "bin", ModeRuleSource.UpgradeFileName), JsonSerializer.Serialize(bundle));
        }

        public string Mode(string name) => Path.Combine(ModeRoot, name);
        public void PutMode(string name, string text)
        {
            var path = Mode(name);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
        }

        public void PutLegacyBaseline() => PutMode(ModeService.ManifestFileName, JsonSerializer.Serialize(new ModeRuleManifest
        {
            Source = "netchx/netch/v2/Storage/mode",
            Blobs = { [@"Game\Steam.txt"] = ModeRuleSource.ReadBlobs(Mode(@"Game\Steam.txt")).Raw }
        }));

        public Setting LegacySettings(Scene scene) => new() { ModeRepositoryPath = ModeRuleSource.LegacyDirectory, Scenes = [scene] };

        public Task<IReadOnlyDictionary<string, string>> Upgrade(Setting settings, Func<Task> save = null) =>
            ModeRuleUpgrade.ApplyAsync(settings, Root, "settings.json", save ?? (() =>
            {
                Saves++;
                return Task.CompletedTask;
            }));

        public void Dispose() => _dir.Delete(recursive: true);
    }
}
