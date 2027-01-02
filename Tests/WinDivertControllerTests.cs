#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch;
using Netch.Controllers;
using Netch.Interfaces;
using Netch.Models.Modes;
using Netch.Models;
using Netch.Servers;
using Netch.Services;
using Netch.Utils;

namespace Tests;

[TestClass]
[DoNotParallelize]
public sealed class WinDivertControllerTests
{
    private static readonly IPNetwork[] Scope = [IPNetwork.Parse("198.51.100.0/24")];
    private static readonly SocksServer Listener = new("127.0.0.1", 1080);
    private static readonly WinDivertCheck Valid = new([new(["game.exe"], null, null)], [], Scope,
        IPEndPoint.Parse("127.0.0.1:1080"), null, null, [], []);

    [TestMethod]
    public void NoInboundPermissionIsRequiredForThePrivateListener()
    {
        var info = WinDivertController.StartInfo(Valid, Listener, null, "session", listenerPort: 41234);
        var portIndex = info.ArgumentList.IndexOf("-listen");
        Assert.AreEqual("41234", info.ArgumentList[portIndex + 1]);
        Assert.IsFalse(info.ArgumentList.Contains("-allow-lan"));
    }

    [TestMethod]
    public void CredentialsArePrivateToOneChildAndPathsAreSingleArguments()
    {
        var check = Valid with { Groups = [new([@"D:\Steam Apps\game.exe"], null, null)], Networks = [.. Scope, IPNetwork.Parse("2001:db8::/64")] };
        var server = new SocksServer("2001:db8:1::1", 1080, "guest-user", "sensitive & test");
        var info = WinDivertController.StartInfo(check, server, @"D:\Cores\alternate.exe", "session");
        Assert.AreEqual(Path.Combine(Global.NetchDir, "bin", "WDSocks.exe"), info.FileName);
        Assert.AreEqual(Bootstrap.BinDirectory, info.WorkingDirectory);
        Assert.IsFalse(info.UseShellExecute);
        Assert.IsTrue(info.RedirectStandardInput && info.RedirectStandardOutput && info.RedirectStandardError);
        CollectionAssert.AreEqual(new[] { "run", "-netch-session", "session", "-guard",
            "-socks", "[2001:db8:1::1]:1080", "-listen", "39179",
            "-cidr", "198.51.100.0/24,2001:db8::/64" }, info.ArgumentList.ToArray());
        Assert.AreEqual(server.Username, info.Environment["WDSOCKS_USER"]);
        Assert.AreEqual(server.Password, info.Environment["WDSOCKS_PASS"]);
        Assert.AreEqual(Global.NetchExecutable, info.Environment["NETCH_APP"]);
        Assert.AreEqual(@"D:\Cores\alternate.exe", info.Environment["NETCH_CORE"]);
        var next = WinDivertController.StartInfo(Valid, Listener, null, "other");
        Assert.IsFalse(next.ArgumentList.Contains("-name"));
        Assert.IsFalse(next.ArgumentList.Contains("-path"));
        Assert.IsFalse(next.Environment.ContainsKey("WDSOCKS_USER"));
        Assert.IsFalse(next.Environment.ContainsKey("WDSOCKS_PASS"));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            WinDivertController.StartInfo(Valid with { Networks = [] }, Listener, null, "other"));
    }

    [TestMethod]
    public void UsesOnlyTheResolvedRoutePortAndValidatesTheActualEndpoint()
    {
        var auth = new SocksServer("203.0.113.1", 1080, "user", "secret");
        var routed = Valid with { Groups = [new(["game.exe"], 2, 2)], SocksEndpoint = null };
        var ports = new Dictionary<int, ushort> { [1] = 12000, [2] = 12001 };
        var listener = WinDivertController.ResolveListener(routed, auth, ports);
        Assert.AreEqual("127.0.0.1", listener.Address);
        Assert.AreEqual(12001, listener.Port);
        Assert.IsFalse(listener.Auth());
        Assert.AreEqual("user", WinDivertController.ResolveListener(Valid, auth, null).Username);
        Assert.ThrowsExactly<MessageException>(() => WinDivertController.ResolveListener(routed, auth, null));
        var direct = WinDivertController.ResolveListener(routed with { Groups = [new(["game.exe"], 0, 0)] }, auth, ports);
        Assert.AreEqual(auth.Address, direct.Address);
        Assert.ThrowsExactly<MessageException>(() => WinDivertController.ResolveListener(Valid with { DnsConflicts = ["DNS"] }, auth, null));
        var conflict = new SocksServer("198.51.100.5", 1080);
        Assert.ThrowsExactly<MessageException>(() => WinDivertController.ResolveListener(Valid, conflict, null));
        Assert.AreEqual(39179, WinDivertController.ResolveListener(Valid, new SocksServer("::1", 39179), null).Port);
    }

    [TestMethod]
    public void RejectsChangedReadyFieldsAndWrongOwnerFamily()
    {
        const string line = "READY socks=127.0.0.1:1080 TCP=39179 scope=[198.51.100.0/24] tcpLanes=2";
        bool Matches(string value) => WinDivertProcess.MatchesReady(value, IPEndPoint.Parse("127.0.0.1:1080"), Scope, 39179);
        Assert.IsTrue(Matches(line));
        foreach (var change in new[] { "READY", "1080", "39179", "198.51.100.0/24", "tcpLanes=2" })
            Assert.IsFalse(Matches(line.Replace(change, "other")));

        foreach (var ip in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            using var listener = new TcpListener(ip, 0);
            listener.Start();
            var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
            IPNetwork[] scope = [new(ip, ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)];
            Assert.IsTrue(WinDivertProcess.OwnsListeners(Environment.ProcessId, scope, port));
            Assert.IsFalse(WinDivertProcess.OwnsListeners(-1, scope, port));
            Assert.IsFalse(DefaultEnvironmentProbe.Instance.IsTcpPortFree(port));
            listener.Stop();
            Assert.IsFalse(WinDivertProcess.OwnsListeners(Environment.ProcessId, scope, port));
        }
    }

    [TestMethod]
    public async Task ReadyDrainsBothPipesUntilRepeatedStopAndKeepsSecretsOutOfErrors()
    {
        var (helper, info) = Stub("run");
        info.Environment["WDSOCKS_USER"] = "temporary";
        info.Environment["WDSOCKS_PASS"] = "sensitive";
        try
        {
            await helper.StartAsync(info, CancellationToken.None);
            Assert.IsTrue(helper.IsRunning);
            Assert.IsFalse(info.Environment.ContainsKey("WDSOCKS_PASS"));
            Assert.IsFalse(info.Environment.ContainsKey("WDSOCKS_USER"));
            Assert.IsFalse(helper.ProtectionConfirmed);
            await Task.WhenAll(helper.StopAsync(), helper.StopAsync());
            Assert.IsFalse(helper.IsRunning);
            Assert.IsTrue(helper.Completion.IsCompletedSuccessfully);
        }
        finally { await helper.StopAsync(); }
    }

    [TestMethod]
    [DataRow("early")]
    [DataRow("wrongPort")]
    [DataRow("noWatcher")]
    [DataRow("selfWatcher")]
    [DataRow("noListener")]
    public async Task PartialStartupIsNeverConnected(string behavior)
    {
        var (helper, info) = Stub(behavior);
        var error = await Assert.ThrowsExactlyAsync<MessageException>(() => helper.StartAsync(info, CancellationToken.None));
        Assert.IsFalse(error.Message.Contains("sensitive"));
        Assert.IsFalse(helper.IsRunning);
        Assert.IsTrue(helper.Completion.IsCompleted);
        await helper.StopAsync();
    }

    [TestMethod]
    public async Task CancellationTimeoutAndStopDuringStartupReapOnlyTheForwarder()
    {
        var (helper, info) = Stub("silent");
        await Assert.ThrowsExactlyAsync<MessageException>(() =>
            helper.StartAsync(info, CancellationToken.None, TimeSpan.FromMilliseconds(100)));
        Assert.IsFalse(helper.IsRunning);
        Assert.IsTrue(helper.Completion.IsCompleted);

        (helper, info) = Stub("silent");
        using var cts = new CancellationTokenSource();
        var start = helper.StartAsync(info, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => start);
        Assert.IsTrue(helper.Completion.IsCompleted);
        (helper, info) = Stub("silent");
        start = helper.StartAsync(info, CancellationToken.None);
        await helper.StopAsync();
        await Assert.ThrowsExactlyAsync<MessageException>(() => start);
        Assert.IsTrue(helper.Completion.IsCompleted);
    }

    [TestMethod]
    public async Task CancelledStartupAndConcurrentStopShareOneCleanup()
    {
        var (helper, info) = Stub("silent");
        using var cts = new CancellationTokenSource();
        var start = helper.StartAsync(info, cts.Token);
        cts.Cancel();
        var stop = helper.StopAsync();
        Assert.AreSame(stop, helper.StopAsync());
        await Assert.ThrowsAsync<OperationCanceledException>(() => start);
        await stop.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsTrue(helper.Completion.IsCompletedSuccessfully);
        Assert.IsFalse(helper.IsRunning);
        Assert.IsFalse(helper.ProtectionConfirmed);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            helper.StartAsync(info, CancellationToken.None));
    }

    [TestMethod]
    public async Task ResumeUsesAFreshSessionOnlyAfterTheOldListenerExits()
    {
        var (before, info) = Stub("run");
        try { await before.StartAsync(info, CancellationToken.None); }
        finally { await before.StopAsync(); }

        Assert.IsTrue(before.Completion.IsCompletedSuccessfully);
        var (after, newInfo) = Stub("run");
        Assert.AreNotEqual(before.SessionId, after.SessionId);
        try
        {
            await after.StartAsync(newInfo, CancellationToken.None);
            await before.StopAsync();
            Assert.IsTrue(after.IsRunning);
        }
        finally { await after.StopAsync(); }
    }

    [TestMethod]
    public async Task UnexpectedExitClearsRunningAndCannotFabricateProtection()
    {
        var (helper, info) = Stub("crash");
        await helper.StartAsync(info, CancellationToken.None);
        await helper.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsFalse(helper.IsRunning);
        Assert.IsFalse(helper.ProtectionConfirmed);
        await helper.StopAsync();
    }

    [TestMethod]
    public void ProtectionSignalBelongsOnlyToThisSessionAndDisappearsWithItsOwner()
    {
        var first = new WinDivertProcess(Listener, Scope);
        var second = new WinDivertProcess(Listener, Scope);
        using (var marker = new EventWaitHandle(true, EventResetMode.ManualReset,
                   $@"Local\WDSocks-Hold-Netch-{first.SessionId}-armed"))
        {
            Assert.IsTrue(first.ProtectionConfirmed);
            Assert.IsFalse(second.ProtectionConfirmed);
        }
        Assert.IsFalse(first.ProtectionConfirmed);
    }

    [TestMethod]
    public void RestartOnlyRecognizesTheArmedProcessFromTheSameInstallation()
    {
        using var self = Process.GetCurrentProcess();
        var path = self.MainModule!.FileName;
        var created = self.StartTime.ToFileTimeUtc();
        using var stale = new EventWaitHandle(false, EventResetMode.ManualReset,
            $@"Local\WDSocks-Hold-Netch-recover-{self.Id}-{created - 1}");
        Assert.IsNull(WinDivertGuard.Recover(self, path));
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset,
            $@"Local\WDSocks-Hold-Netch-recover-{self.Id}-{created}");
        Assert.IsNull(WinDivertGuard.Recover(self, path + ".other"));
        var guard = WinDivertGuard.Recover(self, path);
        Assert.IsNotNull(guard);
        Assert.IsTrue(guard.Owns(self.Id));
        Assert.IsFalse(guard.Owns(self.Id + 1));
        Assert.IsFalse(release.WaitOne(0));
    }

    [TestMethod]
    public async Task ShutdownDoesNotStopTheUpstreamBeforeForwardingEnds()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forwarding = new StopProbe(gate.Task);
        var upstream = new StopProbe(Task.CompletedTask);
        var stopping = MainController.StopControllersAsync([forwarding], upstream);
        Assert.AreEqual(1, forwarding.Stops);
        Assert.AreEqual(0, upstream.Stops);
        gate.SetResult();
        await stopping;
        Assert.AreEqual(1, upstream.Stops);
    }

    private sealed class StopProbe(Task cleanup) : IModeController, IServerController
    {
        public int Stops { get; private set; }
        public string Name => "probe";
        public ushort? Socks5LocalPort { get; set; }
        public string? LocalAddress { get; set; }
        public ModeFeature Features => ModeFeature.SupportIPv6;
        public Task StartAsync(SocksServer server, Mode mode) => throw new NotSupportedException();
        public Task<SocksServer> StartAsync(Server server) => throw new NotSupportedException();
        public Task StopAsync()
        {
            Stops++;
            return cleanup;
        }
    }

    [TestMethod]
    public async Task GuardFailureEndsConnectedStatusBeforeTheProcessExits()
    {
        var (helper, info) = Stub("holding");
        try
        {
            await helper.StartAsync(info, CancellationToken.None);
            await helper.ForwardingEnded.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(helper.IsRunning);
            Assert.IsFalse(helper.Completion.IsCompleted);
            Assert.IsFalse(helper.ProtectionConfirmed);
        }
        finally { await helper.StopAsync(); }
    }

    // Real pipes, subprocesses and loopback listeners. No driver binaries or elevated operations.
    private static (WinDivertProcess Helper, ProcessStartInfo Info) Stub(string behavior)
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = (ushort)((IPEndPoint)reservation.LocalEndpoint).Port;
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $behavior = '{{behavior}}'
            if ($behavior -eq 'silent') { [Console]::ReadLine() | Out-Null; exit 0 }
            if ($behavior -eq 'early') { [Console]::Error.WriteLine('sensitive'); exit 3 }
            $watch = New-Object System.Diagnostics.Process
            $watch.StartInfo.FileName = (Get-Process -Id $PID).Path
            $watch.StartInfo.Arguments = '-NoProfile -NonInteractive -Command "[Console]::ReadLine() | Out-Null"'
            $watch.StartInfo.UseShellExecute = $false
            $watch.StartInfo.CreateNoWindow = $true
            $watch.StartInfo.RedirectStandardInput = $true
            $watch.StartInfo.RedirectStandardOutput = $true
            $watch.StartInfo.RedirectStandardError = $true
            [void]$watch.Start()
            try {
                if ($behavior -eq 'selfWatcher') { [Console]::WriteLine("WATCH pid=$PID") }
                elseif ($behavior -ne 'noWatcher') { [Console]::WriteLine("WATCH pid=$($watch.Id)") }
                $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, {{port}})
                if ($behavior -ne 'noListener') { $listener.Start() }
                $port = if ($behavior -eq 'wrongPort') { 0 } else { {{port}} }
                [Console]::WriteLine("READY socks=127.0.0.1:1080 TCP=$port scope=[198.51.100.0/24] tcpLanes=2")
                if ($behavior -eq 'holding') {
                    Start-Sleep -Milliseconds 600
                    [Console]::WriteLine('GUARD failed, keeping driver')
                }
                if ($behavior -eq 'crash') { Start-Sleep -Milliseconds 650; exit 7 }
                [Console]::Error.WriteLine('sensitive' * 12000)
                [Console]::WriteLine('stats' * 24000)
                [Console]::ReadLine() | Out-Null
            } finally {
                $watch.StandardInput.Close()
                $watch.WaitForExit()
                $watch.Dispose()
            }
            """;
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", script },
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        return (new WinDivertProcess(Listener, Scope, port), info);
    }

    [TestMethod]
    public void RuleEnvelopeResolvesEachPortAndKeepsCredentialsOutOfThePayload()
    {
        var plan = Valid with
        {
            Groups = [new(["game.exe", "store.exe"], 1, 2), new([@"D:\App\voice.exe"], 2, 1)],
            Bypass = [@"D:\Other\game.exe"], Dns = IPEndPoint.Parse("[2001:db8::8]:5353"), DnsRoute = 3
        };
        var ports = new Dictionary<int, ushort> { [1] = 11001, [2] = 11002, [3] = 11003 };
        var server = new SocksServer("127.0.0.1", 1080, "private-user", "private-password");
        var listener = WinDivertController.ResolveListener(plan, server, ports);
        var info = WinDivertController.StartInfo(plan, listener, null, "id", ports);
        var payload = info.Environment["NETCH_RULES"]!;
        Assert.IsFalse(payload.Contains("private-"));
        using var json = System.Text.Json.JsonDocument.Parse(payload);
        var root = json.RootElement;
        Assert.AreEqual(11002, root.GetProperty("Routes")[0].GetProperty("UdpPort").GetInt32());
        Assert.AreEqual("store.exe", root.GetProperty("Routes")[0].GetProperty("Programs")[1].GetString());
        Assert.AreEqual(11001, root.GetProperty("Routes")[1].GetProperty("UdpPort").GetInt32());
        Assert.AreEqual(11003, root.GetProperty("DnsPort").GetInt32());
        Assert.AreEqual("[2001:db8::8]:5353", root.GetProperty("Dns").GetString());
        Assert.AreEqual(@"D:\Other\game.exe", root.GetProperty("Bypass")[0].GetString());
        ports.Remove(3);
        Assert.ThrowsExactly<MessageException>(() => WinDivertController.StartInfo(plan, listener, null, "id", ports));
        ports[3] = 39179;
        Assert.ThrowsExactly<MessageException>(() => WinDivertController.StartInfo(plan, listener, null, "id", ports));
    }

    [TestMethod]
    public void TrafficRequiresAValidHelperSample()
    {
        Assert.IsNull(WinDivertProcess.ParseTraffic("TOTAL 5 10", null));
        Assert.IsNull(WinDivertProcess.ParseTraffic("TRAFFIC unknown 50", null));
        var sample = WinDivertProcess.ParseTraffic("TRAFFIC 984 1590", null);
        Assert.IsNotNull(sample);
        Assert.AreEqual(984UL, sample.Upload);
        Assert.AreEqual(1590UL, sample.Download);
        Assert.IsNull(WinDivertProcess.ParseTraffic("TRAFFIC 984 0", sample));
        Assert.IsNotNull(WinDivertProcess.ParseTraffic("TRAFFIC 984 1590", sample));
    }

    [TestMethod]
    public void IdleTrackingDoesNotPretendToApplyHotEdits()
    {
        var tracker = new ConnectionTrackerService();
        Assert.IsFalse(tracker.TryApplyHotRule(HotRuleKind.HandleIp, "198.51.100.27", "", out var reason));
        Assert.IsFalse(string.IsNullOrEmpty(reason));
        Assert.IsFalse(tracker.HasUnsavedHotRules);
        tracker.Shutdown();
    }

    [TestMethod]
    public void FailedNativeEditsPreserveThePreviousOverlayAndEmitNoChange()
    {
        var overlay = new HotRuleOverlay();
        overlay.Add(HotRuleKind.HandleProcess, "game");
        var original = overlay.Entries.Single();
        var changes = 0;
        overlay.Changed += () => changes++;
        foreach (var edit in new Func<HotRuleOverlay, bool>[]
        {
            o => o.Add(HotRuleKind.BypassProcess, "game"),
            o => o.Remove(original),
            o => o.Clear()
        })
        {
            Assert.ThrowsExactly<MessageException>(() => overlay.TryUpdate(edit, _ => throw new MessageException("failed")));
            Assert.AreEqual(original, overlay.Entries.Single());
            Assert.AreEqual(0, changes);
        }
        Assert.IsTrue(overlay.TryUpdate(o => o.Add(HotRuleKind.BypassProcess, "game"), proposed =>
        {
            Assert.AreEqual(original, overlay.Entries.Single());
            Assert.AreEqual(HotRuleKind.BypassProcess, proposed.Entries.Single().Kind);
        }));
        Assert.AreEqual(1, changes);
        Assert.AreEqual(HotRuleKind.BypassProcess, overlay.Entries.Single().Kind);
    }

    [TestMethod]
    public void NewSessionsCanUseAnExistingProcessAndAnAlternateListener()
    {
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var port = (ushort)((IPEndPoint)occupied.LocalEndpoint).Port;
        var chosen = WinDivertController.ChoosePort(EnvironmentChecker.WinDivertPort);
        Assert.AreNotEqual((ushort)0, chosen);
        Assert.AreNotEqual(EnvironmentChecker.WinDivertPort, chosen);
        var check = Valid with { Groups = [new([".*"], 0, 1, 7, ["192.0.2.0/24"], ["192.0.2.42/32"])] };
        var ports = new Dictionary<int, ushort> { [1] = port };
        var info = WinDivertController.StartInfo(check, Listener, null, "session", ports, chosen);
        Assert.IsTrue(info.ArgumentList.Contains(chosen.ToString()));
        using var data = System.Text.Json.JsonDocument.Parse(info.Environment["NETCH_RULES"]!);
        var route = data.RootElement.GetProperty("Routes")[0];
        Assert.IsTrue(route.GetProperty("TcpDirect").GetBoolean());
        Assert.IsFalse(route.GetProperty("UdpDirect").GetBoolean());
        Assert.AreEqual(7, route.GetProperty("ModeId").GetInt32());
        Assert.AreEqual("192.0.2.42/32", route.GetProperty("Exclude")[0].GetString());
        Assert.AreEqual(port, route.GetProperty("UdpPort").GetUInt16());
    }
}
