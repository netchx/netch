using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch;
using Netch.Enums;
using Netch.Models;
using Netch.Services;
using Netch.Utils;

namespace Tests;

[TestClass]
public class GitHubDownloadTests
{
    private const string Source = "https://github.com/owner/repo/releases/download/v1/a.zip";
    private const string Mirror = "https://mirror.example/gh/";

    [TestMethod]
    public void ChannelDefaultsAndLegacyValuesArePreserved()
    {
        Assert.AreEqual(DownloadChannel.Direct, new Setting().DownloadChannel);
        Assert.AreEqual(0, (int)DownloadChannel.Direct);
        Assert.AreEqual(1, (int)DownloadChannel.Proxy);
        Assert.AreEqual(2, (int)DownloadChannel.GitHubMirror);
        var auto = new Setting { DownloadChannel = DownloadChannel.Auto };
        Configuration.CheckSetting(auto);
        Assert.AreEqual(Constants.GitHubMirrorPresets[0], auto.GitHubMirror);
        auto.GitHubMirror = Mirror;
        Configuration.CheckSetting(auto);
        Assert.AreEqual(DownloadChannel.Auto, auto.DownloadChannel);
        Assert.AreEqual(Mirror.TrimEnd('/'), auto.GitHubMirror);
    }

    [TestMethod]
    public async Task OnlySignedRulesUseAutomaticMirrorFallback()
    {
        var settings = new Setting { DownloadChannel = DownloadChannel.Auto, GitHubMirror = Mirror };
        const string url = "https://raw.githubusercontent.com/owner/repo/main/mode.json";
        var calls = new List<string>();
        Task<byte[]> Fetch(string address)
        {
            calls.Add(address);
            return Task.FromException<byte[]>(new HttpRequestException());
        }

        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => GitHubDownload.FetchRuleAsync(url, settings, Fetch));
        CollectionAssert.AreEqual(new[] { url, Mirror + url }, calls);

        calls.Clear();
        settings.ModeRepository = "owner/repo";
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => GitHubDownload.FetchRuleAsync(url, settings, Fetch));
        CollectionAssert.AreEqual(new[] { url }, calls);

        calls.Clear();
        settings.DownloadChannel = DownloadChannel.GitHubMirror;
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => GitHubDownload.FetchRuleAsync(url, settings, Fetch));
        CollectionAssert.AreEqual(new[] { Mirror + url }, calls);
    }

    [TestMethod]
    public async Task AutoUsesOriginUntilFailureAndRetriesOnlyOnce()
    {
        var calls = new List<string>();
        var result = await GitHubDownload.FetchAsync(Source, DownloadChannel.Auto, Mirror, url =>
        {
            calls.Add(url);
            return Task.FromResult(42);
        });
        Assert.AreEqual(42, result);
        CollectionAssert.AreEqual(new[] { Source }, calls);
        foreach (var url in new[] { Source, "https://raw.githubusercontent.com/a/b/v2/a.json", "https://api.github.com/repos/a/b/releases" })
        {
            calls.Clear();
            await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
                GitHubDownload.FetchAsync<int>(url, DownloadChannel.Auto, Mirror, address =>
                {
                    calls.Add(address);
                    throw new HttpRequestException();
                }));
            CollectionAssert.AreEqual(new[] { url, Mirror + url }, calls);
        }
    }

    [TestMethod]
    public async Task AutoRetriesTimeoutInterruptedStreamAndHttpFailureButRespectsCachedResponses()
    {
        foreach (var error in new Exception[] { new TimeoutException(), new HttpIOException(HttpRequestError.ResponseEnded), new TaskCanceledException() })
        {
            var value = await GitHubDownload.FetchAsync(Source, DownloadChannel.Auto, Mirror,
                address => address == Source ? Task.FromException<string>(error) : Task.FromResult(address));
            Assert.AreEqual(Mirror + Source, value);
        }
        foreach (var status in new[] { HttpStatusCode.BadGateway, HttpStatusCode.NotModified })
        {
            using var response = await GitHubDownload.FetchAsync(Source, DownloadChannel.Auto, Mirror, address =>
                Task.FromResult(new HttpResponseMessage(address == Source ? status : HttpStatusCode.OK)));
            Assert.AreEqual(status == HttpStatusCode.NotModified ? status : HttpStatusCode.OK, response.StatusCode);
        }
    }

    [TestMethod]
    public async Task ExplicitChannelsAndUnrelatedHostsNeverFallBack()
    {
        foreach (var (mode, url) in new[]
        {
            (DownloadChannel.Direct, Source), (DownloadChannel.Proxy, Source), (DownloadChannel.GitHubMirror, Source),
            (DownloadChannel.Auto, "https://github.com.other.example/file"),
            (DownloadChannel.Auto, "https://www.wintun.net/builds/wintun.zip")
        })
        {
            var calls = new List<string>();
            await Assert.ThrowsExactlyAsync<TimeoutException>(() =>
                GitHubDownload.FetchAsync<int>(url, mode, Mirror, address =>
                {
                    calls.Add(address);
                    throw new TimeoutException();
                }));
            CollectionAssert.AreEqual(new[] { mode == DownloadChannel.GitHubMirror ? Mirror + url : url }, calls);
        }
    }

    [TestMethod]
    public async Task AutoNeverRetriesUserCancellationOrInvalidPayload()
    {
        using var cancellation = new CancellationTokenSource();
        var count = 0;
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            GitHubDownload.FetchAsync<int>(Source, DownloadChannel.Auto, Mirror, _ =>
            {
                count++;
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }, cancellation.Token));
        Assert.AreEqual(1, count);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            GitHubDownload.FetchAsync<int>(Source, DownloadChannel.Auto, Mirror, _ =>
            {
                count++;
                throw new InvalidDataException();
            }));
        Assert.AreEqual(2, count);
    }

    [TestMethod]
    public void RepairPreservesANewerSingboxAndMasqueHandlesAnUnreadableVersion()
    {
        Assert.AreEqual(OptionalCore.Singbox.Version, OptionalCore.Singbox.RepairVersion("1.15.0-alpha.7"));
        Assert.AreEqual("1.16.0", OptionalCore.Singbox.RepairVersion("1.16.0"));
        Assert.AreEqual(OptionalCore.Singbox.Version, OptionalCore.Singbox.RepairVersion(""));
        Assert.IsFalse(CoreVersion.SupportsMasque(""));
    }

    [TestMethod]
    public void LockedCompanionDoesNotLeaveAPartialUninstall()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var paths = new[] { Path.Combine(dir.FullName, "sing-box.exe"),
                Path.Combine(dir.FullName, "libcronet.dll") };
            foreach (var file in paths)
                File.WriteAllText(file, Path.GetFileName(file));
            using (File.OpenRead(paths[1]))
                Assert.ThrowsExactly<IOException>(() => OptionalCore.RemoveFiles(paths, File.Delete, _ => true));
            foreach (var file in paths)
                Assert.AreEqual(Path.GetFileName(file), File.ReadAllText(file));

            OptionalCore.RemoveFiles(paths, File.Delete, _ => true);
            Assert.IsEmpty(dir.GetFiles());
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [TestMethod]
    public async Task CorruptOptionalCoreDoesNotPassVerification()
    {
        using var stream = new MemoryStream([1, 2, 3]);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            OptionalCore.Singbox.VerifyAsync(stream, CancellationToken.None));
    }
}
