using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Enums;
using Netch.Models.GitHubRelease;
using Netch.Services;
using Netch.Utils;

namespace Tests;

[TestClass]
public sealed class UpdateSafetyTests
{
    private const string Mirror = "https://mirror.example/gh";
    private const string Url = "https://github.com/owner/repo/releases/download/v1.2.3/core.zip";

    [TestMethod]
    [DataRow("Mihomo Meta v1.19.35 windows amd64 with go1.26.12", "1.19.35", true)]
    [DataRow("Mihomo Meta alpha-1234567 windows amd64 with go1.26.12", "alpha-1234567", false)]
    [DataRow("sing-box version 1.14.10", "1.14.10", true)]
    [DataRow("sing-box version 1.15.0-alpha.7", "1.15.0-alpha.7", false)]
    [DataRow("Xray 26.11.9 (Xray, Penetrates Everything.)", "26.11.9", true)]
    [DataRow("Xray 27.1.1-rc.2", "27.1.1-rc.2", false)]
    [DataRow("tun2socks-2.7.0", "2.7.0", true)]
    [DataRow("pcap2socks 0.6.2", "0.6.2", true)]
    [DataRow("pcap2socks 0.6.2-beta1", "0.6.2-beta1", false)]
    [DataRow("0.14.1", "0.14.1", true)]
    [DataRow("unknown", "", false)]
    public void ManagedCoreVersionKeepsPrereleaseMarkers(string output, string version, bool stable)
    {
        Assert.AreEqual(version, CoreVersion.ParseOutput(output));
        Assert.AreEqual(stable, CoreVersion.IsStable(version));
    }

    [TestMethod]
    public void CoreReleasesMustBeStableEvenWhenAppPrereleasesAreAllowed()
    {
        var release = new Release { tag_name = "v1.2.3", assets = [new Asset { name = "core.zip" }] };
        Assert.IsTrue(CoreVersion.IsStableRelease(release));
        release.prerelease = true;
        Assert.IsFalse(CoreVersion.IsStableRelease(release));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            ReleaseIntegrity.ExpectedHash(release, "v1.2.3", "core.zip", false));
        Assert.IsNull(ReleaseIntegrity.ExpectedHash(release, "v1.2.3", "core.zip", true));
        release.prerelease = false;
        release.draft = true;
        Assert.IsFalse(CoreVersion.IsStableRelease(release));
        release.draft = false;
        foreach (var tag in new[] { "Prerelease-Alpha", "v1.15.0-alpha.7", "v1.2.3-rc1", "nightly", "v1.2.3-beta" })
        {
            release.tag_name = tag;
            Assert.IsFalse(CoreVersion.IsStableRelease(release));
        }
        Assert.IsTrue(CoreVersion.IsStable(OptionalCore.Singbox.Version));
        Assert.IsTrue(CoreVersion.IsStable(OptionalCore.Xray.Version));
    }

    [TestMethod]
    public async Task MatchExactReleaseAssetAndRejectDigestMismatch()
    {
        using var archive = new MemoryStream([1, 2, 3]);
        var hash = Convert.ToHexString(SHA256.HashData(archive.ToArray()));
        var wrong = new string('0', 64);
        Assert.AreEqual("v1.2.3", ReleaseIntegrity.TagForAsset("owner/repo", Url, "core.zip"));
        Assert.ThrowsExactly<InvalidDataException>(() => ReleaseIntegrity.TagForAsset("other/repo", Url, "core.zip"));
        Assert.ThrowsExactly<InvalidDataException>(() => ReleaseIntegrity.TagForAsset("owner/repo", Mirror + "/" + Url, "core.zip"));
        Assert.ThrowsExactly<InvalidDataException>(() => ReleaseIntegrity.TagForAsset("owner/repo", Url, "other.zip"));
        var release = new Release
        {
            tag_name = "v1.2.3",
            assets = [new Asset {name = "core.zip"}],
            body = $"## SHA256\n| other-core.zip | {wrong} |\n| core.zip | {hash} |"
        };
        Assert.IsNull(ReleaseIntegrity.ExpectedHash(release, "v1.2.3", "core.zip", false));
        Assert.AreEqual(hash, ReleaseIntegrity.ExpectedHash(release, "v1.2.3", "core.zip", true));
        release.assets[0].digest = "sha256:" + hash;
        Assert.AreEqual(hash, ReleaseIntegrity.ExpectedHash(release, "v1.2.3", "core.zip", false));
        await ReleaseIntegrity.VerifyAsync(archive, "core.zip", hash, default);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ReleaseIntegrity.VerifyAsync(archive, "core.zip", wrong, default));
        Assert.ThrowsExactly<InvalidDataException>(() => ReleaseIntegrity.ExpectedHash(release, "v1.2.4", "core.zip", true));
        Assert.ThrowsExactly<InvalidDataException>(() => ReleaseIntegrity.ExpectedHash(release, "v1.2.3", "core.7z", true));
        release.assets[0].digest = "sha256:" + wrong;
        Assert.ThrowsExactly<InvalidDataException>(() => ReleaseIntegrity.ExpectedHash(release, "v1.2.3", "core.zip", true));
    }

    [TestMethod]
    public void RateLimitRoutesSurviveReloadWithoutBlockingOtherMirrors()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var origin = now.AddMinutes(10);
            var backup = now.AddMinutes(5);
            var cache = new UpdateCacheState { RateLimitResetUtc = origin };
            var store = new UpdateCacheStore(Path.Combine(dir.FullName, "cache.json"));
            var route = cache.ApiRoute(DownloadChannel.Auto, Mirror, now);
            Assert.AreEqual(DownloadChannel.Direct, route.Channel);
            Assert.AreEqual("", route.Source);
            Assert.IsNull(cache.ApiRoute(DownloadChannel.GitHubMirror, Mirror, now).BlockedUntil);
            cache.RecordLimit(Mirror, backup);
            store.Save(cache);
            cache = store.Load();
            Assert.AreEqual(origin, cache.ApiRoute(DownloadChannel.Auto, Mirror, now).BlockedUntil);
            Assert.AreEqual(backup, cache.ApiRoute(DownloadChannel.GitHubMirror, Mirror + "/", now).BlockedUntil);
            Assert.AreEqual(origin, cache.ApiRoute(DownloadChannel.Direct, Mirror, now).BlockedUntil);
            Assert.IsNull(cache.ApiRoute(DownloadChannel.GitHubMirror, Mirror + "2", now).BlockedUntil);
            Assert.IsNull(cache.ApiRoute(DownloadChannel.Proxy, Mirror, now).BlockedUntil);
            Assert.IsNull(cache.ApiRoute(DownloadChannel.GitHubMirror, Mirror, backup).BlockedUntil);
            cache.RecordLimit(Mirror, origin.AddHours(1));
            Assert.AreEqual(DownloadChannel.Direct, cache.ApiRoute(DownloadChannel.Auto, Mirror, origin).Channel);
        }
        finally { dir.Delete(true); }
    }

    private sealed class FailedWriteStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) =>
            ValueTask.FromException(new IOException("disk full"));
    }

    private sealed class InterruptedSource : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            ValueTask.FromException<int>(new IOException("network interrupted"));
    }

    [TestMethod]
    public async Task NetworkReadFallsBackButLocalWriteFailureDoesNot()
    {
        var transfer = new UpdateStreamTransfer(TimeSpan.FromSeconds(5));
        var calls = 0;
        async Task<int> Copy(bool localFailure)
        {
            return await GitHubDownload.FetchAsync(Url, DownloadChannel.Auto, Mirror, async address =>
            {
                calls++;
                using MemoryStream source = !localFailure && address == Url ? new InterruptedSource() : new MemoryStream([1, 2, 3]);
                using MemoryStream target = localFailure ? new FailedWriteStream() : new MemoryStream();
                await transfer.CopyAsync(source, target, 3, _ => { }, default);
                return (int)target.Length;
            });
        }

        await Assert.ThrowsExactlyAsync<IOException>(() => Copy(true));
        Assert.AreEqual(1, calls);
        calls = 0;
        Assert.AreEqual(3, await Copy(false));
        Assert.AreEqual(2, calls);
    }

    [TestMethod]
    public void InterruptedPairRemainsUnavailableUntilBothNewFilesArePublished()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var files = new[] { "sing-box.exe", "libcronet.dll" }.Select(n => Path.Combine(dir.FullName, n)).ToArray();
            var staged = files.Select(p => p + ".new").ToArray();
            foreach (var path in files) File.WriteAllText(path, "old");
            foreach (var path in staged) File.WriteAllText(path, "new");
            Assert.ThrowsExactly<IOException>(() => OptionalCore.Publish(files, staged, i =>
            {
                if (i == 0) throw new IOException("interrupted after DLL");
            }));
            Assert.AreEqual("new", File.ReadAllText(files[1]));
            Assert.AreEqual("old", File.ReadAllText(files[0]));
            Assert.IsTrue(OptionalCore.InstallPending(files[0]));
            File.WriteAllText(staged[1], "new");
            OptionalCore.Publish(files, staged, _ => { });
            Assert.IsFalse(OptionalCore.InstallPending(files[0]));
            Assert.IsTrue(files.All(path => File.ReadAllText(path) == "new"));
            Assert.HasCount(2, dir.GetFiles());
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void UninstallRecognizesARecreatedFileWithTheSameSizeAndTimestamp(bool overwriteInPlace)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var exe = Path.Combine(dir.FullName, "xray.exe");
            var replacement = Path.Combine(dir.FullName, "reinstalled.exe");
            File.WriteAllText(exe, "version");
            File.WriteAllText(replacement, "version");
            File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(exe));
            Assert.IsFalse(OptionalCore.RemoveFiles([exe], _ => throw new IOException("interrupted"), _ => true));
            if (overwriteInPlace)
            {
                var timestamp = File.GetLastWriteTimeUtc(exe);
                // Simulate a later reinstall even on runners with a coarse filesystem clock.
                // The file ID and restored write time stay identical, only change time advances.
                Assert.IsTrue(SpinWait.SpinUntil(() =>
                {
                    File.WriteAllText(replacement, "version");
                    return File.GetLastWriteTimeUtc(replacement) > timestamp;
                }, TimeSpan.FromSeconds(2)), "The filesystem clock did not advance.");
                File.WriteAllText(exe, "version");
                File.SetLastWriteTimeUtc(exe, timestamp);
            }
            else
                File.Move(replacement, exe, overwrite: true);
            Assert.IsTrue(OptionalCore.FinishRemoval([exe], File.Delete, _ => throw new AssertFailedException()));
            Assert.IsTrue(File.Exists(exe));
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public void CleanupSkipsLockedStagingAndUnknownFiles()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var managed = new System.Collections.Generic.HashSet<string> { "xray.exe" };
            var stale = root.CreateSubdirectory(".install-" + Guid.NewGuid().ToString("N"));
            var unrelated = root.CreateSubdirectory(".install-" + Guid.NewGuid().ToString("N"));
            var other = root.CreateSubdirectory(".install-keep");
            File.WriteAllText(Path.Combine(unrelated.FullName, "user.txt"), "keep");
            using (File.Create(Path.Combine(stale.FullName, "xray.exe")))
            {
                OptionalCore.CleanStaging(root.FullName, managed);
                Assert.IsTrue(Directory.Exists(stale.FullName));
            }
            OptionalCore.CleanStaging(root.FullName, managed);
            Assert.IsFalse(Directory.Exists(stale.FullName));
            Assert.IsTrue(Directory.Exists(unrelated.FullName));
            Assert.IsTrue(Directory.Exists(other.FullName));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void InterruptedRemovalResumesTheWholePairWithoutTouchingANewInstall()
    {
        var dir = Directory.CreateTempSubdirectory();
        string[] paths = [Path.Combine(dir.FullName, "sing-box.exe"), Path.Combine(dir.FullName, "libcronet.dll")];
        var rulesRemoved = 0;
        bool RemoveRule(string exe) { Assert.AreEqual(paths[0], exe); rulesRemoved++; return true; }
        void Interrupt(string file)
        {
            if (file == paths[1]) throw new IOException("busy");
            File.Delete(file);
        }
        try
        {
            foreach (var path in paths) File.WriteAllText(path, "old");
            File.SetAttributes(paths[1], FileAttributes.ReadOnly);
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => OptionalCore.RemoveFiles(paths, Interrupt, RemoveRule));
            Assert.IsTrue(File.Exists(paths[0]));
            File.SetAttributes(paths[1], FileAttributes.Normal);
            Assert.IsFalse(OptionalCore.RemoveFiles(paths, Interrupt, RemoveRule));
            Assert.IsFalse(File.Exists(paths[0]));
            Assert.IsTrue(File.Exists(paths[1]));
            Assert.IsTrue(OptionalCore.FinishRemoval(paths, File.Delete, RemoveRule));
            Assert.AreEqual(1, rulesRemoved);
            Assert.IsEmpty(dir.GetFiles());

            foreach (var path in paths) File.WriteAllText(path, "old");
            Assert.IsFalse(OptionalCore.RemoveFiles(paths, Interrupt, RemoveRule));
            File.WriteAllText(paths[0], "new installation");
            Assert.IsTrue(OptionalCore.FinishRemoval(paths, File.Delete, RemoveRule));
            Assert.IsTrue(paths.All(File.Exists));
            Assert.AreEqual(1, rulesRemoved);
        }
        finally
        {
            if (File.Exists(paths[1])) File.SetAttributes(paths[1], FileAttributes.Normal);
            dir.Delete(true);
        }
    }

    [TestMethod]
    public void OnlyExactOfficialReleaseMetadataCanSupplyCachedDigests()
    {
        var cache = new UpdateCacheState();
        var hash = new string('a', 64);
        var release = new Release { tag_name = "v1.2.3", assets = [new Asset { name = "core.zip", digest = "sha256:" + hash }] };
        const string url = "https://api.github.com/repos/owner/repo/releases";
        string Lookup() => ReleaseIntegrity.CachedHash(cache, "owner/repo", "v1.2.3", "core.zip", false);
        var entry = new CachedApiResponse { Source = "", Body = System.Text.Json.JsonSerializer.Serialize(release) };
        cache.ApiResponses[url + "/latest"] = entry;
        Assert.IsNull(Lookup());
        entry.OfficialGitHub = true;
        Assert.AreEqual(hash, Lookup());
        Assert.IsNull(ReleaseIntegrity.CachedHash(cache, "owner/other", "v1.2.3", "core.zip", false));
        Assert.IsNull(ReleaseIntegrity.CachedHash(cache, "owner/repo", "v1.2.4", "core.zip", false));
        Assert.IsNull(ReleaseIntegrity.CachedHash(cache, "owner/repo", "v1.2.3", "other.zip", false));
        entry.Source = Mirror;
        Assert.IsNull(Lookup());
        cache.ApiResponses[url + "?per_page=20"] = new CachedApiResponse
        {
            Source = "proxy", OfficialGitHub = true, Body = "[" + entry.Body + "]"
        };
        Assert.AreEqual(hash, Lookup());
    }

    [TestMethod]
    public void MirrorRefreshCannotEvictOfficialDigestEvenAfterRestart()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var cache = new UpdateCacheState();
            var store = new UpdateCacheStore(Path.Combine(dir.FullName, "cache.json"));
            const string url = "https://api.github.com/repos/owner/repo/releases/latest";
            var hash = new string('a', 64);
            var release = new Release { tag_name = "v1.2.3", assets = [new Asset { name = "core.zip", digest = "sha256:" + hash }] };
            cache.StoreResponse(url, new CachedApiResponse
            {
                Source = "", OfficialGitHub = true, Body = System.Text.Json.JsonSerializer.Serialize(release)
            });
            cache.RecordLimit("", DateTimeOffset.UtcNow.AddMinutes(10));
            Assert.IsNull(cache.ApiRoute(DownloadChannel.GitHubMirror, Mirror, DateTimeOffset.UtcNow).BlockedUntil);
            cache.StoreResponse(url, new CachedApiResponse { Source = Mirror, Body = "{}", ETag = "mirror" });
            store.Save(cache);
            var reloaded = store.Load();
            Assert.AreEqual(hash, ReleaseIntegrity.CachedHash(reloaded, "owner/repo", "v1.2.3", "core.zip", false));
            Assert.AreEqual("mirror", reloaded.ResponseFor(url, Mirror).ETag);
            Assert.IsNull(reloaded.ResponseFor(url, Mirror + "/other"));
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public void InvalidOrUnrelatedDllCannotSatisfyNaive()
    {
        var file = Path.GetTempFileName();
        try
        {
            Assert.IsFalse(EnvironmentChecker.HasLibcronet(file));
            File.WriteAllText(file, "damaged");
            Assert.IsFalse(EnvironmentChecker.HasLibcronet(file));
            Assert.IsFalse(EnvironmentChecker.HasLibcronet(Path.Combine(Environment.SystemDirectory, "kernel32.dll")));
            Assert.IsFalse(EnvironmentChecker.HasLibcronet(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64", "kernel32.dll")));
        }
        finally { File.Delete(file); }
    }

    [TestMethod]
    public void SceneDraftIsIsolatedUntilCommitAndPreservesItsIdentity()
    {
        var active = new Netch.Models.Scene { Name = "old", ServerId = "a", HotRuleModeId = "rules" };
        active.SetModeIds(["base", "rules"]);
        var id = active.Id;
        var draft = new Netch.Models.Scene { Id = id, ServerId = "b", Name = "new", PinnedToTray = true };
        draft.SetModeIds(["other"]);
        Assert.AreEqual("a", active.ServerId);
        Assert.AreEqual("rules", active.HotRuleModeId);
        active.ApplyEdits(draft);
        draft.SetModeIds(["changed"]);
        Assert.AreEqual(id, active.Id);
        Assert.AreEqual("b", active.ServerId);
        Assert.AreEqual("new", active.Name);
        Assert.IsTrue(active.PinnedToTray);
        Assert.AreEqual("other", active.GetEffectiveModeIds().Single());
        Assert.IsNull(active.HotRuleModeId);
    }

    [TestMethod]
    public void RejectInvalidImageBeforeProbingTheOldCore()
    {
        var file = Path.GetTempFileName();
        try
        {
            Assert.IsFalse(EnvironmentChecker.HasExecutableImage(file));
            File.WriteAllText(file, "not an executable");
            Assert.IsFalse(EnvironmentChecker.HasExecutableImage(file));
            Assert.IsFalse(EnvironmentChecker.HasExecutableImage(Path.Combine(Environment.SystemDirectory, "kernel32.dll")));
            Assert.IsTrue(EnvironmentChecker.HasExecutableImage(Path.Combine(Environment.SystemDirectory, "cmd.exe")));
        }
        finally { File.Delete(file); }
    }

    [TestMethod]
    public void FirewallKeepsRestrictedRules()
    {
        // Detached COM rule. It is never added to the Windows firewall.
        const string exe = @"C:\Netch\bin\xray.exe";
        const WindowsFirewallHelper.FirewallProfiles profiles = WindowsFirewallHelper.FirewallProfiles.Private |
            WindowsFirewallHelper.FirewallProfiles.Public | WindowsFirewallHelper.FirewallProfiles.Domain;
        var rule = new WindowsFirewallHelper.FirewallRules.FirewallWASRule(Firewall.RuleName(exe), exe,
            WindowsFirewallHelper.FirewallAction.Allow, WindowsFirewallHelper.FirewallDirection.Inbound, profiles);
        Assert.IsTrue(Firewall.IsUnmodifiedRule(rule));
        rule.Profiles = WindowsFirewallHelper.FirewallProfiles.Private;
        Assert.IsFalse(Firewall.IsUnmodifiedRule(rule));
        rule.Profiles = profiles;
        var allInterfaces = rule.NetworkInterfaceTypes;
        rule.NetworkInterfaceTypes = WindowsFirewallHelper.NetworkInterfaceTypes.Wireless;
        Assert.IsFalse(Firewall.IsUnmodifiedRule(rule));
        rule.NetworkInterfaceTypes = allInterfaces;
        rule.RemoteAddresses = [WindowsFirewallHelper.Addresses.SingleIP.Loopback];
        Assert.IsFalse(Firewall.IsUnmodifiedRule(rule));
    }

    [TestMethod]
    public void FirewallRemovalMatchesOnlyNetchAtThisExactPath()
    {
        const string exe = @"C:\Netch\bin\xray.exe";
        const string description = "Netch managed application rule";
        Assert.IsTrue(Firewall.MatchesCoreRule(Firewall.RuleName(exe), exe.ToUpperInvariant(), description, exe));
        Assert.IsFalse(Firewall.MatchesCoreRule("Netch", exe, "", exe));
        Assert.IsFalse(Firewall.MatchesCoreRule("other", exe, "", exe));
        Assert.IsFalse(Firewall.MatchesCoreRule("Netch", exe, "manual", exe));
        Assert.IsFalse(Firewall.MatchesCoreRule("Netch", @"C:\Netch2\bin\xray.exe", description, exe));
        Assert.IsFalse(Firewall.MatchesCoreRule("Netch", exe + ".old", "", exe));
    }
}
