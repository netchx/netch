using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Netch.Models;
using Netch.Servers;

namespace Netch.Services;

// First use must work without a release lookup, including when GitHub API access is limited.
public sealed record OptionalCore(string Name, string Version, string Sha256)
{
    public static readonly OptionalCore Xray = new("Xray-core", "26.12.22",
        "911102b2e68f91e38c44a54081657c25c586a1f4119a809b68e24c2e382a369d");
    public static readonly OptionalCore Singbox = new("sing-box", "1.14.12",
        "9ac21f14aa2b5e7c9f93109959403fcdbce16932af774e134c34f0ee0da89a47");

    public static OptionalCore? ForServer(Server server)
    {
        var (kind, customPath) = CoreSelector.ResolveProbeCore(server);
        if (customPath != null)
            return null;

        return kind switch
        {
            CoreSelector.CoreKind.Xray => Xray,
            CoreSelector.CoreKind.Singbox => Singbox,
            _ => null
        };
    }

    // A missing companion DLL must not turn a repair into a downgrade.
    public string RepairVersion(string installed) =>
        CoreVersion.IsStable(installed) && System.Version.Parse(installed) > System.Version.Parse(Version) ? installed : Version;

    // Check the whole set before touching any file. Only the deletion intent survives a crash.
    public static void CheckWritable(IEnumerable<string> paths)
    {
        foreach (var path in paths.Where(File.Exists))
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
                throw new UnauthorizedAccessException(path);
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
    }

    private static string Marker(string[] paths) => paths[0] + ".netch-uninstall";

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdentity
    {
        public ulong Volume;
        public Guid FileId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileIdentity identity, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTimes
    {
        public long Creation, Access, Written, Changed;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    private static extern bool GetFileTimes(SafeFileHandle file, int infoClass, out FileTimes times, uint size);

    private static string Identity(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
            return "-";
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        const int fileIdInfo = 18;
        const int fileBasicInfo = 0;
        // An extractor can reuse the same file and restore its ZIP timestamp. The filesystem's
        // change time still distinguishes that rewrite from the pending deletion.
        return GetFileInformationByHandleEx(handle, fileIdInfo, out var id, (uint)Marshal.SizeOf<FileIdentity>()) &&
               GetFileTimes(handle, fileBasicInfo, out var times, (uint)Marshal.SizeOf<FileTimes>())
            ? $"{id.Volume:X}:{id.FileId:N}:{times.Changed}"
            : "?";
    }

    public static void CleanStaging(string directory, IReadOnlySet<string> managedNames)
    {
        if (!Directory.Exists(directory))
            return;
        try
        {
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                return;
            const string prefix = ".install-";
            foreach (var staging in new DirectoryInfo(directory).EnumerateDirectories(prefix + "*"))
            {
                if (!Guid.TryParseExact(staging.Name.AsSpan(prefix.Length), "N", out _) ||
                    staging.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                try
                {
                    var entries = staging.GetFileSystemInfos();
                    if (entries.Any(e => e is not FileInfo || !managedNames.Contains(e.Name) ||
                                         e.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                        continue;
                    CheckWritable(entries.Select(e => e.FullName));
                    foreach (var file in entries)
                        file.Delete();
                    staging.Delete();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Debug(e, "Skipped busy core staging directory {Directory}", staging.FullName);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Debug(e, "Cannot enumerate core staging in {Directory}", directory);
        }
    }

    internal const string InstallingSuffix = ".netch-installing";
    public static bool InstallPending(string exe) => File.Exists(exe + InstallingSuffix);

    public static void Publish(string[] paths, string[] staged, Action<int> replacing)
    {
        CheckWritable(paths);
        CancelPendingRemoval(paths);
        var marker = paths[0] + InstallingSuffix;
        if (paths.Length > 1)
            File.WriteAllBytes(marker, []);

        // Keep the marker if either move fails, including when updating an existing pair.
        for (var i = paths.Length - 1; i >= 0; i--)
        {
            replacing(i);
            File.Move(staged[i], paths[i], overwrite: true);
        }
        if (paths.Length > 1)
            File.Delete(marker);
    }

    public static bool RemoveFiles(string[] paths) => RemoveFiles(paths, File.Delete, Utils.Firewall.RemoveCoreRules);

    internal static bool RemoveFiles(string[] paths, Action<string> delete, Func<string, bool> removeRule)
    {
        CheckWritable(paths);
        var marker = Marker(paths);
        var pending = marker + ".tmp";
        File.WriteAllLines(pending, paths.Select(Identity));
        File.Move(pending, marker, overwrite: true);
        return FinishRemoval(paths, delete, removeRule, resuming: false);
    }

    public static bool FinishRemoval(string[] paths) => FinishRemoval(paths, File.Delete, Utils.Firewall.RemoveCoreRules);

    internal static bool FinishRemoval(string[] paths, Action<string> delete, Func<string, bool> removeRule, bool resuming = true)
    {
        var marker = Marker(paths);
        if (!File.Exists(marker))
            return true;
        try
        {
            // A manual reinstall supersedes a previous uninstall. Never read paths from the marker.
            var originals = File.ReadAllLines(marker);
            // Some removable volumes do not expose persistent IDs. Only delete there on the original request.
            if (originals.Length == paths.Length && paths.Select((path, i) =>
                    !File.Exists(path) || ((!resuming || originals[i] != "?") && Identity(path) == originals[i]))
                .All(matches => matches))
            {
                foreach (var path in paths.Where(File.Exists))
                {
                    delete(path);
                    CoreVersion.Invalidate(path);
                }
                File.Delete(paths[0] + InstallingSuffix);
                if (!removeRule(paths[0]))
                    return false;
            }
            File.Delete(marker);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning(e, "Could not finish uninstalling {Core}", paths[0]);
            return false;
        }
    }

    public static void CancelPendingRemoval(string[] paths) => File.Delete(Marker(paths));

    public Task VerifyAsync(Stream archive, CancellationToken token) =>
        ReleaseIntegrity.VerifyAsync(archive, $"{Name} {Version}", Sha256, token);
}
