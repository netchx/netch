using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Netch.Interfaces;
using Netch.Models;
using Netch.Models.Modes;
using Netch.Models.Modes.ProcessMode;
using Netch.Servers;
using Netch.Services;
using Netch.Utils;

namespace Netch.Controllers;

internal sealed record WDSocksRoute(string[] Programs, ushort TcpPort, ushort UdpPort, int ModeId,
    string[] Include, string[] Exclude, bool TcpDirect, bool UdpDirect);
internal sealed record WDSocksRules(WDSocksRoute[] Routes, string[] Bypass, bool Parent, bool AllDestinations,
    string? Dns, ushort DnsPort, bool DnsInScope, bool DnsOnly, bool DnsProxy, bool Tcp, bool Udp, bool Icmp,
    int IcmpDelay, bool Loopback, bool Intranet, bool Unmatched);
internal sealed record WDSocksCommand(ulong Id, string Method, ulong Arg, WDSocksRules? Rules);

public sealed class WinDivertController : IModeController, IProcessSession
{
    private static readonly ConcurrentDictionary<string, WinDivertGuard> Guards = new();
    private readonly HotRuleOverlay _savedRouteRules = new();
    private WinDivertProcess? _helper;
    private SceneRoutePlan? _plan;
    private IReadOnlyDictionary<int, ushort>? _ports;
    private SocksServer? _server;
    private string? _core;
    private bool _tracking;
    private ulong _eventCursor;
    public ushort ListenerPort { get; private set; }
    public Redirector? CurrentMode { get; private set; }
    public string Name => "WinDivert";
    public ModeFeature Features => ModeService.GetModeFeatures(ModeType.ProcessMode);
    internal WinDivertTraffic? Traffic => _helper?.Traffic;
    public bool IsRunning => _helper?.IsRunning == true;
    public Task ForwardingEnded => _helper?.ForwardingEnded ?? Task.CompletedTask;
    internal Task Completion => _helper?.Completion ?? Task.CompletedTask;
    public bool ProtectionConfirmed => _helper?.ProtectionConfirmed == true;

    public Task StartAsync(SocksServer server, Mode mode) =>
        StartAsync(server, mode, null, null, CancellationToken.None);

    internal async Task StartAsync(SocksServer server, Mode mode, SceneRoutePlan? plan,
        IReadOnlyDictionary<int, ushort>? ports, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (mode is not Redirector process || Global.Settings.Redirector.Driver != ProcessDriver.WinDivert)
            throw new MessageException(i18N.Translate("Unknown process driver."));

        _server = server;
        _plan = plan;
        _ports = ports;
        _core = (MainController.ServerController as Guard)?.ExecutablePath;
        CurrentMode = process;
        var tracker = ConnectionTrackerService.Instance;
        var check = Snapshot(tracker.PendingHotRules);
        if (plan == null && !IPAddress.TryParse(server.Address, out _))
        {
            var ip = await server.AutoResolveHostnameAsync().WaitAsync(token);
            server = new SocksServer(ip, (ushort)server.Port, server.Username ?? "", server.Password ?? "");
        }
        var listener = ResolveListener(check, server, ports);
        if (ProcessDriverPolicy.UnavailableReason(ProcessDriver.WinDivert) is { } reason)
            throw new MessageException(reason);

        ListenerPort = ChoosePort(listener.Port, ports);
        var helper = new WinDivertProcess(listener, check.Networks, ListenerPort);
        if (Interlocked.CompareExchange(ref _helper, helper, null) != null)
            throw new InvalidOperationException("WDSocks session already started.");

        var info = StartInfo(check, listener, _core, helper.SessionId, ports, ListenerPort);
        try
        {
            await helper.StartAsync(info, token);
            token.ThrowIfCancellationRequested();
            // Never release another program's guard. A replacement has already
            // installed its SOCKET, FLOW and NETWORK handles before READY.
            foreach (var guard in Guards.Values)
            {
                if (!helper.IsRunning)
                    throw new MessageException(i18N.Translate("WDSocks exited unexpectedly."));
                await guard.ReleaseProtectionAsync();
                Guards.TryRemove(guard.SessionId, out _);
            }
            tracker.OnWinDivertStarted(this, process);
            _tracking = true;
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    internal static ushort ChoosePort(int upstream, IReadOnlyDictionary<int, ushort>? ports = null)
    {
        var preferred = EnvironmentChecker.WinDivertPort;
        if (preferred != upstream && ports?.Values.Contains(preferred) != true &&
            DefaultEnvironmentProbe.Instance.IsTcpPortFree(preferred))
            return preferred;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp)
            {
                DualMode = true, ExclusiveAddressUse = true
            };
            socket.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
            var port = (ushort)(socket.LocalEndPoint as IPEndPoint ?? throw new InvalidOperationException()).Port;
            if (port != upstream && ports?.Values.Contains(port) != true)
                return port;
        }
        throw new MessageException(i18N.Translate("The SOCKS5 route listener is unavailable."));
    }

    internal static SocksServer ResolveListener(WinDivertCheck check, SocksServer server, IReadOnlyDictionary<int, ushort>? ports)
    {
        if (!check.RulesCompatible || check.Networks.Count == 0)
            throw new MessageException(string.Join("\n", check.TrafficConflicts.Concat(check.DnsConflicts)));
        // Route 0 is an explicit DIRECT choice, null uses the main listener.
        var first = check.Groups.SelectMany(g => new[] { g.TcpRoute, g.UdpRoute }).Append(check.DnsRoute)
            .FirstOrDefault(id => id > 0);
        if (first is > 0)
            server = new SocksServer(IPAddress.Loopback.ToString(), Port(first, ports));
        var failures = new List<string>();
        var endpoint = ProcessDriverPolicy.CheckEndpoint(server, check.Networks, failures, check.AllDestinations);
        if (endpoint == null || failures.Count > 0)
            throw new MessageException(string.Join("\n", failures));
        return new SocksServer(endpoint.Address.ToString(), (ushort)endpoint.Port, server.Username ?? "", server.Password ?? "");
    }

    private static ushort Port(int? id, IReadOnlyDictionary<int, ushort>? ports)
    {
        if (id is null or 0)
            return 0;
        return id > 0 && ports != null && ports.TryGetValue(id.Value, out var port) && port > 0
            ? port : throw new MessageException(i18N.Translate("The SOCKS5 route listener is unavailable."));
    }

    private static WDSocksRules Rules(WinDivertCheck check, string? core, IReadOnlyDictionary<int, ushort>? ports, ushort listenerPort)
    {
        if (!check.RulesCompatible || check.Networks.Count == 0)
            throw new MessageException(string.Join("\n", check.TrafficConflicts.Concat(check.DnsConflicts)));
        if (ports?.Values.Contains(listenerPort) == true)
            throw new MessageException(i18N.Translate("The SOCKS5 route listener is unavailable."));
        var routes = check.Groups.Select(g => new WDSocksRoute(g.Programs, Port(g.TcpRoute, ports), Port(g.UdpRoute, ports),
            g.ModeId, g.Include ?? [], g.Exclude ?? [], g.TcpRoute == 0, g.UdpRoute == 0)).ToArray();
        return new(routes, check.Exclusions(core).ToArray(), check.Parent, check.AllDestinations,
            check.Dns?.ToString(), Port(check.DnsRoute, ports), check.DnsInScope, check.DnsOnly, check.DnsProxy,
            check.Tcp, check.Udp, check.Icmp, check.IcmpDelay, check.Loopback, check.Intranet,
            ConnectionTrackerService.Instance.TrackUnmatched);
    }

    internal static ProcessStartInfo StartInfo(WinDivertCheck check, SocksServer listener, string? core, string sessionId,
        IReadOnlyDictionary<int, ushort>? ports = null, ushort listenerPort = EnvironmentChecker.WinDivertPort)
    {
        if (!check.RulesCompatible || check.Networks.Count == 0)
            throw new InvalidOperationException("Unresolved WinDivert rules.");

        var info = new ProcessStartInfo(Path.Combine(Global.NetchDir, EnvironmentChecker.WDSocksFile))
        {
            WorkingDirectory = Bootstrap.BinDirectory,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            ArgumentList =
            {
                "run", "-netch-session", sessionId, "-guard",
                "-socks", new IPEndPoint(IPAddress.Parse(listener.Address), listener.Port).ToString(),
                "-listen", listenerPort.ToString(),
                "-cidr", string.Join(",", check.Networks)
            }
        };
        info.Environment.Clear();
        info.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        info.Environment["NETCH_RULES"] = JsonSerializer.Serialize(Rules(check, core, ports, listenerPort), CoreJson.Default.WDSocksRules);
        info.Environment["NETCH_APP"] = Global.NetchExecutable;
        info.Environment["NETCH_CORE"] = core ?? "";
        if (!string.IsNullOrEmpty(listener.Username))
        {
            info.Environment["WDSOCKS_USER"] = listener.Username;
            info.Environment["WDSOCKS_PASS"] = listener.Password;
        }
        return info;
    }

    internal static bool OwnsProcess(int pid) =>
        MainController.WinDivert?._helper?.Owns(pid) == true || Guards.Values.Any(g => g.Owns(pid));

    public static void RecoverProtection()
    {
        var expected = Path.Combine(Global.NetchDir, EnvironmentChecker.WDSocksFile);
        foreach (var process in Process.GetProcessesByName("WDSocks"))
        {
            using (process)
                if (!OwnsProcess(process.Id) && WinDivertGuard.Recover(process, expected) is { } guard)
                    Guards.TryAdd(guard.SessionId, guard);
        }
    }

    public static bool RecoveryPending
    {
        get
        {
            foreach (var (id, guard) in Guards)
                if (!guard.HasLiveGuard)
                    Guards.TryRemove(id, out _);
            return !Guards.IsEmpty;
        }
    }

    public static bool CanReleaseProtection => RecoveryPending && Guards.Values.All(g => g.ProtectionConfirmed);

    // Only for the explicit, confirmed user action after disconnect. Never
    // infer consent to go direct from a timeout, a failed start or a crash.
    public static async Task ReleaseAfterConfirmationAsync()
    {
        if (MainController.WinDivert != null || !CanReleaseProtection)
            return;
        foreach (var guard in Guards.Values)
        {
            await guard.ReleaseProtectionAsync();
            Guards.TryRemove(guard.SessionId, out _);
        }
    }

    private WinDivertCheck Snapshot(HotRuleOverlay overlay) =>
        ProcessDriverPolicy.Inspect(_server, ModeComposer.Compose([CurrentMode ?? throw new InvalidOperationException("No process mode is loaded.")], _plan != null), _plan, overlay,
            _savedRouteRules.Entries);

    private WinDivertProcess Helper => _helper is { IsRunning: true } helper
        ? helper : throw new MessageException(i18N.Translate("WDSocks exited unexpectedly."));

    public bool CanHandleNewProcess(string pattern) => _plan?.CanHandleNewProcess(pattern) ?? true;

    public void ValidateProcessRules(IEnumerable<string> rules)
    {
        var check = Snapshot(new HotRuleOverlay()) with { Groups = [new(rules.ToArray(), null, null)] };
        WinDivertMatcher.Check(check, scan: false);
    }

    public void HotReloadRules(HotRuleOverlay overlay)
    {
        var plan = Snapshot(overlay);
        var rules = Rules(plan, _core, _ports, ListenerPort);
        if (Helper.Command("rules", rules: rules) != "true")
            throw new MessageException(i18N.Translate("WDSocks rejected the rule update. The previous rules are still active."));
    }

    public void CommitBaseModeUpdate(Redirector updatedBase, IReadOnlyList<HotRuleEntry> saved)
    {
        if (_plan != null)
            foreach (var edit in saved)
                if (edit.Kind is HotRuleKind.HandleIp or HotRuleKind.BypassIp)
                    _savedRouteRules.Add(edit.Kind, edit.Pattern);
        CurrentMode = updatedBase;
    }

    public (ulong Down, ulong Up) GetTrafficBytes()
    {
        using var data = JsonDocument.Parse(Helper.Command("traffic"));
        return (data.RootElement[0].GetUInt64(), data.RootElement[1].GetUInt64());
    }

    public string GetConnectionsJson() => Helper.Command("connections");

    public string GetEventsJson()
    {
        var reply = Helper.Command("events", _eventCursor);
        using var data = JsonDocument.Parse(reply);
        _eventCursor = data.RootElement.GetProperty("nextSeq").GetUInt64();
        return reply;
    }

    public bool CloseConnection(ulong id) => Helper.Command("close", id) == "true";
    public void CloseAllConnections() => Helper.Command("closeAll");
    public void ClearClosedConnections() => Helper.Command("clear");
    public void ApplyTrackingOptions(bool track, bool unmatched) =>
        Helper.Command("unmatched", track && unmatched ? 1UL : 0UL);

    public async Task StopAsync()
    {
        if (_helper == null)
            return;
        try
        {
            if (_tracking)
            {
                _tracking = false;
                var tracker = ConnectionTrackerService.Instance;
                await tracker.PausePollingAsync();
                await tracker.OnSessionStoppedAsync();
            }
        }
        finally
        {
            try { await _helper.StopAsync(); }
            finally
            {
                if (_helper.Guard.HasLiveGuard)
                    Guards[_helper.SessionId] = _helper.Guard;
            }
        }
    }
}
