using Netch.Models;

namespace Netch.Services;

public sealed record SceneRouteGroup(ModeRouteBinding? Binding, IReadOnlyList<string> ModeIds);

public static class SceneRouteGroups
{
    public static IReadOnlyList<SceneRouteGroup> Build(Scene scene, IEnumerable<string> processModeIds)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(processModeIds);

        var processIds = NormalizeIds(processModeIds);
        var grouped = scene.GetEffectiveModeIds().ToLookup(id =>
            processIds.Contains(id) ? NormalizeBinding(scene.ModeRoutes.GetValueOrDefault(id)) : null);

        // Keep the default card even when every mode has its own explicit binding.
        var result = new List<SceneRouteGroup> { new(null, grouped[null].ToArray()) };
        foreach (var group in grouped)
            if (group.Key != null)
                result.Add(new(group.Key, group.ToArray()));
        return result;
    }

    public static void Assign(Scene scene, IEnumerable<string> modeIds, ModeRouteBinding? binding, IReadOnlySet<string> processModeIds)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(modeIds);
        ArgumentNullException.ThrowIfNull(processModeIds);

        var requestedIds = NormalizeIds(modeIds);
        var processIds = NormalizeIds(processModeIds);
        if (requestedIds.Count == 0 || processIds.Count == 0)
            return;

        foreach (var modeId in scene.GetEffectiveModeIds())
        {
            if (!requestedIds.Contains(modeId) || !processIds.Contains(modeId))
                continue;

            if (binding is null)
                scene.ModeRoutes.Remove(modeId);
            else
                scene.ModeRoutes[modeId] = binding;
        }
    }

    public static ModeRouteBinding? NormalizeBinding(ModeRouteBinding? binding)
    {
        var tcp = binding?.Tcp ?? binding?.Default;
        var udp = binding?.Udp ?? binding?.Default;
        if (tcp is null && udp is null)
            return null;
        if (tcp is not null && tcp == udp)
            return new ModeRouteBinding(Default: tcp);
        return new ModeRouteBinding(Tcp: tcp, Udp: udp);
    }

    private static HashSet<string> NormalizeIds(IEnumerable<string> ids) =>
        ids.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
}
