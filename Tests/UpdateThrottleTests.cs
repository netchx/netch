#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Services;

namespace Tests;

[TestClass]
public class UpdateThrottleTests
{
    [TestMethod]
    public void AutoCheckIntervalRespectsCooldownAndOffState()
    {
        var now = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

        Assert.IsFalse(GitHubRateLimitPolicy.ShouldRunAutoCheck(0, null, now));
        Assert.IsTrue(GitHubRateLimitPolicy.ShouldRunAutoCheck(24, null, now));
        Assert.IsFalse(GitHubRateLimitPolicy.ShouldRunAutoCheck(24, now - TimeSpan.FromHours(12), now));
        Assert.IsTrue(GitHubRateLimitPolicy.ShouldRunAutoCheck(24, now - TimeSpan.FromHours(24), now));
        Assert.IsTrue(GitHubRateLimitPolicy.ShouldRunAutoCheck(6, now - TimeSpan.FromHours(7), now));
    }

    [TestMethod]
    public void FailedAutoCheckKeepsDailyIntervalAcrossRestartsWithoutRecordingSuccess()
    {
        var temp = Directory.CreateTempSubdirectory("netch-auto-check-");
        try
        {
            var store = new UpdateCacheStore(Path.Combine(temp.FullName, "update-cache.json"));
            var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
            var state = new UpdateCacheState { LastCheckedUtc = now.AddDays(-2) };

            Assert.IsFalse(state.TryBeginAutoCheck(0, now));
            Assert.IsNull(state.LastAutoCheckUtc);
            Assert.IsTrue(state.TryBeginAutoCheck(24, now));
            store.Save(state);

            var restored = store.Load();
            Assert.AreEqual(now.AddDays(-2), restored.LastCheckedUtc);
            Assert.IsFalse(restored.TryBeginAutoCheck(24, now.AddMinutes(1)));
            Assert.IsFalse(restored.TryBeginAutoCheck(24, now.AddDays(1).AddSeconds(-1)));
            Assert.IsTrue(restored.TryBeginAutoCheck(24, now.AddDays(1)));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [TestMethod]
    public void RateLimitHeaderParsingCovers403ResetRetryAfterAndPreemptiveZeroRemaining()
    {
        var now = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

        using var forbiddenWithReset = new HttpResponseMessage(HttpStatusCode.Forbidden);
        forbiddenWithReset.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
        var resetEpoch = (now + TimeSpan.FromMinutes(30)).ToUnixTimeSeconds();
        forbiddenWithReset.Headers.TryAddWithoutValidation("X-RateLimit-Reset", resetEpoch.ToString());
        Assert.IsTrue(GitHubRateLimitPolicy.TryParseRateLimitReset(
            forbiddenWithReset.StatusCode, forbiddenWithReset.Headers, now, out var parsedReset));
        Assert.AreEqual(now + TimeSpan.FromMinutes(30), parsedReset);

        using var tooManyWithRetryAfter = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        tooManyWithRetryAfter.Headers.TryAddWithoutValidation("Retry-After", "120");
        Assert.IsTrue(GitHubRateLimitPolicy.TryParseRateLimitReset(
            tooManyWithRetryAfter.StatusCode, tooManyWithRetryAfter.Headers, now, out var retryReset));
        Assert.AreEqual(now + TimeSpan.FromSeconds(120), retryReset);

        // 200 OK with X-RateLimit-Remaining: 0 should trip preemptively before the next request hits 403.
        using var okExhausted = new HttpResponseMessage(HttpStatusCode.OK);
        okExhausted.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
        okExhausted.Headers.TryAddWithoutValidation("X-RateLimit-Reset", resetEpoch.ToString());
        Assert.IsTrue(GitHubRateLimitPolicy.TryParseRateLimitReset(
            okExhausted.StatusCode, okExhausted.Headers, now, out var preemptiveReset));
        Assert.AreEqual(now + TimeSpan.FromMinutes(30), preemptiveReset);

        using var bareForbidden = new HttpResponseMessage(HttpStatusCode.Forbidden);
        Assert.IsTrue(GitHubRateLimitPolicy.TryParseRateLimitReset(
            bareForbidden.StatusCode, bareForbidden.Headers, now, out var fallbackReset));
        Assert.AreEqual(now + GitHubRateLimitPolicy.DefaultBackoff, fallbackReset);

        using var normalOk = new HttpResponseMessage(HttpStatusCode.OK);
        normalOk.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "55");
        Assert.IsFalse(GitHubRateLimitPolicy.TryParseRateLimitReset(
            normalOk.StatusCode, normalOk.Headers, now, out _));
    }

    [TestMethod]
    public void ApplicationAssetCandidatesMatchDeploymentPreference()
    {
        var sc = GitHubRateLimitPolicy.GetApplicationAssetCandidates("v2.0.1", selfContained: true);
        CollectionAssert.AreEqual(
            new[]
            {
                "Netch-2.0.1-winui-x64-self-contained.7z",
                "Netch-2.0.1-winui-x64-self-contained.zip",
                "Netch-2.0.1-winui-x64.7z",
                "Netch-2.0.1-winui-x64.zip",
                "Netch-v2.0.1-winui-x64-self-contained.7z",
                "Netch-v2.0.1-winui-x64-self-contained.zip",
                "Netch-v2.0.1-winui-x64.7z",
                "Netch-v2.0.1-winui-x64.zip"
            },
            sc.ToArray());

        var fdd = GitHubRateLimitPolicy.GetApplicationAssetCandidates("2.0.1", selfContained: false);
        CollectionAssert.AreEqual(
            new[]
            {
                "Netch-2.0.1-winui-x64-framework-dependent.7z",
                "Netch-2.0.1-winui-x64-framework-dependent.zip",
                "Netch-2.0.1-winui-x64-self-contained.7z",
                "Netch-2.0.1-winui-x64-self-contained.zip",
                "Netch-2.0.1-winui-x64.7z",
                "Netch-2.0.1-winui-x64.zip"
            },
            fdd.ToArray());
    }

    [TestMethod]
    public void UpdateArchiveExtractorExtractsZipSolid7zAndRejectsUnsupported()
    {
        const string solid7zBase64 = "N3q8ryccAAS7kqfO9AAAAAAAAAAiAAAAAAAAAII10CDgAD4ALl0ANxmItlqknB9TjpwS5ZMlf1O3S59X3rEJ55shAUh7VejGEYzFp4Xpj6IKm9QQIAAAAIEzB64P0VujJKCQoHdexUAYkWpwUsECIlKXQnp+hmiI0d+Ei0VNBSMJnP9JMx025UQFmZcyGLoGaZYUzeQtkcdHYs18vU1wXxjPRi+7ZIkWmdxrtR0sh+PAHlGXytjeiGgkWHckthjnFOuedlWdh0w3eAiwY7wkjosTcV0uzrekHHfz6cv0XbOEOJkcxmJhBs1xWSJzA3N/HoymRWLPaH0T52WhonvSKE+dYHanFrj1tKWBEB+V363xpyxAFwY2AQmAvgAHCwEAASMDAQEFXQAQAAAMgU4KAeYkFfAAAA==";

        var tempDir = Directory.CreateTempSubdirectory("netch-archive-extract-test-");
        try
        {
            var zipPath = Path.Combine(tempDir.FullName, "update.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                zip.CreateEntry("./");
                zip.CreateEntry("data/");
                WriteEntry(zip, "Netch.App.exe", "zip-app-payload");
                WriteEntry(zip, "bin/nfdriver.sys", "zip-nfdriver-payload");
                WriteEntry(zip, "bin/sing_box/libcronet.dll", "zip-cronet-payload");
            }

            var zipOut = Path.Combine(tempDir.FullName, "out-zip");
            var zipProgress = new List<ArchiveExtractProgress>();
            RefuseInsufficientSpace(zipPath);
            UpdateArchiveExtractor.ExtractToDirectory(zipPath, zipOut, new ExtractionProgress(zipProgress.Add));
            AssertExtractionProgress(zipProgress, 3);
            Assert.IsTrue(Directory.Exists(Path.Combine(zipOut, "data")));
            Assert.AreEqual("zip-app-payload", File.ReadAllText(Path.Combine(zipOut, "Netch.App.exe")));
            Assert.AreEqual("zip-nfdriver-payload", File.ReadAllText(Path.Combine(zipOut, "bin", "nfdriver.sys")));
            Assert.AreEqual("zip-cronet-payload", File.ReadAllText(Path.Combine(zipOut, "bin", "sing_box", "libcronet.dll")));

            var sevenZipBytes = Convert.FromBase64String(solid7zBase64);
            var sevenZipPath = Path.Combine(tempDir.FullName, "update.7z");
            File.WriteAllBytes(sevenZipPath, sevenZipBytes);

            var sevenZipOut = Path.Combine(tempDir.FullName, "out-7z");
            var sevenZipProgress = new List<ArchiveExtractProgress>();
            RefuseInsufficientSpace(sevenZipPath);
            UpdateArchiveExtractor.ExtractToDirectory(sevenZipPath, sevenZipOut, new ExtractionProgress(sevenZipProgress.Add));
            AssertExtractionProgress(sevenZipProgress, 4);
            Assert.AreEqual("app-exe-payload", File.ReadAllText(Path.Combine(sevenZipOut, "Netch.App.exe")));
            Assert.AreEqual("nfdriver-payload", File.ReadAllText(Path.Combine(sevenZipOut, "bin", "nfdriver.sys")));
            Assert.AreEqual("redirector-payload", File.ReadAllText(Path.Combine(sevenZipOut, "bin", "Redirector.bin")));
            Assert.AreEqual("cronet-payload", File.ReadAllText(Path.Combine(sevenZipOut, "bin", "sing_box", "libcronet.dll")));

            // Signature detection should not rely on the file extension.
            var neutralPath = Path.Combine(tempDir.FullName, "update.tmp");
            File.WriteAllBytes(neutralPath, sevenZipBytes);
            var neutralOut = Path.Combine(tempDir.FullName, "out-tmp");
            UpdateArchiveExtractor.ExtractToDirectory(neutralPath, neutralOut);
            Assert.AreEqual("app-exe-payload", File.ReadAllText(Path.Combine(neutralOut, "Netch.App.exe")));

            var invalidPath = Path.Combine(tempDir.FullName, "corrupt.bin");
            File.WriteAllBytes(invalidPath, Encoding.ASCII.GetBytes("not-an-archive"));
            Assert.ThrowsExactly<InvalidDataException>(() =>
                UpdateArchiveExtractor.ExtractToDirectory(invalidPath, Path.Combine(tempDir.FullName, "out-invalid")));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }

        static void RefuseInsufficientSpace(string archive)
        {
            var output = archive + ".insufficient";
            long required = 0;
            Assert.ThrowsExactly<IOException>(() =>
                UpdateArchiveExtractor.ExtractToDirectory(archive, output, null, checkSpace: bytes =>
                {
                    required = bytes;
                    throw new IOException("Insufficient disk space");
                }));
            Assert.IsTrue(required > 0);
            Assert.IsEmpty(Directory.GetFiles(output, "*", SearchOption.AllDirectories));
        }

        static void WriteEntry(ZipArchive archive, string entryName, string content)
        {
            var entry = archive.CreateEntry(entryName);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }

        static void AssertExtractionProgress(List<ArchiveExtractProgress> progress, int total)
        {
            Assert.IsTrue(progress.Any(value => value.CurrentEntry == "Netch.App.exe"));
            Assert.IsTrue(progress.Zip(progress.Skip(1), (a, b) => a.Percent <= b.Percent).All(value => value));
            Assert.AreEqual(100, progress[^1].Percent);
            Assert.AreEqual(total, progress[^1].ProcessedEntries);
        }
    }

    [TestMethod]
    public void UpdateArchiveExtractionHonorsCancellationAndRejectsTraversal()
    {
        var temp = Directory.CreateTempSubdirectory("netch-archive-cancel-test-");
        try
        {
            var archivePath = Path.Combine(temp.FullName, "update.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                using var entry = archive.CreateEntry("app.exe").Open();
                entry.Write([1, 2, 3]);
            }

            var output = Path.Combine(temp.FullName, "output");
            using var cancellation = new CancellationTokenSource();
            Assert.ThrowsExactly<OperationCanceledException>(() =>
                UpdateArchiveExtractor.ExtractToDirectory(archivePath, output,
                    new ExtractionProgress(_ => cancellation.Cancel()), cancellation.Token));
            Assert.IsFalse(File.Exists(Path.Combine(output, "app.exe")));

            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Update))
            {
                using var entry = archive.CreateEntry("../outside").Open();
                entry.WriteByte(1);
            }
            Assert.ThrowsExactly<InvalidDataException>(() => UpdateArchiveExtractor.ExtractToDirectory(archivePath, output));
            Assert.IsFalse(File.Exists(Path.Combine(temp.FullName, "outside")));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task UpdateStreamTimesOutAndRejectsTruncation()
    {
        var transfer = new UpdateStreamTransfer(TimeSpan.FromMilliseconds(50));
        using var stalled = new PausableReadStream();
        using var target = new MemoryStream();
        await Assert.ThrowsExactlyAsync<TimeoutException>(() =>
            transfer.CopyAsync(stalled, target, null, _ => { }, CancellationToken.None));

        using var truncated = new MemoryStream([1, 2]);
        await Assert.ThrowsExactlyAsync<System.Net.Http.HttpRequestException>(() =>
            transfer.CopyAsync(truncated, target, 3, _ => { }, CancellationToken.None));
    }

    [TestMethod]
    public async Task UpdateStreamSuspendsIdleTimeoutWhilePausedAndCanCancel()
    {
        var transfer = new UpdateStreamTransfer(TimeSpan.FromMilliseconds(100));
        using var source = new PausableReadStream(transfer.TogglePause);
        using var target = new MemoryStream();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var copy = transfer.CopyAsync(source, target, null, _ => { }, cancellation.Token);

        await Task.Delay(250, cancellation.Token);
        Assert.IsTrue(transfer.IsPaused);
        Assert.IsFalse(copy.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => copy);
    }

    [TestMethod]
    public async Task UpdateStreamClampsProgressAndReportsReceivedBytes()
    {
        var transfer = new UpdateStreamTransfer(TimeSpan.FromSeconds(1));
        using var source = new DelayedReadStream();
        using var target = new MemoryStream();
        var progress = new List<UpdateStreamProgress>();
        await transfer.CopyAsync(source, target, 2, progress.Add, CancellationToken.None);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, target.ToArray());
        Assert.AreEqual(0, progress[0].Percent);
        Assert.AreEqual(100, progress[1].Percent);
        Assert.IsTrue(progress[1].BytesPerSecond > 0);
        Assert.AreEqual(100, progress[^1].Percent);
        Assert.AreEqual(3, progress[^1].BytesReceived);
    }

    private sealed class DelayedReadStream() : MemoryStream([1, 2, 3])
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0)
                await Task.Delay(300, cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class ExtractionProgress(Action<ArchiveExtractProgress> report) : IProgress<ArchiveExtractProgress>
    {
        public void Report(ArchiveExtractProgress value) => report(value);
    }

    private sealed class PausableReadStream(Action? onRead = null) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            onRead?.Invoke();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    [TestMethod]
    public void UpdateCacheStorePersistsETagsAndRecoverFromCorruptFile()
    {
        var tempDir = Directory.CreateTempSubdirectory("netch-update-cache-test-");
        try
        {
            var path = Path.Combine(tempDir.FullName, "update-cache.json");
            var store = new UpdateCacheStore(path);
            var now = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

            var state = new UpdateCacheState
            {
                LastAutoCheckUtc = now,
                LastCheckedUtc = now,
                RateLimitResetUtc = now + TimeSpan.FromMinutes(20),
                RemotePacVersion = "202611270000",
                RulesSourceKey = "netchx/netch/v2/Storage/mode",
                RulesTreeSha = "abc1234",
                RemoteRuleCount = 42
            };
            state.ApiResponses["https://api.github.com/repos/netchx/netch/git/trees/v2?recursive=1"] = new CachedApiResponse
            {
                ETag = "W/\"etag-1\"",
                Body = "{\"sha\":\"abc1234\"}",
                FetchedAtUtc = now
            };
            state.CoreLatest["sing-box"] = new CachedUpdateEntry
            {
                Version = "1.14.5",
                Url = "https://github.com/SagerNet/sing-box/releases/download/v1.14.5/sing-box-1.14.5-windows-amd64.zip",
                ReleaseUrl = "https://github.com/SagerNet/sing-box/releases/tag/v1.14.5",
                CheckedAtUtc = now
            };

            store.Save(state);
            var reloaded = store.Load();

            Assert.AreEqual(now, reloaded.LastAutoCheckUtc);
            Assert.AreEqual("202611270000", reloaded.RemotePacVersion);
            Assert.AreEqual("W/\"etag-1\"", reloaded.ApiResponses["https://api.github.com/repos/netchx/netch/git/trees/v2?recursive=1"].ETag);
            Assert.AreEqual("1.14.5", reloaded.CoreLatest["sing-box"].Version);

            File.WriteAllText(path, "{corrupt json");
            var recovered = store.Load();
            Assert.IsNotNull(recovered);
            Assert.AreEqual(0, recovered.ApiResponses.Count);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void DownloadNoticeFormatterHandlesProxyBlockGroupingAndScopes()
    {
        var labels = new DownloadNoticeLabels(
            ProxyBlockedTitle: "Proxy scene not connected",
            ProxyBlockedMessage: "Connect a scene or switch channel.",
            CheckFailedTitle: "Check failed",
            SingleFailedTitleFormat: "{0} check failed",
            MultiFailedTitleFormat: "{0} checks failed",
            RateLimitTitle: "GitHub API rate limit",
            NameSeparator: "、",
            CauseSeparator: "：");

        var blocked = DownloadNoticeFormatter.FormatCoreTabNotice(
            proxyChannelBlocked: true,
            [("Netch", "ignored"), ("sing-box", "ignored")],
            totalItems: 7,
            rateLimitMessage: "ignored",
            labels);
        Assert.IsNotNull(blocked);
        Assert.AreEqual("Proxy scene not connected", blocked.Title);
        Assert.AreEqual("Connect a scene or switch channel.", blocked.Message);
        Assert.IsTrue(blocked.ShowDownloadSettingsAction);

        var allSame = DownloadNoticeFormatter.FormatCoreTabNotice(
            proxyChannelBlocked: false,
            [
                ("Netch", "Timeout"),
                ("sing-box", "Timeout"),
                ("Xray-core", "Timeout"),
                ("Mihomo", "Timeout"),
                ("tun2socks", "Timeout"),
                ("WinTUN", "Timeout"),
                ("pcap2socks", "Timeout")
            ],
            totalItems: 7,
            rateLimitMessage: null,
            labels);
        Assert.IsNotNull(allSame);
        Assert.AreEqual("Check failed", allSame.Title);
        Assert.AreEqual("Timeout", allSame.Message);
        Assert.IsFalse(allSame.ShowDownloadSettingsAction);

        var single = DownloadNoticeFormatter.FormatCoreTabNotice(
            proxyChannelBlocked: false,
            [("sing-box", "Timeout")],
            totalItems: 7,
            rateLimitMessage: null,
            labels);
        Assert.IsNotNull(single);
        Assert.AreEqual("sing-box check failed", single.Title);
        Assert.AreEqual("Timeout", single.Message);

        var twoSame = DownloadNoticeFormatter.FormatCoreTabNotice(
            proxyChannelBlocked: false,
            [("sing-box", "Timeout"), ("WinTUN", "Timeout")],
            totalItems: 7,
            rateLimitMessage: null,
            labels);
        Assert.IsNotNull(twoSame);
        Assert.AreEqual("2 checks failed", twoSame.Title);
        Assert.AreEqual("sing-box、WinTUN：Timeout", twoSame.Message);

        var mixed = DownloadNoticeFormatter.FormatCoreTabNotice(
            proxyChannelBlocked: false,
            [("Netch", "HTTP 502"), ("sing-box", "Timeout"), ("WinTUN", "Timeout")],
            totalItems: 7,
            rateLimitMessage: null,
            labels);
        Assert.IsNotNull(mixed);
        Assert.AreEqual("3 checks failed", mixed.Title);
        Assert.AreEqual($"Netch：HTTP 502{Environment.NewLine}sing-box、WinTUN：Timeout", mixed.Message);
        Assert.IsFalse(mixed.Message.Contains("。 · ", StringComparison.Ordinal));

        var scopeBlocked = DownloadNoticeFormatter.FormatSingleScopeNotice(true, "Tree truncated", null, labels);
        Assert.IsNotNull(scopeBlocked);
        Assert.IsTrue(scopeBlocked.ShowDownloadSettingsAction);

        var scopeError = DownloadNoticeFormatter.FormatSingleScopeNotice(false, "Tree truncated", "Rate limited", labels);
        Assert.IsNotNull(scopeError);
        Assert.AreEqual("Check failed", scopeError.Title);
        Assert.AreEqual("Tree truncated", scopeError.Message);
        Assert.IsFalse(scopeError.ShowDownloadSettingsAction);

        var rateOnly = DownloadNoticeFormatter.FormatSingleScopeNotice(false, null, "Rate limit resets at 21:00.", labels);
        Assert.IsNotNull(rateOnly);
        Assert.AreEqual("GitHub API rate limit", rateOnly.Title);
        Assert.AreEqual("Rate limit resets at 21:00.", rateOnly.Message);

        Assert.IsNull(DownloadNoticeFormatter.FormatCoreTabNotice(false, [], 7, null, labels));
        Assert.IsNull(DownloadNoticeFormatter.FormatSingleScopeNotice(false, null, null, labels));
    }
}
