using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Enums;
using Netch.Services;

namespace Tests;

[TestClass]
public sealed class UpdateFeedTests
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory();
    private readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
    private const string Mirror = "https://mirror.example";
    private Dictionary<string, Dictionary<string, string>> Keys => new()
    {
        ["update"] = new() { ["one"] = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) },
        ["components"] = new()
    };

    [TestCleanup]
    public void Cleanup()
    {
        key.Dispose();
        dir.Delete(true);
    }

    private static AppVersion App(string tag) =>
        new(tag, tag, new string('a', 40), "https://github.com/netchx/netch/releases/tag/" + tag, "日志", "notes",
            new($"Netch-{tag}-winui-x64-self-contained.7z", 42, new string('b', 64)),
            new($"Netch-{tag}-winui-x64-framework-dependent.7z", 24, new string('d', 64)));

    private UpdateManifest Document => new("update", 1, 2, now, now.AddDays(90), App("2.3.1"), App("2.4.0-beta1"));

    private SignedEnvelope Sign(UpdateManifest manifest)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, SignedUpdateJson.Default.UpdateManifest);
        return new("one", Convert.ToBase64String(bytes), Convert.ToBase64String(key.SignData(bytes, HashAlgorithmName.SHA256)));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(send(request));
    }

    private static HttpResponseMessage Ok(SignedEnvelope data) => new()
    {
        Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(data, SignedUpdateJson.Default.SignedEnvelope)),
        Headers = { ETag = new("\"v2\"") }
    };

    [TestMethod]
    public async Task MirrorOnlyCannotFallBackToDirectForInvalidRoutes()
    {
        var count = 0;
        Task<int> Fetch(string url) => Task.FromResult(++count);
        await Assert.ThrowsAsync<HttpRequestException>(() => GitHubDownload.FetchAsync(
            "https://github.com/netchx/netch/releases", DownloadChannel.GitHubMirror, "", Fetch));
        await Assert.ThrowsAsync<HttpRequestException>(() => GitHubDownload.FetchAsync(
            "https://www.wintun.net/builds/wintun-0.14.1.zip", DownloadChannel.GitHubMirror, Mirror, Fetch));
        Assert.AreEqual(0, count);
    }

    [TestMethod]
    public async Task SignedSizeBoundsHeadersAndChunkedTransfers()
    {
        var copy = new UpdateStreamTransfer(TimeSpan.FromSeconds(2));
        using var target = new MemoryStream();
        using var source = new MemoryStream([1, 2, 3, 4]);
        await Assert.ThrowsAsync<InvalidDataException>(() => copy.CopyAsync(source, target, 4, _ => { }, default, 3));
        Assert.AreEqual(0L, source.Position);
        await Assert.ThrowsAsync<InvalidDataException>(() => copy.CopyAsync(source, target, null, _ => { }, default, 3));
        Assert.AreEqual(0L, target.Length);
        source.Position = 0;
        await copy.CopyAsync(source, target, null, _ => { }, default, 4);
        Assert.AreEqual(4L, target.Length);
    }

    [TestMethod]
    public void StaleHistoryAndPacNeverAuthorizeOlderTargets()
    {
        var history = new CoreHistory(now.AddDays(-14), true, []);
        Assert.IsFalse(history.CanInstall(now));
        Assert.IsTrue(history.CanInstall(now.AddTicks(-1)));
        var status = new PacRuleStatus(true, null, true, null, 5);
        Assert.IsFalse(PacRuleService.IsUpdateAvailable(status, "202612300344", "202612290344"));
        Assert.IsTrue(PacRuleService.IsRollback("202612300344", "202612290344"));
        Assert.IsFalse(PacRuleService.IsRollback("202612300344", "202612300344"));
        Assert.IsFalse(PacRuleService.IsRollback("202612300344", null));
    }

    [TestMethod]
    public void SelectionAndKeySeparation()
    {
        var signed = Sign(Document);
        var doc = signed.Verify("update", Keys);
        Assert.AreEqual(42L, doc.Select(false).Package(true).Size);
        Assert.AreEqual("2.4.0-beta1", doc.Select(true).Tag);
        Assert.AreEqual(24L, doc.Select(true).Package(false).Size);
        Assert.Throws<CryptographicException>(() => signed.Verify("rules", Keys));
        Assert.Throws<CryptographicException>(() => (signed with { Payload = "e30=" }).Verify("update", Keys));
        Assert.Throws<InvalidDataException>(() => Sign(Document with { Type = "rules" }).Verify("update", Keys));
        Assert.Throws<InvalidDataException>(() => Sign(Document with { Stable = App("../2.3.1") }).Verify("update", Keys));
        Assert.Throws<InvalidDataException>(() => doc.EnsureTarget(doc, doc.ExpiresAt));
        Assert.Throws<InvalidDataException>(() => doc.EnsureTarget(doc with { Revision = 3 }, now));
        doc.EnsureTarget(doc, now);
        Assert.Throws<InvalidDataException>(() => doc.Stable.SelfContained.Verify([1, 2, 3]));
    }

    [TestMethod]
    public async Task ConditionalAndOfflineCache()
    {
        var calls = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.AreNotEqual("api.github.com", request.RequestUri.Host);
            if (++calls == 1)
                return Ok(Sign(Document));
            if (calls == 2)
            {
                Assert.AreEqual("\"v2\"", request.Headers.IfNoneMatch.Single().Tag);
                return new(HttpStatusCode.NotModified);
            }
            return new(HttpStatusCode.ServiceUnavailable);
        }));
        Task<FeedResult> Get() => new UpdateFeed(dir.FullName, Keys).FetchAsync("update", http, DownloadChannel.Direct, Mirror);
        Assert.IsFalse((await Get()).Cached);
        Assert.IsFalse((await Get()).Cached);
        Assert.IsTrue((await Get()).Cached);
        Assert.AreEqual(4, calls);
        var path = Path.Combine(dir.FullName, "update.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"one\"", "\"two\""));
        await Assert.ThrowsAsync<CryptographicException>(Get);
    }

    [TestMethod]
    public async Task RetiredKeyRequiresFullNewerSignedResponse()
    {
        var old = new UpdateFeed(dir.FullName, Keys);
        using var initial = new HttpClient(new Handler(_ => Ok(Sign(Document))));
        await old.FetchAsync("update", initial, DownloadChannel.Direct, Mirror);
        using var replacement = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var roots = Keys;
        roots["update"] = new() { ["two"] = Convert.ToBase64String(replacement.ExportSubjectPublicKeyInfo()) };
        var feed = new UpdateFeed(dir.FullName, roots);
        Assert.Throws<CryptographicException>(() => feed.Restore("update"));
        var revision = 2L;
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.AreEqual(0, request.Headers.IfNoneMatch.Count);
            var data = JsonSerializer.SerializeToUtf8Bytes(Document with { Revision = revision }, SignedUpdateJson.Default.UpdateManifest);
            return Ok(new SignedEnvelope("two", Convert.ToBase64String(data),
                Convert.ToBase64String(replacement.SignData(data, HashAlgorithmName.SHA256))));
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => feed.FetchAsync("update", client, DownloadChannel.Direct, Mirror));
        revision++;
        await feed.FetchAsync("update", client, DownloadChannel.Direct, Mirror);
        Assert.AreEqual(3L, feed.Restore("update").Revision);
    }

    [TestMethod]
    public async Task InvalidResponseNeverRetriesOrReplacesFloor()
    {
        var calls = 0;
        var envelope = Sign(Document);
        using var http = new HttpClient(new Handler(_ => { calls++; return Ok(envelope); }));
        Task<FeedResult> Get() => new UpdateFeed(dir.FullName, Keys).FetchAsync("update", http, DownloadChannel.Auto, Mirror);
        await Get();
        foreach (var bad in new[] { Document with { Revision = 1 }, Document with { Stable = App("2.3.2") },
            Document with { Revision = 3, Stable = App("2.3.0") },
            Document with { Revision = 3, GeneratedAt = now.AddDays(-10), ExpiresAt = now.AddDays(-1) } })
        {
            envelope = Sign(bad);
            await Assert.ThrowsAsync<InvalidDataException>(Get);
        }
        envelope = envelope with { Signature = "AQ==" };
        await Assert.ThrowsAsync<CryptographicException>(Get);
        Assert.AreEqual(6, calls);
        Assert.AreEqual(2L, new UpdateFeed(dir.FullName, Keys).Restore("update").Revision);
    }

    [TestMethod]
    public async Task MirrorOnlyCancellationAndWriteFailure()
    {
        var calls = 0;
        using var http = new HttpClient(new Handler(r =>
        {
            calls++;
            StringAssert.StartsWith(r.RequestUri.AbsoluteUri, Mirror + "/https://raw.githubusercontent.com/");
            return Ok(Sign(Document));
        }));
        var path = Path.Combine(dir.FullName, "blocked");
        File.WriteAllText(path, "");
        var feed = new UpdateFeed(path, Keys);
        await Assert.ThrowsAsync<IOException>(() => feed.FetchAsync("update", http, DownloadChannel.GitHubMirror, Mirror));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            feed.FetchAsync("update", http, DownloadChannel.GitHubMirror, Mirror, new CancellationToken(true)));
        Assert.AreEqual(1, calls);
    }
    [TestMethod]
    public async Task ThreeStaticRequestsWithNoApiEvenWhenThrottled()
    {
        var keys = Keys;
        using var components = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        keys["components"]["one"] = Convert.ToBase64String(components.ExportSubjectPublicKeyInfo());
        var hash = new string('a', 64);
        var core = new CoreRelease("1.2.3", "v1.2.3", "MetaCubeX/mihomo", "windows-amd64", now,
            new("mihomo-windows-amd64-v1-v1.2.3.zip", 40, hash));
        var cores = new UpdateManifest("cores", 1, 1, now, now.AddDays(14),
            Cores: new() { ["Mihomo"] = new(now, false, [core]) });
        var rules = new UpdateManifest("rules", 1, 1, now, now.AddDays(14),
            Source: ModeRuleSource.Key, Commit: new string('b', 40), Modes: [new("a.json", 10, hash, new string('a', 40))],
            PacRepo: PacRuleService.Repository, PacTag: "202612290344",
            Pac: [new("proxy-list.txt", 5, hash), new("gfw.txt", 5, hash), new("direct-list.txt", 5, hash)]);
        var envelopes = new Dictionary<string, SignedEnvelope>();
        foreach (var doc in new[] { Document, cores, rules })
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(doc, SignedUpdateJson.Default.UpdateManifest);
            var signer = doc.Type == "update" ? key : components;
            envelopes.Add(doc.Type, new("one", Convert.ToBase64String(data),
                Convert.ToBase64String(signer.SignData(data, HashAlgorithmName.SHA256))));
        }
        Assert.Throws<InvalidDataException>(() => (rules with { Modes = [rules.Modes[0] with { Name = "../a.json" }] }).Validate("rules"));
        Assert.Throws<InvalidDataException>(() => (core with { Repo = "bad/repo" }).Validate("Mihomo", now));
        Assert.Throws<InvalidDataException>(() => (cores with { Revision = 2,
            Cores = new() { ["Mihomo"] = new(now, false, [core with { File = core.File with { Size = 5 } }]) }
        }).CheckSuccessor(cores, false));
        await CheckRound(keys, envelopes);
    }

    private async Task CheckRound(Dictionary<string, Dictionary<string, string>> keys,
        Dictionary<string, SignedEnvelope> envelopes)
    {
        var feed = new UpdateFeed(dir.FullName, keys);
        File.WriteAllText(Path.Combine(dir.FullName, "update-cache.json"), "{\"RateLimitResetUtc\":\"2099-01-01T00:00:00Z\"}");
        var calls = 0;
        using var client = new HttpClient(new Handler(request =>
        {
            Interlocked.Increment(ref calls);
            StringAssert.StartsWith(request.RequestUri.AbsoluteUri, "https://netchx.github.io/updates/v1/");
            return Ok(envelopes[Path.GetFileNameWithoutExtension(request.RequestUri.LocalPath)]);
        }));
        var results = await Task.WhenAll(envelopes.Keys.Select(type =>
            feed.FetchAsync(type, client, DownloadChannel.Auto, Mirror)));
        Assert.AreEqual(3, calls);
        Assert.IsFalse(results.Any(result => result.Cached));
    }

    [TestMethod]
    public async Task BackupAndMirrorCannotSubstituteUnsignedData()
    {
        var addresses = new List<string>();
        using var http = new HttpClient(new Handler(request =>
        {
            addresses.Add(request.RequestUri.AbsoluteUri);
            return addresses.Count switch
            {
                1 => new(HttpStatusCode.BadGateway),
                2 => new(HttpStatusCode.ServiceUnavailable),
                _ => Ok(Sign(Document) with { Payload = "e30=" })
            };
        }));
        var feed = new UpdateFeed(dir.FullName, Keys);
        await Assert.ThrowsAsync<CryptographicException>(() => feed.FetchAsync("update", http, DownloadChannel.Auto, Mirror));
        Assert.AreEqual(3, addresses.Count);
        StringAssert.StartsWith(addresses[0], "https://netchx.github.io/");
        StringAssert.StartsWith(addresses[1], "https://raw.githubusercontent.com/");
        Assert.AreEqual(Mirror + "/" + addresses[1], addresses[2]);
        Assert.IsNull(feed.Restore("update"));
    }

    [TestMethod]
    public async Task NodeSigningInterop()
    {
        var path = Environment.GetEnvironmentVariable("NETCH_TEST_VECTORS");
        if (string.IsNullOrEmpty(path))
        {
            // A fixed Node-made vector also exercises interoperability on machines without Node.
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, "Netch.sln")))
                root = root.Parent;
            Assert.IsNotNull(root);
            var vector = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root.FullName, "Tests", "UpdateVector.json")));
            var testKeys = vector.RootElement.GetProperty("public").Deserialize<Dictionary<string, Dictionary<string, string>>>();
            var app = vector.RootElement.GetProperty("update").Deserialize(SignedUpdateJson.Default.SignedEnvelope);
            Assert.AreEqual("2.3.1", app.Verify("update", testKeys).Stable.Version);
            vector.Dispose();
            return;
        }
        var keys = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(
            File.ReadAllText(Path.Combine(path, "public.json")));
        var signed = new[] { "update", "cores", "rules" }.ToDictionary(type => type, type =>
            JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(path, type + ".json")), SignedUpdateJson.Default.SignedEnvelope));
        await CheckRound(keys, signed);
        Assert.AreEqual("2.3.1", signed["update"].Verify("update", keys).Stable.Version);
        Assert.AreEqual(6, signed["cores"].Verify("cores", keys).Cores.Count);
        Assert.AreEqual(3, signed["rules"].Verify("rules", keys).Pac.Length);
    }
}
