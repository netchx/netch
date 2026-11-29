using System.Security.Cryptography;
using System.Text;
using Netch.Models;

namespace Netch.Services;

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

    public static (string? Raw, string? Normalized) ReadBlobs(string path)
    {
        if (!File.Exists(path))
            return (null, null);

        var bytes = File.ReadAllBytes(path);
        var raw = GitBlobId(bytes);
        // Windows checkouts can expand LF to CRLF while GitHub keeps the LF blob.
        if (!bytes.AsSpan().Contains((byte)'\r'))
            return (raw, raw);
        var lf = Encoding.Latin1.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal);
        return (raw, GitBlobId(Encoding.Latin1.GetBytes(lf)));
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
