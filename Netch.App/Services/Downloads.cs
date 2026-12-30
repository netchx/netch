using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Netch.Controllers;
using Netch.Enums;
using Netch.Models;
using Netch.Models.GitHubRelease;
using Netch.Models.Modes.WebProxyMode;
using Netch.Services;
using Netch.Utils;

namespace Netch.App.Services;

internal enum ModeOrigin { Bundled, Update, Modified, Custom }

internal enum RuleChangeKind { Added, Updated, Conflict }
internal enum ConflictAction { Keep, Replace, Copy }

internal sealed record RuleChange(string Path, string Sha, string? LocalSha, RuleChangeKind Kind);

internal sealed record CorePackage(string Name, string Repo, string File, Func<string, string> Asset, string? ArchiveFile = null,
    OptionalCore? Recommended = null)
{
    public UpdateChoice Release(string version)
    {
        var prefix = $"https://github.com/{Repo}/releases";
        return new UpdateChoice(version, $"{prefix}/download/v{version}/{Asset(version)}", $"{prefix}/tag/v{version}");
    }
}
internal sealed record UpdateChoice(string Version, string Url, string ReleaseUrl)
{
    public UpdateFile? File { get; init; }
}
internal enum TransferStage { Connecting, Downloading, Extracting, Verifying, StoppingCore, Replacing, Reconnecting, LaunchingUpdater, Restarting }
internal sealed record TransferProgress(TransferStage Stage, double Percent = -1, ulong BytesPerSecond = 0,
    long Completed = 0, long? Total = null, string? Detail = null, bool CountsFiles = false);
internal sealed record DownloadEntry(DateTime Time, string Name, string Version, bool Success, string? Message = null);

internal sealed class DownloadTransfer(CorePackage? core, PacRulePreset? pacPreset = null) : IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly object _commitGate = new();
    private bool _installing;
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Finished => _finished.Task;

    public CorePackage? Core { get; } = core;
    public PacRulePreset? PacPreset { get; } = pacPreset;
    public bool IsApplication => Core == null && PacPreset == null;
    public volatile TransferProgress Progress = new(TransferStage.Connecting);
    public UpdateStreamTransfer Receiver { get; } = new(TimeSpan.FromSeconds(30));
    public CancellationToken Token => _cancellation.Token;
    public bool IsPaused => Receiver.IsPaused;
    public bool CanCancel => !_installing && !_cancellation.IsCancellationRequested;
    public bool CanPause => Progress.Stage == TransferStage.Downloading && Progress.Percent != 100 && CanCancel;

    public void Cancel()
    {
        lock (_commitGate)
        {
            if (CanCancel)
                _cancellation.Cancel();
        }
    }

    public Action? ValidateTarget { get; set; }

    public void BeginInstall()
    {
        lock (_commitGate)
        {
            Token.ThrowIfCancellationRequested();
            ValidateTarget?.Invoke();
            _installing = true;
        }
    }

    public void Dispose()
    {
        _cancellation.Dispose();
        _finished.TrySetResult();
    }
}

internal static partial class Downloads
{
    public static readonly CorePackage Pcap2Socks =
        new("pcap2socks", "zhxie/pcap2socks", "pcap2socks.exe", v => $"pcap2socks-v{v}-windows-amd64.zip");

    public static readonly CorePackage[] Cores =
    [
        new("sing-box", "SagerNet/sing-box", @"sing_box\sing-box.exe", v => $"sing-box-{v}-windows-amd64.zip", Recommended: OptionalCore.Singbox),
        new("Xray-core", "XTLS/Xray-core", "xray.exe", _ => "Xray-windows-64.zip", Recommended: OptionalCore.Xray),
        new("Mihomo", "MetaCubeX/mihomo", "mihomo.exe", v => $"mihomo-windows-amd64-v1-v{v}.zip", "mihomo-windows-amd64-v1.exe"),
        new("tun2socks", "xjasonlyu/tun2socks", "tun2socks-windows-amd64.exe", _ => "tun2socks-windows-amd64.zip"),
        new("WinTUN", "", "wintun.dll", v => $"wintun-{v}.zip", "wintun/bin/amd64/wintun.dll"),
        Pcap2Socks
    ];

    public static event Action? Changed;
    public static event Action? ProgressChanged;
    public static event Action<DownloadWork>? WorkChanged;
    public static event Action<string>? RuleApplied;

    public static void TogglePause(DownloadTransfer transfer)
    {
        if (ActiveTransfer != transfer || !transfer.CanPause)
            return;
        transfer.Receiver.TogglePause();
        ProgressChanged?.Invoke();
    }

    public static void Cancel(DownloadTransfer transfer)
    {
        if (ActiveTransfer != transfer || !transfer.CanCancel)
            return;
        transfer.Cancel();
        ProgressChanged?.Invoke();
    }

    public static DownloadTransfer? ActiveTransfer { get; private set; }
    public static Dictionary<CorePackage, List<UpdateChoice>> Versions { get; } = [];
    public static Dictionary<CorePackage, string> Installed { get; } = [];
    public static IReadOnlyList<DependencyIssue> PcapDependencyIssues { get; private set; } = [];
    public static ConcurrentDictionary<string, string> Errors { get; } = [];
    public static List<RuleChange> Rules { get; private set; } = [];
    public static int RemoteRuleCount { get; private set; }
    public static string RemoteTree { get; private set; } = "";
    public static DateTime? LastChecked { get; private set; }
    public static DateTimeOffset? LastRulesSynchronized =>
        RulesManifest is { } manifest && manifest.Source == SourceKey ? manifest.SynchronizedAt : null;
    public static string? RemotePacVersion => _rules?.ExpiresAt > DateTimeOffset.UtcNow ? _rules.PacTag : null;
    public static string RemotePacReleaseUrl => string.IsNullOrWhiteSpace(RemotePacVersion)
        ? PacRuleService.ReleasesUrl
        : $"{PacRuleService.ReleasesUrl}/tag/{RemotePacVersion}";
    public static DateTimeOffset? LastPacSynchronized => PacState?.SynchronizedAt;
    public static AppVersion? SelectedApp => _application?.ExpiresAt > DateTimeOffset.UtcNow
        ? _application.Select(Global.Settings.CheckBetaUpdate) : null;
    public static string? FallbackReleaseUrl { get; private set; }
    public static bool IsAppUpdateAvailable => SelectedApp is { } app && IsNewer(app.Tag, UpdateChecker.Version);

    private static (DownloadChannel Channel, DateTimeOffset? BlockedUntil) ApiRoute(DownloadChannel channel, string mirror)
    {
        lock (CacheLock)
            return _cache.ApiRoute(channel, mirror, DateTimeOffset.UtcNow);
    }

    private static DateTimeOffset? RateLimitResetUtc =>
        ApiRoute(Global.Settings.DownloadChannel, Global.Settings.GitHubMirror).BlockedUntil;
    public static bool IsApiRateLimited => RateLimitResetUtc is { } reset && reset > DateTimeOffset.UtcNow;
    public static IReadOnlyList<DownloadEntry> History => LoadHistory() ?? [];
    public static bool Checking { get; private set; }
    public static bool Applying { get; private set; }
    public static bool IsProxyChannelBlocked =>
        _proxyChannelBlocked && Global.Settings.DownloadChannel == DownloadChannel.Proxy && MainController.Socks5Server == null;
    public static void ClearProxyChannelBlocked() => _proxyChannelBlocked = false;
    public static int PendingPacCount => PacRuleService.RemotePresets.Count(IsPacUpdateAvailable);
    public static int PendingCount =>
        Rules.Count + Cores.Count(core => AvailableCore(core) != null) + (IsAppUpdateAvailable ? 1 : 0) + PendingPacCount;
    private static bool _proxyChannelBlocked;
    private static readonly object CacheLock = new();
    private static readonly UpdateCacheStore CacheStore = new(Path.Combine(Configuration.DataDirectoryFullName, "update-cache.json"));
    private static UpdateCacheState _cache = new();
    private static bool _cacheLoaded;
    private sealed record ApiFetchResult(string? Body, string? RateLimitError);
    private static string HistoryPath => Path.Combine(Configuration.DataDirectoryFullName, "downloads.json");
    private static string BaseRulesPath => Path.Combine(ModeService.Instance.ModeDirectoryFullName, ModeService.ManifestFileName);
    private static string PacManifestPath => Path.Combine(PacRuleService.GetUserRuleDirectory(), ModeService.ManifestFileName);
    private static string SourceKey => ModeRuleSource.IsCurrent(Global.Settings)
        ? ModeRuleSource.Key
        : $"{Global.Settings.ModeRepository}/{Global.Settings.ModeBranch}/{Global.Settings.ModeRepositoryPath}";
    private static List<DownloadEntry>? _history;
    internal static ModeRuleManifest? RulesManifest
    {
        get => field ??= ReadJson(BaseRulesPath, DownloadJson.Default.ModeRuleManifest);
        private set;
    }
    private static PacManifest? PacState => field ??= ReadJson(PacManifestPath, DownloadJson.Default.PacManifest);

    private static IOException CacheUnavailable() => new(i18N.Translate("Cannot read or save the update cache."));

    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, WriteIndented = true)]
    [JsonSerializable(typeof(List<DownloadEntry>))]
    [JsonSerializable(typeof(ModeRuleManifest))]
    [JsonSerializable(typeof(PacManifest))]
    [JsonSerializable(typeof(Release))]
    private partial class DownloadJson : JsonSerializerContext;

    private sealed record PacManifest
    {
        public DateTimeOffset? SynchronizedAt { get; set; }
        public Dictionary<string, string> Versions
        {
            get;
            set => field = PacRuleService.RestoreVersions(value);
        } = new(StringComparer.OrdinalIgnoreCase);
    }

    public static string? FormatRateLimitError()
    {
        if (RateLimitResetUtc is not { } reset || reset <= DateTimeOffset.UtcNow)
            return null;

        return Helpers.Ui.TF("GitHub API rate limit reached; resets at {0:HH:mm}.",
            "已触发 GitHub API 速率限制，预计 {0:HH:mm} 恢复。", reset.ToLocalTime());
    }

    private static void EnsureCacheLoaded()
    {
        lock (CacheLock)
        {
            if (_cacheLoaded)
                return;

            _cache = CacheStore.Load();
            _cacheLoaded = true;

            if (_cache.LastCheckedUtc is { } lastChecked)
                LastChecked = lastChecked.LocalDateTime;

            foreach (var type in FeedTypes)
            {
                try
                {
                    if (Feed.Restore(type) is { } manifest)
                        ApplyFeed(manifest, cached: true, restoring: true);
                }
                catch (Exception e) { Log.Warning(e, "Cannot restore {Type} manifest", type); }
            }

            if (!ModeRuleSource.IsCurrent(Global.Settings) &&
                string.Equals(_cache.RulesSourceKey, SourceKey, StringComparison.OrdinalIgnoreCase) &&
                CachedRulesResponse() is { } cachedTree &&
                !string.IsNullOrWhiteSpace(cachedTree.Body))
            {
                try { ApplyRulesTreeJson(cachedTree.Body); }
                catch (Exception ex) { Log.Debug(ex, "Restore cached rules tree failed"); }
            }
        }
    }

    private static CachedApiResponse? CachedRulesResponse()
    {
        var url = RulesTreeApiUrl();
        var mirror = Global.Settings.GitHubMirror.TrimEnd('/');
        return Global.Settings.DownloadChannel switch
        {
            DownloadChannel.GitHubMirror => _cache.ResponseFor(url, mirror),
            DownloadChannel.Proxy => _cache.ResponseFor(url, "proxy"),
            DownloadChannel.Auto => new[] { _cache.ResponseFor(url, ""), _cache.ResponseFor(url, mirror) }
                .OrderByDescending(response => response?.FetchedAtUtc).First(),
            _ => _cache.ResponseFor(url, "")
        };
    }

    private static void SaveCache()
    {
        lock (CacheLock)
            CacheStore.Save(_cache);
    }

    public static void CleanInterruptedCoreOperations()
    {
        var root = Bootstrap.BinDirectory;
        var names = Cores.Select(c => Path.GetFileName(c.File)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        names.Add("libcronet.dll");
        OptionalCore.CleanStaging(root, names);
        OptionalCore.CleanStaging(Path.Combine(root, "sing_box"),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "sing-box.exe", "libcronet.dll" });
        foreach (var core in Cores.Where(c => c.Recommended != null))
            OptionalCore.FinishRemoval(FilesForPath(core, Path.Combine(Bootstrap.BinDirectory, core.File)));
    }

    public static Task CheckIfDueAsync(CorePackage[]? startupProbes = null) =>
        CheckAsync(automatic: true, startupProbes);

    public static Task CheckAsync() => CheckAsync(automatic: false, null);

    private static async Task CheckAsync(bool automatic, CorePackage[]? startupProbes)
    {
        if (App.IsExiting || Checking || Applying)
            return;

        EnsureCacheLoaded();
        if (automatic)
        {
            if (Global.Settings.DownloadChannel == DownloadChannel.Proxy && MainController.Socks5Server == null)
                return;

            lock (CacheLock)
            {
                if (!_cache.TryBeginAutoCheck(Global.Settings.AutoCheckUpdateIntervalHours, DateTimeOffset.UtcNow))
                    return;
            }
        }

        Checking = true;
        _proxyChannelBlocked = false;
        Errors.Clear();
        FreshApp = FreshCores = false;
        var work = new DownloadWork { Retry = CheckAsync };
        var anyDataSucceeded = false;
        try
        {
            WorkChanged?.Invoke(work);
            RefreshPcapDependencyIssues();
            Changed?.Invoke();
            if (Global.Settings.DownloadChannel == DownloadChannel.Proxy && MainController.Socks5Server == null)
            {
                var versions = await Task.WhenAll(Cores.Select(ReadVersionAsync));
                for (var i = 0; i < Cores.Length; i++)
                    Installed[Cores[i]] = versions[i];
                _proxyChannelBlocked = true;
                return;
            }

            var probes = Cores.Where(core => core.Recommended == null || File.Exists(CorePath(core))).ToArray();
            var versionsTask = Task.WhenAll(probes.Select(core =>
                startupProbes?.Contains(core) == true && Installed.TryGetValue(core, out var installed) && installed.Length > 0
                    ? Task.FromResult(installed) : ReadVersionAsync(core)));
            var checks = FeedTypes.Select(CheckFeedAsync).ToList();
            if (!ModeRuleSource.IsCurrent(Global.Settings))
                checks.Add(CheckRulesAsync());
            var results = await Task.WhenAll(checks);
            var installedVersions = await versionsTask;
            for (var i = 0; i < probes.Length; i++)
                Installed[probes[i]] = installedVersions[i];
            anyDataSucceeded = results.Any(ok => ok);
            var nowUtc = DateTimeOffset.UtcNow;
            if (anyDataSucceeded)
            {
                LastChecked = DateTime.Now;
                lock (CacheLock)
                {
                    _cache.LastCheckedUtc = nowUtc;
                    _cache.LastAutoCheckUtc = nowUtc;
                    _cache.RemotePacVersion = RemotePacVersion;
                }
            }
        }
        catch (Exception e)
        {
            work.Error = e.Message;
            throw;
        }
        finally
        {
            Checking = false;
            if (IsProxyChannelBlocked)
                work.Error = Helpers.Ui.T("Proxy scene not connected", "未连接代理场景");
            else if (!Errors.IsEmpty)
                work.Error = string.Join("\n", Errors.OrderBy(p => p.Key).Select(p => $"{p.Key}: {p.Value}"));
            work.Finished = true;
            WorkChanged?.Invoke(work);
            Changed?.Invoke();
            if (automatic || anyDataSucceeded)
                SaveCache();
        }
    }

    public static bool IsNewer(string available, string installed)
    {
        if (available.Length == 0)
            return false;
        if (installed.Length == 0)
            return true;
        return VersionUtil.CompareVersion(available.TrimStart('v', 'V'), installed.TrimStart('v', 'V')) > 0;
    }

    public static string? InstalledPacVersion(PacRulePreset preset) =>
        InstalledPacVersion(preset, PacRuleService.GetRuleStatus(preset, includeRuleCount: false));

    public static string? InstalledPacVersion(PacRulePreset preset, PacRuleStatus status)
    {
        if (PacRuleService.GetFileName(preset) is not { } file)
            return null;

        return status.IsUserUpdated ? PacState?.Versions.GetValueOrDefault(file) : null;
    }

    public static bool IsPacUpdateAvailable(PacRulePreset preset)
    {
        var status = PacRuleService.GetRuleStatus(preset, includeRuleCount: false);
        return PacRuleService.IsUpdateAvailable(status, InstalledPacVersion(preset, status), RemotePacVersion);
    }

    public static UpdateChoice? LatestStable(CorePackage core) =>
        UsableCoreHistory(core)?.FirstOrDefault();

    private static List<UpdateChoice>? UsableCoreHistory(CorePackage core)
    {
        var now = DateTimeOffset.UtcNow;
        return _cores?.ExpiresAt > now && _cores.Cores?.GetValueOrDefault(core.Name)?.CanInstall(now) == true
            ? Versions.GetValueOrDefault(core) : null;
    }

    public static UpdateChoice? AvailableCore(CorePackage core)
    {
        if (core == Pcap2Socks && PcapDependencyIssues.Count > 0)
            return null;

        var latest = LatestStable(core);
        var installed = Installed.GetValueOrDefault(core) ?? "";
        if (core.Recommended != null && (installed.Length == 0 || !CompleteCore(CoreFiles(core))))
            return null;
        return latest != null && (!CoreVersion.IsStable(installed) || IsNewer(latest.Version, installed)) ? latest : null;
    }

    public static async Task<CorePackage[]> PopulateInstalledAsync()
    {
        EnsureCacheLoaded();
        if (Checking || Applying)
            return [];

        Checking = true;
        try
        {
            RefreshPcapDependencyIssues();
            Changed?.Invoke();
            var pending = Cores;
            var values = await Task.WhenAll(pending.Select(core =>
                core == Pcap2Socks ? ReadVersionAsync(core) : CoreVersion.InstalledAsync(CorePath(core))));
            for (var i = 0; i < pending.Length; i++)
                Installed[pending[i]] = values[i];
            return pending;
        }
        finally
        {
            Checking = false;
            Changed?.Invoke();
        }
    }

    private static Task<string> ReadVersionAsync(CorePackage core) =>
        ReadVersionAsync(core, CorePath(core));

    internal static Task<string> ReadVersionAsync(CorePackage core, string path, CancellationToken cancellationToken = default) =>
        core == Pcap2Socks && RefreshPcapDependencyIssues().Count > 0
            ? Task.FromResult("")
            : CoreVersion.ReadAsync(path, cancellationToken);

    public static async Task<List<UpdateChoice>> LoadCoreHistoryAsync(CorePackage core)
    {
        EnsureCacheLoaded();
        if (_cores == null || _cores.ExpiresAt <= DateTimeOffset.UtcNow)
            await CheckAsync();
        return UsableCoreHistory(core) ?? [];
    }

    private static async Task<ApiFetchResult> FetchApiCachedAsync(string url, bool officialOnly = false)
    {
        var mirror = Global.Settings.GitHubMirror.TrimEnd('/');
        var channel = Global.Settings.DownloadChannel;
        if (officialOnly && channel == DownloadChannel.GitHubMirror)
            throw new HttpRequestException(i18N.Translate("Update source unavailable."));
        var route = ApiRoute(officialOnly && channel == DownloadChannel.Auto ? DownloadChannel.Direct : channel, mirror);
        var source = route.Channel switch
        {
            DownloadChannel.GitHubMirror => mirror,
            DownloadChannel.Proxy => "proxy",
            _ => ""
        };
        CachedApiResponse? cached;
        if (route.BlockedUntil != null)
        {
            lock (CacheLock)
                cached = _cache.ResponseFor(url, source);
            return new ApiFetchResult(officialOnly ? null : cached?.Body,
                Helpers.Ui.TF("GitHub API rate limit reached; resets at {0:HH:mm}.",
                    "已触发 GitHub API 速率限制，预计 {0:HH:mm} 恢复。", route.BlockedUntil.Value.ToLocalTime()));
        }

        using var client = CreateClient(isGitHubApi: true);
        cached = null;
        using var response = await GitHubDownload.FetchAsync(url, route.Channel, mirror, async target =>
        {
            source = target != url ? mirror : route.Channel == DownloadChannel.Proxy ? "proxy" : "";
            lock (CacheLock)
                cached = _cache.ResponseFor(url, source);
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            if (cached?.Source == source && (cached.OfficialGitHub || target != url) && !string.IsNullOrWhiteSpace(cached.ETag))
                request.Headers.TryAddWithoutValidation("If-None-Match", cached.ETag);

            var result = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead);
            RememberRateLimit(source, result);
            return result;
        });
        var nowUtc = DateTimeOffset.UtcNow;

        if (officialOnly && (response.RequestMessage?.RequestUri?.AbsoluteUri != url ||
            response.StatusCode == HttpStatusCode.NotModified && cached?.OfficialGitHub != true))
            throw new InvalidDataException("Unexpected GitHub API response source.");

        if (response.StatusCode == HttpStatusCode.NotModified && cached?.Source == source)
        {
            lock (CacheLock)
                cached.FetchedAtUtc = nowUtc;
            SaveCache();
            return new ApiFetchResult(cached.Body, null);
        }

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            var err = FormatRateLimitError() ?? $"GitHub API rate limit reached (HTTP {(int)response.StatusCode}).";
            return new ApiFetchResult(officialOnly ? null : cached?.Body, err);
        }

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        var trimmedBody = body.AsSpan().TrimStart();
        if (trimmedBody.IsEmpty || (trimmedBody[0] != '{' && trimmedBody[0] != '['))
            throw new InvalidDataException("GitHub API returned an unexpected non-JSON response.");

        var etag = response.Headers.ETag?.ToString();
        if (string.IsNullOrWhiteSpace(etag) && response.Headers.TryGetValues("ETag", out var etags))
            etag = etags.FirstOrDefault();

        lock (CacheLock)
        {
            _cache.StoreResponse(url, new CachedApiResponse
            {
                Source = source,
                OfficialGitHub = source is "" or "proxy" &&
                    response.RequestMessage?.RequestUri is { Scheme: "https", Host: "api.github.com" } final &&
                    final.AbsoluteUri == url,
                ETag = etag,
                Body = body,
                FetchedAtUtc = nowUtc
            });
        }
        SaveCache();
        return new ApiFetchResult(body, null);
    }

    private static void RememberRateLimit(string source, HttpResponseMessage response)
    {
        if (!GitHubRateLimitPolicy.TryParseRateLimitReset(response.StatusCode, response.Headers,
                DateTimeOffset.UtcNow, out var reset))
            return;

        lock (CacheLock)
            _cache.RecordLimit(source, reset);
        SaveCache();
    }

    private static HttpClient CreateClient(bool isGitHubApi = false, bool custom = false)
    {
        string? proxy = null;
        if (Global.Settings.DownloadChannel == DownloadChannel.Proxy)
        {
            var server = MainController.Socks5Server;
            if (server == null)
                throw new InvalidOperationException(Helpers.Ui.T("Connect a scene to use the current proxy.", "请先连接场景，以通过当前代理检查更新或下载。"));
            proxy = WebUtil.BuildSocks5ProxyUri(server);
        }
        // Mirror-only requests must not follow a redirect back to an upstream host.
        var client = WebUtil.CreateHttpClient(proxyServer: proxy,
            allowAutoRedirect: custom || Global.Settings.DownloadChannel != DownloadChannel.GitHubMirror);
        if (isGitHubApi)
        {
            client.DefaultRequestHeaders.Accept.Clear();
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        }
        return client;
    }

    private static Task<T> FetchAsync<T>(string url, Func<string, Task<T>> fetch, CancellationToken token = default) =>
        GitHubDownload.FetchAsync(url, Global.Settings.DownloadChannel, Global.Settings.GitHubMirror, fetch, token);

    private static Task DownloadFileAsync(string url, Stream target, DownloadTransfer transfer, long? expectedSize, bool custom = false)
    {
        async Task<bool> DownloadAsync(string address)
        {
            ReportProgress(transfer, new TransferProgress(TransferStage.Connecting));
            using var client = CreateClient(custom: custom);
            client.Timeout = TimeSpan.FromMilliseconds(Math.Max(Global.Settings.RequestTimeout, 30000));
            using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, transfer.Token);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException($"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})", null, response.StatusCode);

            await using var source = await response.Content.ReadAsStreamAsync(transfer.Token);
            target.Position = 0;
            target.SetLength(0);
            await transfer.Receiver.CopyAsync(source, target, response.Content.Headers.ContentLength,
                value => ReportProgress(transfer, new TransferProgress(TransferStage.Downloading, value.Percent,
                    value.BytesPerSecond, value.BytesReceived, value.TotalBytes)), transfer.Token, expectedSize);
            return true;
        }

        return custom ? DownloadAsync(url) : FetchAsync(url, DownloadAsync, transfer.Token);
    }

    private static string RuleUrl(string path) => ModeRuleSource.IsCurrent(Global.Settings)
        ? $"https://raw.githubusercontent.com/{ModeRuleSource.Repository}/{RequireRules().Commit}/{ModeRuleSource.Directory}/" +
            string.Join('/', path.Replace('\\', '/').Split('/').Select(Uri.EscapeDataString))
        : "https://raw.githubusercontent.com/" +
        string.Join('/', Global.Settings.ModeRepository.Split('/').Concat([Global.Settings.ModeBranch])
            .Concat(Global.Settings.ModeRepositoryPath.Split('/')).Concat(path.Replace('\\', '/').Split('/')).Select(Uri.EscapeDataString));

    private static string RulesTreeApiUrl()
    {
        var branch = Uri.EscapeDataString(Global.Settings.ModeBranch);
        return $"https://api.github.com/repos/{Global.Settings.ModeRepository}/git/trees/{branch}?recursive=1";
    }

    private static async Task<bool> CheckRulesAsync()
    {
        try
        {
            var source = SourceKey;
            if (ModeRuleSource.IsCurrent(Global.Settings))
                return false;
            var apiResult = await FetchApiCachedAsync(RulesTreeApiUrl());
            if (source != SourceKey)
                return false;
            if (apiResult.Body != null)
            {
                var candidates = ApplyRulesTreeJson(apiResult.Body);
                if (candidates.Count > 0)
                    await CheckMixedEndingsAsync(candidates, source);
                if (source != SourceKey)
                    return false;
                lock (CacheLock)
                {
                    _cache.RulesSourceKey = SourceKey;
                    _cache.RulesTreeSha = RemoteTree;
                    _cache.RemoteRuleCount = RemoteRuleCount;
                }
            }
            if (apiResult.RateLimitError != null)
                Errors["Rules"] = apiResult.RateLimitError;
            return apiResult.Body != null;
        }
        catch (Exception e)
        {
            Errors["Rules"] = e.Message;
            return false;
        }
    }

    private static async Task CheckMixedEndingsAsync(List<RuleChange> candidates, string source)
    {
        using var client = CreateClient();
        var manifest = RulesManifest ?? throw CacheUnavailable();
        var changed = false;
        foreach (var rule in candidates)
        {
            byte[] content;
            try { content = await FetchAsync(RuleUrl(rule.Path), client.GetByteArrayAsync); }
            catch (Exception ex)
            {
                // Keep the pending change if we cannot prove equivalence.
                Log.Debug(ex, "Could not compare line endings for {Rule}", rule.Path);
                break;
            }
            if (source != SourceKey)
                return;
            var remote = new ModeRuleBlobs(content);
            if (remote.Raw != rule.Sha || !LocalBlobs(rule.Path).Matches(remote.Normalized))
                continue;
            manifest.RecordBaseline(rule.Path, remote);
            Rules.Remove(rule);
            changed = true;
        }
        if (changed)
            WriteJson(BaseRulesPath, manifest, DownloadJson.Default.ModeRuleManifest);
    }

    private static List<RuleChange> ApplyRulesTreeJson(string json)
    {
        using var response = JsonDocument.Parse(json);
        if (response.RootElement.GetProperty("truncated").GetBoolean())
            throw new InvalidDataException("The GitHub tree response is incomplete.");
        var prefix = Global.Settings.ModeRepositoryPath.Trim('/') + "/";
        var tree = response.RootElement.GetProperty("tree");
        var files = tree.EnumerateArray()
            .Where(item => item.GetProperty("type").GetString() == "blob")
            .Select(item => (Path: item.GetProperty("path").GetString()!, Sha: item.GetProperty("sha").GetString()!,
                Size: item.TryGetProperty("size", out var size) ? size.GetInt64() : -1))
            .Where(item => item.Path.StartsWith(prefix, StringComparison.Ordinal))
            .Select(item => (Path: item.Path[prefix.Length..].Replace('/', Path.DirectorySeparatorChar), item.Sha, item.Size))
            .Where(item => Path.GetExtension(item.Path).ToLowerInvariant() is ".txt" or ".json" && !Path.IsPathRooted(item.Path)
                && item.Path.Split(Path.DirectorySeparatorChar).All(part => part is not ("." or "..") && part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0))
            .ToArray();
        return ApplyRuleFiles(response.RootElement.GetProperty("sha").GetString() ?? "", files);
    }

    private static List<RuleChange> ApplyRuleFiles(string tree, (string Path, string Sha, long Size)[] files)
    {
        if (files.Length == 0)
            throw new InvalidDataException("No mode files were found in the configured source.");
        var manifest = RulesManifest ?? throw CacheUnavailable();
        if (manifest.Source != SourceKey)
            RulesManifest = manifest = new ModeRuleManifest { Source = SourceKey };
        RemoteTree = tree;
        RemoteRuleCount = files.Length;
        var next = new List<RuleChange>();
        var candidates = new List<RuleChange>();
        foreach (var (path, sha, size) in files)
        {
            var localBlobs = LocalBlobs(path);
            if (manifest.Matches(localBlobs, sha))
            {
                if (localBlobs.Raw == sha)
                    manifest.RecordBaseline(path, localBlobs);
                else
                    manifest.Blobs[path] = sha;
                continue;
            }

            manifest.Blobs.TryGetValue(path, out var baseline);
            var local = baseline != null && manifest.Matches(localBlobs, baseline) ? baseline : localBlobs.Raw;
            var kind = Classify(local, sha, baseline);
            if (kind.HasValue)
            {
                var change = new RuleChange(path, sha, localBlobs.Raw, kind.Value);
                next.Add(change);
                // Official mode-v2 JSON is committed with eol=lf (.gitattributes).
                if ((!ModeRuleSource.IsCurrent(Global.Settings) || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) &&
                    localBlobs.CouldMatchMixedEndings(size))
                    candidates.Add(change);
            }
        }
        Rules = next;
        WriteJson(BaseRulesPath, manifest, DownloadJson.Default.ModeRuleManifest);
        return candidates;
    }

    internal static RuleChangeKind? Classify(string? local, string remote, string? baseline)
    {
        if (local == null) return RuleChangeKind.Added;
        if (local == remote || remote == baseline) return null;
        return local == baseline ? RuleChangeKind.Updated : RuleChangeKind.Conflict;
    }

    public static ModeOrigin Origin(string path) => Origin(path, RulesManifest);

    internal static ModeOrigin Origin(string path, ModeRuleManifest? manifest)
    {
        if (Rules.FirstOrDefault(change => change.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) is { } rule)
            return rule.Kind == RuleChangeKind.Conflict ? ModeOrigin.Modified : ModeOrigin.Update;
        // With no readable baseline the hot-rule editor must default to saving a copy.
        if (manifest == null)
            return ModeOrigin.Modified;
        if (manifest.Source == SourceKey && manifest.Blobs.TryGetValue(path, out var baseline))
        {
            var localBlobs = LocalBlobs(path);
            return manifest.Matches(localBlobs, baseline) ? ModeOrigin.Bundled : ModeOrigin.Modified;
        }
        return ModeOrigin.Custom;
    }

    private static string? LocalBlob(string path)
    {
        var fullPath = ModeService.Instance.GetFullPath(path);
        return File.Exists(fullPath) ? ModeRuleSource.GitBlobId(File.ReadAllBytes(fullPath)) : null;
    }

    private static ModeRuleBlobs LocalBlobs(string path) =>
        ModeRuleSource.ReadBlobs(ModeService.Instance.GetFullPath(path));

    public static void SourceChanged()
    {
        EnsureCacheLoaded();
        Rules = [];
        RemoteRuleCount = 0;
        RemoteTree = "";
        lock (CacheLock)
        {
            _cache.RulesSourceKey = null;
            _cache.RulesTreeSha = null;
            _cache.RemoteRuleCount = 0;
        }
        SaveCache();
        Changed?.Invoke();
    }

    public static async Task<(string[] Added, string[] Removed)> DiffAsync(RuleChange change)
    {
        using var client = CreateClient();
        var bytes = await ReadRuleAsync(client, change);
        using var reader = new StreamReader(new MemoryStream(bytes));
        var remote = (await reader.ReadToEndAsync()).GetLines().ToHashSet(StringComparer.Ordinal);
        var path = ModeService.Instance.GetFullPath(change.Path);
        var local = File.Exists(path) ? (await File.ReadAllLinesAsync(path)).Where(l => !string.IsNullOrWhiteSpace(l)).ToHashSet(StringComparer.Ordinal) : [];
        return (remote.Except(local).ToArray(), local.Except(remote).ToArray());
    }

    public static async Task SyncAsync(IReadOnlyList<(RuleChange Rule, ConflictAction Action)> selection)
    {
        if (Applying || Checking || App.IsExiting)
            return;
        var targets = selection.Where(item => item.Action != ConflictAction.Keep).ToArray();
        if (targets.Length == 0)
            return;
        var source = SourceKey;
        var work = new DownloadWork { RuleTotal = targets.Length };
        Applying = true;
        var written = 0;
        try
        {
            WorkChanged?.Invoke(work);
            Changed?.Invoke();
            using var client = CreateClient();
            var manifest = RulesManifest ?? throw CacheUnavailable();
            var ready = new List<(RuleChange Rule, ConflictAction Action, byte[] Content, ModeRuleBlobs Blobs)>();
            foreach (var (rule, action) in targets)
            {
                work.RuleName = rule.Path;
                var bytes = await ReadRuleAsync(client, rule);
                var blobs = new ModeRuleBlobs(bytes);
                if (blobs.Raw != rule.Sha)
                    throw new InvalidDataException($"The remote rule changed. Check for updates again: {rule.Path}");
                ready.Add((rule, action, bytes, blobs));
                work.RuleCompleted = ready.Count;
            }

            work.Writing = true;
            work.RuleCompleted = 0;
            work.RuleName = null;
            WorkChanged?.Invoke(work);
            // Let the UI display the write stage before validating and committing the files.
            await Task.Yield();
            App.ExitToken.ThrowIfCancellationRequested();
            if (source != SourceKey)
                throw new InvalidOperationException(Helpers.Ui.T("Check for updates to load online rules.", "检查更新以读取在线规则。"));
            foreach (var (rule, action, _, _) in ready)
                if (action == ConflictAction.Replace && LocalBlob(rule.Path) != rule.LocalSha)
                    throw new InvalidDataException($"The local rule changed. Check for updates again: {rule.Path}");

            try
            {
                var nextFrame = Environment.TickCount64 + 100;
                var resumed = false;
                foreach (var (rule, action, content, blobs) in ready)
                {
                    if (Environment.TickCount64 >= nextFrame)
                    {
                        WorkChanged?.Invoke(work);
                        await Task.Yield();
                        App.ExitToken.ThrowIfCancellationRequested();
                        nextFrame = Environment.TickCount64 + 100;
                        resumed = true;
                    }
                    // An edit can run on the dispatcher while we yield a long write batch.
                    if (resumed && action == ConflictAction.Replace && LocalBlob(rule.Path) != rule.LocalSha)
                        throw new InvalidDataException($"The local rule changed. Check for updates again: {rule.Path}");
                    if (source != SourceKey)
                        throw new InvalidOperationException(i18N.Translate("Check for updates to load online rules."));
                    if (ModeRuleSource.IsCurrent(Global.Settings))
                        RequireRules();
                    work.RuleName = rule.Path;
                    var path = ModeService.Instance.GetFullPath(rule.Path);
                    if (action == ConflictAction.Copy)
                    {
                        var filename = Path.GetFileNameWithoutExtension(path);
                        var extension = Path.GetExtension(path);
                        var directory = Path.GetDirectoryName(path)!;
                        path = Path.Combine(directory, filename + " (remote)" + extension);
                        for (var n = 2; File.Exists(path); n++)
                            path = Path.Combine(directory, $"{filename} (remote {n}){extension}");
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    WriteBytes(path, content);
                    work.RuleCompleted = ++written;
                    if (action == ConflictAction.Replace)
                    {
                        manifest.RecordBaseline(rule.Path, blobs);
                        Rules.Remove(rule);
                    }
                    RuleApplied?.Invoke(rule.Path);
                }
            }
            finally
            {
                if (written > 0)
                {
                    manifest.SynchronizedAt = DateTimeOffset.UtcNow;
                    try { WriteJson(BaseRulesPath, manifest, DownloadJson.Default.ModeRuleManifest); }
                    finally { ModeService.Instance.Load(completeSceneDefaults: true); }
                }
            }
            Record("Mode rules", $"{written}", true);
        }
        catch (Exception e)
        {
            work.Error = e.Message;
            // Never repeat completed copies, or apply old conflict choices to a new source.
            var pending = targets.Skip(written).ToArray();
            if (pending.Length > 0)
                work.Retry = () => SourceKey == source && pending.All(p => Rules.Contains(p.Rule))
                    ? SyncAsync(pending)
                    : Task.FromException(new InvalidOperationException(Helpers.Ui.T(
                        "Check for updates to load online rules.", "检查更新以读取在线规则。")));
            Record("Mode rules", $"{written}", false, e.Message);
            throw;
        }
        finally
        {
            Applying = false;
            work.Finished = true;
            WorkChanged?.Invoke(work);
            Changed?.Invoke();
        }
    }

    public static bool InUse(CorePackage core) => Session.Current.IsRunning && (core.Name switch
    {
        // Custom cores may use the same controller, but run a different executable.
        "Xray-core" or "sing-box" => MainController.ServerController is Guard guard &&
            string.Equals(guard.ExecutablePath, CorePath(core), StringComparison.OrdinalIgnoreCase),
        "WinTUN" => MainController.ModeControllers.Any(c => c is TUNController) || MainController.ModeController is TUNController,
        _ => core.Name.Equals(MainController.ServerController?.Name, StringComparison.OrdinalIgnoreCase) ||
             MainController.ModeControllers.Any(c => core.Name.Equals(c.Name, StringComparison.OrdinalIgnoreCase)) ||
             core.Name.Equals(MainController.ModeController?.Name, StringComparison.OrdinalIgnoreCase)
    });

    public static string CorePath(CorePackage core) => ResolveCorePath(core, Bootstrap.BinDirectory);

    private static string ResolveCorePath(CorePackage core, string bin)
    {
        // The launcher also prefers the legacy flat layout when both exist.
        if (core.Recommended == OptionalCore.Singbox && File.Exists(Path.Combine(bin, "sing-box.exe")))
            return Path.Combine(bin, "sing-box.exe");
        return Path.Combine(bin, core.File);
    }

    internal static string[] CoreFiles(CorePackage core, string? binDirectory = null)
    {
        return FilesForPath(core, ResolveCorePath(core, binDirectory ?? Bootstrap.BinDirectory));
    }

    private static string[] FilesForPath(CorePackage core, string path) =>
        core.Name == "sing-box" ? [path, Path.Combine(Path.GetDirectoryName(path)!, "libcronet.dll")] : [path];

    internal static bool CompleteCore(string[] paths) =>
        File.Exists(paths[0]) && (paths.Length == 1 || !OptionalCore.InstallPending(paths[0]) && EnvironmentChecker.HasLibcronet(paths[1]));

    private static IReadOnlyList<DependencyIssue> RefreshPcapDependencyIssues() =>
        PcapDependencyIssues = EnvironmentChecker.GetPcapDependencyIssues();

    private static void EnsureCoreDependencies(CorePackage core)
    {
        if (core == Pcap2Socks && RefreshPcapDependencyIssues().Count > 0)
            throw new DependencyException(core.Name, PcapDependencyIssues);
    }

    public static Task<bool> InstallAsync(CorePackage core, UpdateChoice version, Func<Task<bool>>? beforeDisconnect = null) =>
        RunTransferAsync(core, transfer => InstallCoreAsync(core, version, transfer, beforeDisconnect: beforeDisconnect),
            retry: () => InstallAsync(core, version));

    public static Task<bool> InstallLocalAsync(CorePackage core, string archive) =>
        RunTransferAsync(core, transfer => InstallCoreAsync(core, null, transfer, archive),
            retry: () => InstallLocalAsync(core, archive), archive: archive);

    public static async Task UninstallAsync(CorePackage core)
    {
        if (core.Recommended == null || InUse(core) || Checking || Applying || Session.Current.IsBusy)
            throw new InvalidOperationException(Helpers.Ui.T("The core is in use.", "核心正在使用中。"));

        var paths = CoreFiles(core);
        // Never remove user files or a legacy installation in the root of bin.
        if (paths[0] != Path.Combine(Bootstrap.BinDirectory, core.File))
            throw new InvalidOperationException(Helpers.Ui.T("Manage this legacy installation manually.", "请手动管理旧版根目录中的核心。"));
        Applying = true;
        var complete = false;
        try
        {
            Changed?.Invoke();
            await Session.Current.RunCoreReplacementAsync(async () =>
            {
                complete = await Task.Run(() => OptionalCore.RemoveFiles(paths));
                Installed.Remove(core);
                Firewall.InvalidateCoreList();
            });
        }
        finally
        {
            Applying = false;
            Changed?.Invoke();
        }
        if (!complete)
            await Helpers.Ui.ShowAsync(App.MainWindow?.Content?.XamlRoot, core.Name,
                Helpers.Ui.Text(Helpers.Ui.T("Uninstall incomplete. Netch will retry at startup.",
                    "卸载未完成，Netch 将在下次启动时重试。")));

    }

    public static Task<bool> UpdateApplicationAsync(AppVersion target) =>
        RunTransferAsync(null, transfer => UpdateApplicationAsync(transfer, target), retry: () => UpdateApplicationAsync(target));

    public static Task<bool> UpdatePacRuleAsync(PacRulePreset preset, string? customUrl = null, bool reloadActiveScene = true) =>
        RunTransferAsync(null, transfer => DownloadPacRuleAsync(preset, customUrl, transfer, reloadActiveScene), preset,
            () => UpdatePacRuleAsync(preset, customUrl));

    public static void ReloadActivePacSceneIfNeeded(IReadOnlyCollection<PacRulePreset> updatedPresets)
    {
        if (updatedPresets.Count == 0 || App.IsExiting)
            return;

        if (Session.Current.IsRunning && Session.Current.ActiveScene is { } activeScene &&
            MainController.Modes.OfType<WebProxyMode>().FirstOrDefault() is { Strategy: WebProxyStrategy.Pac } activeWeb &&
            updatedPresets.Contains(activeWeb.PacPreset))
        {
            if (App.MainWindow is { } window)
                window.DispatcherQueue.TryEnqueue(() => Session.Current.StartAsync(activeScene).Forget());
            else
                Session.Current.StartAsync(activeScene).Forget();
        }
    }

    internal static async Task FinishBeforeExitAsync()
    {
        // An app update calls ExitAsync itself once the installer owns the staging directory.
        if (ActiveTransfer is { } transfer && (!transfer.IsApplication || transfer.CanCancel))
        {
            transfer.Cancel();
            await transfer.Finished;
        }
    }

    private static async Task<bool> RunTransferAsync(CorePackage? core, Func<DownloadTransfer, Task> download,
        PacRulePreset? pacPreset = null, Func<Task>? retry = null, string? archive = null)
    {
        if (App.IsExiting || ActiveTransfer != null || Applying || Checking)
            return false;

        using var transfer = new DownloadTransfer(core, pacPreset);
        var work = new DownloadWork { Transfer = transfer, Retry = retry, Archive = archive };
        ActiveTransfer = transfer;
        Applying = true;
        try
        {
            WorkChanged?.Invoke(work);
            Changed?.Invoke();
            await download(transfer);
            return true;
        }
        catch (OperationCanceledException) when (transfer.Token.IsCancellationRequested)
        {
            work.Cancelled = true;
            return false;
        }
        catch (Exception e)
        {
            work.Error = e.Message;
            throw;
        }
        finally
        {
            ActiveTransfer = null;
            Applying = false;
            work.Finished = true;
            WorkChanged?.Invoke(work);
            Changed?.Invoke();
        }
    }

    internal static void ReportProgress(DownloadTransfer transfer, TransferProgress progress)
    {
        transfer.Progress = progress;
        ProgressChanged?.Invoke();
    }

    internal static string StageLabel(TransferStage stage) => stage switch
    {
        TransferStage.Connecting => i18N.Translate("Connecting…"),
        TransferStage.Downloading => i18N.Translate("Downloading…"),
        TransferStage.Extracting => i18N.Translate("Extracting…"),
        TransferStage.Verifying => i18N.Translate("Verifying update…"),
        TransferStage.StoppingCore => i18N.Translate("Stopping core…"),
        TransferStage.Replacing => i18N.Translate("Installing update…"),
        TransferStage.Reconnecting => i18N.Translate("Reconnecting scene…"),
        TransferStage.LaunchingUpdater => i18N.Translate("Launching installer…"),
        _ => i18N.Translate("Restarting Netch…")
    };

    internal static IProgress<ArchiveExtractProgress> ExtractionProgress(DownloadTransfer transfer) =>
        new ArchiveProgressReporter(transfer);

    private sealed class ArchiveProgressReporter(DownloadTransfer transfer) : IProgress<ArchiveExtractProgress>
    {
        public void Report(ArchiveExtractProgress value)
        {
            var countsFiles = value.TotalBytes == 0;
            ReportProgress(transfer, new TransferProgress(TransferStage.Extracting, value.Percent,
                Completed: countsFiles ? value.ProcessedEntries : value.ExtractedBytes,
                Total: countsFiles ? value.TotalEntries : value.TotalBytes, Detail: value.CurrentEntry, CountsFiles: countsFiles));
        }
    }

    private static string FailureMessage(DownloadTransfer transfer, Exception error) =>
        $"{StageLabel(transfer.Progress.Stage)}\n{error.Message}";

    private static async Task DownloadPacRuleAsync(PacRulePreset preset, string? customUrl, DownloadTransfer transfer, bool reloadActiveScene)
    {
        var file = PacRuleService.GetFileName(preset)
            ?? throw new InvalidOperationException("The selected PAC preset does not use a remote rule list.");

        try
        {
            var pac = PacState ?? throw CacheUnavailable();
            var custom = !string.IsNullOrWhiteSpace(customUrl);
            if (!custom && (_rules == null || _rules.ExpiresAt <= DateTimeOffset.UtcNow))
                await CheckFeedAsync("rules");
            var manifest = custom ? null : RequireRules();
            var usedTag = manifest?.PacTag;
            if (PacRuleService.IsRollback(InstalledPacVersion(preset), usedTag))
                throw MissingTarget();
            var url = custom ? customUrl!.Trim() : $"{PacRuleService.ReleasesUrl}/download/{usedTag}/{file}";
            var target = manifest?.Pac?.Single(f => f.Name == file);
            using var buffer = new MemoryStream();
            await DownloadFileAsync(url, buffer, transfer, target?.Size, custom);
            if (manifest != null)
            {
                (target ?? throw MissingTarget()).Verify(buffer.ToArray());
                transfer.ValidateTarget = () => CheckTarget(manifest, _rules);
            }
            buffer.Position = 0;
            using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var content = await reader.ReadToEndAsync(transfer.Token);
            ReportProgress(transfer, new TransferProgress(TransferStage.Verifying));
            var rules = await Task.Run(() => PacRuleService.SaveValidatedContentAsync(preset, content,
                cancellationToken: transfer.Token, beforeReplace: () =>
                {
                    transfer.BeginInstall();
                    ReportProgress(transfer, new TransferProgress(TransferStage.Replacing));
                }), transfer.Token);

            if (!string.IsNullOrWhiteSpace(usedTag))
                pac.Versions[file] = usedTag;
            else
                pac.Versions.Remove(file);
            pac.SynchronizedAt = DateTimeOffset.UtcNow;
            Directory.CreateDirectory(Path.GetDirectoryName(PacManifestPath)!);
            WriteJson(PacManifestPath, pac, DownloadJson.Default.PacManifest);

            var versionLabel = !string.IsNullOrWhiteSpace(customUrl) ? "custom" : usedTag ?? PacRuleService.Branch;
            Record($"PAC · {file}", versionLabel, true, $"{rules.RuleCount:N0} rules");

            if (reloadActiveScene)
                ReloadActivePacSceneIfNeeded([preset]);
        }
        catch (Exception e) when (e is not OperationCanceledException || !transfer.Token.IsCancellationRequested)
        {
            var failedVersion = !string.IsNullOrWhiteSpace(customUrl) ? "custom" : RemotePacVersion ?? PacRuleService.Branch;
            var message = FailureMessage(transfer, e);
            Record($"PAC · {file}", failedVersion, false, message);
            throw new InvalidOperationException(message, e);
        }
    }

    private static async Task InstallCoreAsync(CorePackage core, UpdateChoice? version, DownloadTransfer transfer, string? localPath = null,
        Func<Task<bool>>? beforeDisconnect = null)
    {
        EnsureCoreDependencies(core);
        try
        {
            using var archiveFile = localPath == null
                ? File.Create(Path.GetTempFileName(), 81920, FileOptions.DeleteOnClose)
                : File.OpenRead(localPath);
            if (version != null)
            {
                await DownloadVerifiedAsync(core, version.Version, version.Url, core.Asset(version.Version), archiveFile, transfer, version.File);
            }
            var paths = CoreFiles(core);
            var staging = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(paths[0])!, $".install-{Guid.NewGuid():N}"));
            var staged = paths.Select(path => Path.Combine(staging.FullName, Path.GetFileName(path))).ToArray();
            try
            {
                ReportProgress(transfer, new TransferProgress(TransferStage.Extracting));
                await Task.Run(() =>
                {
                    archiveFile.Position = 0;
                    using var zip = new ZipArchive(archiveFile, ZipArchiveMode.Read);
                    var fileName = core.ArchiveFile ?? Path.GetFileName(core.File);
                    var entry = zip.Entries.SingleOrDefault(e => core.ArchiveFile?.Contains('/') == true ? e.FullName == fileName : e.Name == fileName)
                        ?? throw new InvalidDataException($"The archive is missing {fileName}.");
                    var entries = new List<(ZipArchiveEntry, string)> { (entry, staged[0]) };
                    if (paths.Length > 1)
                    {
                        var dllName = entry.FullName[..(entry.FullName.LastIndexOf('/') + 1)] + Path.GetFileName(paths[1]);
                        var dll = zip.GetEntry(dllName) ?? throw new InvalidDataException($"The archive is missing {dllName}.");
                        entries.Add((dll, staged[1]));
                    }
                    UpdateArchiveExtractor.ExtractZipEntries(entries, ExtractionProgress(transfer), transfer.Token);
                }, transfer.Token);
                ReportProgress(transfer, new TransferProgress(TransferStage.Verifying));
                if (!CompleteCore(staged))
                    throw new InvalidDataException(i18N.Translate("Invalid libcronet.dll. Install a sing-box ZIP with the matching x64 DLL."));
                var installed = await ReadVersionAsync(core, staged[0], transfer.Token);
                if (!CoreVersion.IsStable(installed))
                    throw new InvalidDataException(i18N.TranslateFormat(CoreVersion.StableRequirement, core.Name));
                if (version != null && !string.Equals(installed, version.Version, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Expected {version.Version}, but the replacement reports {installed}.");

                transfer.Token.ThrowIfCancellationRequested();
                if (beforeDisconnect != null && InUse(core) && !await beforeDisconnect().WaitAsync(transfer.Token))
                    transfer.Cancel();
                transfer.Token.ThrowIfCancellationRequested();
                await Session.Current.RunCoreReplacementAsync(() =>
                {
                    transfer.BeginInstall();
                    return ReplaceCoreAsync(core, paths, staged, installed, transfer, reconnect: beforeDisconnect == null);
                });
            }
            finally
            {
                // Windows may briefly retain the image lock after the version process exits.
                for (var attempt = 0; ; attempt++)
                {
                    try { staging.Delete(recursive: true); break; }
                    catch (DirectoryNotFoundException) { break; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        if (attempt == 4)
                        {
                            Log.Warning(e, "Could not remove staged files for {Core}", core.Name);
                            break;
                        }
                        await Task.Delay(50 << attempt);
                    }
                }
            }
            Record(core.Name, Installed[core], true);
        }
        catch (Exception e) when (e is not DependencyException &&
                                  (e is not OperationCanceledException || !transfer.Token.IsCancellationRequested))
        {
            var message = FailureMessage(transfer, e);
            Record(core.Name, version?.Version ?? "ZIP", false, message);
            throw new InvalidOperationException(message, e);
        }
    }

    private static async Task ReplaceCoreAsync(CorePackage core, string[] paths, string[] staged,
        string installed, DownloadTransfer transfer, bool reconnect)
    {
        EnsureCoreDependencies(core);
        var session = Session.Current;
        var scene = InUse(core) ? session.ActiveScene : null;
        if (scene != null)
        {
            ReportProgress(transfer, new TransferProgress(TransferStage.StoppingCore));
            await session.StopCoreAsync();
        }

        Installed.Remove(core);
        try
        {
            await Task.Run(() =>
            {
                OptionalCore.Publish(paths, staged, i =>
                {
                    var completed = paths.Length - 1 - i;
                    ReportProgress(transfer, new TransferProgress(TransferStage.Replacing,
                        100.0 * completed / paths.Length, Completed: completed, Total: paths.Length,
                        Detail: Path.GetFileName(paths[i]), CountsFiles: true));
                });
            });
            Installed[core] = installed;
        }
        finally
        {
            CoreVersion.Invalidate(paths[0]);
            if (core.Recommended != null)
                Firewall.InvalidateCoreList();
        }

        if (reconnect && scene != null && !App.IsExiting)
        {
            ReportProgress(transfer, new TransferProgress(TransferStage.Reconnecting));
            await session.StartCoreAsync(scene);
            if (!session.IsRunning || session.ActiveScene != scene)
                throw new InvalidDataException(Helpers.Ui.T("The updated core could not reconnect the scene.",
                    "更新后的核心未能重新连接场景。") + " " + session.ErrorMessage);
        }
    }

    private static async Task UpdateApplicationAsync(DownloadTransfer transfer, AppVersion target)
    {
        var version = target.Tag;
        try
        {
            if (!IsAppUpdateAvailable || target != SelectedApp)
                throw MissingTarget();
            var archive = await DownloadApplicationAsync(transfer, target);
            await AppUpdate.RestartAsync(archive, transfer, version, HistoryPath);
        }
        catch (Exception e) when (e is not OperationCanceledException || !transfer.Token.IsCancellationRequested)
        {
            var message = FailureMessage(transfer, e);
            Record(UpdateChecker.Name, version, false, message);
            throw new InvalidOperationException(message, e);
        }
    }

    private static async Task<string> DownloadApplicationAsync(DownloadTransfer transfer, AppVersion app)
    {
        var package = app.Package(UpdateChecker.IsSelfContained);
        var file = Path.Combine(Path.GetTempPath(), $"Netch-update-{Guid.NewGuid():N}.7z");
        try
        {
            await using var target = File.Create(file);
            await DownloadVerifiedAsync(null, app.Tag, AppUrl(app, package), package.Name, target, transfer);
            return file;
        }
        catch
        {
            DeleteUpdateFile(file);
            throw;
        }
    }

    internal static void DeleteUpdateFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning(e, "Could not remove temporary update file {Path}", path);
        }
    }

    private static void Record(string name, string version, bool ok, string? message = null)
    {
        if (LoadHistory() is not { } history)
            return;
        history.Insert(0, new DownloadEntry(DateTime.Now, name, version, ok, message));
        if (history.Count > 100) history.RemoveRange(100, history.Count - 100);
        try { WriteJson(HistoryPath, history, DownloadJson.Default.ListDownloadEntry); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning(e, "Could not save download history");
        }
    }

    private static List<DownloadEntry>? LoadHistory()
    {
        if (_history == null)
        {
            _history = ReadJson(HistoryPath, DownloadJson.Default.ListDownloadEntry);
            _history?.RemoveAll(item => item == null);
        }
        return _history;
    }

    // Only a missing or malformed cache can start empty. A read error must be retried
    // before writing, especially for the PAC version floor and local rule conflicts.
    private static T? ReadJson<T>(string path, JsonTypeInfo<T> type) where T : class, new()
    {
        try { return JsonSerializer.Deserialize(File.ReadAllText(path), type) ?? new T(); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return new T(); }
        catch (JsonException e) { Log.Warning(e, "Read {Path}", path); return new T(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning(e, "Cannot read {Path}", path);
            return null;
        }
    }

    private static void WriteJson<T>(string path, T value, JsonTypeInfo<T> type) =>
        WriteBytes(path, JsonSerializer.SerializeToUtf8Bytes(value, type));

    private static void WriteBytes(string path, byte[] content)
    {
        var temporary = path + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, content);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
