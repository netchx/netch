using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Netch.Models;
using Netch.Models.Modes;
using Netch.Utils;

namespace Netch.Services;

public static class ModeRuleUpgrade
{
    private const string BackupDirectoryName = "mode-v2-migration";
    private const string StateFileName = "state.json";
    private const string StagedDirectoryName = "converted";
    private const string OriginalDirectoryName = "original";

    internal sealed record Bundle(ModeRuleManifest Manifest, Dictionary<string, string> Paths);
    internal sealed record UpgradeState(Dictionary<string, string> Paths, List<string> Created,
        bool HadManifest, bool Committed = false, bool Archived = false);

    public static Task<IReadOnlyDictionary<string, string>?> ApplyAsync() =>
        ApplyAsync(Global.Settings, Global.NetchDir, Path.GetFileName(Configuration.FileFullName),
            () => Configuration.SaveAsync(throwOnError: true));

    internal static async Task<IReadOnlyDictionary<string, string>?> ApplyAsync(
        Setting settings, string root, string settingsFileName, Func<Task> save)
    {
        var modeRoot = Path.Combine(root, "mode");
        var manifestPath = Path.Combine(modeRoot, ModeService.ManifestFileName);
        var dataRoot = Path.Combine(root, "data");
        var backup = Path.Combine(dataRoot, BackupDirectoryName);
        var statePath = Path.Combine(backup, StateFileName);
        var state = Read(statePath, CoreJson.Local.UpgradeState);

        // The settings replacement commits the migration. The journal covers both sides of that write.
        if (state != null && !settings.ModeRulesMigrated)
        {
            if (state.Committed || state.Archived)
            {
                // A recovered settings.json.bak can predate the physical migration.
                if (settings.Scenes == null)
                    InitializeScenes(settings, modeRoot, state.Paths);
                ReplaceScenePaths(settings, state.Paths);
                if (ModeRuleSource.IsLegacy(settings))
                    UseNewSource(settings);
                settings.ModeRulesMigrated = true;
                await save();
            }
            else
            {
                RollBackFiles(state, modeRoot, backup);
                File.Delete(statePath);
                state = null;
            }
        }
        if (state is { Archived: false } && settings.ModeRulesMigrated)
            state = Archive(state, modeRoot, backup);

        if (!ModeRuleSource.IsCurrent(settings) && !ModeRuleSource.IsLegacy(settings))
            return state?.Paths.ToDictionary(StringComparer.OrdinalIgnoreCase);

        var bundle = Read(Path.Combine(root, "bin", ModeRuleSource.UpgradeFileName), CoreJson.Local.Bundle);
        if (bundle == null)
            return state?.Paths.ToDictionary(StringComparer.OrdinalIgnoreCase);

        var aliases = bundle.Paths.ToDictionary(StringComparer.OrdinalIgnoreCase);
        if (state != null)
        {
            foreach (var (oldId, newId) in state.Paths)
                aliases[oldId] = newId;
        }
        if (settings.ModeRulesMigrated)
            return aliases;

        var isLegacySource = ModeRuleSource.IsLegacy(settings);
        ModeRuleManifest? oldManifest = null;
        try { oldManifest = Read(manifestPath, CoreJson.Local.ModeRuleManifest); }
        catch (JsonException ex) { Log.Warning(ex, "Read {Path}", manifestPath); }
        if (!isLegacySource && (oldManifest?.Source == ModeRuleSource.Key ||
            !aliases.Keys.Any(path => File.Exists(Path.Combine(modeRoot, path)))))
            return aliases;

        // An old settings file may have omitted the previously default path.
        settings.ModeRepositoryPath = ModeRuleSource.LegacyDirectory;
        var originalBranch = settings.ModeBranch;
        var originalScenes = settings.Scenes;
        var originalStartup = settings.StartupSceneId;
        var sceneReferences = originalScenes?.Select(scene => (Scene: scene, scene.ModeId, scene.ModeIds, scene.HotRuleModeId,
            Routes: new Dictionary<string, ModeRouteBinding>(scene.ModeRoutes, StringComparer.OrdinalIgnoreCase))).ToArray();
        UpgradeState? prepared = null;
        UpgradeState committed;
        try
        {
            if (originalScenes == null)
                InitializeScenes(settings, modeRoot);

            Directory.CreateDirectory(backup);
            var settingsPath = Path.Combine(dataRoot, settingsFileName);
            if (File.Exists(settingsPath))
                File.Copy(settingsPath, Path.Combine(backup, settingsFileName), overwrite: true);
            var hadManifest = File.Exists(manifestPath);
            if (hadManifest)
                File.Copy(manifestPath, Path.Combine(backup, ModeService.ManifestFileName), overwrite: true);

            var nextManifest = new ModeRuleManifest { Source = ModeRuleSource.Key, Blobs = bundle.Manifest.Blobs };
            var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var created = new List<string>();
            foreach (var (oldId, canonicalId) in aliases)
            {
                var original = Path.Combine(modeRoot, oldId);
                if (!File.Exists(original))
                    continue;

                var matchesBaseline = true;
                Mode mode;
                try
                {
                    mode = ModeHelper.LoadMode(original, modeRoot, onTextRead: dependency =>
                    {
                        matchesBaseline &= ReadUnmodifiedBlob(oldManifest, modeRoot, dependency) != null;
                    });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
                {
                    throw new InvalidDataException($"Could not convert mode {oldId}.", ex);
                }
                var bytes = ModeHelper.SerializeMode(mode);
                var newId = FindTarget(modeRoot, canonicalId, bytes);
                paths.Add(oldId, newId);
                if (!File.Exists(Path.Combine(modeRoot, newId)))
                {
                    var staged = Path.Combine(backup, StagedDirectoryName, newId);
                    WriteBytes(staged, bytes);
                    if (!ModeHelper.SerializeMode(ModeHelper.LoadMode(staged, modeRoot)).AsSpan().SequenceEqual(bytes))
                        throw new InvalidDataException($"Converted mode changed after reloading {oldId}.");
                    created.Add(newId);
                }
                if (matchesBaseline && newId == canonicalId && nextManifest.Blobs.ContainsKey(newId))
                {
                    var blobs = ModeRuleSource.ReadBlobs(Path.Combine(modeRoot, newId));
                    nextManifest.Blobs[newId] = blobs.Normalized ?? blobs.Raw ?? ModeRuleSource.GitBlobId(bytes);
                }
            }

            // Same-path JSON entries can also have a pending official update from their old baseline.
            if (oldManifest != null && IsLegacyManifest(oldManifest))
            {
                foreach (var path in oldManifest.Blobs.Keys)
                    if (nextManifest.Blobs.ContainsKey(path) && !paths.ContainsValue(path) &&
                        ReadUnmodifiedBlob(oldManifest, modeRoot, Path.Combine(modeRoot, path)) is { } baseline)
                        nextManifest.Blobs[path] = baseline;
            }

            committed = new UpgradeState(paths, created, hadManifest);
            Write(statePath, committed, CoreJson.Local.UpgradeState);
            prepared = committed;
            foreach (var relative in created)
            {
                var target = Path.Combine(modeRoot, relative);
                var bytes = File.ReadAllBytes(Path.Combine(backup, StagedDirectoryName, relative));
                WriteBytes(target, bytes, overwrite: false);
            }
            Write(manifestPath, nextManifest, CoreJson.Local.ModeRuleManifest);

            ReplaceScenePaths(settings, paths);
            UseNewSource(settings);
            settings.ModeRulesMigrated = true;
            await save();
        }
        catch (Exception ex)
        {
            settings.ModeBranch = originalBranch;
            settings.ModeRepositoryPath = ModeRuleSource.LegacyDirectory;
            settings.ModeRulesMigrated = false;
            settings.Scenes = originalScenes;
            settings.StartupSceneId = originalStartup;
            if (sceneReferences != null)
                foreach (var entry in sceneReferences)
                {
                    entry.Scene.ModeId = entry.ModeId;
                    entry.Scene.ModeIds = entry.ModeIds;
                    entry.Scene.HotRuleModeId = entry.HotRuleModeId;
                    entry.Scene.ModeRoutes = entry.Routes;
                }
            if (prepared != null)
            {
                RollBackFiles(prepared, modeRoot, backup);
                File.Delete(statePath);
            }
            Log.Warning(ex, "Built-in mode migration will retry on the next launch");
            return null;
        }

        state = Archive(committed, modeRoot, backup);
        foreach (var (oldId, newId) in state.Paths)
            aliases[oldId] = newId;
        return aliases;
    }

    private static void UseNewSource(Setting settings)
    {
        settings.ModeBranch = ModeRuleSource.Branch;
        settings.ModeRepositoryPath = ModeRuleSource.Directory;
    }

    private static void ReplaceScenePaths(Setting settings, IReadOnlyDictionary<string, string> paths)
    {
        foreach (var scene in settings.Scenes ?? [])
            foreach (var (oldId, newId) in paths)
                scene.ReplaceModeId(oldId, newId);
    }

    private static void InitializeScenes(Setting settings, string modeRoot, IReadOnlyDictionary<string, string>? aliases = null)
    {
        var modes = ModeService.ReadModes(modeRoot, aliases);
        SceneService.Initialize(settings, modes, mode => Path.GetRelativePath(modeRoot, mode.FullName));
    }

    private static bool IsLegacyManifest(ModeRuleManifest? manifest) =>
        string.Equals(manifest?.Source, ModeRuleSource.Repository + "/v2/" + ModeRuleSource.LegacyDirectory, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(manifest?.Source, ModeRuleSource.Repository + "/main/" + ModeRuleSource.LegacyDirectory, StringComparison.OrdinalIgnoreCase);

    private static string? ReadUnmodifiedBlob(ModeRuleManifest? manifest, string modeRoot, string file)
    {
        if (manifest == null || !IsLegacyManifest(manifest) ||
            !manifest.Blobs.TryGetValue(Path.GetRelativePath(modeRoot, file), out var baseline))
            return null;
        var blobs = ModeRuleSource.ReadBlobs(file);
        return blobs.Matches(baseline) ? blobs.Normalized : null;
    }

    private static string FindTarget(string modeRoot, string canonicalId, byte[] bytes)
    {
        var stem = Path.ChangeExtension(canonicalId, null);
        var target = canonicalId;
        for (var number = 1; File.Exists(Path.Combine(modeRoot, target)); number++)
        {
            try
            {
                var mode = ModeHelper.LoadMode(Path.Combine(modeRoot, target), modeRoot);
                if (ModeHelper.SerializeMode(mode).AsSpan().SequenceEqual(bytes))
                    return target;
            }
            catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException)
            {
                Log.Debug(ex, "Preserving existing mode {Path} during migration", target);
            }
            target = $"{stem} (legacy{(number == 1 ? "" : $" {number}")}).json";
        }
        return target;
    }

    private static UpgradeState Archive(UpgradeState state, string modeRoot, string backup)
    {
        var statePath = Path.Combine(backup, StateFileName);
        if (!state.Committed)
        {
            state = state with { Committed = true };
            Write(statePath, state, CoreJson.Local.UpgradeState);
        }
        foreach (var (oldId, newId) in state.Paths)
        {
            var source = Path.Combine(modeRoot, oldId);
            if (!File.Exists(source))
                continue;
            if (!File.Exists(Path.Combine(modeRoot, newId)))
                throw new FileNotFoundException("The migrated mode is missing.", newId);
            var destination = Path.Combine(backup, OriginalDirectoryName, oldId);
            Directory.GetParent(destination)?.Create();
            File.Move(source, destination);
        }
        var archived = state with { Archived = true };
        Write(statePath, archived, CoreJson.Local.UpgradeState);
        foreach (var relative in state.Created)
            File.Delete(Path.Combine(backup, StagedDirectoryName, relative));
        return archived;
    }

    private static void RollBackFiles(UpgradeState state, string modeRoot, string backup)
    {
        foreach (var relative in state.Created)
        {
            var target = Path.Combine(modeRoot, relative);
            if (File.Exists(target) && File.ReadAllBytes(target).AsSpan()
                .SequenceEqual(File.ReadAllBytes(Path.Combine(backup, StagedDirectoryName, relative))))
                File.Delete(target);
        }

        var manifest = Path.Combine(modeRoot, ModeService.ManifestFileName);
        if (state.HadManifest)
        {
            var original = File.ReadAllBytes(Path.Combine(backup, ModeService.ManifestFileName));
            if (!File.Exists(manifest) || !File.ReadAllBytes(manifest).AsSpan().SequenceEqual(original))
                WriteBytes(manifest, original);
        }
        else
        {
            File.Delete(manifest);
        }
    }

    private static T? Read<T>(string path, JsonTypeInfo<T> type) where T : class =>
        File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), type) : null;

    private static void Write<T>(string path, T value, JsonTypeInfo<T> type) =>
        WriteBytes(path, JsonSerializer.SerializeToUtf8Bytes(value, type));

    private static void WriteBytes(string path, byte[] bytes, bool overwrite = true)
    {
        Directory.GetParent(path)?.Create();
        var temp = path + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
