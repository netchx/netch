using System.Security.Cryptography;
using System.Text;
using Netch.Models;

namespace Netch.Services;

public sealed class ModeRuleBlobs(byte[]? bytes)
{
    public string? Raw { get; } = bytes == null ? null : ModeRuleSource.GitBlobId(bytes);

    // Latin1 round-trips every byte, including UTF-8 BOMs and non-ASCII rule text.
    private string Lf => field ??= Encoding.Latin1.GetString(bytes ?? []).Replace("\r\n", "\n", StringComparison.Ordinal);
    public string? Normalized => bytes == null || Lf.Length == bytes.Length ? Raw : field ??= Blob(Lf);

    private static string Blob(string text) => ModeRuleSource.GitBlobId(Encoding.Latin1.GetBytes(text));

    // A single final newline is optional. Never collapse extra blank lines.
    private string? Alternate => !Lf.EndsWith('\n') ? Lf + "\n" :
        Lf.EndsWith("\n\n", StringComparison.Ordinal) ? null : Lf[..^1];

    private HashSet<string>? _variants;
    public bool Matches(string? blobId)
    {
        if (blobId == null || bytes == null)
            return false;
        if (Raw == blobId || Normalized == blobId)
            return true;
        if (_variants == null)
        {
            _variants = [];
            var crlf = Lf.Replace("\n", "\r\n", StringComparison.Ordinal);
            if (crlf.Length != Lf.Length && crlf.Length != bytes.Length)
                _variants.Add(Blob(crlf));
            if (Alternate is { } alternate)
            {
                _variants.Add(Blob(alternate));
                if (alternate.Contains('\n'))
                    _variants.Add(Blob(alternate.Replace("\n", "\r\n", StringComparison.Ordinal)));
            }
        }
        return _variants.Contains(blobId);
    }

    public bool HasMixedEndings => bytes != null && bytes.AsSpan().Contains((byte)'\r') &&
        Lf.Length < bytes.Length && bytes.Length < Lf.Length + Lf.AsSpan().Count('\n');

    public bool CouldMatchMixedEndings(long size)
    {
        // Mixed files are strictly between the all-LF and all-CRLF sizes.
        bool Fits(string text) => size > text.Length && size < text.Length + text.AsSpan().Count('\n');
        return Raw != null && (Fits(Lf) || (Alternate is { } alternate && Fits(alternate)));
    }
}

public static class ModeRuleSource
{
    public const string Repository = "netchx/netch";
    public const string Branch = "v2";
    public const string Directory = "Storage/mode-v2";
    public const string LegacyDirectory = "Storage/mode";
    public const string Key = Repository + "/" + Branch + "/" + Directory;
    public const string UpgradeFileName = "mode-v2-upgrade.json";

    public static bool IsCurrent(Setting settings) =>
        IsOfficial(settings) && settings.ModeBranch == Branch && settings.ModeRepositoryPath == Directory;

    internal static bool IsLegacy(Setting settings) =>
        IsOfficial(settings) && settings.ModeBranch is Branch or "main" && settings.ModeRepositoryPath == LegacyDirectory;

    private static bool IsOfficial(Setting settings) =>
        string.Equals(settings.ModeRepository, Repository, StringComparison.OrdinalIgnoreCase);

    public static string GitBlobId(byte[] bytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes($"blob {bytes.Length}\0"));
        hash.AppendData(bytes);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public static ModeRuleBlobs ReadBlobs(string path) =>
        new(File.Exists(path) ? File.ReadAllBytes(path) : null);
}

public sealed class ModeRuleManifest
{
    public string? Source { get; set; }
    public DateTimeOffset? SynchronizedAt { get; set; }

    // Mixed line endings cannot be reconstructed from a tree SHA alone.
    // Generated JSON constructors pass null for init-only members missing from old manifests.
    public Dictionary<string, string> MixedLineEndings { get; init => field = value ?? []; } = [];

    public bool Matches(ModeRuleBlobs local, string sha) =>
        !string.IsNullOrEmpty(sha) && (local.Raw == sha || local.Matches(MixedLineEndings.GetValueOrDefault(sha, sha)));

    public void RecordBaseline(string path, ModeRuleBlobs remote)
    {
        if (remote.Raw is not { } sha)
            return;
        Blobs[path] = sha;
        if (remote.HasMixedEndings && remote.Normalized is { } normalized)
            MixedLineEndings[sha] = normalized;
    }

    public Dictionary<string, string> Blobs
    {
        get;
        // Keep the bundled path so hot rules default to a copy. An empty hash never permits replacement.
        init => field = CoreJson.RestoreCacheIndex(value, string.Empty);
    } = new(StringComparer.OrdinalIgnoreCase);
}
