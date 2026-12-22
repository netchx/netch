using Netch.Models;
using Netch.Models.Modes;
using Netch.Utils;

namespace Netch.Services;

public static class SceneService
{
    public static List<Scene> Scenes => Global.Settings.Scenes ?? throw new InvalidOperationException($"{nameof(SceneService)}.{nameof(Initialize)} has not run");

    /// <summary>
    ///     On the first start, migrates legacy <see cref="Setting.Profiles" /> into scenes. Needs servers and modes loaded.
    /// </summary>
    /// <returns>True when scenes were created and the configuration should be saved.</returns>
    public static bool Initialize() => Initialize(Global.Settings, Global.Modes, GetModeId);

    internal static bool Initialize(Setting settings, IReadOnlyList<Mode> modes, Func<Mode, string> getModeId)
    {
        if (settings.Scenes != null)
        {
            foreach (var scene in settings.Scenes)
            {
                scene.Icon = SceneIcon.NormalizeKey(scene.Icon);
                scene.NormalizeModes();
            }
            return false;
        }

        var scenes = settings.Profiles.OrderBy(p => p.Index).Select(profile =>
        {
            var server = settings.Server.FirstOrDefault(s => s.Remarks == profile.ServerRemark);
            var mode = modes.FirstOrDefault(m => m.Remark.Any(r => r.Value == profile.ModeRemark));
            var name = profile.ProfileName.IsNullOrWhiteSpace() ? profile.ModeRemark : profile.ProfileName;
            return CreateScene(name, mode, server, getModeId);
        }).ToList();
        settings.Scenes = scenes;
        var hasSelection = settings.ServerComboBoxSelectedIndex >= 0 || settings.ModeComboBoxSelectedIndex >= 0;
        if (settings.Server.Count == 0 || modes.Count == 0 || (!settings.StartWhenOpened && !hasSelection))
            return true;

        var server = settings.Server[LegacySelectionIndex(settings.ServerComboBoxSelectedIndex, settings.Server.Count)];
        var mode = modes[LegacySelectionIndex(settings.ModeComboBoxSelectedIndex, modes.Count)];
        var modeId = getModeId(mode);
        var selected = scenes.Find(scene => scene.ServerId == server.Id &&
            scene.GetEffectiveModeIds().Count == 1 &&
            scene.UsesMode(modeId));
        if (selected == null)
        {
            selected = CreateScene(mode.i18NRemark.ValueOrDefault() ?? Path.GetFileNameWithoutExtension(modeId), mode, server, getModeId);
            scenes.Add(selected);
        }

        settings.StartupSceneId = selected.Id;
        return true;
    }

    private static int LegacySelectionIndex(int index, int count) => index >= 0 && index < count ? index : 0;

    private static Scene CreateScene(string name, Mode? mode, Server? server, Func<Mode, string> getModeId)
    {
        var scene = new Scene
        {
            Name = name,
            Icon = mode?.Type switch
            {
                ModeType.TunMode => SceneIcon.Globe,
                ModeType.WebProxyMode => SceneIcon.Globe,
                ModeType.ShareMode => SceneIcon.Console,
                _ => SceneIcon.Gamepad
            },
            ServerId = server?.Id ?? string.Empty
        };
        scene.SetModeIds(mode == null ? Array.Empty<string>() : [getModeId(mode)]);
        return scene;
    }

    public static string GetModeId(Mode mode) => ModeService.Instance.GetRelativePath(mode.FullName);

    public static Mode? FindMode(Scene scene) => FindModes(scene).FirstOrDefault();

    public static IReadOnlyList<Mode> FindModes(Scene scene) => FindModes(scene, out _);

    public static IReadOnlyList<Mode> FindModes(Scene scene, out int requestedCount)
    {
        var ids = scene.GetEffectiveModeIds();
        requestedCount = ids.Count;
        if (ids.Count == 0)
            return Array.Empty<Mode>();

        var modes = new List<Mode>(ids.Count);
        foreach (var id in ids)
        {
            var found = Global.Modes.FirstOrDefault(m => string.Equals(GetModeId(m), id, StringComparison.OrdinalIgnoreCase));
            if (found != null)
                modes.Add(found);
        }

        return modes;
    }

    public static IReadOnlyList<string> FindMissingModeIds(Scene scene)
    {
        var ids = scene.GetEffectiveModeIds();
        if (ids.Count == 0)
            return Array.Empty<string>();

        var missing = new List<string>();
        foreach (var id in ids)
        {
            if (!Global.Modes.Any(m => string.Equals(GetModeId(m), id, StringComparison.OrdinalIgnoreCase)))
                missing.Add(id);
        }

        return missing;
    }

    public static IReadOnlyList<SceneRouteGroup> RouteGroups(Scene scene, IReadOnlyList<Mode> modes) =>
        SceneRouteGroups.Build(scene, modes.Where(m => m.Type == ModeType.ProcessMode)
            .Select(GetModeId));

    public static bool HasValidModes(Scene scene)
    {
        var modes = FindModes(scene, out var requestedCount);
        return requestedCount > 0 && modes.Count == requestedCount;
    }

    public static IReadOnlyDictionary<string, int> CountNodeReferences()
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var scene in Scenes)
            foreach (var id in scene.GetReferencedServerIds())
                counts[id] = counts.GetValueOrDefault(id) + 1;
        return counts;
    }

    public static IReadOnlyDictionary<string, int> CountModeReferences()
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var scene in Scenes)
        {
            foreach (var id in scene.GetEffectiveModeIds().Union(scene.ModeRoutes.Keys, StringComparer.OrdinalIgnoreCase))
                counts[id] = counts.GetValueOrDefault(id) + 1;
        }
        return counts;
    }

    public static bool ReferencesMode(Scene scene, string? modeId) =>
        scene.UsesMode(modeId) ||
        (!string.IsNullOrWhiteSpace(modeId) && scene.ModeRoutes.ContainsKey(modeId.Trim()));

    public static Server? FindServer(Scene scene) => string.IsNullOrEmpty(scene.ServerId)
        ? null
        : Global.Settings.Server.FirstOrDefault(s => s.Id == scene.ServerId);
}
