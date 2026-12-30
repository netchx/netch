using System.Security.Cryptography;
using System.Text.Json;
using Netch.Controllers;
using Netch.Models.GitHubRelease;

namespace Netch.Services;

public static class ReleaseIntegrity
{
    // Never follow a mirror-provided link to another repository or a different release.
    public static string TagForAsset(string repo, string url, string filename)
    {
        var prefix = $"https://github.com/{repo}/releases/download/";
        if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected download source.");

        var parts = url[prefix.Length..].Split('/');
        if (parts.Length != 2 || parts[0] is "" or "." or ".." || parts[0].IndexOfAny(['?', '#', '\\']) >= 0 ||
            string.IsNullOrEmpty(filename) || filename.IndexOfAny(['/', '\\', '?', '#']) >= 0 ||
            !string.Equals(parts[1], filename, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected release asset.");
        return parts[0];
    }

    public static string? CachedHash(UpdateCacheState cache, string repo, string tag, string filename, bool application)
    {
        var prefix = $"https://api.github.com/repos/{repo}/releases";
        string? hash = null;
        foreach (var suffix in new[] { "/latest", "?per_page=20" })
        {
            if (!cache.ApiResponses.TryGetValue(prefix + suffix, out var response) ||
                !response.OfficialGitHub || response.Source is not ("" or "proxy"))
                continue;
            var release = suffix == "/latest"
                ? JsonSerializer.Deserialize(response.Body, CoreJson.Default.Release)
                : JsonSerializer.Deserialize(response.Body, CoreJson.Default.ListRelease)?.FirstOrDefault(r => r.tag_name == tag);
            if (release == null || release.tag_name != tag || release.assets?.Any(a => a.name == filename) != true)
                continue;
            var candidate = ExpectedHash(release, tag, filename, application);
            if (candidate == null)
                continue;
            if (hash != null && !string.Equals(hash, candidate, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Conflicting upstream SHA-256 values.");
            hash = candidate;
        }
        return hash;
    }

    public static string? ExpectedHash(Release release, string tag, string filename, bool application)
    {
        if (release.draft || (!application && !CoreVersion.IsStableRelease(release)) || !string.Equals(release.tag_name, tag, StringComparison.Ordinal))
            throw new InvalidDataException("The upstream release tag does not match.");
        var asset = release.assets?.SingleOrDefault(a => a.name == filename)
            ?? throw new InvalidDataException("The upstream release does not contain the selected file.");

        string? hash = null;
        if (asset.digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true)
        {
            hash = asset.digest[7..];
            if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Invalid upstream SHA-256.");
        }
        if (!application || string.IsNullOrWhiteSpace(release.body))
            return hash;

        foreach (var entry in UpdateChecker.ReadReleaseHashes(release.body).Where(e => e.fileName == filename))
        {
            if (hash != null && !string.Equals(hash, entry.sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Conflicting upstream SHA-256 values.");
            hash = entry.sha256;
        }
        return hash;
    }

    public static async Task VerifyAsync(Stream archive, string filename, string expected, CancellationToken token)
    {
        archive.Position = 0;
        var actual = await SHA256.HashDataAsync(archive, token);
        if (!string.Equals(Convert.ToHexString(actual), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{filename} SHA-256 mismatch.");
    }
}
