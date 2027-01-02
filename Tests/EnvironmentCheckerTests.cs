#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch;
using Netch.Enums;
using Netch.Models;
using Netch.Models.Modes;
using Netch.Models.Modes.ProcessMode;
using Netch.Models.Modes.ShareMode;
using Netch.Models.Modes.TunMode;
using Netch.Models.Modes.WebProxyMode;
using Netch.Servers;
using Netch.Services;
using Netch.Utils;

namespace Tests;

[TestClass]
[DoNotParallelize]
public class EnvironmentCheckerTests
{
    private sealed class FakeEnvironmentProbe : IEnvironmentProbe
    {
        public int WindowsBuild { get; set; } = 26100;
        public bool Arm64Emulated { get; set; }
        public string SystemDirectory { get; set; } = @"C:\Windows\System32";
        public bool Avx2V3 { get; set; } = true;
        public bool? BfeRunning { get; set; } = true;
        public bool? NpcapWinPcapCompatible { get; set; } = true;
        public HashSet<string> ExistingFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> InstalledDrivers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> X64Libraries { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> LoadableLibraries { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int FileExistsCallCount { get; private set; }
        public int CanLoadNativeLibraryCallCount { get; private set; }
        public int IsServiceRunningCallCount { get; private set; }
        public HashSet<string> LoadedLibraryQueries { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, IReadOnlySet<string>> NativeExports { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void SeedAllBinaries(string baseDir)
        {
            X64Libraries.Add(Path.Combine(baseDir, @"bin\sing_box\libcronet.dll"));
            NativeExports[Path.Combine(baseDir, @"bin\sing_box\libcronet.dll")] = new HashSet<string> { "Cronet_Engine_Create", "Cronet_UrlRequest_Create" };
            foreach (var rel in new[]
                     {
                         @"bin\mihomo.exe",
                         @"bin\xray.exe",
                         @"bin\sing_box\sing-box.exe",
                         @"bin\sing_box\libcronet.dll",
                         @"bin\aiodns.conf",
                         @"bin\nfdriver.sys",
                         @"bin\nfapi.dll",
                         @"bin\Redirector.bin",
                         @"bin\wintun.dll",
                         @"bin\tun2socks-windows-amd64.exe",
                         @"bin\RouteHelper.bin",
                         @"bin\pcap2socks.exe"
                     })
            {
                ExistingFiles.Add(Path.Combine(baseDir, rel));
            }
        }

        public bool IsWindowsVersionAtLeast(int major, int minor, int build) =>
            major < 10 || (major == 10 && minor == 0 && WindowsBuild >= build);

        public bool IsArm64Emulated() => Arm64Emulated;

        public bool FileExists(string path)
        {
            FileExistsCallCount++;
            return ExistingFiles.Contains(path);
        }

        public bool CanLoadNativeLibrary(string libraryName)
        {
            CanLoadNativeLibraryCallCount++;
            LoadedLibraryQueries.Add(libraryName);
            return LoadableLibraries.Contains(libraryName);
        }

        public bool Elevated { get; set; } = true;
        public bool WDSocksRunning { get; set; }
        public bool OwnsActiveWinDivert { get; set; }
        public bool IsReusableWinDivert { get; set; }
        public bool PortFree { get; set; } = true;
        public string? InvalidFile { get; set; }
        public HashSet<string> Active { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsElevated() => Elevated;
        public bool IsWDSocksRunning() => WDSocksRunning;
        public bool IsTcpPortFree(ushort port) => PortFree;
        public bool IsWinDivertFileValid(string path) => Path.GetFileName(path) != InvalidFile;
        public bool IsDriverInstalled(string serviceName) => InstalledDrivers.Contains(serviceName);
        public bool? IsNpcapWinPcapCompatible() => NpcapWinPcapCompatible;
        public bool HasX64Library(string path) => X64Libraries.Contains(path);

        public IReadOnlySet<string>? GetNativeExports(string path) =>
            NativeExports.TryGetValue(path, out var exports) ? exports : null;

        public bool SupportsX8664V3() => Avx2V3;

        public bool? IsServiceRunning(string serviceName)
        {
            IsServiceRunningCallCount++;
            return string.Equals(serviceName, "BFE", StringComparison.OrdinalIgnoreCase) ? BfeRunning : Active.Contains(serviceName);
        }

        public void ResetCallCounts()
        {
            FileExistsCallCount = 0;
            CanLoadNativeLibraryCallCount = 0;
            IsServiceRunningCallCount = 0;
            LoadedLibraryQueries.Clear();
        }
    }

    private Setting _savedSettings = null!;

    [TestInitialize]
    public void Setup()
    {
        i18N.Load("en-US");
        _savedSettings = Global.Settings;
        Global.Settings = new Setting();
    }

    [TestCleanup]
    public void Cleanup()
    {
        Global.Settings = _savedSettings;
        i18N.Load("en-US");
    }

    private static FakeEnvironmentProbe CreateHealthyProbe(string baseDir)
    {
        var probe = new FakeEnvironmentProbe();
        probe.SeedAllBinaries(baseDir);
        probe.InstalledDrivers.Add("npcap");
        var packet = Path.Combine(probe.SystemDirectory, "Packet.dll");
        probe.ExistingFiles.Add(packet);
        probe.X64Libraries.Add(packet);
        probe.LoadableLibraries.Add("vcruntime140.dll");
        return probe;
    }

    [TestMethod]
    public void InspectChecksWindows1809BoundaryAndArm64Emulation()
    {
        const string baseDir = @"D:\Netch";
        var probe = CreateHealthyProbe(baseDir);

        probe.WindowsBuild = 17762;
        Assert.IsFalse(EnvironmentChecker.Inspect(baseDir, probe).IsOsSupported);

        probe.WindowsBuild = 17763;
        Assert.IsTrue(EnvironmentChecker.Inspect(baseDir, probe).IsOsSupported);

        probe.Arm64Emulated = true;
        var report = EnvironmentChecker.Inspect(baseDir, probe);
        Assert.IsTrue(report.IsArm64Emulated);

        var driverIssues = EnvironmentChecker.GetIssuesForModes([new Redirector(), new TunMode()], baseDir, probe);
        Assert.AreEqual(1, driverIssues.Count(i => i.Code == "arm64_driver_unsupported"));

        var webIssues = EnvironmentChecker.GetIssuesForModes([new WebProxyMode()], baseDir, probe);
        Assert.IsEmpty(webIssues);
    }

    [TestMethod]
    public void InspectDistinguishesNpcapStatesAndChecksVcRedistOnlyForShareMode()
    {
        const string baseDir = @"D:\Netch";
        var probe = CreateHealthyProbe(baseDir);

        Assert.IsEmpty(EnvironmentChecker.GetIssuesForModes([new ShareMode()], baseDir, probe));

        probe.InstalledDrivers.Clear();
        var systemPacket = Path.Combine(probe.SystemDirectory, "Packet.dll");
        probe.X64Libraries.Clear();
        probe.ExistingFiles.Remove(systemPacket);
        var missingNpcap = EnvironmentChecker.Inspect(baseDir, probe);
        Assert.AreEqual(NpcapStatus.Missing, missingNpcap.Npcap);
        var missingIssues = EnvironmentChecker.GetIssuesForModes([new ShareMode()], baseDir, probe);
        CollectionAssert.Contains(missingIssues.Select(i => i.Code).ToArray(), "npcap_missing");

        probe.InstalledDrivers.Add("npcap");
        probe.NpcapWinPcapCompatible = false;
        probe.ExistingFiles.Add(Path.Combine(probe.SystemDirectory, "Npcap", "Packet.dll"));
        var noCompat = EnvironmentChecker.Inspect(baseDir, probe);
        Assert.AreEqual(NpcapStatus.MissingWinPcapCompat, noCompat.Npcap);
        var noCompatIssues = EnvironmentChecker.GetIssuesForModes([new ShareMode()], baseDir, probe);
        CollectionAssert.Contains(noCompatIssues.Select(i => i.Code).ToArray(), "npcap_winpcap_compat");

        probe.NpcapWinPcapCompatible = true;
        Assert.AreEqual(NpcapStatus.Incomplete, EnvironmentChecker.Inspect(baseDir, probe).Npcap);
        Assert.AreEqual("pcap_install_incomplete", EnvironmentChecker.GetPcapDependencyIssues(probe).Single().Code);

        probe.ExistingFiles.Add(systemPacket);
        Assert.AreEqual("pcap_install_incomplete", EnvironmentChecker.GetPcapDependencyIssues(probe).Single().Code);

        probe.X64Libraries.Add(systemPacket);
        Assert.IsEmpty(EnvironmentChecker.GetPcapDependencyIssues(probe));
        Assert.IsEmpty(EnvironmentChecker.GetIssuesForModes([new ShareMode()], baseDir, probe));

        probe.InstalledDrivers.Clear();
        probe.InstalledDrivers.Add("npf");
        Assert.IsEmpty(EnvironmentChecker.GetPcapDependencyIssues(probe));
        CollectionAssert.AreEquivalent(new[] { "vcruntime140.dll" }, probe.LoadedLibraryQueries.ToArray());

        probe.LoadableLibraries.Clear();
        var vcMissingShare = EnvironmentChecker.GetIssuesForModes([new ShareMode()], baseDir, probe);
        Assert.AreEqual(1, vcMissingShare.Count);
        Assert.AreEqual("vcredist_x64_missing", vcMissingShare[0].Code);

        Assert.IsEmpty(EnvironmentChecker.GetIssuesForModes([new Redirector(), new WebProxyMode()], baseDir, probe));
        Assert.IsEmpty(EnvironmentChecker.GetIssuesForModes([new TunMode()], baseDir, probe));
    }

    [TestMethod]
    public void NpcapCompatibilityDisabledRequiresAWinPcapProviderEvenWithPacketDll()
    {
        const string baseDir = @"D:\Netch";
        var probe = CreateHealthyProbe(baseDir);
        probe.NpcapWinPcapCompatible = false;

        Assert.AreEqual("npcap_winpcap_compat", EnvironmentChecker.GetPcapDependencyIssues(probe).Single().Code);

        probe.InstalledDrivers.Add("npf");
        Assert.IsEmpty(EnvironmentChecker.GetPcapDependencyIssues(probe));
    }

    [TestMethod]
    public void TunModeAllowsCpuWithoutAvx2AndProcessModeStillRequiresBfe()
    {
        const string baseDir = @"D:\Netch";
        var probe = CreateHealthyProbe(baseDir);

        probe.Avx2V3 = false;
        probe.BfeRunning = false;

        Assert.IsFalse(EnvironmentChecker.Inspect(baseDir, probe).SupportsAvx2V3);
        Assert.IsEmpty(EnvironmentChecker.GetIssuesForModes([new TunMode()], baseDir, probe));

        var processIssues = EnvironmentChecker.GetIssuesForModes([new Redirector()], baseDir, probe);
        Assert.AreEqual(1, processIssues.Count);
        Assert.AreEqual("bfe_service_stopped", processIssues[0].Code);

        probe.BfeRunning = null;
        Assert.IsEmpty(EnvironmentChecker.GetIssuesForModes([new Redirector()], baseDir, probe));
        Assert.IsEmpty(EnvironmentChecker.GetIssuesForModes([new ShareMode(), new WebProxyMode()], baseDir, probe));
    }

    [TestMethod]
    public void ProcessModeReportsRedirectorFromOlderRelease()
    {
        const string baseDir = @"D:\Netch";
        var probe = CreateHealthyProbe(baseDir);
        var redirector = Path.Combine(baseDir, @"bin\Redirector.bin");

        // Exports of a 1.9.x Redirector.bin, which rejects the rule and tracking options used by v2.
        probe.NativeExports[redirector] = new HashSet<string>
        {
            "aio_register", "aio_unregister", "aio_dial", "aio_init", "aio_free", "aio_getUP", "aio_getDL"
        };

        var issues = EnvironmentChecker.GetIssuesForModes([new Redirector()], baseDir, probe);
        Assert.AreEqual(1, issues.Count);
        Assert.AreEqual("outdated_process_files", issues[0].Code);
        Assert.AreEqual(DependencyScope.ProcessMode, issues[0].Scope);
        Assert.Contains("bin\\Redirector.bin", issues[0].Detail);
        Assert.Contains("older Netch release", issues[0].Detail);

        var server = new SocksServer("127.0.0.1", 1080);
        var ex = Assert.ThrowsExactly<DependencyException>(() => EnvironmentChecker.EnsureReady(server, [new Redirector()], baseDir, probe));
        Assert.AreEqual("outdated_process_files", ex.Issues.Single().Code);

        var diag = EnvironmentChecker.FormatDiagnostics(EnvironmentChecker.Inspect(baseDir, probe));
        Assert.Contains("Process mode files: Outdated bin\\Redirector.bin", diag);

        var nfapi = Path.Combine(baseDir, @"bin\nfapi.dll");
        probe.ExistingFiles.Remove(nfapi);
        var mixedReport = EnvironmentChecker.Inspect(baseDir, probe);
        Assert.Contains("Process mode files: Missing bin\\nfapi.dll · Outdated bin\\Redirector.bin",
            EnvironmentChecker.FormatDiagnostics(mixedReport));
        probe.ExistingFiles.Add(nfapi);

        // Other modes do not need Redirector.bin.
        Assert.IsEmpty(EnvironmentChecker.GetIssuesForModes([new TunMode(), new WebProxyMode()], baseDir, probe));

        probe.NativeExports[redirector] = new HashSet<string>(Netch.Interops.Redirector.RequiredExports);
        Assert.IsEmpty(EnvironmentChecker.GetIssuesForModes([new Redirector()], baseDir, probe));
        Assert.Contains("Process mode files: Complete", EnvironmentChecker.FormatDiagnostics(EnvironmentChecker.Inspect(baseDir, probe)));

        // A 2.3.1 binary has the old entry point only.
        var previousExports = new HashSet<string>(Netch.Interops.Redirector.RequiredExports) { "aio_init" };
        Assert.IsTrue(previousExports.Remove("aio_init_ex"));
        probe.NativeExports[redirector] = previousExports;
        Assert.AreEqual("outdated_process_files",
            EnvironmentChecker.GetIssuesForModes([new Redirector()], baseDir, probe).Single().Code);

        // An unreadable image is left to the loader instead of being reported as outdated.
        probe.NativeExports.Remove(redirector);
        Assert.IsEmpty(EnvironmentChecker.GetIssuesForModes([new Redirector()], baseDir, probe));

        // A missing file is reported once, as missing.
        probe.NativeExports[redirector] = new HashSet<string>();
        probe.ExistingFiles.Remove(redirector);
        Assert.AreEqual("missing_process_files", EnvironmentChecker.GetIssuesForModes([new Redirector()], baseDir, probe).Single().Code);
    }

    [TestMethod]
    public void RequiredRedirectorExportsMatchInteropImports()
    {
        var imported = typeof(Netch.Interops.Redirector)
            .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Select(m => (Method: m, Import: m.GetCustomAttribute<DllImportAttribute>()))
            .Where(m => m.Import?.Value == "Redirector.bin")
            .Select(m => m.Import!.EntryPoint ?? m.Method.Name)
            .ToArray();

        Assert.IsNotEmpty(imported);
        CollectionAssert.AreEquivalent(imported, Netch.Interops.Redirector.RequiredExports);
    }

    [TestMethod]
    public void DefaultProbeReadsPeExportNames()
    {
        var probe = DefaultEnvironmentProbe.Instance;

        var kernel32 = probe.GetNativeExports(Path.Combine(Environment.SystemDirectory, "kernel32.dll"));
        Assert.IsNotNull(kernel32);
        Assert.Contains("GetProcAddress", kernel32);
        Assert.Contains("LoadLibraryW", kernel32);

        var temp = Path.GetTempFileName();
        try
        {
            File.WriteAllText(temp, "not a PE image");
            Assert.IsNull(probe.GetNativeExports(temp));
        }
        finally
        {
            File.Delete(temp);
        }

        Assert.IsNull(probe.GetNativeExports(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "Redirector.bin")));
    }

    [TestMethod]
    public void OptionalCoresAreCheckedForTheirNodesOnly()
    {
        const string root = @"D:\Netch";
        var probe = CreateHealthyProbe(root);
        foreach (var file in new[] { @"bin\xray.exe", @"bin\sing_box\sing-box.exe", @"bin\sing_box\libcronet.dll" })
            probe.ExistingFiles.Remove(Path.Combine(root, file));
        Assert.IsEmpty(EnvironmentChecker.Inspect(root, probe).AllMissingBinFiles);
        var regular = new VLESSServer { Network = "xhttp", StreamSecurity = "tls" };
        Assert.IsNull(OptionalCore.ForServer(regular));
        Assert.IsEmpty(EnvironmentChecker.GetIssuesForBuiltInCore(regular, [new Redirector()], root, probe));

        var reality = new VLESSServer { Network = "xhttp", StreamSecurity = "reality" };
        Assert.AreEqual(OptionalCore.Xray, OptionalCore.ForServer(reality));
        Assert.Contains("xray.exe", EnvironmentChecker.GetIssuesForBuiltInCore(reality, [], root, probe).Single().Detail);
        var naive = new NaiveServer();
        Assert.AreEqual(OptionalCore.Singbox, OptionalCore.ForServer(naive));
        var issue = EnvironmentChecker.GetIssuesForBuiltInCore(naive, [], root, probe).Single();
        Assert.Contains("libcronet.dll", issue.Detail);
        Assert.Contains("sing-box.exe", issue.Detail);
        Assert.AreEqual(OptionalCore.Singbox, OptionalCore.ForServer(new MASQUEServer()));
        Assert.IsFalse(CoreVersion.SupportsMasque("1.14.10"));
        Assert.IsFalse(CoreVersion.SupportsMasque("1.15.0-alpha.7"));
        Assert.IsTrue(CoreVersion.SupportsMasque("1.15.0"));
        Assert.IsNull(OptionalCore.ForServer(new ExternalCliServer()));
        probe.ExistingFiles.Add(Path.Combine(root, @"bin\sing_box\sing-box.exe"));
        Assert.Contains(@"bin\sing_box\libcronet.dll", EnvironmentChecker.Inspect(root, probe).MissingCoreFiles);
    }

    [TestMethod]
    public void InspectDetectsMissingBinFilesAndRespectsRootSingboxLayout()
    {
        const string baseDir = @"D:\Netch";
        var probe = CreateHealthyProbe(baseDir);

        // Root bin\sing-box.exe + bin\libcronet.dll layout is also supported by SingboxController.
        probe.ExistingFiles.Remove(Path.Combine(baseDir, @"bin\sing_box\sing-box.exe"));
        probe.ExistingFiles.Remove(Path.Combine(baseDir, @"bin\sing_box\libcronet.dll"));
        probe.ExistingFiles.Add(Path.Combine(baseDir, @"bin\sing-box.exe"));
        probe.ExistingFiles.Add(Path.Combine(baseDir, @"bin\libcronet.dll"));
        probe.X64Libraries.Add(Path.Combine(baseDir, @"bin\libcronet.dll"));
        probe.NativeExports[Path.Combine(baseDir, @"bin\libcronet.dll")] = new HashSet<string> { "Cronet_Engine_Create", "Cronet_UrlRequest_Create" };

        var report = EnvironmentChecker.Inspect(baseDir, probe);
        Assert.IsEmpty(report.AllMissingBinFiles);

        probe.ExistingFiles.Remove(Path.Combine(baseDir, @"bin\libcronet.dll"));
        var naive = new NaiveServer { Address = "1.2.3.4", Port = 443, Username = "u", Password = "p" };
        var coreIssues = EnvironmentChecker.GetIssuesForBuiltInCore(naive, [new Redirector()], baseDir, probe);
        Assert.AreEqual(1, coreIssues.Count);
        Assert.AreEqual("missing_core_files", coreIssues[0].Code);
        Assert.Contains("bin\\libcronet.dll", coreIssues[0].Detail);

        // Direct SOCKS5 without auth/HTTP requirement needs no built-in core binary.
        probe.ExistingFiles.Remove(Path.Combine(baseDir, @"bin\mihomo.exe"));
        var socks = new SocksServer("127.0.0.1", 1080);
        Assert.IsEmpty(EnvironmentChecker.GetIssuesForBuiltInCore(socks, [new Redirector()], baseDir, probe));

        // ExternalCli in WebProxy mode requires mihomo HTTP bridge, whereas Process mode does not.
        var ext = new ExternalCliServer { ProtoExtra = new ProtocolExtraItem { CliExecutable = @"C:\Tools\cli.exe" } };
        Assert.IsEmpty(EnvironmentChecker.GetIssuesForBuiltInCore(ext, [new Redirector()], baseDir, probe));
        var extWebIssues = EnvironmentChecker.GetIssuesForBuiltInCore(ext, [new WebProxyMode()], baseDir, probe);
        Assert.AreEqual(1, extWebIssues.Count);
        Assert.Contains("bin\\mihomo.exe", extWebIssues[0].Detail);
    }

    [TestMethod]
    public void EnsureReadyThrowsDependencyExceptionWithStructuredIssuesAndDiagnostics()
    {
        const string baseDir = @"D:\Netch";
        var probe = CreateHealthyProbe(baseDir);
        probe.InstalledDrivers.Clear();
        probe.LoadableLibraries.Remove("vcruntime140.dll");
        probe.BfeRunning = true;

        var server = new ShadowsocksServer { Address = "1.2.3.4", Port = 8388, Password = "pw" };
        server.ProtoExtra.SsMethod = "aes-256-gcm";
        Mode[] modes = [new Redirector(), new ShareMode()];

        // Healthy Process mode + failing Share mode should scope the title strictly to Share mode.
        var shareOnlyEx = Assert.ThrowsExactly<DependencyException>(() => EnvironmentChecker.EnsureReady(server, modes, baseDir, probe));
        Assert.AreEqual("Share mode", shareOnlyEx.ScopeTitle);
        Assert.AreEqual(2, shareOnlyEx.Issues.Count);
        CollectionAssert.AreEquivalent(
            new[] { "npcap_missing", "vcredist_x64_missing" },
            shareOnlyEx.Issues.Select(i => i.Code).ToArray());

        probe.BfeRunning = false;
        var ex = Assert.ThrowsExactly<DependencyException>(() => EnvironmentChecker.EnsureReady(server, modes, baseDir, probe));
        Assert.IsInstanceOfType<MessageException>(ex);
        Assert.AreEqual("Process mode + Share mode", ex.ScopeTitle);
        Assert.AreEqual(3, ex.Issues.Count);
        CollectionAssert.AreEquivalent(
            new[] { "bfe_service_stopped", "npcap_missing", "vcredist_x64_missing" },
            ex.Issues.Select(i => i.Code).ToArray());
        Assert.Contains("Npcap", ex.Message);

        var diag = EnvironmentChecker.FormatDiagnostics(EnvironmentChecker.Inspect(baseDir, probe));
        Assert.Contains("Core files: Complete", diag);
        Assert.Contains("BFE service: Stopped", diag);
        Assert.Contains("Npcap: Not installed", diag);
        Assert.Contains("VC++ v14 (x64): Not installed", diag);
    }

    [TestMethod]
    public void TargetedModeProbesArm64TunScopeAndCliCustomCoreHttpBridge()
    {
        const string baseDir = @"D:\Netch";
        var probe = CreateHealthyProbe(baseDir);

        probe.ResetCallCounts();
        Assert.IsEmpty(EnvironmentChecker.GetIssuesForModes([new WebProxyMode()], baseDir, probe));
        Assert.AreEqual(0, probe.FileExistsCallCount);
        Assert.AreEqual(0, probe.CanLoadNativeLibraryCallCount);
        Assert.AreEqual(0, probe.IsServiceRunningCallCount);

        probe.ResetCallCounts();
        Assert.IsEmpty(EnvironmentChecker.GetIssuesForModes([new Redirector()], baseDir, probe));
        Assert.AreEqual(0, probe.CanLoadNativeLibraryCallCount);
        Assert.IsEmpty(probe.LoadedLibraryQueries);

        probe.Arm64Emulated = true;
        var arm64Server = new ShadowsocksServer { Address = "1.2.3.4", Port = 8388, Password = "pw" };
        arm64Server.ProtoExtra.SsMethod = "aes-256-gcm";
        var arm64Ex = Assert.ThrowsExactly<DependencyException>(() =>
            EnvironmentChecker.EnsureReady(arm64Server, [new TunMode()], baseDir, probe));
        Assert.AreEqual("TUN mode", arm64Ex.ScopeTitle);
        Assert.IsTrue(arm64Ex.Issues.All(i => i.Scope == DependencyScope.TunMode));

        var customCore = new CustomCore
        {
            Id = "custom-ss-cli",
            Name = "Custom SS CLI",
            Protocol = EConfigType.Shadowsocks,
            ExecutablePath = @"C:\Tools\sslocal.exe",
            Mode = CustomCoreMode.CliArguments,
            ArgumentsTemplate = "-s {address} -p {port} -b {local_addr} -l {local_port}"
        };
        Global.Settings.CustomCores = [customCore];

        var customServer = new ShadowsocksServer { Address = "1.2.3.4", Port = 8388, Password = "pw" };
        customServer.ProtoExtra.SsMethod = "aes-256-gcm";
        customServer.ProtoExtra.CustomCoreId = customCore.Id;

        probe.ExistingFiles.Remove(Path.Combine(baseDir, @"bin\mihomo.exe"));
        Assert.IsEmpty(EnvironmentChecker.GetIssuesForBuiltInCore(customServer, [new Redirector()], baseDir, probe));
        var webBridgeIssues = EnvironmentChecker.GetIssuesForBuiltInCore(customServer, [new WebProxyMode()], baseDir, probe);
        Assert.AreEqual(1, webBridgeIssues.Count);
        Assert.Contains("bin\\mihomo.exe", webBridgeIssues[0].Detail);
    }

    [TestMethod]
    public void WinDivertAndNfCheckOnlyTheirOwnComponents()
    {
        const string root = @"D:\Netch";
        var mode = new Redirector();
        var probe = new FakeEnvironmentProbe();
        var files = new[] { "WDSocks.exe", "WinDivert.dll", "WinDivert64.sys" };
        foreach (var file in files)
            probe.ExistingFiles.Add(Path.Combine(root, "bin", file));
        IReadOnlyList<DependencyIssue> Issues() => EnvironmentChecker.GetIssuesForModes([mode], root, probe);

        Global.Settings.Redirector.Driver = ProcessDriver.WinDivert;
        var helper = Path.Combine(root, WinDivertMatcher.Library);
        StringAssert.Contains(Issues().Single().Detail, "RouteHelper.bin");
        probe.ExistingFiles.Add(helper);
        probe.X64Libraries.Add(helper);
        probe.NativeExports[helper] = new HashSet<string> { "nr_create" };
        StringAssert.Contains(Issues().Single().Detail, "RouteHelper.bin");
        probe.NativeExports[helper] = WinDivertMatcher.Exports.ToHashSet();
        Assert.IsEmpty(Issues());
        Assert.IsEmpty(EnvironmentChecker.Inspect(root, probe).MissingProcessFiles);
        foreach (var file in files)
        {
            probe.InvalidFile = file;
            StringAssert.Contains(Issues().Single().Detail, file);
            probe.InvalidFile = null;
            var path = Path.Combine(root, "bin", file);
            probe.ExistingFiles.Remove(path);
            StringAssert.Contains(Issues().Single().Detail, file);
            probe.ExistingFiles.Add(path);
        }
        Assert.IsEmpty(probe.LoadedLibraryQueries.Where(p => p.Contains("WinDivert")));
        probe.PortFree = probe.Elevated = false;
        probe.BfeRunning = false;
        Assert.HasCount(3, Issues());
        Assert.IsEmpty(EnvironmentChecker.GetIssuesForModes([new WebProxyMode()], root, probe));

        probe = CreateHealthyProbe(root);
        Global.Settings.Redirector.Driver = ProcessDriver.NF;
        Assert.IsEmpty(Issues());
        probe.WDSocksRunning = true;
        Assert.AreEqual("filter_conflict", Issues().Single().Code);
        probe.WDSocksRunning = false;
        probe.Active.Add("WinDivert");
        Assert.AreEqual("filter_conflict", Issues().Single().Code);
    }

    [TestMethod]
    public void MaintenanceDistinguishesMissingAndInvalidComponentsWithoutLoadingTheDriver()
    {
        var root = Directory.CreateTempSubdirectory("netch-driver-report-");
        try
        {
            var bin = root.CreateSubdirectory("bin");
            File.WriteAllBytes(Path.Combine(bin.FullName, "RouteHelper.bin"), [0x4D, 0x5A]);
            File.WriteAllText(Path.Combine(bin.FullName, "WDSocks.exe"), "foreign");
            var result = EnvironmentChecker.InspectWinDivertComponents(root.FullName).ToArray();
            Assert.HasCount(4, result);
            CollectionAssert.AreEquivalent(new[] { "WinDivert.dll", "WinDivert64.sys" },
                result.Where(f => !f.Exists).Select(f => Path.GetFileName(f.RelativePath)).ToArray());
            CollectionAssert.AreEquivalent(new[] { "WDSocks.exe", "RouteHelper.bin" },
                result.Where(f => f.Exists && !f.Valid).Select(f => Path.GetFileName(f.RelativePath)).ToArray());
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void EmbeddedWinDivertManifestRejectsForeignFilesWithoutExecutingThem()
    {
        var root = Directory.CreateTempSubdirectory("netch-driver-files-");
        try
        {
            var pins = System.Text.Json.JsonSerializer.Deserialize(EmbedUtils.GetEmbedText("Netch.WDSocks"),
                CoreJson.Default.DictionaryStringString);
            Assert.IsNotNull(pins);
            foreach (var name in new[] { "WDSocks.exe", "WinDivert.dll", "WinDivert64.sys" })
            {
                Assert.AreEqual(32, Convert.FromHexString(pins[name]).Length);
                var file = Path.Combine(root.FullName, name);
                File.Copy(Path.Combine(Environment.SystemDirectory, "kernel32.dll"), file);
                Assert.IsFalse(DefaultEnvironmentProbe.Instance.IsWinDivertFileValid(file));
            }
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void ReusableWinDivertDoesNotOverrideNfOrExternalFilterConflicts()
    {
        var probe = new FakeEnvironmentProbe { IsReusableWinDivert = true };
        probe.InstalledDrivers.Add("WinDivert");
        foreach (var conflict in new[] { "netfilter2", "WinDivert14", "PortmasterKext" })
        {
            probe.Active.Add(conflict);
            StringAssert.Contains(EnvironmentChecker.DriverConflict(ProcessDriver.WinDivert, probe), conflict);
            probe.Active.Clear();
            Assert.IsNull(EnvironmentChecker.DriverConflict(ProcessDriver.WinDivert, probe));
        }
        probe.IsReusableWinDivert = false;
        StringAssert.Contains(EnvironmentChecker.DriverConflict(ProcessDriver.WinDivert, probe), "WinDivert");
    }

    [TestMethod]
    public void ConflictsDoNotRemoveOrStopServices()
    {
        var probe = new FakeEnvironmentProbe();
        foreach (var name in new[] { "WinDivert", "WinDivert1.4", "WinDivert14", "PortmasterKext" })
        {
            probe.InstalledDrivers.Add(name);
            if (name != "WinDivert")
                Assert.IsNull(EnvironmentChecker.DriverConflict(ProcessDriver.WinDivert, probe));
            probe.Active.Add(name);
            StringAssert.Contains(EnvironmentChecker.DriverConflict(ProcessDriver.WinDivert, probe), name);
            probe.Active.Remove(name);
            Assert.IsTrue(probe.InstalledDrivers.Remove(name));
        }
        probe.InstalledDrivers.Add("netfilter2");
        Assert.IsNull(EnvironmentChecker.DriverConflict(ProcessDriver.WinDivert, probe));
        probe.Active.Add("netfilter2");
        StringAssert.Contains(EnvironmentChecker.DriverConflict(ProcessDriver.WinDivert, probe), "netfilter2");
        Assert.IsTrue(probe.Active.Contains("netfilter2"));
        Assert.IsNull(EnvironmentChecker.DriverConflict(ProcessDriver.NF, probe));
        probe.WDSocksRunning = true;
        StringAssert.Contains(EnvironmentChecker.DriverConflict(ProcessDriver.WinDivert, probe), "WDSocks");
    }

    [TestMethod]
    public void OwnSceneIsNotAForeignDriverButAnUnrelatedHelperAlwaysBlocks()
    {
        var probe = new FakeEnvironmentProbe { OwnsActiveWinDivert = true };
        probe.InstalledDrivers.Add("WinDivert");
        probe.Active.Add("WinDivert");
        Assert.IsNull(EnvironmentChecker.DriverConflict(ProcessDriver.WinDivert, probe));
        Assert.IsNotNull(EnvironmentChecker.DriverConflict(ProcessDriver.NF, probe));
        probe.WDSocksRunning = true;
        Assert.IsNotNull(EnvironmentChecker.DriverConflict(ProcessDriver.WinDivert, probe));
        probe.WDSocksRunning = probe.OwnsActiveWinDivert = false;
        Assert.IsNotNull(EnvironmentChecker.DriverConflict(ProcessDriver.WinDivert, probe));
        probe.Active.Clear();
        probe.IsReusableWinDivert = true;
        Assert.IsNull(EnvironmentChecker.DriverConflict(ProcessDriver.WinDivert, probe));
    }

    [TestMethod]
    public void ProcessUpdateRejectsIncompleteOrMismatchedComponentsBeforeLaunch()
    {
        var root = Directory.CreateTempSubdirectory("netch-process-update-");
        try
        {
            var bin = root.CreateSubdirectory("bin").FullName;
            var licenses = root.CreateSubdirectory("licenses").FullName;
            EnvironmentChecker.CheckProcessUpdate(root.FullName);
            var exe = Path.Combine(bin, "WDSocks.exe");
            File.WriteAllText(exe, "candidate");
            Assert.ThrowsExactly<InvalidDataException>(() => EnvironmentChecker.CheckProcessUpdate(root.FullName));
            var pins = new Dictionary<string,string>();
            foreach (var name in new[] { "WDSocks.exe", "WinDivert.dll", "WinDivert64.sys" })
            {
                File.WriteAllText(Path.Combine(bin, name), name);
                pins[name] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(bin, name))));
            }
            File.WriteAllText(Path.Combine(licenses, "WDSocks.json"), System.Text.Json.JsonSerializer.Serialize(pins));
            var error = Assert.ThrowsExactly<InvalidDataException>(() => EnvironmentChecker.CheckProcessUpdate(root.FullName));
            StringAssert.Contains(error.Message, "RouteHelper.bin");
            var helper = Path.Combine(Global.NetchDir, WinDivertMatcher.Library);
            if (File.Exists(helper))
            {
                File.Copy(helper, Path.Combine(bin, "RouteHelper.bin"));
                EnvironmentChecker.CheckProcessUpdate(root.FullName);
            }
            File.AppendAllText(exe, "different");
            error = Assert.ThrowsExactly<InvalidDataException>(() => EnvironmentChecker.CheckProcessUpdate(root.FullName));
            StringAssert.Contains(error.Message, "WDSocks.exe");
            File.Delete(exe);
            Assert.ThrowsExactly<InvalidDataException>(() => EnvironmentChecker.CheckProcessUpdate(root.FullName));
        }
        finally { root.Delete(true); }
    }
}
