using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Netch.Models;
using Netch.Models.GitHubRelease;
using Netch.Utils;

namespace Netch.Services;

public static partial class CoreVersion
{
    public static bool IsStable(string? version) =>
        Version.TryParse(version, out var parsed) && parsed.Build >= 0 &&
        version.All(c => char.IsAsciiDigit(c) || c == '.');

    public static bool IsStableRelease(Release release) =>
        !release.draft && !release.prerelease && IsStable(release.tag_name?.TrimStart('v', 'V'));

    public static bool SupportsMasque(string version) =>
        IsStable(version) && Version.Parse(version) >= new Version(1, 15, 0);

    public const string MasqueRequirement = "MASQUE requires a stable sing-box 1.15.0 or later with masque-client support.";
    public const string StableRequirement = "A stable version of {0} is required. Install it in Downloads.";

    // Keep suffixes intact. An alpha build must never be parsed as its numeric base version.
    [GeneratedRegex(@"\balpha-[0-9a-f]{7,40}\b|(?<![A-Za-z0-9.])[vV]?(\d+\.\d+\.\d+(?:\.\d+)?[a-zA-Z0-9.+_-]*)")]
    private static partial Regex VersionNumber();

    internal static string ParseOutput(string? line)
    {
        var match = VersionNumber().Match(line ?? "");
        return match.Groups[1].Success ? match.Groups[1].Value : match.Value;
    }

    // Startup, connection and latency checks often probe the same binary.
    private static readonly ConcurrentDictionary<string, (DateTime Written, long Size, string Version)> Installed =
        new(StringComparer.OrdinalIgnoreCase);

    public static void Invalidate(string path) => Installed.TryRemove(path, out _);

    public static async Task<string> InstalledAsync(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var file = new FileInfo(path);
        if (!file.Exists)
            return "";
        var written = file.LastWriteTimeUtc;
        var size = file.Length;
        if (Installed.TryGetValue(path, out var cached) && cached.Written == written && cached.Size == size)
            return cached.Version;
        var version = await ReadAsync(path, token);
        if (version.Length > 0)
            Installed[path] = (written, size, version);
        return version;
    }

    public static async Task RequireStableAsync(string path, bool masque = false)
    {
        var version = await InstalledAsync(path);
        if (masque && !SupportsMasque(version))
            throw new MessageException(i18N.Translate(MasqueRequirement));
        if (!IsStable(version))
            throw new MessageException(i18N.TranslateFormat(StableRequirement, Path.GetFileName(path)));
    }

    public static async Task<string> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        var argument = Path.GetFileName(path).ToLowerInvariant() switch
        {
            "mihomo.exe" => "-v",
            "sing-box.exe" or "xray.exe" => "version",
            "wintun.dll" => "",
            "tun2socks-windows-amd64.exe" or "pcap2socks.exe" => "--version",
            _ => throw new ArgumentException("Unknown managed core.", nameof(path))
        };
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(path))
            return "";
        try
        {
            if (argument.Length == 0)
                return Utils.Utils.GetFileVersion(path);

            if (!EnvironmentChecker.HasExecutableImage(path))
                return "";

            using var process = Process.Start(new ProcessStartInfo(path, argument)
                { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden });
            if (process == null)
                return "";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            string? version;
            try
            {
                version = await process.StandardOutput.ReadLineAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    await process.WaitForExitAsync();
                }
                cancellationToken.ThrowIfCancellationRequested();
                return "";
            }
            return process.ExitCode == 0 ? ParseOutput(version) : "";
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Log.Debug(e, "Read {Name} version", Path.GetFileName(path));
            return "";
        }
    }
}
