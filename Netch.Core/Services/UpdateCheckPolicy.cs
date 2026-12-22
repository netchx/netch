using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Netch.Enums;

namespace Netch.Services;

public static class GitHubRateLimitPolicy
{
    public static readonly TimeSpan DefaultBackoff = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(2);

    public static bool ShouldRunAutoCheck(int intervalHours, DateTimeOffset? lastAutoCheckUtc, DateTimeOffset nowUtc)
    {
        if (intervalHours <= 0)
            return false;

        if (lastAutoCheckUtc == null)
            return true;

        return nowUtc - lastAutoCheckUtc.Value >= TimeSpan.FromHours(intervalHours);
    }

    public static bool TryParseRateLimitReset(
        HttpStatusCode statusCode,
        HttpResponseHeaders? headers,
        DateTimeOffset nowUtc,
        out DateTimeOffset resetUtc)
    {
        resetUtc = default;
        var isLimitStatus = statusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests;
        var remainingExhausted = false;

        if (headers != null &&
            headers.TryGetValues("X-RateLimit-Remaining", out var remainingValues) &&
            remainingValues.FirstOrDefault() is { } remainingRaw &&
            long.TryParse(remainingRaw.Trim(), out var remaining) &&
            remaining <= 0)
        {
            remainingExhausted = true;
        }

        if (!isLimitStatus && !remainingExhausted)
            return false;

        DateTimeOffset? candidate = null;
        if (headers?.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta)
                candidate = nowUtc + delta;
            else if (retryAfter.Date is { } date)
                candidate = date.ToUniversalTime();
        }

        if (candidate == null &&
            headers != null &&
            headers.TryGetValues("X-RateLimit-Reset", out var resetValues) &&
            resetValues.FirstOrDefault() is { } resetRaw &&
            long.TryParse(resetRaw.Trim(), out var epochSeconds) &&
            epochSeconds > 0)
        {
            candidate = DateTimeOffset.FromUnixTimeSeconds(epochSeconds);
        }

        var rawTarget = candidate ?? nowUtc + DefaultBackoff;
        var minTarget = nowUtc + MinBackoff;
        var maxTarget = nowUtc + MaxBackoff;
        resetUtc = rawTarget < minTarget ? minTarget : rawTarget > maxTarget ? maxTarget : rawTarget;
        return true;
    }

    public static IReadOnlyList<string> GetApplicationAssetCandidates(string? tag, bool selfContained)
    {
        var rawTag = (tag ?? string.Empty).Trim();
        var cleanTag = rawTag.TrimStart('v', 'V');
        if (cleanTag.Length == 0)
            return [];

        var tags = string.Equals(rawTag, cleanTag, StringComparison.Ordinal)
            ? [cleanTag]
            : new[] { cleanTag, rawTag };

        var result = new List<string>(tags.Length * 6);
        foreach (var t in tags)
        {
            if (selfContained)
            {
                result.Add($"Netch-{t}-winui-x64-self-contained.7z");
                result.Add($"Netch-{t}-winui-x64-self-contained.zip");
                result.Add($"Netch-{t}-winui-x64.7z");
                result.Add($"Netch-{t}-winui-x64.zip");
            }
            else
            {
                result.Add($"Netch-{t}-winui-x64-framework-dependent.7z");
                result.Add($"Netch-{t}-winui-x64-framework-dependent.zip");
                result.Add($"Netch-{t}-winui-x64-self-contained.7z");
                result.Add($"Netch-{t}-winui-x64-self-contained.zip");
                result.Add($"Netch-{t}-winui-x64.7z");
                result.Add($"Netch-{t}-winui-x64.zip");
            }
        }

        return result;
    }

    public static bool TryNormalizeHttpsUrl(string? raw, out string normalized)
    {
        if (Uri.TryCreate((raw ?? string.Empty).Trim(), UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            !string.IsNullOrWhiteSpace(uri.Host))
        {
            normalized = uri.AbsoluteUri.TrimEnd('/');
            return true;
        }

        normalized = string.Empty;
        return false;
    }
}

public sealed record DownloadNotice(string Title, string Message, bool ShowDownloadSettingsAction);

public sealed record DownloadNoticeLabels(
    string ProxyBlockedTitle,
    string ProxyBlockedMessage,
    string CheckFailedTitle,
    string SingleFailedTitleFormat,
    string MultiFailedTitleFormat,
    string RateLimitTitle,
    string NameSeparator,
    string CauseSeparator);

public static class DownloadNoticeFormatter
{
    public static DownloadNotice? FormatCoreTabNotice(
        bool proxyChannelBlocked,
        IReadOnlyList<(string Name, string Error)> orderedErrors,
        int totalItems,
        string? rateLimitMessage,
        DownloadNoticeLabels labels)
    {
        if (proxyChannelBlocked)
            return new DownloadNotice(labels.ProxyBlockedTitle, labels.ProxyBlockedMessage, true);

        var validErrors = orderedErrors
            .Where(item => !string.IsNullOrWhiteSpace(item.Error))
            .Select(item => (Name: item.Name.Trim(), Error: item.Error.Trim()))
            .ToList();

        if (validErrors.Count > 0)
        {
            var groups = new List<(string Error, List<string> Names)>();
            var groupIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (name, error) in validErrors)
            {
                if (!groupIndex.TryGetValue(error, out var idx))
                {
                    idx = groups.Count;
                    groupIndex[error] = idx;
                    groups.Add((error, []));
                }

                if (!string.IsNullOrEmpty(name) && !groups[idx].Names.Contains(name, StringComparer.Ordinal))
                    groups[idx].Names.Add(name);
            }

            if (groups.Count == 1 && totalItems > 0 && validErrors.Count >= totalItems)
                return new DownloadNotice(labels.CheckFailedTitle, groups[0].Error, false);

            if (groups.Count == 1 && groups[0].Names.Count == 1)
                return new DownloadNotice(string.Format(labels.SingleFailedTitleFormat, groups[0].Names[0]), groups[0].Error, false);

            if (groups.Count == 1)
            {
                return new DownloadNotice(
                    string.Format(labels.MultiFailedTitleFormat, validErrors.Count),
                    $"{string.Join(labels.NameSeparator, groups[0].Names)}{labels.CauseSeparator}{groups[0].Error}",
                    false);
            }

            var lines = groups.Select(g =>
                g.Names.Count > 0
                    ? $"{string.Join(labels.NameSeparator, g.Names)}{labels.CauseSeparator}{g.Error}"
                    : g.Error);

            return new DownloadNotice(
                string.Format(labels.MultiFailedTitleFormat, validErrors.Count),
                string.Join(Environment.NewLine, lines),
                false);
        }

        if (!string.IsNullOrWhiteSpace(rateLimitMessage))
            return new DownloadNotice(labels.RateLimitTitle, rateLimitMessage.Trim(), false);

        return null;
    }

    public static DownloadNotice? FormatSingleScopeNotice(
        bool proxyChannelBlocked,
        string? scopeError,
        string? rateLimitMessage,
        DownloadNoticeLabels labels)
    {
        if (proxyChannelBlocked)
            return new DownloadNotice(labels.ProxyBlockedTitle, labels.ProxyBlockedMessage, true);

        if (!string.IsNullOrWhiteSpace(scopeError))
            return new DownloadNotice(labels.CheckFailedTitle, scopeError.Trim(), false);

        if (!string.IsNullOrWhiteSpace(rateLimitMessage))
            return new DownloadNotice(labels.RateLimitTitle, rateLimitMessage.Trim(), false);

        return null;
    }
}

public sealed class CachedApiResponse
{
    public bool OfficialGitHub { get; set; }

    public string? Source { get; set; }

    public string? ETag { get; set; }

    public string Body { get; set; } = string.Empty;

    public DateTimeOffset FetchedAtUtc { get; set; }
}

public sealed class CachedUpdateEntry
{
    public string Version { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;

    public string ReleaseUrl { get; set; } = string.Empty;

    public bool Prerelease { get; set; }

    public DateTimeOffset CheckedAtUtc { get; set; }
}

public sealed class CachedCoreHistory
{
    public bool IncludePrerelease { get; set; }

    public DateTimeOffset FetchedAtUtc { get; set; }

    public List<CachedUpdateEntry> Entries { get; set; } = [];
}

public sealed class CachedAppReleaseEntry
{
    public string TagName { get; set; } = string.Empty;

    public string HtmlUrl { get; set; } = string.Empty;

    public bool Prerelease { get; set; }

    public string? AssetName { get; set; }

    public string? AssetDownloadUrl { get; set; }

    public DateTimeOffset CheckedAtUtc { get; set; }
}

public sealed class UpdateCacheState
{
    public DateTimeOffset? LastAutoCheckUtc { get; set; }

    public DateTimeOffset? LastCheckedUtc { get; set; }

    public bool TryBeginAutoCheck(int intervalHours, DateTimeOffset nowUtc)
    {
        if (!GitHubRateLimitPolicy.ShouldRunAutoCheck(intervalHours, LastAutoCheckUtc, nowUtc))
            return false;

        // Even a failed attempt consumes the interval. LastCheckedUtc tracks successful checks only.
        LastAutoCheckUtc = nowUtc;
        return true;
    }

    // Existing cache files store the GitHub origin deadline in this field.
    public DateTimeOffset? RateLimitResetUtc { get; set; }
    public Dictionary<string, DateTimeOffset> OtherRateLimits { get; set; } = [];

    public void RecordLimit(string source, DateTimeOffset reset)
    {
        if (source.Length == 0)
            RateLimitResetUtc = reset;
        else
            OtherRateLimits[source] = reset;
    }

    public (DownloadChannel Channel, DateTimeOffset? BlockedUntil) ApiRoute(
        DownloadChannel channel, string mirror, DateTimeOffset now)
    {
        var direct = RateLimitResetUtc > now ? RateLimitResetUtc : null;
        if (channel == DownloadChannel.Direct)
            return (channel, direct);
        var key = channel == DownloadChannel.Proxy ? "proxy" : mirror.TrimEnd('/');
        DateTimeOffset? other = OtherRateLimits.TryGetValue(key, out var reset) && reset > now ? reset : null;
        if (channel != DownloadChannel.Auto)
            return (channel, other);
        if (key.Length == 0 || other != null && direct == null)
            return (DownloadChannel.Direct, direct);
        if (direct == null)
            return (DownloadChannel.Auto, null);
        if (other == null)
            return (DownloadChannel.GitHubMirror, null);
        return (channel, direct < other ? direct : other);
    }

    public Dictionary<string, CachedApiResponse> ApiResponses { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Keep one mirror slot per endpoint. Only the origin slot can supply a trusted digest.
    private static string ResponseKey(string url, string? source) =>
        source is "" or "proxy" ? url : "mirror:" + url;

    public void StoreResponse(string url, CachedApiResponse response) =>
        ApiResponses[ResponseKey(url, response.Source)] = response;

    public CachedApiResponse? ResponseFor(string url, string source)
    {
        var entry = ApiResponses.GetValueOrDefault(ResponseKey(url, source));
        return entry?.Source == source ? entry : null;
    }

    public Dictionary<string, CachedUpdateEntry> CoreLatest { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, CachedCoreHistory> CoreHistory { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public CachedAppReleaseEntry? AppRelease { get; set; }

    public string? RemotePacVersion { get; set; }

    public string? RulesSourceKey { get; set; }

    public string? RulesTreeSha { get; set; }

    public int RemoteRuleCount { get; set; }
}

public sealed class UpdateCacheStore(string filePath)
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly object _sync = new();

    public string FilePath { get; } = filePath;

    public UpdateCacheState Load()
    {
        lock (_sync)
        {
            if (!File.Exists(FilePath))
                return new UpdateCacheState();

            try
            {
                var json = File.ReadAllText(FilePath);
                var state = JsonSerializer.Deserialize<UpdateCacheState>(json, SerializerOptions) ?? new UpdateCacheState();
                state.OtherRateLimits ??= [];
                state.ApiResponses = new Dictionary<string, CachedApiResponse>(state.ApiResponses ?? [], StringComparer.OrdinalIgnoreCase);
                state.CoreLatest = new Dictionary<string, CachedUpdateEntry>(state.CoreLatest ?? [], StringComparer.OrdinalIgnoreCase);
                state.CoreHistory = new Dictionary<string, CachedCoreHistory>(state.CoreHistory ?? [], StringComparer.OrdinalIgnoreCase);
                return state;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Warning(ex, "Read update cache {Path} failed", FilePath);
                return new UpdateCacheState();
            }
        }
    }

    public void Save(UpdateCacheState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        lock (_sync)
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tmp = FilePath + ".tmp";
            try
            {
                File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(state, SerializerOptions));
                File.Move(tmp, FilePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp))
                    File.Delete(tmp);
            }
        }
    }
}
