using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch;
using Netch.Controllers;
using Netch.Enums;
using Netch.Models;
using Netch.Services;
using Netch.Utils;

namespace Tests;

[TestClass]
public sealed class RecoveryTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("netch-recovery-");
    private string SettingsPath => Path.Combine(_root.FullName, "data", "settings.json");

    [TestCleanup]
    public void Cleanup() => _root.Delete(true);

    [TestMethod]
    public async Task FirstLaunchHasAnAutomaticChannelAndMirrorBeforeReload()
    {
        var initial = await Configuration.LoadSettingsAsync(SettingsPath);
        Assert.AreEqual(DownloadChannel.Auto, initial.DownloadChannel);
        Assert.AreEqual(Constants.GitHubMirrorPresets[0], initial.GitHubMirror);
        var reloaded = await Configuration.LoadSettingsAsync(SettingsPath);
        Assert.AreEqual(initial.DownloadChannel, reloaded.DownloadChannel);
        Assert.AreEqual(initial.GitHubMirror, reloaded.GitHubMirror);
    }

    [TestMethod]
    [DataRow("{}", DownloadChannel.Direct)]
    [DataRow("""{"DownloadChannel":"Direct"}""", DownloadChannel.Direct)]
    [DataRow("""{"DownloadChannel":1}""", DownloadChannel.Proxy)]
    [DataRow("""{"DownloadChannel":"GitHubMirror"}""", DownloadChannel.GitHubMirror)]
    [DataRow("""{"DownloadChannel":"Auto"}""", DownloadChannel.Auto)]
    public async Task ExistingDownloadChannelSurvivesUpgrade(string json, DownloadChannel expected)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        await File.WriteAllTextAsync(SettingsPath, json);
        var settings = await Configuration.LoadSettingsAsync(SettingsPath);
        Assert.AreEqual(expected, settings.DownloadChannel);
        await Configuration.WriteSettingsAsync(settings, SettingsPath);
        Assert.AreEqual(expected, (await Configuration.LoadSettingsAsync(SettingsPath)).DownloadChannel);
    }

    [TestMethod]
    public void CleanupPreservesUserBackupsAndSkipsLockedFiles()
    {
        var root = _root.FullName;
        Bootstrap.PrepareDataDirectories(root);
        var backups = new[] { SettingsPath + ".old", Path.Combine(root, "mode", "Custom", "game.json.old") };
        foreach (var path in backups)
            File.WriteAllText(path, "mine");
        Bootstrap.PrepareDataDirectories(root);
        foreach (var path in backups)
            Assert.AreEqual("mine", File.ReadAllText(path));

        var logs = Path.Combine(root, "logging");
        using var lockedLog = File.Create(Path.Combine(logs, "application.log"));
        using var lockedConfig = File.Create(Path.Combine(root, Constants.TempConfig));
        var unlockedLog = Path.Combine(logs, "other.log");
        var route = Path.Combine(root, Constants.TempRouteFile);
        File.WriteAllText(unlockedLog, "old");
        File.WriteAllText(route, "old");
        Bootstrap.CleanLogs(logs);
        Bootstrap.CleanTemporaryFiles(root);
        Assert.IsFalse(File.Exists(unlockedLog));
        Assert.IsFalse(File.Exists(route));
        Assert.IsTrue(File.Exists(lockedConfig.Name));
        Assert.IsTrue(File.Exists(lockedLog.Name));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ValidBackupRepairsMissingOrCorruptPrimaryWithoutLosingBackup(bool missing)
    {
        var path = SettingsPath;
        var backup = path + ".bak";
        await Configuration.WriteSettingsAsync(new Setting { OutboundDNS = "9.9.9.9" }, path);
        Assert.IsFalse(File.Exists(backup));
        await Configuration.WriteSettingsAsync(new Setting(), path);
        var saved = File.ReadAllBytes(backup);
        if (missing)
            File.Delete(path);
        else
            File.WriteAllText(path, "{");
        Assert.AreEqual("9.9.9.9", (await Configuration.LoadSettingsAsync(path)).OutboundDNS);
        CollectionAssert.AreEqual(saved, File.ReadAllBytes(backup));
        Assert.IsTrue(File.Exists(path));
        Assert.AreEqual("9.9.9.9", (await Configuration.LoadSettingsAsync(path)).OutboundDNS);
        Assert.AreEqual(missing ? 0 : 1, Directory.GetFiles(Path.GetDirectoryName(path), "*.corrupt.*").Length);
    }

    [TestMethod]
    [DataRow("Server")]
    [DataRow("Subscription")]
    [DataRow("Profiles")]
    public async Task UnusableListsFallBackBeforeStartup(string field)
    {
        await Configuration.WriteSettingsAsync(new Setting { OutboundDNS = "9.9.9.9" }, SettingsPath);
        File.Move(SettingsPath, SettingsPath + ".bak");
        File.WriteAllText(SettingsPath, $"{{\"{field}\":null}}");
        var settings = await Configuration.LoadSettingsAsync(SettingsPath);
        Assert.AreEqual("9.9.9.9", settings.OutboundDNS);
        Assert.IsNotNull(settings.Server);
        Assert.IsNotNull(settings.Subscription);
        Assert.IsNotNull(settings.Profiles);
        Assert.IsNull(settings.Scenes); // Legacy profiles are migrated after modes load.
    }

    [TestMethod]
    [DataRow("""{"SubscribeLink":null}""", "")]
    [DataRow("""{"SubscribeLink":[{"Remark":"Legacy"}]}""", "Legacy")]
    [DataRow("""{"Subscription":[{"Remark":"Current"}],"SubscribeLink":[{"Remark":"Legacy"}]}""", "Current")]
    public async Task LegacySubscriptionFallbackSurvivesReload(string json, string expected)
    {
        Bootstrap.PrepareDataDirectories(_root.FullName);
        File.WriteAllText(SettingsPath, json);
        var settings = await Configuration.LoadSettingsAsync(SettingsPath);
        await Configuration.WriteSettingsAsync(settings, SettingsPath);
        var reloaded = await Configuration.LoadSettingsAsync(SettingsPath);
        if (expected.Length == 0)
            Assert.IsEmpty(reloaded.Subscription);
        else
        {
            Assert.HasCount(1, reloaded.Subscription);
            Assert.AreEqual(expected, reloaded.Subscription[0].Remark);
        }
    }

    [TestMethod]
    public async Task InvalidBackupIsPreservedInsteadOfCreatingDefaults()
    {
        Bootstrap.PrepareDataDirectories(_root.FullName);
        File.WriteAllText(SettingsPath + ".bak", "broken");
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Configuration.LoadSettingsAsync(SettingsPath));
        Assert.IsFalse(File.Exists(SettingsPath));
        var preserved = Directory.GetFiles(Path.GetDirectoryName(SettingsPath), "*.bak.corrupt.*");
        Assert.AreEqual(1, preserved.Length);
        Assert.AreEqual("broken", File.ReadAllText(preserved[0]));
    }

    [TestMethod]
    public async Task LockedPrimaryIsNotReplacedByOlderSettings()
    {
        await Configuration.WriteSettingsAsync(new Setting(), SettingsPath);
        await Configuration.WriteSettingsAsync(new Setting { OutboundDNS = "9.9.9.9" }, SettingsPath);
        using (File.Open(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
            await Assert.ThrowsExactlyAsync<IOException>(() => Configuration.LoadSettingsAsync(SettingsPath));
        Assert.AreEqual("9.9.9.9", (await Configuration.LoadSettingsAsync(SettingsPath)).OutboundDNS);
    }

    [TestMethod]
    public async Task ExplicitTcpEndpointsSurviveSaveAndReload()
    {
        var settings = await Configuration.LoadSettingsAsync(SettingsPath);
        Assert.AreEqual("udp://223.5.5.5:53", settings.AioDNS.ChinaDNS);
        Assert.AreEqual("udp://1.1.1.1:53", settings.AioDNS.OtherDNS);
        settings.AioDNS.ChinaDNS = "tcp://223.5.5.5:53";
        settings.AioDNS.OtherDNS = "tcp://1.1.1.1:53";
        await Configuration.WriteSettingsAsync(settings, SettingsPath);
        var reloaded = await Configuration.LoadSettingsAsync(SettingsPath);
        Assert.AreEqual(settings.AioDNS.ChinaDNS, reloaded.AioDNS.ChinaDNS);
        Assert.AreEqual(settings.AioDNS.OtherDNS, reloaded.AioDNS.OtherDNS);
    }

    [TestMethod]
    public void TunAdapterSelectionMatchesOnlyTheRequestedDevice()
    {
        var tun = new TUNController();
        Assert.IsTrue(tun.MatchesInterfaceName(tun.InterfaceName.ToLowerInvariant()));
        Assert.IsFalse(tun.MatchesInterfaceName(tun.InterfaceName + " Backup"));
        Assert.IsFalse(tun.MatchesInterfaceName(tun.InterfaceName + " 2"));
    }

    [TestMethod]
    public void TunSetupRequiresImmediateSuccess()
    {
        NetworkInterfaceExtension.CheckDnsResult(42, 0u);
        foreach (var status in new object[] { null, 1u, 91u })
            Assert.ThrowsExactly<MessageException>(() => NetworkInterfaceExtension.CheckDnsResult(42, status));
        NetworkInterfaceUtils.CheckNetworkResult("SetIpInterfaceEntry", 42, 0);
        Assert.ThrowsExactly<MessageException>(() => NetworkInterfaceUtils.CheckNetworkResult("SetIpInterfaceEntry", 42, 5));
    }
}
