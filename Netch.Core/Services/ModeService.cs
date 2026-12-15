using Netch.Controllers;
using Netch.Interfaces;
using Netch.Models;
using Netch.Models.Modes;
using Netch.Utils;

namespace Netch.Services;

public class ModeService
{
    public const string ManifestFileName = ".manifest.json";

    public static readonly ModeService Instance = new();

    public string ModeDirectoryFullName => Path.Combine(Global.NetchDir, "mode");

    public IReadOnlyDictionary<string, string>? LegacyIncludes { get; set; }

    public string GetRelativePath(string fullName)
    {
        var length = ModeDirectoryFullName.Length;
        if (!ModeDirectoryFullName.EndsWith("\\"))
            length++;

        return fullName.Substring(length);
    }

    public string GetFullPath(string relativeName)
    {
        return Path.Combine(ModeDirectoryFullName, relativeName);
    }

    public string GetGroup(Mode mode) => Path.GetDirectoryName(GetRelativePath(mode.FullName)) ?? string.Empty;

    public string GetNewPath(string group, string name)
    {
        var invalidFileNameChars = Path.GetInvalidFileNameChars();
        var parts = group.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Any(part => part is "." or ".." || part.IndexOfAny(invalidFileNameChars) >= 0))
            throw new InvalidDataException(i18N.Translate("Invalid group directory."));

        var directory = Path.Combine([ModeDirectoryFullName, .. parts]);
        var fileName = string.Concat(name.Select(c => invalidFileNameChars.Contains(c) ? '_' : c)).TrimEnd('.', ' ');
        if (fileName.Length == 0)
            fileName = "Mode";

        var path = Path.Combine(directory, fileName + ".json");
        for (var suffix = 2; Path.Exists(path); suffix++)
            path = Path.Combine(directory, $"{fileName} ({suffix}).json");
        return path;
    }

    public void Load(bool completeSceneDefaults = false)
    {
        var modes = ReadModes(ModeDirectoryFullName, LegacyIncludes);
        if (completeSceneDefaults)
            foreach (var mode in modes)
                ModeHelper.CompleteSceneDefaults(mode);
        Global.Modes.Clear();
        Global.Modes.AddRange(modes);
        AppEvents.RaiseModesChanged();
    }

    public IReadOnlyList<(string FileName, Exception Error)> Reload() => Reload(ModeDirectoryFullName);

    internal IReadOnlyList<(string FileName, Exception Error)> Reload(string root)
    {
        var errors = new List<(string FileName, Exception Error)>();
        var modes = ReadModes(root, LegacyIncludes, (file, error) => errors.Add((file, error)));
        foreach (var mode in modes)
            ModeHelper.CompleteSceneDefaults(mode);

        var failedPaths = errors.Select(error => error.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        modes.AddRange(Global.Modes.Where(mode => failedPaths.Contains(mode.FullName)));
        modes.Sort(CompareModes);
        Global.Modes.Clear();
        Global.Modes.AddRange(modes);
        AppEvents.RaiseModesChanged();
        return errors;
    }

    public Mode Reload(Mode mode)
    {
        var index = Global.Modes.FindIndex(current =>
            string.Equals(current.FullName, mode.FullName, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            throw new InvalidOperationException("The mode is no longer loaded.");

        var reloaded = ModeHelper.LoadMode(Global.Modes[index].FullName);
        ModeHelper.CompleteSceneDefaults(reloaded);
        Global.Modes[index] = reloaded;
        Sort();
        return reloaded;
    }

    internal static List<Mode> ReadModes(string root, IReadOnlyDictionary<string, string>? aliases = null,
        Action<string, Exception>? onError = null)
    {
        var modes = new List<Mode>();
        LoadCore(root);
        modes.Sort(CompareModes);
        return modes;

        void LoadCore(string modeDirectory)
        {
            foreach (var directory in Directory.GetDirectories(modeDirectory))
                LoadCore(directory);

            // The marker disables files in this directory; subdirectories are checked separately.
            if (File.Exists(Path.Combine(modeDirectory, Constants.DisableModeDirectoryFileName)))
                return;

            foreach (var file in Directory.GetFiles(modeDirectory))
            {
                if (Path.GetFileName(file).Equals(ManifestFileName, StringComparison.OrdinalIgnoreCase) ||
                    Path.GetExtension(file).ToLowerInvariant() is not (".json" or ".txt"))
                    continue;

                try
                {
                    modes.Add(ModeHelper.LoadMode(file, root, aliases));
                }
                catch (Exception e)
                {
                    Log.Warning(e, "Load mode \"{FileName}\" failed", file);
                    onError?.Invoke(file, e);
                }
            }
        }
    }

    private static int CompareModes(Mode a, Mode b) =>
        string.Compare(a.i18NRemark, b.i18NRemark, StringComparison.Ordinal);

    public void Add(Mode mode)
    {
        if (mode.FullName == null)
            throw new InvalidOperationException();

        mode.WriteFile();
        Global.Modes.Add(mode);
        Sort();
    }

    public void Sort()
    {
        Global.Modes.Sort(CompareModes);
        AppEvents.RaiseModesChanged();
    }

    public static void Delete(Mode mode)
    {
        if (mode.FullName == null)
            throw new ArgumentException(nameof(mode.FullName));

        if (File.Exists(mode.FullName))
            File.Delete(mode.FullName);

        AppEvents.RaiseModeDeleted(mode);
        Global.Modes.Remove(mode);
    }

    public static ModeFeature GetModeFeatures(ModeType type) => type switch
    {
        ModeType.ProcessMode => ModeFeature.SupportIPv6 | ModeFeature.SupportSocks5Auth,
        ModeType.TunMode => ModeFeature.SupportIPv6 | ModeFeature.SupportSocks5Auth,
        ModeType.ShareMode => ModeFeature.SupportSocks5Auth,
        ModeType.WebProxyMode => ModeFeature.SupportIPv6 | ModeFeature.SupportSocks5Auth | ModeFeature.RequireLocalHttpProxy,
        _ => throw new MessageException("Unknown Mode Type")
    };

    public static IModeController GetModeControllerByType(ModeType type, out ushort? port, out string portName)
    {
        port = null;
        portName = string.Empty;
        switch (type)
        {
            case ModeType.ProcessMode:
                return new NFController();
            case ModeType.TunMode:
                return new TUNController();
            case ModeType.ShareMode:
                return new PcapController();
            case ModeType.WebProxyMode:
                return new WebProxyController();
            default:
                Log.Error("Unknown Mode Type \"{Type}\"", (int)type);
                throw new MessageException("Unknown Mode Type");
        }
    }
}
