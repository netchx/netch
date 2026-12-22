using System.Text.Json.Serialization;

namespace Netch.Models;

/// <summary>
///     Ordered modes, a default node and optional per-protocol routes. Replaces <see cref="Profile" />.
/// </summary>
public class Scene
{
    private Dictionary<string, ModeRouteBinding> _modeRoutes = new(StringComparer.OrdinalIgnoreCase);

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = string.Empty;

    public string Icon { get; set; } = SceneIcon.Default;

    /// <summary>Primary mode file path relative to the mode directory. Kept for backward compatibility.</summary>
    public string ModeId { get; set; } = string.Empty;

    /// <summary>Ordered mode file paths relative to the mode directory.</summary>
    public List<string> ModeIds { get; set; } = new();

    /// <summary>Scene-specific incremental process mode created by hot-rule persistence.</summary>
    public string? HotRuleModeId { get; set; }

    /// <summary><see cref="Server.Id" /> of the node.</summary>
    public string ServerId { get; set; } = string.Empty;

    public string? PreProxyServerId { get; set; }

    public RouteTarget? TcpRoute { get; set; }

    public RouteTarget? UdpRoute { get; set; }

    public RouteTarget? DnsRoute { get; set; }

    public Dictionary<string, ModeRouteBinding> ModeRoutes
    {
        get => _modeRoutes;
        set => _modeRoutes = CopyModeRoutes(value);
    }

    [JsonIgnore]
    public bool HasCustomRoutes => HasSceneRoutes || ModeRoutes.Values.Any(HasRouteOverride);

    [JsonIgnore]
    public bool HasSceneRoutes =>
        !string.IsNullOrWhiteSpace(PreProxyServerId) ||
        TcpRoute is not null ||
        UdpRoute is not null ||
        DnsRoute is not null;

    public string? Hotkey { get; set; }

    public bool PinnedToTray { get; set; }

    public DateTime? LastUsed { get; set; }

    public RouteTarget ResolveRoute(string? modeId, bool udp)
    {
        if (!string.IsNullOrWhiteSpace(modeId) &&
            ModeRoutes.TryGetValue(modeId.Trim(), out var binding) &&
            binding is not null)
        {
            var modeRoute = udp ? binding.Udp : binding.Tcp;
            if (modeRoute is not null)
                return modeRoute;
            if (binding.Default is not null)
                return binding.Default;
        }

        var sceneRoute = udp ? UdpRoute : TcpRoute;
        if (sceneRoute is not null)
            return sceneRoute;

        return new RouteTarget(ServerId ?? string.Empty, PreProxyServerId);
    }

    // Deletion prompts count all stored references. Editing and running use only
    // the active groups, so an unused binding cannot block its own repair.
    public IEnumerable<string> GetReferencedServerIds(IEnumerable<ModeRouteBinding?>? bindings = null)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        AddId(ServerId);
        AddId(PreProxyServerId);
        AddTarget(TcpRoute);
        AddTarget(UdpRoute);
        AddTarget(DnsRoute);
        foreach (var binding in bindings ?? ModeRoutes.Values)
        {
            if (binding == null) continue;
            AddTarget(binding.Default);
            AddTarget(binding.Tcp);
            AddTarget(binding.Udp);
        }
        return ids;

        void AddId(string? id)
        {
            if (!string.IsNullOrWhiteSpace(id)) ids.Add(id);
        }

        void AddTarget(RouteTarget? target)
        {
            AddId(target?.ServerId);
            AddId(target?.PreProxyServerId);
        }
    }

    public bool HasSameRoutes(Scene other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (ServerId != other.ServerId ||
            PreProxyServerId != other.PreProxyServerId ||
            TcpRoute != other.TcpRoute ||
            UdpRoute != other.UdpRoute ||
            DnsRoute != other.DnsRoute)
        {
            return false;
        }

        var routeCount = 0;
        foreach (var (modeId, binding) in ModeRoutes)
        {
            if (!HasRouteOverride(binding))
                continue;

            routeCount++;
            if (!other.ModeRoutes.TryGetValue(modeId, out var otherBinding) ||
                !HasRouteOverride(otherBinding) ||
                binding != otherBinding)
            {
                return false;
            }
        }

        return routeCount == other.ModeRoutes.Values.Count(HasRouteOverride);
    }

    public IReadOnlyList<string> GetEffectiveModeIds()
    {
        var source = ModeIds is { Count: > 0 }
            ? (IEnumerable<string>)ModeIds
            : string.IsNullOrWhiteSpace(ModeId) ? Array.Empty<string>() : [ModeId];

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in source)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var trimmed = raw.Trim();
            if (seen.Add(trimmed))
                result.Add(trimmed);
        }

        if (result.Count == 0 && !string.IsNullOrWhiteSpace(ModeId))
            result.Add(ModeId.Trim());

        return result;
    }

    public void ApplyEdits(Scene draft)
    {
        Name = draft.Name;
        Icon = draft.Icon;
        ServerId = draft.ServerId;
        PreProxyServerId = draft.PreProxyServerId;
        TcpRoute = draft.TcpRoute;
        UdpRoute = draft.UdpRoute;
        DnsRoute = draft.DnsRoute;
        ModeRoutes = draft.ModeRoutes;
        PinnedToTray = draft.PinnedToTray;
        Hotkey = draft.Hotkey;
        HotRuleModeId = draft.HotRuleModeId;
        SetModeIds(draft.GetEffectiveModeIds());
    }

    public void NormalizeModes()
    {
        SetModeIds(GetEffectiveModeIds());
        _modeRoutes = CopyModeRoutes(_modeRoutes);
    }

    public void SetModeIds(IEnumerable<string> modeIds)
    {
        ArgumentNullException.ThrowIfNull(modeIds);

        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in modeIds)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var trimmed = raw.Trim();
            if (seen.Add(trimmed))
                normalized.Add(trimmed);
        }

        ModeIds = normalized;
        ModeId = normalized.Count > 0 ? normalized[0] : string.Empty;

        if (string.IsNullOrWhiteSpace(HotRuleModeId))
        {
            HotRuleModeId = null;
        }
        else
        {
            var trimmedOverlay = HotRuleModeId.Trim();
            HotRuleModeId = seen.Contains(trimmedOverlay) ? trimmedOverlay : null;
        }
    }

    public bool UsesMode(string? modeId) =>
        !string.IsNullOrWhiteSpace(modeId) &&
        GetEffectiveModeIds().Any(id => string.Equals(id, modeId.Trim(), StringComparison.OrdinalIgnoreCase));

    public bool AddModeId(string modeId)
    {
        if (string.IsNullOrWhiteSpace(modeId))
            return false;

        var trimmed = modeId.Trim();
        var current = GetEffectiveModeIds().ToList();
        if (current.Any(id => string.Equals(id, trimmed, StringComparison.OrdinalIgnoreCase)))
            return false;

        current.Add(trimmed);
        SetModeIds(current);
        return true;
    }

    public bool ReplaceModeId(string oldId, string newId)
    {
        if (string.IsNullOrWhiteSpace(oldId) || string.IsNullOrWhiteSpace(newId))
            return false;

        var oldTrimmed = oldId.Trim();
        var newTrimmed = newId.Trim();
        var current = GetEffectiveModeIds();
        var replaced = false;
        var updated = new List<string>(current.Count);
        foreach (var id in current)
        {
            if (string.Equals(id, oldTrimmed, StringComparison.OrdinalIgnoreCase))
            {
                updated.Add(newTrimmed);
                replaced = true;
            }
            else
            {
                updated.Add(id);
            }
        }

        var routesReplaced = false;
        if (ModeRoutes.TryGetValue(oldTrimmed, out var routeBinding))
        {
            ModeRoutes.Remove(oldTrimmed);
            if (routeBinding is not null)
                ModeRoutes[newTrimmed] = routeBinding;
            routesReplaced = true;
        }

        if (!replaced && !routesReplaced)
            return false;

        if (replaced)
        {
            var previousOverlay = HotRuleModeId;
            SetModeIds(updated);
            if (!string.IsNullOrWhiteSpace(previousOverlay) &&
                string.Equals(previousOverlay.Trim(), oldTrimmed, StringComparison.OrdinalIgnoreCase))
            {
                HotRuleModeId = newTrimmed;
            }
        }

        return true;
    }

    public Scene Duplicate(string name)
    {
        var modeIds = GetEffectiveModeIds().ToList();
        return new()
        {
            Name = name,
            Icon = Icon,
            ModeId = modeIds.FirstOrDefault() ?? string.Empty,
            ModeIds = modeIds,
            ServerId = ServerId,
            PreProxyServerId = PreProxyServerId,
            TcpRoute = TcpRoute,
            UdpRoute = UdpRoute,
            DnsRoute = DnsRoute,
            ModeRoutes = ModeRoutes,
            PinnedToTray = PinnedToTray
        };
    }

    private static Dictionary<string, ModeRouteBinding> CopyModeRoutes(
        IEnumerable<KeyValuePair<string, ModeRouteBinding>>? routes)
    {
        var copy = new Dictionary<string, ModeRouteBinding>(StringComparer.OrdinalIgnoreCase);
        if (routes is null)
            return copy;

        foreach (var (rawId, binding) in routes)
        {
            if (string.IsNullOrWhiteSpace(rawId) || binding is null)
                continue;

            copy[rawId.Trim()] = binding;
        }

        return copy;
    }

    private static bool HasRouteOverride(ModeRouteBinding? binding) =>
        binding is not null && (binding.Default is not null || binding.Tcp is not null || binding.Udp is not null);
}
