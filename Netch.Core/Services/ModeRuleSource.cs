using System.Security.Cryptography;
using System.Text;
using Netch.Models;

namespace Netch.Services;

public readonly record struct ModeRuleBlobs(string? Raw, string? Normalized)
{
    internal IReadOnlySet<string>? TextVariants { get; init; }

    public bool Matches(string? blobId) => blobId != null &&
        (Raw == blobId || Normalized == blobId || TextVariants?.Contains(blobId) == true);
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

    public static ModeRuleBlobs ReadBlobs(string path)
    {
        if (!File.Exists(path))
            return default;

        var bytes = File.ReadAllBytes(path);
        var raw = GitBlobId(bytes);
        // Windows checkouts can expand LF to CRLF while GitHub keeps the LF blob.
        // 仅将 0/1 个终止换行视为等价，保留额外的尾空行。
        var lf = Encoding.Latin1.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal);
        var textVariants = new HashSet<string>(StringComparer.Ordinal) { lf };
        if (lf.EndsWith('\n'))
        {
            if (!lf.EndsWith("\n\n", StringComparison.Ordinal))
                textVariants.Add(lf[..^1]);
        }
        else
        {
            textVariants.Add(lf + "\n");
        }

        var variants = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in textVariants)
        {
            variants.Add(GitBlobId(Encoding.Latin1.GetBytes(text)));
            variants.Add(GitBlobId(Encoding.Latin1.GetBytes(text.Replace("\n", "\r\n", StringComparison.Ordinal))));
        }
        return new ModeRuleBlobs(raw, GitBlobId(Encoding.Latin1.GetBytes(lf))) { TextVariants = variants };
    }
}

public sealed class ModeRuleManifest
{
    public string? Source { get; set; }
    public DateTimeOffset? SynchronizedAt { get; set; }

    private Dictionary<string, string> _blobs = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Blobs
    {
        get => _blobs;
        init => _blobs = new(value, StringComparer.OrdinalIgnoreCase);
    }
}
