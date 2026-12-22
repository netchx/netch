using Netch.Controllers;
using Netch.Enums;
using Netch.Models;
using Netch.Models.Modes;
using Netch.Models.Modes.ProcessMode;
using Netch.Servers;
using Netch.Utils;

namespace Netch.Services;

public sealed record SceneOutbound(int Id, Server Server, Server? Front, bool RequiresUdp);
public sealed record ProcessRoute(int ModeId, Redirector Mode, int TcpRoute, int UdpRoute, bool IsOverlay);

/// <summary>Session-local route IDs start at one. Zero means explicit direct traffic.</summary>
public sealed record SceneRoutePlan(IReadOnlyList<SceneOutbound> Outbounds, int TcpRoute, int UdpRoute,
    int DnsRoute, IReadOnlyList<ProcessRoute> Processes)
{
    public string? CorePath { get; init; }

    internal bool CanHandleNewProcess(string pattern) =>
        Processes.Count <= 1 || UdpRoute == 0 || Outbounds[UdpRoute - 1].RequiresUdp ||
        !Processes.Any(p => p.Mode.FilterUDP ?? Global.Settings.Redirector.FilterUDP) ||
        Processes.Any(p => p.Mode.Handle.Contains(pattern, StringComparer.OrdinalIgnoreCase));

    public static SceneRoutePlan Build(Scene scene, IReadOnlyList<Mode> modes, IReadOnlyList<Server> servers)
    {
        var composition = ModeComposer.Compose(modes, independentProcessRoutes: true);
        var ids = scene.GetEffectiveModeIds();
        if (ids.Count != modes.Count || composition.SourceModes.Count != modes.Count)
            throw new MessageException(i18N.Translate("One or more modes in this scene no longer exist. Edit the scene to update its modes."));

        var nodes = new Dictionary<string, Server>(StringComparer.Ordinal);
        foreach (var node in servers)
            nodes.TryAdd(node.Id, node);

        var paths = new List<SceneOutbound>();
        var assigned = new Dictionary<RouteTarget, int>();
        var processes = new List<ProcessRoute>();
        string? corePath = null;
        bool coreChosen = false;

        Server Find(string id, string label)
        {
            if (string.IsNullOrWhiteSpace(id) || !nodes.TryGetValue(id, out var node))
                throw new MessageException(i18N.TranslateFormat("{0}: a referenced node is missing. Edit this route.", label));
            return node;
        }

        void CheckCore(Server node, string label)
        {
            var core = CoreSelector.ResolveProbeCore(node);
            if (core.Kind != CoreSelector.CoreKind.Mihomo ||
                !CustomCoreHelper.SupportsMode(node.ConfigType, CustomCoreMode.MihomoConfig) ||
                coreChosen && !string.Equals(corePath, core.CustomExecutablePath, StringComparison.OrdinalIgnoreCase))
                throw new MessageException(i18N.TranslateFormat("{0}: {1} must use the same Mihomo core as the other routes.", label, node.Remarks));
            if (ServerValidator.ValidateLegacyMux(node) is { } muxError)
                throw new MessageException($"{label} · {node.Remarks}: {i18N.Translate(muxError)}");
            corePath = core.CustomExecutablePath;
            coreChosen = true;
        }

        int Add(RouteTarget target, string label, bool udp)
        {
            if (target.IsDirect)
            {
                if (!string.IsNullOrEmpty(target.PreProxyServerId))
                    throw new MessageException(i18N.TranslateFormat("{0}: direct traffic cannot use a front proxy.", label));
                return 0;
            }

            var server = Find(target.ServerId, label);
            var front = string.IsNullOrEmpty(target.PreProxyServerId) ? null :
                Find(target.PreProxyServerId, label + " · " + i18N.Translate("Front proxy"));
            if (front == server)
                throw new MessageException(i18N.TranslateFormat("{0}: choose different front and exit nodes.", label));
            if (udp && !MainController.ServerSupportsUdp(server))
                throw new MessageException(i18N.TranslateFormat("{0}: {1} cannot relay UDP.", label, server.Remarks));
            if (front != null && NeedsDatagramTransport(server, udp) && !MainController.ServerSupportsUdp(front))
                throw new MessageException(i18N.TranslateFormat("{0}: {1} cannot relay UDP.", label, front.Remarks));

            if (assigned.TryGetValue(target, out var found))
            {
                if (udp && !paths[found - 1].RequiresUdp)
                    paths[found - 1] = paths[found - 1] with { RequiresUdp = true };
                return found;
            }

            CheckCore(server, label);
            if (front != null)
                CheckCore(front, label);
            var id = paths.Count + 1;
            paths.Add(new(id, server, front, udp));
            assigned.Add(target, id);
            return id;
        }

        Find(scene.ServerId, scene.Name);
        var tcp = Add(scene.ResolveRoute(null, false), "TCP", false);
        var udp = Add(scene.ResolveRoute(null, true), "UDP",
            composition.EffectiveTunMode != null || composition.EffectiveShareMode != null);
        if (composition.EffectiveTunMode != null && (tcp == 0 || udp == 0))
            throw new MessageException(i18N.Translate("Use TUN bypass rules for direct traffic to avoid a routing loop."));

        var defaults = Global.Settings.Redirector;
        var dns = 0;
        if (composition.EffectiveProcessMode is { } pm &&
            (pm.FilterDNS ?? defaults.FilterDNS) && (pm.DNSProxy ?? defaults.DNSProxy))
        {
            dns = Add(scene.DnsRoute ?? scene.ResolveRoute(null, true), "DNS", true);
            if (dns == 0 && scene.DnsRoute == null)
                throw new MessageException(i18N.Translate("Choose a UDP-capable DNS route or disable DNS proxying."));
        }

        for (var i = 0; i < modes.Count; i++)
        {
            if (modes[i] is not Redirector mode)
                continue;
            var name = mode.i18NRemark;
            var tcpId = (mode.FilterTCP ?? defaults.FilterTCP) ? Add(scene.ResolveRoute(ids[i], false), name + " · TCP", false) : 0;
            var udpId = (mode.FilterUDP ?? defaults.FilterUDP) ? Add(scene.ResolveRoute(ids[i], true), name + " · UDP", true) : 0;
            processes.Add(new(i + 1, mode, tcpId, udpId,
                string.Equals(ids[i], scene.HotRuleModeId, StringComparison.OrdinalIgnoreCase)));
        }

        var bindings = processes.Select(p => SceneRouteGroups.NormalizeBinding(
            scene.ModeRoutes.GetValueOrDefault(ids[p.ModeId - 1])));
        foreach (var id in scene.GetReferencedServerIds(bindings))
            Find(id, scene.Name);

        // A new process in a multi-mode scene uses the default route even when all
        // current modes override UDP. Its port must already be listening.
        if (udp > 0 && processes.Count > 1 && processes.Any(p => p.Mode.FilterUDP ?? defaults.FilterUDP))
        {
            var path = paths[udp - 1];
            if (!path.RequiresUdp && MainController.ServerSupportsUdp(path.Server) &&
                (path.Front == null || !NeedsDatagramTransport(path.Server, true) || MainController.ServerSupportsUdp(path.Front)))
                paths[udp - 1] = path with { RequiresUdp = true };
        }

        return new(paths, tcp, udp, dns, processes) { CorePath = corePath };
    }

    private static bool NeedsDatagramTransport(Server server, bool udp) =>
        !server.SupportsTcpPreScreen() ||
        udp && server.ProtoExtra.Uot != true &&
            server.ConfigType is EConfigType.SOCKS or EConfigType.Shadowsocks or EConfigType.ShadowsocksR;
}
