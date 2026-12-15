namespace Netch.Services;

public static class BundleCache
{
    private const string RetiredPrefix = ".netch-retired-";

    public static void CleanOldVersions()
    {
        try
        {
            var root = Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR");
            if (string.IsNullOrWhiteSpace(root))
                root = Path.Combine(Path.GetTempPath(), ".net");

            if (Path.IsPathFullyQualified(root))
                CleanOldVersions(Path.Combine(root, "Netch.App"), AppContext.BaseDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Debug(ex, "Cannot inspect the single-file cache");
        }
    }

    internal static void CleanOldVersions(string cachePath, string currentPath)
    {
        var current = new DirectoryInfo(Path.TrimEndingDirectorySeparator(currentPath));
        var cache = new DirectoryInfo(Path.TrimEndingDirectorySeparator(cachePath));
        if (!string.Equals(current.Parent?.FullName, cache.FullName, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(cache.Name, "Netch.App", StringComparison.OrdinalIgnoreCase) ||
            cache.Attributes.HasFlag(FileAttributes.ReparsePoint) || !IsBundle(current))
            return;

        foreach (var candidate in cache.EnumerateDirectories())
        {
            try
            {
                if (candidate.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    string.Equals(candidate.Name, current.Name, StringComparison.OrdinalIgnoreCase))
                    continue;

                // A previous cleanup may already have removed the bundle markers.
                if (candidate.Name.StartsWith(RetiredPrefix, StringComparison.Ordinal) &&
                    Guid.TryParseExact(candidate.Name.AsSpan(RetiredPrefix.Length), "N", out _))
                {
                    if (CanRemove(candidate))
                        candidate.Delete(recursive: true);
                    continue;
                }

                if (candidate.CreationTimeUtc >= current.CreationTimeUtc || !IsBundle(candidate) || !CanRemove(candidate))
                    continue;

                // The runtime reuses a directory by bundle ID. Never leave a partially
                // deleted directory at that path, even if Windows interrupts deletion.
                var retired = Path.Combine(cache.FullName, RetiredPrefix + Guid.NewGuid().ToString("N"));
                Directory.Move(candidate.FullName, retired);
                Directory.Delete(retired, recursive: true);
                Log.Information("Removed old Netch extraction cache {Bundle}", candidate.Name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug(ex, "Skipped busy or inaccessible extraction cache {Bundle}", candidate.Name);
            }
        }
    }

    private static bool IsBundle(DirectoryInfo directory) =>
        directory.Name.Length == 12 &&
        directory.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') &&
        !directory.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
        File.Exists(Path.Combine(directory.FullName, "Netch.App.runtimeconfig.json")) &&
        File.Exists(Path.Combine(directory.FullName, "Netch.App.dll")) &&
        File.Exists(Path.Combine(directory.FullName, "Netch.Core.dll"));

    private static bool CanRemove(DirectoryInfo directory)
    {
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return false;

            if (entry is DirectoryInfo child)
            {
                if (child.Name.ToLowerInvariant() is "data" or "logging" or "mode" or "bin" or "licenses" || !CanRemove(child))
                    return false;
                continue;
            }

            if (entry.Attributes.HasFlag(FileAttributes.ReadOnly) ||
                entry.Name.Equals("Netch.App.exe", StringComparison.OrdinalIgnoreCase))
                return false;

            // A second version may still have assemblies mapped or files open.
            using var handle = File.OpenHandle(entry.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        return true;
    }
}
