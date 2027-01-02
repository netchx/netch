using System.ComponentModel;
using System.Net;
using System.ServiceProcess;
using Netch.Interfaces;
using Netch.Models;
using Netch.Models.Modes;
using Netch.Models.Modes.ProcessMode;
using Netch.Servers;
using Netch.Services;
using Netch.Utils;
using Windows.Win32.Foundation;
using static Netch.Interops.Redirector;

namespace Netch.Controllers;

public class NFController : IModeController
{
    private static readonly object RuleSync = new();
    private SceneRoutePlan? _plan;
    private IReadOnlyDictionary<int, ushort> _ports = new Dictionary<int, ushort>();
    private readonly HotRuleOverlay _savedRouteRules = new();

    internal void ConfigureRoutes(SceneRoutePlan plan, IReadOnlyDictionary<int, ushort> ports)
    {
        _plan = plan;
        _ports = ports;
    }

    private ushort Port(int route) => route == 0 ? (ushort)0 : _ports[route];

    private static readonly string SystemDriver = $"{Environment.SystemDirectory}\\drivers\\netfilter2.sys";

    public string Name => "Redirector";

    public Redirector? CurrentMode { get; private set; }
    internal bool CanHandleNewProcess(string pattern) => _plan?.CanHandleNewProcess(pattern) ?? true;

    public ModeFeature Features => ModeFeature.SupportIPv6 | ModeFeature.SupportSocks5Auth;

    public async Task StartAsync(SocksServer server, Mode mode)
    {
        if (mode is not Redirector processMode)
            throw new InvalidOperationException();

        if (Global.Settings.Redirector.Driver != ProcessDriver.NF)
            throw new MessageException(i18N.Translate("Select NF in Settings → Network to use process mode."));
        if (WinDivertController.RecoveryPending)
            throw new MessageException(i18N.Translate("Waiting for WinDivert cleanup. Close the target application before retrying."));
        if (EnvironmentChecker.DriverConflict(ProcessDriver.NF, DefaultEnvironmentProbe.Instance) is { } reason)
            throw new MessageException(reason);

        var filter = ProcessFilter.Resolve(processMode, Global.Settings.Redirector, _plan);
        CheckDriver();

        Dial(NameList.AIO_FILTERLOOPBACK, processMode.FilterLoopback);
        Dial(NameList.AIO_FILTERINTRANET, processMode.FilterIntranet);
        Dial(NameList.AIO_FILTERPARENT, filter.Parent);
        Dial(NameList.AIO_FILTERICMP, filter.Icmp);
        if (filter.Icmp)
            Dial(NameList.AIO_ICMPING, filter.IcmpDelay.ToString());

        Dial(NameList.AIO_FILTERTCP, filter.Tcp);
        Dial(NameList.AIO_FILTERUDP, filter.Udp);
        Dial(NameList.AIO_FILTERDNS, filter.Dns);
        Dial(NameList.AIO_DNSONLY, filter.DnsOnly);
        Dial(NameList.AIO_DNSPROX, filter.DnsProxy);
        if (filter.Dns)
        {
            var dns = filter.DnsEndpoint();
            Dial(NameList.AIO_DNSHOST, dns.Address.ToString());
            Dial(NameList.AIO_DNSPORT, dns.Port.ToString());
        }

        // The main listener can use IPv6 or a LAN address. Private route listeners
        // (including the shared DNS route) always bind to IPv4 loopback.
        var dnsRoute = _plan?.DnsRoute ?? 0;
        Dial(NameList.AIO_TGTHOST, dnsRoute > 0 ? IPAddress.Loopback.ToString() : await server.AutoResolveHostnameAsync());
        Dial(NameList.AIO_TGTPORT, (dnsRoute > 0 ? Port(dnsRoute) : server.Port).ToString());
        Dial(NameList.AIO_TGTUSER, server.Username ?? string.Empty);
        Dial(NameList.AIO_TGTPASS, server.Password ?? string.Empty);

        // Connection tracking options
        Dial(NameList.AIO_TRACKCONNECTIONS, true);
        Dial(NameList.AIO_TRACKUNMATCHED, ConnectionTrackerService.Instance.TrackUnmatched);

        // Mode Rule (preserving active hot-rule overlay on suspend/resume)
        CurrentMode = processMode;
        HotReloadRules(ConnectionTrackerService.Instance.PendingHotRules);

        if (await InitAsync() is { } failure)
            throw RedirectorStartException.Create(failure);

        ConnectionTrackerService.Instance.OnSessionStarted(this, processMode);
    }

    public async Task StopAsync()
    {
        await ConnectionTrackerService.Instance.PausePollingAsync();
        await FreeAsync();
        await ConnectionTrackerService.Instance.OnSessionStoppedAsync();
    }

    public void HotReloadRules(HotRuleOverlay overlay)
    {
        var edits = overlay.Entries;
        lock (RuleSync)
        {
            var mode = CurrentMode ?? throw new InvalidOperationException("No process mode is loaded.");
            var (handle, bypass, handleIps, bypassIps) = HotRuleOverlay.BuildEffectiveRules(mode, edits);
            var groups = _plan == null ? null :
                BuildGroups(_plan, handle, _savedRouteRules.Entries.Concat(edits));
            DialRuleSnapshot(handle, bypass, handleIps, bypassIps, groups);
        }
    }

    internal sealed record Group(int ModeId, int Tcp, int Udp, List<string> Names,
        List<string> HandleIps, List<string> BypassIps);

    internal static List<Group> BuildGroups(SceneRoutePlan plan, List<string> names,
        IEnumerable<HotRuleEntry> edits)
    {
        var groups = new List<Group>();
        var comparer = StringComparer.OrdinalIgnoreCase;
        var handled = new HashSet<string>(names, comparer);
        var remaining = new HashSet<string>(names, comparer);
        var common = new HotRuleOverlay();
        foreach (var source in plan.Processes.Where(p => p.IsOverlay || p.Mode.Handle.Count == 0))
        {
            foreach (var ip in source.Mode.HandleIPs)
                common.Add(HotRuleKind.HandleIp, ip);
            foreach (var ip in source.Mode.BypassIPs)
                common.Add(HotRuleKind.BypassIp, ip);
        }
        // A merged allowlist can be empty even though one of the source modes
        // restricts IPs. Replay edits on each source instead of diffing merged lists.
        foreach (var edit in edits)
            if (edit.Kind is HotRuleKind.HandleIp or HotRuleKind.BypassIp)
                common.Add(edit.Kind, edit.Pattern);
        foreach (var route in plan.Processes)
        {
            var rules = route.Mode.Handle.Select(n => n.Trim()).Where(handled.Contains).ToList();
            if (rules.Count == 0)
                continue;
            remaining.ExceptWith(rules);
            var effective = common.BuildEffectiveRules(route.Mode);
            groups.Add(new(route.ModeId, route.TcpRoute, route.UdpRoute, rules, effective.HandleIPs, effective.BypassIPs));
        }
        if (remaining.Count > 0)
        {
            var only = plan.Processes.Count == 1 ? plan.Processes[0] : null;
            var effective = common.BuildEffectiveRules(only?.Mode ?? new Redirector());
            groups.Add(new(only?.ModeId ?? int.MaxValue, only?.TcpRoute ?? plan.TcpRoute,
                only?.UdpRoute ?? plan.UdpRoute, names.Where(remaining.Contains).ToList(),
                effective.HandleIPs, effective.BypassIPs));
        }
        return groups;
    }

    public void CommitBaseModeUpdate(Redirector updatedBase, IReadOnlyList<HotRuleEntry> saved)
    {
        lock (RuleSync)
        {
            if (_plan != null)
                foreach (var edit in saved)
                    if (edit.Kind is HotRuleKind.HandleIp or HotRuleKind.BypassIp)
                        _savedRouteRules.Add(edit.Kind, edit.Pattern);
            CurrentMode = updatedBase;
        }
    }

    public static void ApplyTrackingOptions(bool trackConnections, bool trackUnmatched)
    {
        Dial(NameList.AIO_TRACKCONNECTIONS, trackConnections);
        Dial(NameList.AIO_TRACKUNMATCHED, trackUnmatched);
    }

    #region CheckRule

    private static bool CheckCppRegex(string rule) =>
        Dial(NameList.AIO_ADDNAME, rule.StartsWith('!') ? rule[1..] : rule);

    public static void ValidateProcessRules(IEnumerable<string> rules)
    {
        try
        {
            if (!CheckRules(rules, out var invalid))
                throw new InvalidDataException(GenerateInvalidRulesMessage(invalid));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw RuleApiUnavailable();
        }
    }

    private static MessageException RuleApiUnavailable() =>
        new(i18N.Translate("NF rule validation requires matching Redirector.bin and nfapi.dll files."));

    private static void BeginRuleBatch()
    {
        // A legacy DLL without staging would otherwise edit live rules during validation.
        if (!Dial(NameList.AIO_BEGINRULES, string.Empty))
            throw RuleApiUnavailable();
    }

    private static void DiscardRuleBatch()
    {
        // A new batch replaces the staged rules. Committing an empty append leaves live rules intact.
        BeginRuleBatch();
        if (!Dial(NameList.AIO_COMMITRULES, string.Empty))
            throw RuleApiUnavailable();
    }

    public static bool CheckRules(IEnumerable<string> rules, out IEnumerable<string> results)
    {
        lock (RuleSync)
        {
            BeginRuleBatch();
            try
            {
                var invalid = rules.Where(r => !CheckCppRegex(r)).ToList();
                results = invalid;
                return invalid.Count == 0;
            }
            finally
            {
                DiscardRuleBatch();
            }
        }
    }

    public static bool CheckIpRules(IEnumerable<string> rules, out IEnumerable<string> results)
    {
        var invalid = rules.Where(r => !RouteUtils.TryNormalizeIpOrCidr(r, out _)).ToList();
        results = invalid;
        return invalid.Count == 0;
    }

    public static (List<string> Handle, List<string> Bypass) NormalizeIpRules(IEnumerable<string> handle, IEnumerable<string> bypass)
    {
        var invalid = new List<string>();
        var normalizedHandle = Normalize(handle);
        var normalizedBypass = Normalize(bypass);
        if (invalid.Count != 0)
            throw new InvalidDataException(GenerateInvalidIpRulesMessage(invalid));
        return (normalizedHandle, normalizedBypass);

        List<string> Normalize(IEnumerable<string> rules)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            foreach (var rule in rules)
            {
                if (!RouteUtils.TryNormalizeIpOrCidr(rule, out var normalized))
                    invalid.Add(rule);
                else if (seen.Add(normalized))
                    result.Add(normalized);
            }
            return result;
        }
    }

    public static string GenerateInvalidRulesMessage(IEnumerable<string> rules)
    {
        return $"{string.Join("\n", rules)}\n" + i18N.Translate("Above rules does not conform to C++ regular expression syntax");
    }

    public static string GenerateInvalidIpRulesMessage(IEnumerable<string> rules)
    {
        return $"{string.Join("\n", rules)}\n" + i18N.Translate("Above rules are not valid IP addresses or CIDR ranges");
    }

    #endregion

    internal static string SelfBypassBinPrefix(string netchDir) =>
        Path.Combine(Path.GetFullPath(netchDir), "bin") + Path.DirectorySeparatorChar;

    internal static IReadOnlyList<string> BuildSelfBypassRules(string netchDir, string netchExecutable, string? coreExecutable)
    {
        var rules = new List<string>
        {
            "^" + Path.GetFullPath(netchExecutable).ToRegexString() + "$",
            "^" + SelfBypassBinPrefix(netchDir).ToRegexString()
        };
        if (!string.IsNullOrWhiteSpace(coreExecutable))
            rules.Add("^" + Path.GetFullPath(coreExecutable).ToRegexString() + "$");
        return rules;
    }

    private void DialRuleSnapshot(
        IReadOnlyList<string> handle,
        IReadOnlyList<string> bypass,
        IReadOnlyList<string> handleIps,
        IReadOnlyList<string> bypassIps,
        IReadOnlyList<Group>? groups)
    {
        var invalidProcess = new List<string>();
        var invalidIps = new List<string>();

        BeginRuleBatch();
        try
        {
            if (!Dial(NameList.AIO_CLRNAME, string.Empty) || !Dial(NameList.AIO_CLRIP, string.Empty))
                throw RuleApiUnavailable();

            foreach (var s in bypass)
            {
                if (!Dial(NameList.AIO_BYPNAME, s))
                    invalidProcess.Add(s);
            }

            // Bypass only Netch itself, bundled helper programs and the selected external core.
            var coreExecutable = (MainController.ServerController as Guard)?.ExecutablePath;
            foreach (var rule in BuildSelfBypassRules(Global.NetchDir, Global.NetchExecutable, coreExecutable))
            {
                if (!Dial(NameList.AIO_BYPNAME, rule))
                    invalidProcess.Add(rule);
            }

            void SendRules(IReadOnlyList<string> names, IReadOnlyList<string> include, IReadOnlyList<string> exclude)
            {
                foreach (var name in names)
                    if (!Dial(NameList.AIO_ADDNAME, name))
                        invalidProcess.Add(name);
                foreach (var ip in exclude)
                    if (!RouteUtils.TryNormalizeIpOrCidr(ip, out var normalized) || !Dial(NameList.AIO_BYPIP, normalized))
                        invalidIps.Add(ip);
                foreach (var ip in include)
                    if (!RouteUtils.TryNormalizeIpOrCidr(ip, out var normalized) || !Dial(NameList.AIO_ADDIP, normalized))
                        invalidIps.Add(ip);
            }

            if (groups == null)
                SendRules(handle, handleIps, bypassIps);
            else
            {
                foreach (var group in groups)
                {
                    if (!Dial(NameList.AIO_ROUTE, $"{group.ModeId} {Port(group.Tcp)} {Port(group.Udp)}"))
                        throw new MessageException(i18N.Translate("Could not configure process routes. Update Redirector.dll."));
                    SendRules(group.Names, group.HandleIps, group.BypassIps);
                }
            }

            if (invalidProcess.Any())
                throw new MessageException(GenerateInvalidRulesMessage(invalidProcess));

            if (invalidIps.Any())
                throw new MessageException(GenerateInvalidIpRulesMessage(invalidIps));

            if (!Dial(NameList.AIO_COMMITRULES, string.Empty))
                throw new MessageException("Failed to apply Redirector rules.");
        }
        catch
        {
            DiscardRuleBatch();
            throw;
        }
    }

    #region DriverUtil

    private static void CheckDriver()
    {
        var binFileVersion = Utils.Utils.GetFileVersion(Constants.NFDriver);
        var systemFileVersion = Utils.Utils.GetFileVersion(SystemDriver);

        Log.Information("Built-in  netfilter2 driver version: {Name}", binFileVersion);
        Log.Information("Installed netfilter2 driver version: {Name}", systemFileVersion);

        if (!File.Exists(SystemDriver))
        {
            if (DriverServiceExists())
                UninstallDriver();
            InstallDriver();
            return;
        }

        var reinstall = false;
        if (Version.TryParse(binFileVersion, out var binResult) && Version.TryParse(systemFileVersion, out var systemResult))
        {
            if (binResult.CompareTo(systemResult) > 0)
                // Update
                reinstall = true;
            else if (systemResult.Major != binResult.Major)
                // Downgrade when Major version different (may have breaking changes)
                reinstall = true;
        }
        else
        {
            // Parse File versionName to Version failed
            if (!systemFileVersion.Equals(binFileVersion))
                // versionNames are different, Reinstall
                reinstall = true;
        }

        if (!reinstall)
        {
            if (!DriverServiceExists())
                RegisterDriver();
            return;
        }

        Log.Information("Update netfilter2 driver");
        UninstallDriver();
        InstallDriver();
    }

    /// <summary>
    ///     安装 NF 驱动
    /// </summary>
    private static void InstallDriver()
    {
        Log.Information("Install netfilter2 driver");
        AppEvents.ReportStatus(i18N.Translate("Installing netfilter2 driver"));

        if (!File.Exists(Constants.NFDriver))
            throw new MessageException(i18N.Translate("builtin driver files missing, can't install NF driver"));

        try
        {
            File.Copy(Constants.NFDriver, SystemDriver);
        }
        catch (Exception e)
        {
            Log.Error(e, "Copy netfilter2.sys failed\n");
            throw new MessageException($"Copy netfilter2.sys failed\n{e.Message}");
        }

        RegisterDriver();
    }

    private static void RegisterDriver()
    {
        if (!Interops.Redirector.aio_register("netfilter2"))
            throw new MessageException(i18N.Translate("Failed to register the netfilter2 driver service."));

        Log.Information("Install netfilter2 driver finished");
    }

    /// <summary>
    ///     卸载 NF 驱动
    /// </summary>
    public static void UninstallDriver()
    {
        UninstallDriver(StopDriver, UnregisterDriver, () => File.Delete(SystemDriver));
    }

    internal static void UninstallDriver(Func<bool> stopDriver, Func<bool> unregisterDriver, Action deleteDriver)
    {
        Log.Information("Uninstall netfilter2");
        var failure = "Failed to stop the netfilter2 driver.";
        try
        {
            var serviceExists = stopDriver();
            failure = "Failed to unregister the netfilter2 driver service.";
            if (serviceExists && !unregisterDriver())
                throw new MessageException(i18N.Translate(failure));

            failure = "Failed to delete netfilter2.sys.";
            deleteDriver();
        }
        catch (Exception e) when (e is not MessageException)
        {
            Log.Error(e, "{Failure}", failure);
            throw new MessageException($"{i18N.Translate(failure)}\n{e.GetBaseException().Message}");
        }
    }

    private static bool StopDriver()
    {
        using var service = new ServiceController { ServiceName = "netfilter2" };
        var status = GetDriverStatus(service);
        if (status is null)
            return false;

        if (status != ServiceControllerStatus.Stopped)
        {
            if (status != ServiceControllerStatus.StopPending)
                service.Stop(false);

            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
        }

        return true;
    }

    private static bool UnregisterDriver()
    {
        if (!Interops.Redirector.aio_unregister("netfilter2"))
            return false;

        if (DriverServiceExists())
            throw new MessageException(i18N.Translate("The netfilter2 driver service is still registered or pending deletion."));

        return true;
    }

    private static bool DriverServiceExists()
    {
        using var service = new ServiceController { ServiceName = "netfilter2" };
        return GetDriverStatus(service) is not null;
    }

    internal static ServiceControllerStatus? GetDriverStatus(ServiceController service)
    {
        try
        {
            service.Refresh();
            return service.Status;
        }
        catch (InvalidOperationException e) when (e.InnerException is Win32Exception { NativeErrorCode: (int)WIN32_ERROR.ERROR_SERVICE_DOES_NOT_EXIST })
        {
            return null;
        }
    }

    #endregion
}
