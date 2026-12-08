using System.Net;
using System.ServiceProcess;
using Netch.Interfaces;
using Netch.Models;
using Netch.Models.Modes;
using Netch.Models.Modes.ProcessMode;
using Netch.Servers;
using Netch.Services;
using Netch.Utils;
using static Netch.Interops.Redirector;

namespace Netch.Controllers;

public class NFController : IModeController
{
    private Server? _server;
    private Redirector _mode = null!;
    private RedirectorConfig _rdrConfig = null!;
    private static readonly object RuleSync = new();

    private static readonly ServiceController NFService = new("netfilter2");

    private static readonly string SystemDriver = $"{Environment.SystemDirectory}\\drivers\\netfilter2.sys";

    public string Name => "Redirector";

    public Redirector CurrentMode => _mode;

    public ModeFeature Features => ModeFeature.SupportIPv6 | ModeFeature.SupportSocks5Auth;

    public async Task StartAsync(SocksServer server, Mode mode)
    {
        if (mode is not Redirector processMode)
            throw new InvalidOperationException();

        _server = server;
        _mode = processMode;
        _rdrConfig = Global.Settings.Redirector;

        CheckDriver();

        Dial(NameList.AIO_FILTERLOOPBACK, _mode.FilterLoopback);
        Dial(NameList.AIO_FILTERINTRANET, _mode.FilterIntranet);
        Dial(NameList.AIO_FILTERPARENT, _mode.FilterParent ?? _rdrConfig.FilterParent);
        Dial(NameList.AIO_FILTERICMP, _mode.FilterICMP ?? _rdrConfig.FilterICMP);
        if (_mode.FilterICMP ?? _rdrConfig.FilterICMP)
            Dial(NameList.AIO_ICMPING, (_mode.FilterICMP != null ? _mode.ICMPDelay ?? 10 : _rdrConfig.ICMPDelay).ToString());

        Dial(NameList.AIO_FILTERTCP, _mode.FilterTCP ?? _rdrConfig.FilterTCP);
        Dial(NameList.AIO_FILTERUDP, _mode.FilterUDP ?? _rdrConfig.FilterUDP);

        // DNS
        Dial(NameList.AIO_FILTERDNS, _mode.FilterDNS ?? _rdrConfig.FilterDNS);
        Dial(NameList.AIO_DNSONLY, _mode.HandleOnlyDNS ?? _rdrConfig.HandleOnlyDNS);
        Dial(NameList.AIO_DNSPROX, _mode.DNSProxy ?? _rdrConfig.DNSProxy);
        if (_mode.FilterDNS ?? _rdrConfig.FilterDNS)
        {
            var dnsStr = _mode.FilterDNS != null ? _mode.DNSHost : _rdrConfig.DNSHost;

            dnsStr = dnsStr.ValueOrDefault() ?? $"{Constants.DefaultPrimaryDNS}:53";

            var dns = IPEndPoint.Parse(dnsStr);
            if (dns.Port == 0)
                dns.Port = 53;

            Dial(NameList.AIO_DNSHOST, dns.Address.ToString());
            Dial(NameList.AIO_DNSPORT, dns.Port.ToString());
        }

        // Server
        Dial(NameList.AIO_TGTHOST, await server.AutoResolveHostnameAsync());
        Dial(NameList.AIO_TGTPORT, server.Port.ToString());
        Dial(NameList.AIO_TGTUSER, server.Username ?? string.Empty);
        Dial(NameList.AIO_TGTPASS, server.Password ?? string.Empty);

        // Connection tracking options
        Dial(NameList.AIO_TRACKCONNECTIONS, true);
        Dial(NameList.AIO_TRACKUNMATCHED, ConnectionTrackerService.Instance.TrackUnmatched);

        // Mode Rule (preserving active hot-rule overlay on suspend/resume)
        HotReloadRules(ConnectionTrackerService.Instance.PendingHotRules);

        if (!await InitAsync())
            throw new MessageException("Redirector start failed.");

        ConnectionTrackerService.Instance.OnSessionStarted(this, _mode);
    }

    public async Task StopAsync()
    {
        await ConnectionTrackerService.Instance.PausePollingAsync();
        await FreeAsync();
        await ConnectionTrackerService.Instance.OnSessionStoppedAsync();
    }

    public void HotReloadRules(HotRuleOverlay overlay)
    {
        var (handle, bypass, handleIps, bypassIps) = overlay.BuildEffectiveRules(_mode);
        DialRuleSnapshot(handle, bypass, handleIps, bypassIps);
    }

    public void CommitBaseModeUpdate(Redirector updatedBase)
    {
        lock (RuleSync)
            _mode = updatedBase;
    }

    public static void ApplyTrackingOptions(bool trackConnections, bool trackUnmatched)
    {
        Dial(NameList.AIO_TRACKCONNECTIONS, trackConnections);
        Dial(NameList.AIO_TRACKUNMATCHED, trackUnmatched);
    }

    #region CheckRule

    /// <summary>
    /// </summary>
    /// <param name="r"></param>
    /// <param name="clear"></param>
    /// <returns>No Problem true</returns>
    private static bool CheckCppRegex(string r, bool clear = true)
    {
        try
        {
            if (r.StartsWith("!"))
                return Dial(NameList.AIO_ADDNAME, r.Substring(1));

            return Dial(NameList.AIO_ADDNAME, r);
        }
        finally
        {
            if (clear)
                Dial(NameList.AIO_CLRNAME, "");
        }
    }

    /// <summary>
    /// </summary>
    /// <param name="rules"></param>
    /// <param name="results"></param>
    /// <returns>No Problem true</returns>
    public static bool CheckRules(IEnumerable<string> rules, out IEnumerable<string> results)
    {
        lock (RuleSync)
        {
            Dial(NameList.AIO_BEGINRULES, string.Empty);
            try
            {
                var invalid = rules.Where(r => !CheckCppRegex(r, false)).ToList();
                results = invalid;
                return invalid.Count == 0;
            }
            finally
            {
                // Reset staged batch and commit empty append so live rules remain untouched and staging exits cleanly.
                Dial(NameList.AIO_BEGINRULES, string.Empty);
                Dial(NameList.AIO_COMMITRULES, string.Empty);
            }
        }
    }

    public static bool CheckIpRules(IEnumerable<string> rules, out IEnumerable<string> results)
    {
        var invalid = rules.Where(r => !RouteUtils.TryNormalizeIpOrCidr(r, out _)).ToList();
        results = invalid;
        return invalid.Count == 0;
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
        IReadOnlyList<string> bypassIps)
    {
        lock (RuleSync)
        {
            var invalidProcess = new List<string>();
            var invalidIps = new List<string>();

            Dial(NameList.AIO_BEGINRULES, string.Empty);
            try
            {
                Dial(NameList.AIO_CLRNAME, string.Empty);
                Dial(NameList.AIO_CLRIP, string.Empty);

                foreach (var s in bypass)
                {
                    if (!Dial(NameList.AIO_BYPNAME, s))
                        invalidProcess.Add(s);
                }

                foreach (var s in handle)
                {
                    if (!Dial(NameList.AIO_ADDNAME, s))
                        invalidProcess.Add(s);
                }

                // Bypass only Netch itself, bundled helper programs and the selected external core.
                var coreExecutable = (MainController.ServerController as Guard)?.ExecutablePath;
                foreach (var rule in BuildSelfBypassRules(Global.NetchDir, Global.NetchExecutable, coreExecutable))
                {
                    if (!Dial(NameList.AIO_BYPNAME, rule))
                        invalidProcess.Add(rule);
                }

                foreach (var ip in bypassIps)
                {
                    if (!RouteUtils.TryNormalizeIpOrCidr(ip, out var normalized) || !Dial(NameList.AIO_BYPIP, normalized))
                        invalidIps.Add(ip);
                }

                foreach (var ip in handleIps)
                {
                    if (!RouteUtils.TryNormalizeIpOrCidr(ip, out var normalized) || !Dial(NameList.AIO_ADDIP, normalized))
                        invalidIps.Add(ip);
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
                Dial(NameList.AIO_BEGINRULES, string.Empty);
                Dial(NameList.AIO_COMMITRULES, string.Empty);
                throw;
            }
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
            // Install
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
            return;

        Log.Information("Update netfilter2 driver");
        UninstallDriver();
        InstallDriver();
    }

    /// <summary>
    ///     安装 NF 驱动
    /// </summary>
    /// <returns>驱动是否安装成功</returns>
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

        // 注册驱动文件
        if (Interops.Redirector.aio_register("netfilter2"))
        {
            Log.Information("Install netfilter2 driver finished");
        }
        else
        {
            Log.Error("Register netfilter2 failed");
        }
    }

    /// <summary>
    ///     卸载 NF 驱动
    /// </summary>
    /// <returns>是否成功卸载</returns>
    public static bool UninstallDriver()
    {
        Log.Information("Uninstall netfilter2");
        try
        {
            if (NFService.Status == ServiceControllerStatus.Running)
            {
                NFService.Stop();
                NFService.WaitForStatus(ServiceControllerStatus.Stopped);
            }
        }
        catch (Exception)
        {
            // ignored
        }

        if (!File.Exists(SystemDriver))
            return true;

        Interops.Redirector.aio_unregister("netfilter2");
        File.Delete(SystemDriver);

        return true;
    }

    #endregion
}