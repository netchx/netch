using System.Security.Cryptography;
using System.Text.Json;
using Netch.Controllers;
using Netch.Enums;
using Netch.Models.GitHubRelease;
using Netch.Services;
using Netch.Utils;

namespace Netch.App.Services;

internal static partial class Downloads
{
    private static readonly UpdateFeed Feed = new(Path.Combine(Configuration.DataDirectoryFullName, "updates"));
    private static readonly string[] FeedTypes = ["update", "cores", "rules"];
    private static UpdateManifest? _application, _cores, _rules;
    private static bool _freshRules;
    public static bool FreshRules => _freshRules && RemotePacVersion != null;
    public static bool CachedRules => !_freshRules && RemotePacVersion != null;
    public static bool CachedReleases => !FreshApp && SelectedApp != null ||
        !FreshCores && _cores?.ExpiresAt > DateTimeOffset.UtcNow;
    public static bool FreshApp { get; private set; }
    public static bool FreshCores { get; private set; }
    public static bool Current => FreshApp && FreshCores && _application?.ExpiresAt > DateTimeOffset.UtcNow &&
        _cores?.ExpiresAt > DateTimeOffset.UtcNow;

    private static void ClearFeed(string type)
    {
        switch (type)
        {
            case "update":
                _application = null;
                FallbackReleaseUrl = null;
                FreshApp = false;
                break;
            case "cores":
                _cores = null;
                Versions.Clear();
                FreshCores = false;
                break;
            case "rules":
                _rules = null;
                _freshRules = false;
                if (ModeRuleSource.IsCurrent(Global.Settings))
                {
                    Rules = [];
                    RemoteTree = "";
                    RemoteRuleCount = 0;
                }
                break;
        }
    }

    private static IEnumerable<string> Scopes(string type) => type switch
    {
        "update" => [UpdateChecker.Name],
        "cores" => Cores.Select(core => core.Name),
        _ => ModeRuleSource.IsCurrent(Global.Settings) ? ["Rules", "PAC"] : ["PAC"]
    };

    private static async Task<bool> CheckFeedAsync(string type)
    {
        string message;
        try
        {
            using var client = CreateClient();
            client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
            var result = await Feed.FetchAsync(type, client, Global.Settings.DownloadChannel,
                Global.Settings.GitHubMirror, ActiveTransfer?.Token ?? App.ExitToken);
            ApplyFeed(result.Manifest, result.Cached);
            return !result.Cached;
        }
        catch (OperationCanceledException) { throw; }
        catch (HttpRequestException)
        {
            ClearFeed(type);
            message = i18N.Translate("Update source unavailable.");
            if (type == "update" && Global.Settings.DownloadChannel != DownloadChannel.GitHubMirror)
            {
                // Display only. Never copy asset URLs, digests or release notes from an unsigned source.
                try
                {
                    var info = await FetchApiCachedAsync("https://api.github.com/repos/netchx/netch/releases/latest", officialOnly: true);
                    if (info.RateLimitError != null)
                        message += " " + info.RateLimitError;
                    if (info.Body != null && JsonSerializer.Deserialize(info.Body, DownloadJson.Default.Release) is { draft: false, prerelease: false } release &&
                        CoreVersion.IsStable(release.tag_name))
                    {
                        FallbackReleaseUrl = $"https://github.com/netchx/netch/releases/tag/{release.tag_name}";
                        message += $" GitHub: {release.tag_name}";
                    }
                }
                catch (Exception ex) { Log.Debug(ex, "Netch release lookup failed"); }
            }
        }
        catch (Exception ex)
        {
            ClearFeed(type);
            Log.Warning(ex, "Rejected {Type} manifest", type);
            message = ex switch
            {
                CryptographicException or JsonException or FormatException => i18N.Translate("Invalid update signature or format."),
                IOException or UnauthorizedAccessException => i18N.Translate("Cannot read or save the update cache."),
                _ => i18N.Translate("Invalid, expired or rolled back update manifest.") + " " + ex.Message
            };
        }
        foreach (var scope in Scopes(type))
            Errors[scope] = message;
        return false;
    }

    private static void ApplyFeed(UpdateManifest manifest, bool cached, bool restoring = false)
    {
        ClearFeed(manifest.Type);
        foreach (var scope in Scopes(manifest.Type))
        {
            Errors.TryRemove(scope, out _);
            if (cached && !restoring)
                Errors[scope] = i18N.Translate("Showing cached versions. Check again to confirm the latest version.");
        }

        switch (manifest.Type)
        {
            case "update":
                _application = manifest;
                FreshApp = !cached;
                break;
            case "cores":
                _cores = manifest;
                foreach (var core in Cores)
                {
                    if (manifest.Cores!.TryGetValue(core.Name, out var history))
                    {
                        if (!history.CanInstall(DateTimeOffset.UtcNow))
                        {
                            Errors[core.Name] = i18N.Translate("Could not confirm the latest compatible version.");
                            continue;
                        }
                        Versions[core] = history.Releases.Select(r => Choice(core, r.Version) with { File = r.File }).ToList();
                        if (!history.Stale)
                            continue;
                    }
                    Errors[core.Name] = i18N.Translate("Could not confirm the latest compatible version.");
                }
                FreshCores = !cached;
                break;
            case "rules":
                _rules = manifest;
                _freshRules = !cached;
                if (ModeRuleSource.IsCurrent(Global.Settings))
                {
                    try
                    {
                        ApplyRuleFiles(manifest.Commit!, manifest.Modes!.Select(m =>
                            (m.Name.Replace('/', Path.DirectorySeparatorChar), m.Blob!, m.Size)).ToArray());
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // A locked local mode file does not invalidate the signed PAC data.
                        Rules = [];
                        RemoteTree = "";
                        RemoteRuleCount = 0;
                        Errors["Rules"] = e.Message;
                    }
                }
                break;
        }
    }

    private static UpdateChoice Choice(CorePackage core, string version) => core.Repo.Length == 0
        ? new(version, $"https://www.wintun.net/builds/{core.Asset(version)}", "https://www.wintun.net/")
        : core.Release(version);

    private static string AppUrl(AppVersion app, UpdateFile file) =>
        $"https://github.com/netchx/netch/releases/download/{app.Tag}/{file.Name}";

    private static InvalidDataException MissingTarget() =>
        new(i18N.Translate("No verified download for this version. Check for updates again."));

    private static void CheckTarget(UpdateManifest expected, UpdateManifest? current)
    {
        expected.EnsureTarget(current, DateTimeOffset.UtcNow);
    }

    private static UpdateManifest RequireRules()
    {
        var rules = _rules ?? throw MissingTarget();
        rules.EnsureCurrent(DateTimeOffset.UtcNow);
        return rules;
    }

    private static async Task<byte[]> ReadRuleAsync(HttpClient client, RuleChange change)
    {
        var source = SourceKey;
        var manifest = ModeRuleSource.IsCurrent(Global.Settings) ? RequireRules() : null;
        var file = manifest?.Modes?.SingleOrDefault(m => m.Name == change.Path.Replace('\\', '/') && m.Blob == change.Sha);
        if (manifest != null && file == null)
            throw MissingTarget();
        var bytes = await GitHubDownload.FetchRuleAsync(RuleUrl(change.Path), Global.Settings, async address =>
        {
            if (file == null)
                return await client.GetByteArrayAsync(address, App.ExitToken);
            using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, App.ExitToken);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(App.ExitToken);
            using var buffer = new MemoryStream();
            var receiver = new UpdateStreamTransfer(TimeSpan.FromSeconds(30));
            await receiver.CopyAsync(stream, buffer, response.Content.Headers.ContentLength, _ => { }, App.ExitToken, file.Size);
            return buffer.ToArray();
        }, App.ExitToken);
        if (source != SourceKey)
            throw MissingTarget();
        if (manifest != null)
        {
            CheckTarget(manifest, _rules);
            file!.Verify(bytes);
        }
        return bytes;
    }

    private static async Task DownloadVerifiedAsync(CorePackage? core, string version, string url, string filename,
        Stream target, DownloadTransfer transfer, UpdateFile? selected = null)
    {
        UpdateFile? file;
        string hash;
        if (core == null)
        {
            var manifest = _application ?? throw MissingTarget();
            var app = manifest.Select(Global.Settings.CheckBetaUpdate) ?? throw MissingTarget();
            file = app.Package(UpdateChecker.IsSelfContained);
            if (version != app.Tag || !IsNewer(version, UpdateChecker.Version) || url != AppUrl(app, file))
                throw MissingTarget();
            transfer.ValidateTarget = () =>
            {
                CheckTarget(manifest, _application);
                if (manifest.Select(Global.Settings.CheckBetaUpdate) != app)
                    throw MissingTarget();
            };
            hash = file.Sha256;
        }
        else
        {
            if (!CoreVersion.IsStable(version) || url != Choice(core, version).Url || filename != core.Asset(version))
                throw MissingTarget();
            var pin = core.Recommended?.Version == version ? core.Recommended.Sha256 :
                core.Name == "WinTUN" && version == "0.14.1" ? CoreRelease.WinTunHash : null;
            if (pin == null && selected == null && (_cores == null || _cores.ExpiresAt <= DateTimeOffset.UtcNow))
                await CheckFeedAsync("cores");
            var manifest = _cores;
            var history = manifest?.Cores?.GetValueOrDefault(core.Name);
            file = history?.Releases.SingleOrDefault(r => r.Version == version)?.File;
            if (selected != null && file != selected || pin != null && file != null && pin != file.Sha256)
                throw MissingTarget();
            if (file != null && manifest != null && (selected != null || pin == null))
                transfer.ValidateTarget = () =>
                {
                    CheckTarget(manifest, _cores);
                    if (history?.CanInstall(DateTimeOffset.UtcNow) != true)
                        throw MissingTarget();
                };
            hash = pin ?? file?.Sha256 ?? throw MissingTarget();
        }

        if (file != null && file.Name != filename)
            throw MissingTarget();
        transfer.ValidateTarget?.Invoke();
        await DownloadFileAsync(url, target, transfer, file?.Size);
        ReportProgress(transfer, new TransferProgress(TransferStage.Verifying));
        if (file != null && target.Length != file.Size)
            throw new InvalidDataException(i18N.Translate("Download size or SHA-256 mismatch."));
        try { await ReleaseIntegrity.VerifyAsync(target, filename, hash, transfer.Token); }
        catch (InvalidDataException e) { throw new InvalidDataException(i18N.Translate("Download size or SHA-256 mismatch."), e); }
        transfer.ValidateTarget?.Invoke();
    }
}
