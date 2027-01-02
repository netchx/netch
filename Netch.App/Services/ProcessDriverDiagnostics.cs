using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using Microsoft.Win32;
using Netch.Controllers;
using Netch.Models;
using Netch.Services;
using Netch.Utils;
using static Netch.App.Helpers.Ui;

namespace Netch.App.Services;

internal enum DriverServiceState
{
    NotInstalled,
    Stopped,
    Running,
    Pending,
    Unknown
}

internal enum ComponentFileState
{
    Valid,
    Missing,
    Invalid
}

internal enum WinDivertProtectionState
{
    Inactive,
    Standby,
    ActiveConfirmed,
    UnconfirmedPending
}

internal sealed record DriverServiceInfo(
    string Name,
    DriverServiceState State,
    bool IsRegisteredDriver,
    string? ImagePath,
    bool IsOwnedByNetch);

internal sealed record ComponentCheckItem(
    string RelativePath,
    ComponentFileState State,
    string? Detail = null);

internal sealed record ProcessDriverDiagnosticsSnapshot(
    ProcessDriver SelectedDriver,
    ProcessDriver? ActiveDriver,
    ushort? ActiveWinDivertPort,
    bool IsElevated,
    bool IsArm64Emulated,
    bool? IsBfeRunning,
    bool IsWinDivertSessionActive,
    bool IsRecoveryPending,
    DriverServiceInfo NfService,
    DriverServiceInfo WinDivertService,
    IReadOnlyList<DriverServiceInfo> ConflictingWinDivertServices,
    int OwnedWDSocksProcessCount,
    int ExternalWDSocksProcessCount,
    bool HasUnverifiedWDSocksProcess,
    IReadOnlyList<ComponentCheckItem> WinDivertComponents,
    WinDivertProtectionState ProtectionState,
    string? ProtectionNotice,
    string? IdleCoreUnavailableReason)
{
    public bool IsWinDivertServiceOwnedRunning =>
        WinDivertService.State == DriverServiceState.Running &&
        IsWinDivertSessionActive &&
        (WinDivertService.IsOwnedByNetch || WinDivertService.ImagePath == null);

    public bool IsWinDivertServicePresent =>
        WinDivertService.State != DriverServiceState.NotInstalled || WinDivertService.IsRegisteredDriver;

    public bool HasExternalWinDivertServiceConflict =>
        ConflictingWinDivertServices.Count > 0 ||
        (IsWinDivertServicePresent && !(WinDivertService.State == DriverServiceState.Stopped && WinDivertService.IsOwnedByNetch) &&
         !(IsWinDivertSessionActive && (WinDivertService.IsOwnedByNetch || WinDivertService.ImagePath == null)) &&
         !(IsRecoveryPending && (WinDivertService.IsOwnedByNetch || WinDivertService.ImagePath == null)));

    public bool HasExternalWDSocksConflict =>
        ExternalWDSocksProcessCount > 0 ||
        (!IsWinDivertSessionActive && !IsRecoveryPending && (OwnedWDSocksProcessCount > 0 || HasUnverifiedWDSocksProcess));

    public int MissingComponentCount => WinDivertComponents.Count(c => c.State == ComponentFileState.Missing);

    public int InvalidComponentCount => WinDivertComponents.Count(c => c.State == ComponentFileState.Invalid);
}

internal static class ProcessDriverDiagnostics
{
    private const string WdsocksRelativePath = @"bin\WDSocks.exe";
    private const string WinDivertSysRelativePath = @"bin\WinDivert64.sys";

    private static readonly string[] ExternalWinDivertServices =
    [
        "WinDivert1.4",
        "WinDivert14",
        "PortmasterKext"
    ];

    public static ProcessDriverDiagnosticsSnapshot Inspect(EnvironmentReport env, string? protectionNotice)
    {
        ArgumentNullException.ThrowIfNull(env);

        var baseDir = Global.NetchDir;
        var selectedDriver = Global.Settings.Redirector.Driver;
        var activeDriver = MainController.ActiveProcessDriver;
        var activeWinDivert = MainController.WinDivert;
        var isWinDivertSessionActive = activeWinDivert?.IsRunning == true || activeDriver == ProcessDriver.WinDivert;
        ushort rawPort = activeWinDivert?.ListenerPort ?? (ushort)0;
        ushort? activePort = isWinDivertSessionActive && rawPort > 0 ? rawPort : null;

        var isElevated = IsCurrentProcessElevated();
        var isRecoveryPending = WinDivertController.RecoveryPending;

        var nfService = InspectService("netfilter2", null);
        var expectedSysPath = Path.Combine(baseDir, WinDivertSysRelativePath);
        var winDivertService = InspectService("WinDivert", expectedSysPath);

        var conflictingServices = new List<DriverServiceInfo>();
        foreach (var serviceName in ExternalWinDivertServices)
        {
            var info = InspectService(serviceName, null);
            if (info.State is DriverServiceState.Running or DriverServiceState.Pending)
                conflictingServices.Add(info);
        }

        var (ownedWdsocks, externalWdsocks, hasUnverifiedWdsocks) = InspectWdsocksProcesses(baseDir);
        var components = InspectWinDivertComponents(baseDir);

        var isConfirmed = activeWinDivert?.ProtectionConfirmed == true || WinDivertController.CanReleaseProtection;

        var protectionState = isConfirmed
            ? WinDivertProtectionState.ActiveConfirmed
            : isRecoveryPending || !string.IsNullOrEmpty(protectionNotice)
                ? WinDivertProtectionState.UnconfirmedPending
                : isWinDivertSessionActive
                    ? WinDivertProtectionState.Standby
                    : WinDivertProtectionState.Inactive;

        // Avoid calling Core's preflight conflict check while our own WinDivert session or cleanup owns the helper/service.
        var idleUnavailableReason = !isWinDivertSessionActive && !isRecoveryPending && string.IsNullOrEmpty(protectionNotice)
            ? ProcessDriverPolicy.UnavailableReason(ProcessDriver.WinDivert)
            : null;

        return new ProcessDriverDiagnosticsSnapshot(
            selectedDriver,
            activeDriver,
            activePort,
            isElevated,
            env.IsArm64Emulated,
            env.IsBfeRunning,
            isWinDivertSessionActive,
            isRecoveryPending,
            nfService,
            winDivertService,
            conflictingServices,
            ownedWdsocks,
            externalWdsocks,
            hasUnverifiedWdsocks,
            components,
            protectionState,
            protectionNotice,
            idleUnavailableReason);
    }

    public static void OpenLocalComponentDirectory()
    {
        var path = Directory.Exists(Bootstrap.BinDirectory) ? Bootstrap.BinDirectory : Global.NetchDir;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            Log.Warning(e, "Failed to open component directory {Path}", path);
        }
    }

    public static string DriverName(ProcessDriver driver) => driver switch
    {
        ProcessDriver.NF => "NF",
        ProcessDriver.WinDivert => "WinDivert",
        _ => T("Unknown", "未知")
    };

    public static string FormatActiveDriver(ProcessDriver? active, ushort? winDivertPort) => active switch
    {
        ProcessDriver.WinDivert when winDivertPort is ushort port and > 0 => $"WinDivert (TCP {port})",
        ProcessDriver.WinDivert => "WinDivert",
        ProcessDriver.NF => "NF",
        _ => T("Not running", "未运行")
    };

    public static string FormatProcessDriverSummary(ProcessDriverDiagnosticsSnapshot snapshot)
    {
        var selected = DriverName(snapshot.SelectedDriver);
        if (snapshot.ActiveDriver is not { } active)
            return $"{selected} · {T("Not running", "未运行")}";

        if (active == snapshot.SelectedDriver)
        {
            if (active == ProcessDriver.WinDivert && snapshot.ActiveWinDivertPort is ushort port)
                return TF("{0} (running · TCP {1})", "{0}（运行中 · TCP {1}）", selected, port);
            return TF("{0} (running)", "{0}（运行中）", selected);
        }

        return $"{selected} · {FormatActiveDriver(active, snapshot.ActiveWinDivertPort)}";
    }

    public static string FormatProcessDriverTooltip(ProcessDriverDiagnosticsSnapshot snapshot)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{T("Selected driver", "所选驱动")}: {DriverName(snapshot.SelectedDriver)}");
        sb.Append($"{T("Active driver", "运行驱动")}: {FormatActiveDriver(snapshot.ActiveDriver, snapshot.ActiveWinDivertPort)}");
        if (snapshot.ActiveWinDivertPort is ushort port)
            sb.Append($"\n{T("WinDivert TCP port", "WinDivert TCP 端口")}: {port}");
        return sb.ToString();
    }

    public static string FormatServiceState(DriverServiceState state, bool ownedRunning = false) => state switch
    {
        DriverServiceState.Running when ownedRunning => T("Running (Netch)", "运行中（Netch）"),
        DriverServiceState.Running => T("Running", "运行中"),
        DriverServiceState.Stopped => T("Installed", "已安装"),
        DriverServiceState.Pending => T("Pending", "处理中"),
        DriverServiceState.NotInstalled => T("Not installed", "未安装"),
        _ => T("Unknown", "未知")
    };

    public static string FormatDriverServicesSummary(ProcessDriverDiagnosticsSnapshot snapshot)
    {
        var items = new List<string>
        {
            $"NF: {FormatServiceState(snapshot.NfService.State)}",
            $"WinDivert: {FormatServiceState(snapshot.WinDivertService.State, snapshot.IsWinDivertServiceOwnedRunning)}"
        };
        foreach (var conflict in snapshot.ConflictingWinDivertServices)
            items.Add($"{conflict.Name}: {FormatServiceState(conflict.State)}");
        return string.Join(" · ", items);
    }

    public static string FormatDriverServicesTooltip(ProcessDriverDiagnosticsSnapshot snapshot)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{T("NF service (netfilter2)", "NF 服务（netfilter2）")}: {FormatServiceState(snapshot.NfService.State)}");
        sb.Append($"{T("WinDivert service", "WinDivert 服务")}: {FormatServiceState(snapshot.WinDivertService.State, snapshot.IsWinDivertServiceOwnedRunning)}");
        if (snapshot.ConflictingWinDivertServices.Count > 0)
        {
            var list = string.Join(", ", snapshot.ConflictingWinDivertServices.Select(s => $"{s.Name} ({FormatServiceState(s.State)})"));
            sb.Append($"\n{T("Conflicting filter services", "冲突筛选服务")}: {list}");
        }
        return sb.ToString();
    }

    public static string FormatComponentsSummary(ProcessDriverDiagnosticsSnapshot snapshot)
    {
        var missing = snapshot.WinDivertComponents
            .Where(c => c.State == ComponentFileState.Missing)
            .Select(c => Path.GetFileName(c.RelativePath))
            .ToArray();
        var invalid = snapshot.WinDivertComponents
            .Where(c => c.State == ComponentFileState.Invalid)
            .Select(c => Path.GetFileName(c.RelativePath))
            .ToArray();

        var items = new List<string>();
        if (missing.Length > 0)
            items.Add(string.Format(i18N.Translate("Missing {0}"), string.Join(", ", missing)));
        if (invalid.Length > 0)
            items.Add(TF("Invalid {0}", "无效 {0}", string.Join(", ", invalid)));

        return items.Count == 0 ? T("Complete", "完整") : string.Join(" · ", items);
    }

    public static string FormatWdsocksSummary(ProcessDriverDiagnosticsSnapshot snapshot)
    {
        if (snapshot.IsWinDivertSessionActive)
        {
            return snapshot.ActiveWinDivertPort is ushort port
                ? TF("Running (TCP {0})", "运行中（TCP {0}）", port)
                : T("Running", "运行中");
        }

        if (snapshot.IsRecoveryPending ||
            snapshot.ProtectionState is WinDivertProtectionState.ActiveConfirmed or WinDivertProtectionState.UnconfirmedPending)
        {
            return T("Waiting for cleanup", "等待清理");
        }

        var findings = GetWinDivertFindings(snapshot);
        if (findings.Count == 0)
            return T("Available", "可用");

        string reason;
        if (snapshot.MissingComponentCount > 0)
            reason = TF("Missing {0} files", "缺失 {0} 个文件", snapshot.MissingComponentCount);
        else if (snapshot.InvalidComponentCount > 0)
            reason = TF("{0} invalid files", "{0} 个文件校验失败", snapshot.InvalidComponentCount);
        else if (snapshot.IsArm64Emulated)
            reason = T("ARM64 unsupported", "不支持 ARM64");
        else if (!snapshot.IsElevated)
            reason = T("Administrator required", "需要管理员权限");
        else if (snapshot.IsBfeRunning == false)
            reason = T("BFE stopped", "BFE 未运行");
        else if (snapshot.NfService.State == DriverServiceState.Running)
            reason = T("NF running", "NF 运行中");
        else if (snapshot.HasExternalWDSocksConflict)
            reason = T("WDSocks running", "WDSocks 仍在运行");
        else if (snapshot.HasExternalWinDivertServiceConflict)
            reason = T("Service conflict", "服务冲突");
        else
            return T("Unavailable", "不可用");

        return $"{T("Unavailable", "不可用")} · {reason}";
    }

    public static string FormatWdsocksDetail(ProcessDriverDiagnosticsSnapshot snapshot)
    {
        var summary = FormatWdsocksSummary(snapshot);
        var findings = GetWinDivertFindings(snapshot);
        if (findings.Count == 0)
            return summary;

        if (snapshot.IsWinDivertSessionActive || snapshot.IsRecoveryPending ||
            snapshot.ProtectionState is WinDivertProtectionState.ActiveConfirmed or WinDivertProtectionState.UnconfirmedPending)
            return $"{summary}\n{string.Join("\n", findings)}";

        return $"{T("Unavailable", "不可用")}: {string.Join(" ", findings)}";
    }

    public static string FormatProtectionSummary(ProcessDriverDiagnosticsSnapshot snapshot) => snapshot.ProtectionState switch
    {
        WinDivertProtectionState.Standby => T("Standby (watcher running)", "待命（监控运行中）"),
        WinDivertProtectionState.ActiveConfirmed => T("Active (confirmed)", "已生效（已确认）"),
        WinDivertProtectionState.UnconfirmedPending => T("Unconfirmed (waiting for cleanup)", "未确认（等待清理）"),
        _ => T("Inactive", "未激活")
    };

    public static string FormatProtectionDetail(ProcessDriverDiagnosticsSnapshot snapshot)
    {
        var summary = FormatProtectionSummary(snapshot);
        if (!string.IsNullOrWhiteSpace(snapshot.ProtectionNotice))
            return $"{summary} · {snapshot.ProtectionNotice}";
        if (snapshot.IsRecoveryPending)
            return $"{summary} · {i18N.Translate("Waiting for WinDivert cleanup. Close the target application before retrying.")}";
        return summary;
    }

    public static IReadOnlyList<string> GetWinDivertFindings(ProcessDriverDiagnosticsSnapshot snapshot)
    {
        var findings = new List<string>();

        var missing = snapshot.WinDivertComponents
            .Where(c => c.State == ComponentFileState.Missing)
            .Select(c => Path.GetFileName(c.RelativePath))
            .ToArray();
        if (missing.Length > 0)
            findings.Add(i18N.TranslateFormat("Missing WinDivert components: {0}.", string.Join(", ", missing)));

        foreach (var item in snapshot.WinDivertComponents.Where(c => c.State == ComponentFileState.Invalid))
            findings.Add(i18N.TranslateFormat("Invalid WinDivert component: {0}.", item.RelativePath));

        if (snapshot.IsArm64Emulated)
            findings.Add(i18N.Translate("x64 kernel drivers are not supported on ARM64 Windows"));

        if (!snapshot.IsElevated)
            findings.Add(i18N.Translate("WinDivert requires administrator privileges."));

        if (snapshot.IsBfeRunning == false)
            findings.Add(i18N.Translate("Process mode requires the Windows Base Filtering Engine (BFE) service to be running."));

        if (snapshot.ExternalWDSocksProcessCount > 0)
            findings.Add(T("External WDSocks process detected.", "检测到外部 WDSocks 进程。"));
        else if (!snapshot.IsWinDivertSessionActive && !snapshot.IsRecoveryPending &&
                 (snapshot.OwnedWDSocksProcessCount > 0 || snapshot.HasUnverifiedWDSocksProcess))
            findings.Add(i18N.Translate("WDSocks or its protection process is still running. Close the target application before retrying."));

        if (snapshot.IsWinDivertServicePresent &&
            !(snapshot.WinDivertService.State == DriverServiceState.Stopped && snapshot.WinDivertService.IsOwnedByNetch) &&
            !(snapshot.IsWinDivertSessionActive && (snapshot.WinDivertService.IsOwnedByNetch || snapshot.WinDivertService.ImagePath == null)) &&
            !(snapshot.IsRecoveryPending && (snapshot.WinDivertService.IsOwnedByNetch || snapshot.WinDivertService.ImagePath == null)))
        {
            findings.Add(i18N.TranslateFormat("Conflicting filter service: {0}.", snapshot.WinDivertService.Name));
        }

        foreach (var conflict in snapshot.ConflictingWinDivertServices)
            findings.Add(i18N.TranslateFormat("Conflicting filter service: {0}.", conflict.Name));

        if (snapshot.NfService.State == DriverServiceState.Running)
            findings.Add(T("NF (netfilter2) is currently running. Disconnect NF before using WinDivert.", "NF（netfilter2）正在运行，请先断开 NF 再使用 WinDivert。"));
        else if (snapshot.NfService.State is DriverServiceState.Pending or DriverServiceState.Unknown)
            findings.Add(i18N.TranslateFormat("Conflicting filter service: {0}.", "netfilter2"));

        if (findings.Count == 0 && !string.IsNullOrWhiteSpace(snapshot.IdleCoreUnavailableReason))
            findings.Add(snapshot.IdleCoreUnavailableReason);

        return findings;
    }

    public static string SummarizeEnvironment(EnvironmentReport env, ProcessDriverDiagnosticsSnapshot snapshot)
    {
        var items = new List<string>();
        if (env.AllMissingBinFiles.Count > 0)
            items.Add(TF("Missing {0} files", "缺失 {0} 个文件", env.AllMissingBinFiles.Count));
        if (env.OutdatedProcessFiles.Count > 0)
        {
            items.Add(snapshot.SelectedDriver == ProcessDriver.WinDivert
                ? T("Invalid WinDivert components", "WinDivert 组件校验失败")
                : i18N.Translate("Outdated Process mode files"));
        }
        if (env.IsBfeRunning == false)
            items.Add(T("BFE stopped", "BFE 未运行"));
        if (env.Npcap == NpcapStatus.MissingWinPcapCompat)
            items.Add(T("Npcap no compat", "Npcap 未开兼容"));
        else if (env.Npcap == NpcapStatus.Missing)
            items.Add(i18N.Translate("Neither Npcap nor WinPcap is installed"));
        else if (env.Npcap == NpcapStatus.Incomplete)
            items.Add(EnvironmentChecker.FormatNpcapStatus(env.Npcap));
        if (!env.HasVcRedistX64)
            items.Add(T("No VC++ x64", "缺 VC++ x64"));

        return items.Count == 0 ? T("All checks passed", "全部正常") : string.Join(" · ", items);
    }

    public static string BuildFullDiagnosticsText(EnvironmentReport env, ProcessDriverDiagnosticsSnapshot snapshot)
    {
        var deployment = UpdateChecker.IsSelfContained
            ? T("Self-contained", "自带框架")
            : T("Framework-dependent", "系统框架");
        var osText = env.IsArm64Emulated
            ? $"{RuntimeInformation.OSDescription} (ARM64)"
            : RuntimeInformation.OSDescription;
        var privileges = snapshot.IsElevated
            ? T("Administrator", "管理员")
            : T("Standard user", "标准用户");
        var directory = Configuration.DataDirectoryFullName;
        var envSummary = SummarizeEnvironment(env, snapshot);
        var envDetail = EnvironmentChecker.FormatDiagnostics(env);

        var sb = new StringBuilder();
        sb.AppendLine($"Netch {UpdateChecker.Version} · {RuntimeInformation.ProcessArchitecture}");
        sb.AppendLine($"{T("System", "系统")}: {osText}");
        sb.AppendLine($"{T("Runtime", "运行时")}: {RuntimeInformation.FrameworkDescription} ({deployment})");
        sb.AppendLine($"{T("Privileges", "权限")}: {privileges}");
        sb.AppendLine($"{T("Selected driver", "所选驱动")}: {DriverName(snapshot.SelectedDriver)}");
        sb.AppendLine($"{T("Active driver", "运行驱动")}: {FormatActiveDriver(snapshot.ActiveDriver, snapshot.ActiveWinDivertPort)}");
        if (snapshot.ActiveWinDivertPort is ushort port)
            sb.AppendLine($"{T("WinDivert TCP port", "WinDivert TCP 端口")}: {port}");
        sb.AppendLine($"{T("NF service (netfilter2)", "NF 服务（netfilter2）")}: {FormatServiceState(snapshot.NfService.State)}");
        sb.AppendLine($"{T("WinDivert service", "WinDivert 服务")}: {FormatServiceState(snapshot.WinDivertService.State, snapshot.IsWinDivertServiceOwnedRunning)}");
        if (snapshot.ConflictingWinDivertServices.Count > 0)
        {
            var conflicts = string.Join(", ", snapshot.ConflictingWinDivertServices.Select(s => $"{s.Name} ({FormatServiceState(s.State)})"));
            sb.AppendLine($"{T("Conflicting filter services", "冲突筛选服务")}: {conflicts}");
        }
        sb.AppendLine($"WDSocks: {FormatWdsocksDetail(snapshot).Replace("\n", " · ", StringComparison.Ordinal)}");
        sb.AppendLine($"{T("WinDivert components", "WinDivert 组件")}: {FormatComponentsSummary(snapshot)}");
        sb.AppendLine($"{T("WinDivert protection", "WinDivert 保护")}: {FormatProtectionDetail(snapshot)}");
        sb.AppendLine($"{T("Environment", "运行环境")}: {envSummary}");
        sb.AppendLine($"{T("Data directory", "数据目录")}: {directory}");
        sb.Append(envDetail);
        return sb.ToString();
    }

    private static bool IsCurrentProcessElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static DriverServiceInfo InspectService(string serviceName, string? expectedOwnedImagePath)
    {
        var isRegisteredDriver = false;
        string? imagePath = null;
        try
        {
            var keyPath = $@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\{serviceName}";
            isRegisteredDriver = Registry.GetValue(keyPath, "Type", null) is 1;
            if (Registry.GetValue(keyPath, "ImagePath", null) is string rawPath && !string.IsNullOrWhiteSpace(rawPath))
                imagePath = NormalizeServiceImagePath(rawPath);
        }
        catch (Exception e) when (e is SecurityException or UnauthorizedAccessException or IOException)
        {
        }

        DriverServiceState state;
        try
        {
            using var service = new ServiceController(serviceName);
            state = service.Status switch
            {
                ServiceControllerStatus.Running => DriverServiceState.Running,
                ServiceControllerStatus.Stopped => DriverServiceState.Stopped,
                _ => DriverServiceState.Pending
            };
        }
        catch (InvalidOperationException)
        {
            state = isRegisteredDriver ? DriverServiceState.Pending : DriverServiceState.NotInstalled;
        }
        catch (Win32Exception)
        {
            state = DriverServiceState.Unknown;
        }

        var isOwned = expectedOwnedImagePath != null &&
            imagePath != null &&
            string.Equals(NormalizeFullPath(imagePath), NormalizeFullPath(expectedOwnedImagePath), StringComparison.OrdinalIgnoreCase);

        return new DriverServiceInfo(serviceName, state, isRegisteredDriver, imagePath, isOwned);
    }

    private static (int Owned, int External, bool HasUnverified) InspectWdsocksProcesses(string baseDir)
    {
        var expectedPath = NormalizeFullPath(Path.Combine(baseDir, WdsocksRelativePath));
        var processes = Process.GetProcessesByName("WDSocks");
        var owned = 0;
        var external = 0;
        var hasUnverified = false;
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    var fileName = process.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(fileName))
                        hasUnverified = true;
                    else if (string.Equals(NormalizeFullPath(fileName), expectedPath, StringComparison.OrdinalIgnoreCase))
                        owned++;
                    else
                        external++;
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException)
                {
                    try
                    {
                        if (!process.HasExited)
                            hasUnverified = true;
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                    {
                        hasUnverified = true;
                    }
                }
            }
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }

        return (owned, external, hasUnverified);
    }

    private static IReadOnlyList<ComponentCheckItem> InspectWinDivertComponents(string baseDir) =>
        EnvironmentChecker.InspectWinDivertComponents(baseDir).Select(component =>
        {
            var (path, exists, valid) = component;
            if (!exists)
                return new ComponentCheckItem(path, ComponentFileState.Missing);
            if (valid)
                return new ComponentCheckItem(path, ComponentFileState.Valid);
            return new ComponentCheckItem(path, ComponentFileState.Invalid, Path.GetFileName(path) == "RouteHelper.bin"
                ? T("Missing required exports", "缺少所需导出接口")
                : T("SHA-256 mismatch", "SHA-256 不匹配"));
        }).ToArray();

    private static string NormalizeServiceImagePath(string rawPath)
    {
        var path = rawPath.Trim().Trim('"');
        if (path.StartsWith(@"\??\", StringComparison.Ordinal))
            path = path[4..];
        return path;
    }

    private static string NormalizeFullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }
}
