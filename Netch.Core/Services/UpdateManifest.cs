using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Netch.Models.GitHubRelease;

namespace Netch.Services;

public sealed record UpdateFile(string Name, long Size, string Sha256, string? Blob = null)
{
    internal void Validate(string expected, bool mode = false)
    {
        if (Name != expected || Size <= 0 || !UpdateManifest.Hex(Sha256, 64) ||
            (mode ? !UpdateManifest.Hex(Blob, 40) : Blob != null))
            throw new InvalidDataException("Invalid update file.");
    }

    public void Verify(byte[] bytes)
    {
        if (Size != bytes.LongLength || Convert.ToHexStringLower(SHA256.HashData(bytes)) != Sha256 ||
            Blob != null && ModeRuleSource.GitBlobId(bytes) != Blob)
            throw new InvalidDataException($"{Name} SHA-256 mismatch.");
    }
}

public sealed record AppVersion(string Version, string Tag, string Commit, string ReleaseUrl, string Zh, string En,
    UpdateFile SelfContained, UpdateFile FrameworkDependent)
{
    public UpdateFile Package(bool selfContained) => selfContained ? SelfContained : FrameworkDependent;

    internal void Validate(bool preview)
    {
        if (Tag != Version || !UpdateManifest.IsVersion(Version, preview) ||
            ReleaseUrl != $"https://github.com/netchx/netch/releases/tag/{Tag}" ||
            !UpdateManifest.Hex(Commit, 40) || string.IsNullOrWhiteSpace(Zh) || string.IsNullOrWhiteSpace(En))
            throw new InvalidDataException("Invalid Netch release.");
        SelfContained.Validate($"Netch-{Tag}-winui-x64-self-contained.7z");
        FrameworkDependent.Validate($"Netch-{Tag}-winui-x64-framework-dependent.7z");
    }
}

public sealed record CoreRelease(string Version, string Tag, string Repo, string Arch, DateTimeOffset PublishedAt, UpdateFile File)
{
    internal void Validate(string name, DateTimeOffset checkedAt)
    {
        var (repo, file) = name switch
        {
            "Mihomo" => ("MetaCubeX/mihomo", $"mihomo-windows-amd64-v1-v{Version}.zip"),
            "Xray-core" => ("XTLS/Xray-core", "Xray-windows-64.zip"),
            "sing-box" => ("SagerNet/sing-box", $"sing-box-{Version}-windows-amd64.zip"),
            "tun2socks" => ("xjasonlyu/tun2socks", "tun2socks-windows-amd64.zip"),
            "pcap2socks" => ("zhxie/pcap2socks", $"pcap2socks-v{Version}-windows-amd64.zip"),
            "WinTUN" => ("www.wintun.net", $"wintun-{Version}.zip"),
            _ => throw new InvalidDataException("Unknown core.")
        };
        if (!UpdateManifest.IsVersion(Version, false) || Tag != (name == "WinTUN" ? Version : "v" + Version)
            || Repo != repo || Arch != "windows-amd64" || PublishedAt == default || PublishedAt > checkedAt)
            throw new InvalidDataException("Invalid core release.");
        File.Validate(file);
        var pin = name switch { "sing-box" => OptionalCore.Singbox, "Xray-core" => OptionalCore.Xray, _ => null };
        if (pin != null && pin.Version == Version && pin.Sha256 != File.Sha256 ||
            name == "WinTUN" && Version == "0.14.1" && File.Sha256 != WinTunHash)
            throw new InvalidDataException("Conflicting upstream SHA-256 values.");
    }

    public const string WinTunHash = "07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51";
}

public sealed record CoreHistory(DateTimeOffset CheckedAt, bool Stale, CoreRelease[] Releases)
{
    public bool CanInstall(DateTimeOffset now) => !Stale || now - CheckedAt < TimeSpan.FromDays(14);
}

public sealed record UpdateManifest(string Type, int SchemaVersion, long Revision, DateTimeOffset GeneratedAt,
    DateTimeOffset ExpiresAt, AppVersion? Stable = null, AppVersion? Prerelease = null,
    Dictionary<string, CoreHistory>? Cores = null, string? Source = null, string? Commit = null,
    UpdateFile[]? Modes = null, string? PacRepo = null, string? PacTag = null, UpdateFile[]? Pac = null)
{
    internal static bool Hex(string? value, int length) =>
        value?.Length == length && value.All(char.IsAsciiHexDigitLower);

    internal static bool IsVersion(string value, bool preview) =>
        Regex.IsMatch(value, preview ? @"^[0-9]+\.[0-9]+\.[0-9]+-[a-zA-Z]+\.?[0-9]+\z" : @"^[0-9]+\.[0-9]+\.[0-9]+\z") &&
        SuffixVersion.TryParse(value, out _);

    public AppVersion? Select(bool preview) =>
        preview && Prerelease != null && (Stable == null || VersionUtil.CompareVersion(Prerelease.Version, Stable.Version) > 0)
            ? Prerelease : Stable;

    public void EnsureTarget(UpdateManifest? current, DateTimeOffset now)
    {
        if (!ReferenceEquals(this, current))
            throw new InvalidDataException("Update target changed.");
        EnsureCurrent(now);
    }

    public void EnsureCurrent(DateTimeOffset now)
    {
        if (ExpiresAt <= now || GeneratedAt > now.AddMinutes(5))
            throw new InvalidDataException("Update manifest expired or not yet valid.");
    }

    internal void Validate(string expected)
    {
        if (Type != expected || SchemaVersion != 1 || Revision <= 0 || GeneratedAt == default ||
            ExpiresAt <= GeneratedAt || ExpiresAt - GeneratedAt > TimeSpan.FromDays(Type == "update" ? 90 : 14))
            throw new InvalidDataException("Invalid update manifest header.");

        switch (Type)
        {
            case "update" when Stable != null && Cores == null && Modes == null && Pac == null:
                Stable.Validate(false);
                Prerelease?.Validate(true);
                break;
            case "cores" when Cores is { Count: > 0 } && Stable == null && Prerelease == null && Modes == null && Pac == null:
                foreach (var (name, history) in Cores)
                {
                    if (history.Releases.Length is < 1 or > 10 || history.CheckedAt > GeneratedAt ||
                        history.CheckedAt == default || !history.Stale && GeneratedAt - history.CheckedAt > TimeSpan.FromDays(14))
                        throw new InvalidDataException("Invalid core history.");
                    string? previous = null;
                    foreach (var release in history.Releases)
                    {
                        release.Validate(name, history.CheckedAt);
                        if (previous != null && VersionUtil.CompareVersion(previous, release.Version) <= 0)
                            throw new InvalidDataException("Invalid core order.");
                        previous = release.Version;
                    }
                }
                break;
            case "rules" when Source == ModeRuleSource.Key && Hex(Commit, 40) && Modes is { Length: > 0 } &&
                PacRepo == PacRuleService.Repository && PacTag != null && PacRuleService.TryParseReleaseTagTimestampUtc(PacTag, out _) &&
                Pac is { Length: 3 } && Stable == null && Prerelease == null && Cores == null:
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var mode in Modes)
                {
                    if (!paths.Add(mode.Name) || mode.Name.Equals(ModeService.ManifestFileName, StringComparison.OrdinalIgnoreCase) || !mode.Name.EndsWith(".json", StringComparison.Ordinal) ||
                        mode.Name.Split('/').Any(part => string.IsNullOrWhiteSpace(part) || part.EndsWith('.') ||
                            part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                            Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
                        throw new InvalidDataException("Invalid mode path.");
                    mode.Validate(mode.Name, true);
                }
                foreach (var preset in PacRuleService.RemotePresets)
                {
                    var name = PacRuleService.GetFileName(preset) ?? "";
                    Pac.Single(f => f.Name == name).Validate(name);
                }
                break;
            default:
                throw new InvalidDataException("Invalid update manifest type or contents.");
        }
    }

    internal void CheckSuccessor(UpdateManifest old, bool samePayload)
    {
        if (Revision < old.Revision || Revision == old.Revision && !samePayload)
            throw new InvalidDataException("Update revision rollback or conflict.");

        static void Compare(AppVersion? before, AppVersion? after)
        {
            if (before != null && (after == null || VersionUtil.CompareVersion(after.Version, before.Version) < 0 ||
                after.Version == before.Version && (after.Commit != before.Commit || after.SelfContained != before.SelfContained ||
                    after.FrameworkDependent != before.FrameworkDependent)))
                throw new InvalidDataException("Netch release rollback or conflict.");
        }

        Compare(old.Stable, Stable);
        Compare(old.Prerelease, Prerelease);
        if (old.PacTag != null && (string.CompareOrdinal(PacTag, old.PacTag) < 0 ||
            PacTag == old.PacTag && Pac != null && old.Pac != null && !Pac.SequenceEqual(old.Pac)))
            throw new InvalidDataException("PAC version rollback.");
        if (old.Cores != null && Cores != null)
            foreach (var (key, history) in old.Cores)
                if (!Cores.TryGetValue(key, out var next) ||
                    VersionUtil.CompareVersion(next.Releases[0].Version, history.Releases[0].Version) < 0 ||
                    next.Releases.Any(r => history.Releases.Any(o => o.Version == r.Version && o.File != r.File)))
                    throw new InvalidDataException("Core release rollback or conflict.");
    }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SignedEnvelope))]
[JsonSerializable(typeof(UpdateFeed.Entry))]
[JsonSerializable(typeof(UpdateManifest))]
internal partial class SignedUpdateJson : JsonSerializerContext;

internal sealed record SignedEnvelope(string KeyId, string Payload, string Signature)
{
    private static byte[] Decode(string text)
    {
        var bytes = Convert.FromBase64String(text);
        if (Convert.ToBase64String(bytes) != text)
            throw new InvalidDataException("Invalid Base64.");
        return bytes;
    }

    public UpdateManifest Verify(string type, Dictionary<string, Dictionary<string, string>> keys)
    {
        var scope = type switch
        {
            "update" => "update",
            "cores" or "rules" => "components",
            _ => throw new InvalidDataException("Unknown update scope.")
        };
        if (!keys[scope].TryGetValue(KeyId, out var encoded))
            throw new CryptographicException("Unknown update signing key.");
        using var key = ECDsa.Create();
        var spki = Decode(encoded);
        key.ImportSubjectPublicKeyInfo(spki, out var read);
        var bytes = Decode(Payload);
        var signature = Decode(Signature);
        if (read != spki.Length || key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value ||
            signature.Length != 64 || !key.VerifyData(bytes, signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new CryptographicException("Invalid update signature.");

        var document = JsonSerializer.Deserialize(bytes, SignedUpdateJson.Default.UpdateManifest) ?? throw new JsonException();
        document.Validate(type);
        return document;
    }
}
