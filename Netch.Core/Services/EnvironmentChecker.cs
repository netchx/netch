using System.ComponentModel;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.ServiceProcess;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Win32;
using Netch.Controllers;
using Netch.Enums;
using Netch.Models;
using Netch.Models.Modes;
using Netch.Servers;
using Netch.Utils;
using Windows.Win32;
using Windows.Win32.System.SystemInformation;

namespace Netch.Services;

internal interface IEnvironmentProbe
{
    bool IsWindowsVersionAtLeast(int major, int minor, int build);

    bool IsArm64Emulated();

    bool FileExists(string path);

    bool CanLoadNativeLibrary(string libraryName);

    string SystemDirectory { get; }

    bool IsDriverInstalled(string serviceName);
    bool IsElevated();
    bool IsWDSocksRunning();
    bool OwnsActiveWinDivert => false;
    bool IsReusableWinDivert => false;
    bool IsTcpPortFree(ushort port);
    bool IsWinDivertFileValid(string path);
    bool? IsNpcapWinPcapCompatible();
    bool HasX64Library(string path);

    /// <summary>Names exported by a PE image, or null when the file cannot be read as one.</summary>
    IReadOnlySet<string>? GetNativeExports(string path);

    bool SupportsX8664V3();

    bool? IsServiceRunning(string serviceName);
}

internal sealed class DefaultEnvironmentProbe : IEnvironmentProbe
{
    public static DefaultEnvironmentProbe Instance { get; } = new();

    private DefaultEnvironmentProbe()
    {
    }

    public bool IsWindowsVersionAtLeast(int major, int minor, int build) =>
        OperatingSystem.IsWindowsVersionAtLeast(major, minor, build);

    public bool IsArm64Emulated()
    {
        try
        {
            using var currentProcess = Process.GetCurrentProcess();
            if (!PInvoke.IsWow64Process2(currentProcess.SafeHandle, out _, out var nativeMachine))
                return false;

            return nativeMachine == IMAGE_FILE_MACHINE.IMAGE_FILE_MACHINE_ARM64;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    public bool FileExists(string path) => File.Exists(path);

    public bool CanLoadNativeLibrary(string libraryName)
    {
        if (!NativeLibrary.TryLoad(libraryName, out var handle))
            return false;

        NativeLibrary.Free(handle);
        return true;
    }

    public string SystemDirectory => Environment.SystemDirectory;

    public bool IsDriverInstalled(string serviceName) =>
        Registry.GetValue($@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\{serviceName}", "Type", null) is 1;

    public bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public bool IsWDSocksRunning()
    {
        var processes = Process.GetProcessesByName("WDSocks");
        try { return processes.Any(p => !WinDivertController.OwnsProcess(p.Id)); }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    public bool OwnsActiveWinDivert => MainController.WinDivert?.IsRunning == true;

    public bool IsReusableWinDivert
    {
        get
        {
            var image = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\WinDivert",
                "ImagePath", null) as string;
            image = image?.Trim('"');
            if (image?.StartsWith(@"\??\", StringComparison.Ordinal) == true)
                image = image[4..];
            return string.Equals(image, Path.Combine(Bootstrap.BinDirectory, "WinDivert64.sys"),
                StringComparison.OrdinalIgnoreCase) && IsServiceRunning("WinDivert") == false;
        }
    }

    public bool IsTcpPortFree(ushort port)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp)
            {
                DualMode = true, ExclusiveAddressUse = true
            };
            socket.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
            return true;
        }
        catch (SocketException) { return false; }
    }

    private static readonly Lazy<Dictionary<string, string>?> WinDivertHashes = new(() =>
        System.Text.Json.JsonSerializer.Deserialize(EmbedUtils.GetEmbedText("Netch.WDSocks"),
            CoreJson.Default.DictionaryStringString));

    public bool IsWinDivertFileValid(string path)
    {
        // Pin the same signed SDK images as WDSocks.verify. Never load a candidate DLL to inspect it.
        try
        {
            using var stream = File.OpenRead(path);
            // A stock WDSocks.exe is also an x64 PE but cannot enforce the Netch guard or DNS contract.
            var pins = WinDivertHashes.Value;
            return pins != null && pins.TryGetValue(Path.GetFileName(path), out var expected) &&
                Convert.ToHexString(SHA256.HashData(stream)) == expected;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return false;
        }
    }

    public bool? IsNpcapWinPcapCompatible() =>
        Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\npcap\Parameters", "WinPcapCompatible", null)
            is int value ? value != 0 : null;

    public bool HasX64Library(string path)
    {
        try
        {
            using var reader = new PEReader(File.OpenRead(path));
            var headers = reader.PEHeaders;
            if (headers.PEHeader == null || !headers.IsDll)
                return false;

            if (headers.CoffHeader.Machine == Machine.Amd64)
                return true;

            // Npcap ships ARM64X DLLs on Windows on Arm.
            const uint x64Compatible = (1u << 1) | (1u << 4);
            return headers.CoffHeader.Machine == Machine.Arm64 && IsArm64Emulated()
                && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621)
                && RtlGetImageFileMachines(path, out var machines) == 0 && (machines & x64Compatible) != 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return false;
        }
    }

    [DllImport("ntdll.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RtlGetImageFileMachines(string path, out uint machines);

    public IReadOnlySet<string>? GetNativeExports(string path)
    {
        try
        {
            using var reader = new PEReader(File.OpenRead(path));
            var exportTable = reader.PEHeaders.PEHeader?.ExportTableDirectory;
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (exportTable is not { RelativeVirtualAddress: > 0, Size: > 0 } table)
                return names;

            // IMAGE_EXPORT_DIRECTORY: NumberOfNames at +24, AddressOfNames at +32.
            var directory = reader.GetSectionData(table.RelativeVirtualAddress).GetReader();
            directory.Offset = 24;
            var count = directory.ReadInt32();
            directory.Offset = 32;
            var tableRva = directory.ReadInt32();
            if (count < 0 || tableRva <= 0)
                return null;
            var nameTable = reader.GetSectionData(tableRva).GetReader();
            if (count > nameTable.RemainingBytes / sizeof(int))
                return null;
            for (var i = 0; i < count; i++)
            {
                var rva = nameTable.ReadInt32();
                if (rva <= 0)
                    return null;
                var name = reader.GetSectionData(rva).GetReader();
                var length = name.IndexOf(0);
                if (length < 0)
                    return null;

                names.Add(name.ReadUTF8(length));
            }

            return names;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public bool SupportsX8664V3() =>
        Avx2.IsSupported
        && Bmi1.IsSupported
        && Bmi2.IsSupported
        && Fma.IsSupported
        && Lzcnt.IsSupported
        && Popcnt.IsSupported;

    public bool? IsServiceRunning(string serviceName)
    {
        try
        {
            using var service = new ServiceController(serviceName);
            return service.Status == ServiceControllerStatus.Running;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return null;
        }
    }
}

public sealed record EnvironmentReport(
    bool IsOsSupported,
    bool IsArm64Emulated,
    IReadOnlyList<string> MissingCoreFiles,
    IReadOnlyList<string> MissingProcessFiles,
    IReadOnlyList<string> MissingTunFiles,
    IReadOnlyList<string> MissingShareFiles,
    NpcapStatus Npcap,
    bool HasVcRedistX64,
    bool SupportsAvx2V3,
    bool? IsBfeRunning)
{
    /// <summary>Present files left over from an older release that this version cannot use.</summary>
    public IReadOnlyList<string> OutdatedProcessFiles { get; init; } = [];

    public IReadOnlyList<string> AllMissingBinFiles { get; } = MissingCoreFiles
        .Concat(MissingProcessFiles)
        .Concat(MissingTunFiles)
        .Concat(MissingShareFiles)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();
}

public static class EnvironmentChecker
{
    public const int MinimumWindowsBuild = 17763;
    public const string NpcapDownloadUrl = "https://npcap.com/";
    public const string VcRedistX64DownloadUrl = "https://aka.ms/vc14/vc_redist.x64.exe";
    public const string DotNet10DesktopDownloadUrl = "https://dotnet.microsoft.com/download/dotnet/10.0";

    private const string MihomoFile = "bin\\mihomo.exe";
    private const string XrayFile = "bin\\xray.exe";
    private const string RootSingboxFile = "bin\\sing-box.exe";
    private const string RootLibcronetFile = "bin\\libcronet.dll";
    private const string SubdirSingboxFile = "bin\\sing_box\\sing-box.exe";
    private const string SubdirLibcronetFile = "bin\\sing_box\\libcronet.dll";
    private const string AioDnsRuleFile = Constants.AioDnsRuleFile;
    private const string RedirectorFile = "bin\\Redirector.bin";

    internal const ushort WinDivertPort = 39179;
    internal const string WDSocksFile = @"bin\WDSocks.exe";
    private static readonly string[] WinDivertFiles = [WDSocksFile, @"bin\WinDivert.dll", @"bin\WinDivert64.sys", WinDivertMatcher.Library];
    private static readonly string[] WinDivertServices = ["WinDivert", "WinDivert1.4", "WinDivert14", "PortmasterKext"];

    private static readonly string[] ProcessFiles =
    [
        Constants.NFDriver,
        "bin\\nfapi.dll",
        RedirectorFile
    ];

    private static readonly string[] TunFiles =
    [
        Constants.WintunDllFile,
        Constants.TUN2SocksFile,
        "bin\\RouteHelper.bin"
    ];

    private static readonly string[] ShareFiles =
    [
        "bin\\pcap2socks.exe"
    ];

    public static bool HasLibcronet(string path) => HasLibcronet(DefaultEnvironmentProbe.Instance, path);

    private static bool HasLibcronet(IEnvironmentProbe probe, string path) =>
        probe.FileExists(path) && probe.HasX64Library(path) && probe.GetNativeExports(path) is { } exports &&
        exports.Contains("Cronet_Engine_Create") && exports.Contains("Cronet_UrlRequest_Create");

    public static bool IsOsSupported => DefaultEnvironmentProbe.Instance.IsWindowsVersionAtLeast(10, 0, MinimumWindowsBuild);

    // Starting a truncated executable to ask for its version can block on a
    // Windows loader dialog before Process.Start returns and our timeout begins.
    public static bool HasExecutableImage(string path)
    {
        try
        {
            using var reader = new PEReader(File.OpenRead(path));
            var headers = reader.PEHeaders;
            return headers.PEHeader != null && headers.IsExe && !headers.IsDll;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return false;
        }
    }

    public static EnvironmentReport Inspect(string? baseDir = null) =>
        Inspect(NormalizeBaseDir(baseDir), DefaultEnvironmentProbe.Instance);

    internal static EnvironmentReport Inspect(string baseDir, IEnvironmentProbe probe)
    {
        ArgumentNullException.ThrowIfNull(baseDir);
        ArgumentNullException.ThrowIfNull(probe);

        var missingCore = new List<string>();
        foreach (var file in new[] { MihomoFile, AioDnsRuleFile })
        {
            if (!probe.FileExists(Path.Combine(baseDir, file)))
                missingCore.Add(file);
        }

        var hasRootSingbox = probe.FileExists(Path.Combine(baseDir, RootSingboxFile));
        var hasSubdirSingbox = probe.FileExists(Path.Combine(baseDir, SubdirSingboxFile));
        // Optional cores may be absent. A partial sing-box installation still needs repair.
        if (hasRootSingbox || hasSubdirSingbox)
        {
            var cronetFile = hasRootSingbox ? RootLibcronetFile : SubdirLibcronetFile;
            var exe = hasRootSingbox ? RootSingboxFile : SubdirSingboxFile;
            if (probe.FileExists(Path.Combine(baseDir, exe + OptionalCore.InstallingSuffix)) ||
                !HasLibcronet(probe, Path.Combine(baseDir, cronetFile)))
                missingCore.Add(cronetFile);
        }
        else if (probe.FileExists(Path.Combine(baseDir, SubdirLibcronetFile)))
            missingCore.Add(SubdirSingboxFile);

        var winDivert = Global.Settings.Redirector.Driver == ProcessDriver.WinDivert;
        var missingProcess = CollectMissingFiles(baseDir, winDivert ? WinDivertFiles : ProcessFiles, probe);
        var missingTun = CollectMissingFiles(baseDir, TunFiles, probe);
        var missingShare = CollectMissingFiles(baseDir, ShareFiles, probe);

        var npcap = DetectNpcap(probe);
        var hasVcRedist = probe.CanLoadNativeLibrary("vcruntime140.dll");

        return new EnvironmentReport(
            probe.IsWindowsVersionAtLeast(10, 0, MinimumWindowsBuild),
            probe.IsArm64Emulated(),
            missingCore,
            missingProcess,
            missingTun,
            missingShare,
            npcap,
            hasVcRedist,
            probe.SupportsX8664V3(),
            probe.IsServiceRunning("BFE"))
        {
            OutdatedProcessFiles = winDivert
                ? WinDivertFiles.Except(missingProcess).Where(f => !ValidWinDivertFile(probe, Path.Combine(baseDir, f))).ToArray()
                : CollectOutdatedProcessFiles(baseDir, missingProcess, probe)
        };
    }

    public static IReadOnlyList<DependencyIssue> GetIssuesForModes(IReadOnlyList<Mode> modes, string? baseDir = null) =>
        GetIssuesForModes(modes, NormalizeBaseDir(baseDir), DefaultEnvironmentProbe.Instance);

    internal static IReadOnlyList<DependencyIssue> GetIssuesForModes(
        IReadOnlyList<Mode> modes,
        string baseDir,
        IEnvironmentProbe probe)
    {
        ArgumentNullException.ThrowIfNull(modes);
        ArgumentNullException.ThrowIfNull(baseDir);
        ArgumentNullException.ThrowIfNull(probe);

        if (modes.Count == 0)
            return Array.Empty<DependencyIssue>();

        return CollectModeIssues(modes, baseDir, probe);
    }

    public static IReadOnlyList<DependencyIssue> GetIssuesForBuiltInCore(
        Server server,
        IReadOnlyList<Mode> modes,
        string? baseDir = null) =>
        GetIssuesForBuiltInCore(server, modes, NormalizeBaseDir(baseDir), DefaultEnvironmentProbe.Instance);

    internal static IReadOnlyList<DependencyIssue> GetIssuesForBuiltInCore(
        Server server,
        IReadOnlyList<Mode> modes,
        string baseDir,
        IEnvironmentProbe probe)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(modes);
        ArgumentNullException.ThrowIfNull(baseDir);
        ArgumentNullException.ThrowIfNull(probe);

        if (CoreSelector.DirectSocks(server, modes, out var requireLocalHttp) != null)
            return Array.Empty<DependencyIssue>();

        var customCore = server is ExternalCliServer ? null : CustomCoreHelper.ResolveForServer(server);
        var requiredFiles = new List<string>();
        var optional = false;
        if (server is ExternalCliServer || customCore?.Mode == CustomCoreMode.CliArguments)
        {
            if (requireLocalHttp && !probe.FileExists(Path.Combine(baseDir, MihomoFile)))
                requiredFiles.Add(MihomoFile);
        }
        else if (customCore == null)
        {
            switch (CoreSelector.SelectCore(server))
            {
                case CoreSelector.CoreKind.Xray:
                    optional = true;
                    if (!probe.FileExists(Path.Combine(baseDir, XrayFile)))
                        requiredFiles.Add(XrayFile);
                    break;
                case CoreSelector.CoreKind.Singbox:
                    optional = true;
                    var hasRootSingbox = probe.FileExists(Path.Combine(baseDir, RootSingboxFile));
                    var hasSubdirSingbox = probe.FileExists(Path.Combine(baseDir, SubdirSingboxFile));
                    var exe = hasRootSingbox ? RootSingboxFile : SubdirSingboxFile;
                    if ((!hasRootSingbox && !hasSubdirSingbox) ||
                        probe.FileExists(Path.Combine(baseDir, exe + OptionalCore.InstallingSuffix)))
                        requiredFiles.Add(exe);

                    if (server.ConfigType == EConfigType.Naive)
                    {
                        var cronetFile = hasRootSingbox ? RootLibcronetFile : SubdirLibcronetFile;
                        if (!HasLibcronet(probe, Path.Combine(baseDir, cronetFile)))
                            requiredFiles.Add(cronetFile);
                    }
                    break;
                default:
                    if (!probe.FileExists(Path.Combine(baseDir, MihomoFile)))
                        requiredFiles.Add(MihomoFile);
                    break;
            }
        }

        if (requiredFiles.Count == 0)
            return Array.Empty<DependencyIssue>();

        return
        [
            new DependencyIssue(
                "missing_core_files",
                DependencyScope.CoreFiles,
                i18N.Translate("Missing core binary files"),
                string.Format(
                    i18N.Translate(optional ? "Install or repair the optional core in Downloads. Missing: {0}."
                        : "Missing: {0}. Extract the full release archive and check antivirus quarantine."),
                    string.Join(", ", requiredFiles)),
                DependencyActionKind.OpenDirectory,
                i18N.Translate("Open directory"),
                baseDir)
        ];
    }

    public static void EnsureReady(Server server, IReadOnlyList<Mode> modes, string? baseDir = null) =>
        EnsureReady(server, modes, NormalizeBaseDir(baseDir), DefaultEnvironmentProbe.Instance);

    internal static void EnsureReady(
        Server server,
        IReadOnlyList<Mode> modes,
        string baseDir,
        IEnvironmentProbe probe)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(modes);
        ArgumentNullException.ThrowIfNull(baseDir);
        ArgumentNullException.ThrowIfNull(probe);

        var coreIssues = GetIssuesForBuiltInCore(server, modes, baseDir, probe);
        var modeIssues = modes.Count > 0 ? CollectModeIssues(modes, baseDir, probe) : Array.Empty<DependencyIssue>();

        if (coreIssues.Count == 0 && modeIssues.Count == 0)
            return;

        var issues = coreIssues.Concat(modeIssues).ToArray();
        var scopeTitle = ResolveScopeTitle(issues);
        throw new DependencyException(scopeTitle, issues);
    }

    public static string FormatDiagnostics(EnvironmentReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder();
        sb.AppendLine($"{i18N.Translate("Core files")}: {(report.MissingCoreFiles.Count == 0 ? i18N.Translate("Complete") : string.Format(i18N.Translate("Missing {0}"), string.Join(", ", report.MissingCoreFiles)))}");
        sb.AppendLine($"{i18N.Translate("Process mode files")}: {FormatProcessFiles(report)}");
        sb.AppendLine($"{i18N.Translate("TUN mode files")}: {(report.MissingTunFiles.Count == 0 ? i18N.Translate("Complete") : string.Format(i18N.Translate("Missing {0}"), string.Join(", ", report.MissingTunFiles)))}");
        sb.AppendLine($"{i18N.Translate("Share mode files")}: {(report.MissingShareFiles.Count == 0 ? i18N.Translate("Complete") : string.Format(i18N.Translate("Missing {0}"), string.Join(", ", report.MissingShareFiles)))}");
        sb.AppendLine($"{i18N.Translate("BFE service")}: {FormatBfeStatus(report.IsBfeRunning)}");
        sb.AppendLine($"CPU AVX2 (x86-64-v3): {(report.SupportsAvx2V3 ? i18N.Translate("Supported") : i18N.Translate("Unsupported"))}");
        sb.AppendLine($"Npcap: {FormatNpcapStatus(report.Npcap)}");
        sb.Append($"VC++ v14 (x64): {(report.HasVcRedistX64 ? i18N.Translate("Installed") : i18N.Translate("Not installed"))}");
        return sb.ToString();
    }

    private static string FormatProcessFiles(EnvironmentReport report)
    {
        var items = new List<string>();
        if (report.MissingProcessFiles.Count > 0)
            items.Add(string.Format(i18N.Translate("Missing {0}"), string.Join(", ", report.MissingProcessFiles)));

        if (report.OutdatedProcessFiles.Count > 0)
            items.Add(string.Format(i18N.Translate("Outdated {0}"), string.Join(", ", report.OutdatedProcessFiles)));

        return items.Count == 0 ? i18N.Translate("Complete") : string.Join(" · ", items);
    }

    public static string FormatBfeStatus(bool? running) => running switch
    {
        true => i18N.Translate("Running"),
        false => i18N.Translate("Stopped"),
        null => i18N.Translate("Unknown")
    };

    public static string FormatNpcapStatus(NpcapStatus status) => status switch
    {
        NpcapStatus.Ready => i18N.Translate("WinPcap compatible"),
        NpcapStatus.MissingWinPcapCompat => i18N.Translate("WinPcap compatibility disabled"),
        NpcapStatus.Incomplete => i18N.Translate("Capture driver installation incomplete"),
        _ => i18N.Translate("Not installed")
    };

    internal static string? DriverConflict(ProcessDriver driver, IEnvironmentProbe probe)
    {
        if (probe.IsWDSocksRunning())
            return i18N.Translate("WDSocks or its protection process is still running. Close the target application before retrying.");

        foreach (var name in WinDivertServices)
        {
            if (name == "WinDivert" && driver == ProcessDriver.WinDivert)
            {
                // Scene preflight precedes disconnect. Actual startup rechecks ownership.
                if (probe.IsDriverInstalled(name) && !probe.OwnsActiveWinDivert && !probe.IsReusableWinDivert)
                    return i18N.TranslateFormat("Conflicting filter service: {0}.", name);
            }
            else if ((driver == ProcessDriver.WinDivert || name != "PortmasterKext") && probe.IsServiceRunning(name) == true)
                return i18N.TranslateFormat("Conflicting filter service: {0}.", name);
        }
        if (driver == ProcessDriver.WinDivert && probe.IsServiceRunning("netfilter2") != false)
            return i18N.TranslateFormat("Conflicting filter service: {0}.", "netfilter2");
        return null;
    }

    // Use the incoming archive's manifest: the installed client pins a
    // different WDSocks version. This checks consistency after extraction.
    public static void CheckProcessUpdate(string source)
    {
        var manifest = Path.Combine(source, "licenses", "WDSocks.json");
        if (!File.Exists(manifest) && !WinDivertFiles.Where(f => f != WinDivertMatcher.Library)
                .Any(f => File.Exists(Path.Combine(source, f))))
            return; // Earlier NF-only archive.
        if (!File.Exists(manifest))
            throw new InvalidDataException("The update archive is missing licenses/WDSocks.json.");
        var pins = System.Text.Json.JsonSerializer.Deserialize(File.ReadAllBytes(manifest),
            CoreJson.Default.DictionaryStringString) ?? throw new InvalidDataException("Invalid WDSocks manifest.");
        foreach (var relative in WinDivertFiles)
        {
            var path = Path.Combine(source, relative);
            var file = Path.GetFileName(relative);
            if (!File.Exists(path))
                throw new InvalidDataException($"The update archive is missing {relative}.");
            if (relative == WinDivertMatcher.Library)
            {
                if (!ValidWinDivertFile(DefaultEnvironmentProbe.Instance, path))
                    throw new InvalidDataException("RouteHelper.bin is missing process rule exports.");
                continue;
            }
            using var stream = File.OpenRead(path);
            if (!pins.TryGetValue(file, out var digest) ||
                !string.Equals(Convert.ToHexString(SHA256.HashData(stream)), digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(i18N.TranslateFormat("Invalid WinDivert component: {0}.", file));
        }
    }

    // Maintenance must apply the same hash, architecture and export checks as startup.
    public static IEnumerable<(string RelativePath, bool Exists, bool Valid)> InspectWinDivertComponents(string baseDir)
    {
        var probe = DefaultEnvironmentProbe.Instance;
        foreach (var relative in WinDivertFiles)
        {
            var path = Path.Combine(baseDir, relative);
            var exists = probe.FileExists(path);
            yield return (relative, exists, exists && ValidWinDivertFile(probe, path));
        }
    }

    private static bool ValidWinDivertFile(IEnvironmentProbe probe, string path) =>
        Path.GetFileName(path).Equals("RouteHelper.bin", StringComparison.OrdinalIgnoreCase)
            ? probe.HasX64Library(path) && probe.GetNativeExports(path) is { } exports && WinDivertMatcher.Exports.All(exports.Contains)
            : probe.IsWinDivertFileValid(path);

    internal static IEnumerable<string> WinDivertIssues(string baseDir, IEnvironmentProbe probe)
    {
        var missing = CollectMissingFiles(baseDir, WinDivertFiles, probe);
        if (missing.Count > 0)
            yield return i18N.TranslateFormat("Missing WinDivert components: {0}.", string.Join(", ", missing.Select(Path.GetFileName)));
        foreach (var file in WinDivertFiles.Except(missing))
        {
            var full = Path.Combine(baseDir, file);
            if (!ValidWinDivertFile(probe, full))
                yield return i18N.TranslateFormat("Invalid WinDivert component: {0}.", file);
        }
        if (!probe.IsElevated())
            yield return i18N.Translate("WinDivert requires administrator privileges.");
        if (!probe.IsTcpPortFree(WinDivertPort) && !probe.IsTcpPortFree(0))
            yield return i18N.TranslateFormat("The {0} port is in use.", $"TCP {WinDivertPort}");
    }

    internal static IReadOnlyList<DependencyIssue> GetProcessDriverIssues(ProcessDriver driver) =>
        CollectModeIssues([new Models.Modes.ProcessMode.Redirector()], Global.NetchDir, DefaultEnvironmentProbe.Instance, driver);

    private static IReadOnlyList<DependencyIssue> CollectModeIssues(
        IReadOnlyList<Mode> modes,
        string baseDir,
        IEnvironmentProbe probe,
        ProcessDriver? selectedDriver = null)
    {
        var issues = new List<DependencyIssue>();
        bool? isArm64 = null;
        var addedArm64 = false;

        bool IsArm64() => isArm64 ??= probe.IsArm64Emulated();

        var types = modes.Select(m => m.Type).Distinct().ToArray();
        foreach (var type in types)
        {
            switch (type)
            {
                case ModeType.ProcessMode:
                    if (IsArm64() && !addedArm64)
                    {
                        addedArm64 = true;
                        issues.Add(CreateArm64DriverIssue(DependencyScope.ProcessMode));
                    }

                    var driver = selectedDriver ?? Global.Settings.Redirector.Driver;
                    if (DriverConflict(driver, probe) is { } conflict)
                        issues.Add(new("filter_conflict", DependencyScope.ProcessMode, i18N.Translate("Process mode"), conflict));
                    if (driver == ProcessDriver.WinDivert)
                    {
                        foreach (var issue in WinDivertIssues(baseDir, probe))
                            issues.Add(new("windivert", DependencyScope.ProcessMode, "WinDivert", issue));
                    }
                    else if (driver != ProcessDriver.NF)
                        issues.Add(new("unknown_driver", DependencyScope.ProcessMode, i18N.Translate("Process mode"),
                            i18N.Translate("Unknown process driver.")));
                    else
                    {
                        var missingProcess = CollectMissingFiles(baseDir, ProcessFiles, probe);
                        if (missingProcess.Count > 0)
                        {
                            issues.Add(new DependencyIssue(
                                "missing_process_files",
                                DependencyScope.ProcessMode,
                                i18N.Translate("Missing Process mode files"),
                                string.Format(
                                    i18N.Translate("Missing: {0}. Extract the full release archive and check antivirus quarantine."),
                                    string.Join(", ", missingProcess)),
                                DependencyActionKind.OpenDirectory,
                                i18N.Translate("Open directory"),
                                baseDir));
                        }

                        var outdatedProcess = CollectOutdatedProcessFiles(baseDir, missingProcess, probe);
                        if (outdatedProcess.Count > 0)
                        {
                            issues.Add(new DependencyIssue(
                                "outdated_process_files",
                                DependencyScope.ProcessMode,
                                i18N.Translate("Outdated Process mode files"),
                                string.Format(
                                    i18N.Translate("Outdated: {0}. It is from an older Netch release. Extract the full release archive to a new folder."),
                                    string.Join(", ", outdatedProcess)),
                                DependencyActionKind.OpenDirectory,
                                i18N.Translate("Open directory"),
                                baseDir));
                        }
                    }

                    if (probe.IsServiceRunning("BFE") == false)
                    {
                        issues.Add(new DependencyIssue(
                            "bfe_service_stopped",
                            DependencyScope.ProcessMode,
                            i18N.Translate("Base Filtering Engine (BFE) service is stopped"),
                            i18N.Translate("Process mode requires the Windows Base Filtering Engine (BFE) service to be running."),
                            DependencyActionKind.OpenServices,
                            i18N.Translate("Open Services"),
                            "services.msc"));
                    }
                    break;

                case ModeType.TunMode:
                    if (IsArm64() && !addedArm64)
                    {
                        addedArm64 = true;
                        issues.Add(CreateArm64DriverIssue(DependencyScope.TunMode));
                    }

                    var missingTun = CollectMissingFiles(baseDir, TunFiles, probe);
                    if (missingTun.Count > 0)
                    {
                        issues.Add(new DependencyIssue(
                            "missing_tun_files",
                            DependencyScope.TunMode,
                            i18N.Translate("Missing TUN mode files"),
                            string.Format(
                                i18N.Translate("Missing: {0}. Extract the full release archive and check antivirus quarantine."),
                                string.Join(", ", missingTun)),
                            DependencyActionKind.OpenDirectory,
                            i18N.Translate("Open directory"),
                            baseDir));
                    }
                    break;

                case ModeType.ShareMode:
                    var missingShare = CollectMissingFiles(baseDir, ShareFiles, probe);
                    if (missingShare.Count > 0)
                    {
                        issues.Add(new DependencyIssue(
                            "missing_share_files",
                            DependencyScope.ShareMode,
                            i18N.Translate("Missing Share mode files"),
                            string.Format(
                                i18N.Translate("Missing: {0}. Extract the full release archive and check antivirus quarantine."),
                                string.Join(", ", missingShare)),
                            DependencyActionKind.OpenDirectory,
                            i18N.Translate("Open directory"),
                            baseDir));
                    }

                    issues.AddRange(GetPcapDependencyIssues(probe));
                    break;
            }
        }

        return issues;
    }

    private static IReadOnlyList<string> CollectOutdatedProcessFiles(
        string baseDir,
        IReadOnlyList<string> missingProcessFiles,
        IEnvironmentProbe probe)
    {
        if (missingProcessFiles.Contains(RedirectorFile, StringComparer.OrdinalIgnoreCase))
            return [];

        // Leave unreadable images to the loader; only flag a readable Redirector.bin that lacks imported functions.
        var exports = probe.GetNativeExports(Path.Combine(baseDir, RedirectorFile));
        if (exports == null || Interops.Redirector.RequiredExports.All(exports.Contains))
            return [];

        return [RedirectorFile];
    }

    private static DependencyIssue CreateArm64DriverIssue(DependencyScope scope) => new(
        "arm64_driver_unsupported",
        scope,
        i18N.Translate("x64 kernel drivers are not supported on ARM64 Windows"),
        i18N.Translate("Process mode and TUN mode rely on x64 drivers that cannot load under ARM64 emulation. Use Web proxy mode instead."));

    public static IReadOnlyList<DependencyIssue> GetPcapDependencyIssues() =>
        GetPcapDependencyIssues(DefaultEnvironmentProbe.Instance);

    internal static IReadOnlyList<DependencyIssue> GetPcapDependencyIssues(IEnvironmentProbe probe)
    {
        var issues = new List<DependencyIssue>(2);
        var captureIssue = DetectNpcap(probe) switch
        {
            NpcapStatus.Missing => (
                "npcap_missing", "Neither Npcap nor WinPcap is installed",
                "Install Npcap with \"Install Npcap in WinPcap API-compatible Mode\" checked."),
            NpcapStatus.MissingWinPcapCompat => (
                "npcap_winpcap_compat", "Npcap WinPcap compatibility mode is disabled",
                "Npcap is installed, but WinPcap API-compatible mode is not enabled. Reinstall Npcap with \"Install Npcap in WinPcap API-compatible Mode\" checked."),
            NpcapStatus.Incomplete => (
                "pcap_install_incomplete", "Capture driver installation incomplete",
                "A compatible Packet.dll is missing from the Windows system directory. Repair the capture driver installation."),
            _ => default
        };
        if (captureIssue is (string code, string title, string detail))
        {
            issues.Add(new DependencyIssue(code, DependencyScope.ShareMode, i18N.Translate(title), i18N.Translate(detail),
                DependencyActionKind.OpenUrl, i18N.Translate("Download Npcap"), NpcapDownloadUrl));
        }

        if (!probe.CanLoadNativeLibrary("vcruntime140.dll"))
        {
            issues.Add(new DependencyIssue(
                "vcredist_x64_missing",
                DependencyScope.ShareMode,
                i18N.Translate("Missing Visual C++ v14 Redistributable (x64)"),
                i18N.Translate("pcap2socks.exe requires VCRUNTIME140.dll from Microsoft Visual C++ v14 Redistributable (x64)."),
                DependencyActionKind.OpenUrl,
                i18N.Translate("Download runtime"),
                VcRedistX64DownloadUrl));
        }

        return issues;
    }

    private static NpcapStatus DetectNpcap(IEnvironmentProbe probe)
    {
        var hasNpcap = probe.IsDriverInstalled("npcap");
        var hasWinPcap = probe.IsDriverInstalled("npf");
        if (!hasNpcap && !hasWinPcap)
            return NpcapStatus.Missing;

        var npcapOnly = hasNpcap && !hasWinPcap;
        var compatible = npcapOnly ? probe.IsNpcapWinPcapCompatible() : null;
        if (compatible == false)
            return NpcapStatus.MissingWinPcapCompat;

        var systemPacket = Path.Combine(probe.SystemDirectory, "Packet.dll");
        if (probe.HasX64Library(systemPacket))
            return NpcapStatus.Ready;

        if (npcapOnly && compatible == null && !probe.FileExists(systemPacket) &&
            probe.FileExists(Path.Combine(probe.SystemDirectory, "Npcap", "Packet.dll")))
            return NpcapStatus.MissingWinPcapCompat;

        return NpcapStatus.Incomplete;
    }

    private static IReadOnlyList<string> CollectMissingFiles(string baseDir, IEnumerable<string> relativePaths, IEnvironmentProbe probe)
    {
        var missing = new List<string>();
        foreach (var file in relativePaths)
        {
            if (!probe.FileExists(Path.Combine(baseDir, file)))
                missing.Add(file);
        }
        return missing;
    }

    private static string ResolveScopeTitle(IReadOnlyList<DependencyIssue> issues)
    {
        var labels = issues
            .Select(issue => issue.Scope switch
            {
                DependencyScope.ProcessMode => i18N.Translate("Process mode"),
                DependencyScope.TunMode => i18N.Translate("TUN mode"),
                DependencyScope.ShareMode => i18N.Translate("Share mode"),
                _ => null
            })
            .Where(label => label != null)
            .Distinct()
            .ToArray();

        return labels.Length > 0 ? string.Join(" + ", labels) : i18N.Translate("Core components");
    }

    private static string NormalizeBaseDir(string? baseDir) =>
        string.IsNullOrWhiteSpace(baseDir) ? Global.NetchDir : Path.TrimEndingDirectorySeparator(baseDir);
}
