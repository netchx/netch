using System.Collections.Concurrent;
using System.Net;
using Netch.Enums;
using Netch.Models;
using Netch.Services;
using Timer = System.Timers.Timer;

namespace Netch.Utils;

public static class DelayTestHelper
{
    private const int ProbeConcurrency = 16;
    private const int PreScreenConcurrency = 24;

    private static readonly Timer Timer;

    private static readonly SemaphoreSlim Lock = new(1, 1);

    private static readonly object StateLock = new();

    private static CancellationTokenSource? _activeCts;

    private static long _manualGeneration;

    private static long _cancelGeneration;

    public static readonly NumberRange Range = new(0, int.MaxValue / 1000);

    private static bool _enabled = true;

    private static volatile bool _isTesting;

    private static int _activeMode = -1;

    static DelayTestHelper()
    {
        Timer = new Timer
        {
            Interval = 10000,
            AutoReset = true
        };

        Timer.Elapsed += (_, _) => PerformCoreAsync(null, waitFinish: false, fromTimer: true, CancellationToken.None, modeOverride: null).Forget();
    }

    public static bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            UpdateTick();
        }
    }

    public static bool IsTesting => _isTesting;

    public static bool CanTest(Server server) => server.ConfigType != EConfigType.ExternalCli;

    public static Uri? ParseTestUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : null;

    public static DelayTestMode? ActiveMode
    {
        get
        {
            var raw = Volatile.Read(ref _activeMode);
            return raw >= 0 ? (DelayTestMode)raw : null;
        }
    }

    public static int CurrentCompleted { get; private set; }

    public static int CurrentTotal { get; private set; }

    public static int LastReachableCount { get; private set; }

    public static DelayTestMode LastRunMode { get; private set; }

    public static bool LastRunCancelled { get; private set; }

    public static string? LastRunError { get; private set; }
    public static IReadOnlyList<string> FailedRunTargets { get; private set; } = [];

    public static void Cancel() => CancelInternal();

    private static long CancelInternal()
    {
        CancellationTokenSource? cts;
        long gen;
        lock (StateLock)
        {
            gen = ++_cancelGeneration;
            cts = _activeCts;
        }

        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Active test run already finished.
            }
        }

        return gen;
    }

    /// <param name="waitFinish">if does not get lock, block until last release</param>
    /// <param name="ct">cancellation token for the test run</param>
    /// <param name="modeOverride">optional delay test mode for this run without modifying saved settings</param>
    public static Task PerformTestAsync(bool waitFinish = false, CancellationToken ct = default, DelayTestMode? modeOverride = null) =>
        PerformCoreAsync(null, waitFinish, fromTimer: false, ct, modeOverride);

    public static Task PerformTestAsync(IEnumerable<Server> targets, bool waitFinish = false, CancellationToken ct = default, DelayTestMode? modeOverride = null)
    {
        var servers = targets as Server[] ?? targets.ToArray();
        if (servers.Length == 0)
            return Task.CompletedTask;

        return PerformCoreAsync(servers, waitFinish, fromTimer: false, ct, modeOverride);
    }

    private static bool IsCurrentRequest(bool fromTimer, long generation) =>
        fromTimer ? Enabled : generation == Volatile.Read(ref _manualGeneration);

    private static async Task PerformCoreAsync(Server[]? explicitTargets, bool waitFinish, bool fromTimer, CancellationToken ct, DelayTestMode? modeOverride)
    {
        var generation = fromTimer ? 0 : Interlocked.Increment(ref _manualGeneration);
        long expectedCancelGen;
        if (waitFinish && !fromTimer)
        {
            expectedCancelGen = CancelInternal();
            await Lock.WaitAsync(ct);
        }
        else
        {
            lock (StateLock)
                expectedCancelGen = _cancelGeneration;
            if (!await Lock.WaitAsync(0, ct))
                return;
        }

        try
        {
            if (!IsCurrentRequest(fromTimer, generation))
                return;

            var servers = (explicitTargets ?? Global.Settings.Server.ToArray()).Distinct().ToArray();
            if (servers.Length > 0)
                await RunTestsAsync(servers, fromTimer, generation, expectedCancelGen, modeOverride, ct);
        }
        finally
        {
            Lock.Release();
        }
    }

    private static async Task RunTestsAsync(Server[] servers, bool fromTimer, long myGen, long expectedCancelGen, DelayTestMode? modeOverride, CancellationToken ct)
    {
        var settings = Global.Settings;
        var mode = modeOverride ?? settings.DelayTestMode;
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (StateLock)
        {
            if (!IsCurrentRequest(fromTimer, myGen))
                return;

            if (_cancelGeneration != expectedCancelGen || ct.IsCancellationRequested)
            {
                if (!fromTimer && myGen == Volatile.Read(ref _manualGeneration))
                    LastRunCancelled = true;
                return;
            }

            _activeCts = runCts;
            Volatile.Write(ref _activeMode, (int)mode);
            _isTesting = true;
        }

        LastRunError = null;
        FailedRunTargets = [];
        var previousDelays = servers.Select(s => (s.Delay, s.LastDelayMode)).ToArray();
        foreach (var server in servers)
            server.SetDelay(DelayStatus.Testing, mode);

        var total = servers.Length;
        var completed = 0;
        CurrentTotal = total;
        CurrentCompleted = 0;
        long lastNotifyTicks = 0;
        var notifyLock = new object();

        AppEvents.RaiseNodeDelaysChanged();
        AppEvents.RaiseDelayTestProgress(true, 0, total);

        void RecordResult(Server server, int delay, DelayTestMode source)
        {
            server.SetDelay(delay, source);
            int done;
            lock (notifyLock)
            {
                done = ++completed;
                CurrentCompleted = done;
                var now = Environment.TickCount64;
                if (done < total && now - lastNotifyTicks < 120)
                    return;
                lastNotifyTicks = now;
            }

            AppEvents.RaiseNodeDelaysChanged();
            AppEvents.RaiseDelayTestProgress(true, done, total);
        }

        try
        {
            var timeoutMs = Math.Clamp(settings.DelayTestTimeout, Constants.MinDelayTestTimeout, Constants.MaxDelayTestTimeout);
            var steadySecond = settings.DelayTestSteadySecondRequest;
            var testUri = ParseTestUrl(settings.DelayTestUrl) ?? new Uri(Constants.DefaultDelayTestUrl);
            var token = runCts.Token;
            void ReportResult(Server server, int delay) => RecordResult(server, delay, mode);

            var resolved = await ResolveTargetsAsync(servers, settings.OutboundDNS, timeoutMs, ReportResult, token);
            if (resolved.Count == 0)
                return;

            if (mode is DelayTestMode.TCPing or DelayTestMode.ICMPing)
            {
                await TestRawAsync(resolved, timeoutMs, mode == DelayTestMode.ICMPing, ReportResult, token);
                return;
            }

            // URL-Test sends every resolved endpoint to the core. Hybrid first screens TCP
            // endpoints and keeps the measured RTT only for a missing core.
            var targets = new List<(Server Server, IPAddress PrimaryIp)>(resolved.Count);
            var tcpFallbacks = new Dictionary<Server, int>();
            if (mode == DelayTestMode.UrlTest)
                targets.AddRange(resolved.Select(target => (target.Server, target.PrimaryIp)));
            else
                await PrepareHybridAsync(resolved, timeoutMs, targets, tcpFallbacks, ReportResult, token);

            void OnMissingCore(Server server, int failure)
            {
                if (tcpFallbacks.TryGetValue(server, out var delay))
                    RecordResult(server, delay, DelayTestMode.TCPing);
                else
                    ReportResult(server, failure);
            }

            using var slots = new SemaphoreSlim(ProbeConcurrency);
            await CoreDelayTester.TestBatchAsync(targets, testUri, timeoutMs, steadySecond, slots, ReportResult, token, OnMissingCore);
        }
        catch (OperationCanceledException) when (runCts.IsCancellationRequested)
        {
            // Cancelled cleanly; remaining Testing nodes are restored below.
        }
        catch (Exception ex)
        {
            LastRunError = ex.Message;
            FailedRunTargets = servers.Select(s => s.Id).ToArray();
            Log.Warning(ex, "Delay test run failed");
        }
        finally
        {
            // Targets are a distinct snapshot, so unfinished results can be restored by index.
            for (var i = 0; i < servers.Length; i++)
                if (servers[i].Delay == DelayStatus.Testing)
                    servers[i].SetDelay(previousDelays[i].Delay, previousDelays[i].LastDelayMode);

            LastRunMode = mode;
            LastRunCancelled = runCts.IsCancellationRequested;
            LastReachableCount = servers.Count(s => DelayStatus.IsValid(s.Delay));
            CurrentCompleted = Volatile.Read(ref completed);

            lock (StateLock)
            {
                if (ReferenceEquals(_activeCts, runCts))
                    _activeCts = null;
                Volatile.Write(ref _activeMode, -1);
                _isTesting = false;
            }

            AppEvents.RaiseNodeDelaysChanged();
            AppEvents.RaiseDelayTestProgress(false, Volatile.Read(ref completed), total);
        }
    }

    internal readonly record struct ResolvedTarget(Server Server, IPAddress[] Ips)
    {
        public IPAddress PrimaryIp => Ips[0];

        // ProbeFirstAsync can dial either address. A shared primary IP alone does
        // not mean the second address is valid for every hostname in the group.
        public (IPAddress Primary, IPAddress? Alternate, int Port) ProbeKey(bool useIcmp) =>
            (PrimaryIp, Ips.Length > 1 ? Ips[1] : null, useIcmp ? 0 : Server.Port);
    }

    private static async Task ForEachLimitedAsync<T>(IEnumerable<T> items, int concurrency, Func<T, Task> action, CancellationToken ct)
    {
        using var slots = new SemaphoreSlim(concurrency);
        await Task.WhenAll(items.Select(async item =>
        {
            await slots.WaitAsync(ct);
            try
            {
                await action(item);
            }
            finally
            {
                slots.Release();
            }
        }));
    }

    private static async Task<List<ResolvedTarget>> ResolveTargetsAsync(Server[] servers, string outboundDns,
        int timeoutMs, Action<Server, int> report, CancellationToken ct)
    {
        var testable = new List<Server>(servers.Length);
        foreach (var server in servers)
        {
            if (CanTest(server))
                testable.Add(server);
            else
                report(server, DelayStatus.Untested);
        }

        var results = new ConcurrentDictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase);
        var hosts = testable.Select(s => s.Address?.Trim()).OfType<string>()
            .Where(host => host.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);
        await ForEachLimitedAsync(hosts, ProbeConcurrency, async host =>
        {
            results[host] = await DnsUtils.LookupAllAsync(host, dns: outboundDns, timeout: Math.Min(timeoutMs, 3000), ct: ct);
        }, ct);

        var resolved = new List<ResolvedTarget>(testable.Count);
        foreach (var server in testable)
        {
            if (results.TryGetValue(server.Address?.Trim() ?? "", out var ips) && ips.Length > 0)
                resolved.Add(new ResolvedTarget(server, ips));
            else
                report(server, DelayStatus.DnsFailed);
        }
        return resolved;
    }

    private static Task TestRawAsync(List<ResolvedTarget> resolved, int timeoutMs, bool useIcmp,
        Action<Server, int> report, CancellationToken ct)
    {
        var groups = resolved.GroupBy(target => target.ProbeKey(useIcmp));
        return ForEachLimitedAsync(groups, ProbeConcurrency, async group =>
        {
            var delay = await ProbeRawEndpointAsync(group.First().Ips, group.Key.Port, timeoutMs, useIcmp, ct);
            foreach (var target in group)
                report(target.Server, delay);
        }, ct);
    }

    private static async Task PrepareHybridAsync(List<ResolvedTarget> resolved, int timeoutMs,
        List<(Server Server, IPAddress PrimaryIp)> targets, Dictionary<Server, int> tcpFallbacks,
        Action<Server, int> report, CancellationToken ct)
    {
        var tcp = new List<ResolvedTarget>();
        var direct = new List<ResolvedTarget>();
        foreach (var target in resolved)
            (target.Server.SupportsTcpPreScreen() ? tcp : direct).Add(target);

        var alive = new ConcurrentBag<(Server Server, IPAddress Ip, int Delay)>();
        var groups = tcp.GroupBy(target => target.ProbeKey(useIcmp: false));
        await ForEachLimitedAsync(groups, PreScreenConcurrency, async group =>
        {
            var (ip, delay) = await ProbeFirstAsync(group.First().Ips, group.Key.Port, Math.Min(timeoutMs, 1500), useIcmp: false, ct);
            foreach (var target in group)
            {
                if (DelayStatus.IsValid(delay))
                    alive.Add((target.Server, ip, delay));
                else
                    report(target.Server, delay);
            }
        }, ct);

        foreach (var (server, ip, delay) in alive)
        {
            targets.Add((server, ip));
            tcpFallbacks[server] = delay;
        }
        targets.AddRange(direct.Select(target => (target.Server, target.PrimaryIp)));
    }

    // Both raw probes and hybrid pre-screening try the second address only if the first failed.
    private static async Task<(IPAddress Ip, int Delay)> ProbeFirstAsync(
        IPAddress[] ips, int port, int timeoutMs, bool useIcmp, CancellationToken ct)
    {
        var first = await ProbeOnceAsync(ips[0], port, timeoutMs, useIcmp, ct);
        if (DelayStatus.IsValid(first) || ips.Length == 1)
            return (ips[0], first);

        var alternate = await ProbeOnceAsync(ips[1], port, timeoutMs, useIcmp, ct);
        if (DelayStatus.IsValid(alternate))
            return (ips[1], alternate);
        if (first == DelayStatus.Unreachable && alternate == DelayStatus.Timeout)
            first = DelayStatus.Timeout;
        return (ips[0], first);
    }

    internal static async Task<int> ProbeRawEndpointAsync(
        IPAddress[] ips,
        int port,
        int timeoutMs,
        bool useIcmp,
        CancellationToken ct)
    {
        if (ips.Length == 0)
            return DelayStatus.DnsFailed;

        var (chosenIp, first) = await ProbeFirstAsync(ips, port, timeoutMs, useIcmp, ct);
        if (first == DelayStatus.Unreachable)
            return DelayStatus.Unreachable;

        if (first == DelayStatus.Timeout)
        {
            await Task.Delay(40, ct);
            return await ProbeOnceAsync(chosenIp, port, timeoutMs, useIcmp, ct);
        }

        var samples = new List<int>(3) { first };
        for (var i = 0; i < 2; i++)
        {
            await Task.Delay(40, ct);
            var next = await ProbeOnceAsync(chosenIp, port, timeoutMs, useIcmp, ct);
            if (DelayStatus.IsValid(next))
                samples.Add(next);
            else if (next == DelayStatus.Unreachable)
                break;
        }

        samples.Sort();
        return samples.Count == 2 ? (samples[0] + samples[1]) / 2 : samples[samples.Count / 2];
    }

    private static Task<int> ProbeOnceAsync(IPAddress ip, int port, int timeoutMs, bool useIcmp, CancellationToken ct) =>
        useIcmp ? Utils.ICMPingAsync(ip, timeoutMs, ct) : Utils.TCPingAsync(ip, port, timeoutMs, ct);

    public static void UpdateTick(bool performTestAtOnce = false)
    {
        UpdateTick(Global.Settings.DetectionTick, performTestAtOnce);
    }

    /// <param name="interval">interval(seconds), 0 disable, MaxValue <c>int.MaxValue/1000</c></param>
    /// <param name="performTestAtOnce"></param>
    private static void UpdateTick(int interval, bool performTestAtOnce = false)
    {
        Timer.Stop();

        var enable = Enabled && interval > 0 && Range.InRange(interval);
        if (enable)
        {
            Timer.Interval = interval * 1000.0;
            Timer.Start();
            if (performTestAtOnce)
                PerformTestAsync().Forget();
        }
    }
}
