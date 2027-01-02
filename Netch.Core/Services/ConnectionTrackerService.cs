using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Netch.Controllers;
using Netch.Interfaces;
using Netch.Models;
using Netch.Models.Modes.ProcessMode;
using Netch.Utils;

namespace Netch.Services;

public enum ProcessRuleSafety
{
    Normal,
    Caution,
    Blocked
}

public sealed record FilteredConnectionEventRow(ProcessConnectionEvent Event, int Count);

public sealed class ConnectionTrackerService
{
    private const int MaxBufferedEvents = 5000;
    private const int MaxDrainBatchesPerTick = 20;

    private static readonly HashSet<string> BlockedSystemProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle",
        "System",
        "Unknown",
        "Registry",
        "Memory Compression",
        "smss",
        "smss.exe",
        "csrss",
        "csrss.exe",
        "wininit",
        "wininit.exe",
        "services",
        "services.exe",
        "lsass",
        "lsass.exe",
        "winlogon",
        "winlogon.exe"
    };

    private static readonly HashSet<string> CautionSystemProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "svchost",
        "svchost.exe"
    };

    public static ConnectionTrackerService Instance { get; } = new();

    private readonly EtwNetworkMonitor _etwMonitor = new();
    private readonly string? _logFilePathOverride;
    private readonly object _stateLock = new();
    private readonly object _pollExecLock = new();
    private readonly Dictionary<ulong, (ulong Up, ulong Down)> _prevBytesByConnId = new();
    private readonly Dictionary<ulong, RouteLabelCacheEntry> _routeLabelCache = new();
    private readonly Dictionary<(uint Pid, string Protocol, string RemoteIp, ushort RemotePort, ushort LocalPort), DateTimeOffset> _recentNativeClosed = new();
    private readonly Dictionary<(uint Pid, string Protocol, string RemoteIp, ushort RemotePort, ushort LocalPort), DateTimeOffset> _recentNativeEvents = new();
    private readonly List<ProcessConnectionEvent> _events = new();
    private ProcessConnectionSnapshot[] _nativeActiveConnections = Array.Empty<ProcessConnectionSnapshot>();
    private ProcessConnectionSnapshot[] _nativeClosedConnections = Array.Empty<ProcessConnectionSnapshot>();
    private ProcessConnectionSnapshot[] _etwActiveConnections = Array.Empty<ProcessConnectionSnapshot>();
    private ProcessConnectionSnapshot[] _etwClosedConnections = Array.Empty<ProcessConnectionSnapshot>();
    private ProcessConnectionSnapshot[] _activeConnections = Array.Empty<ProcessConnectionSnapshot>();
    private ProcessConnectionSnapshot[] _closedConnections = Array.Empty<ProcessConnectionSnapshot>();

    private IProcessSession? _session;
    // The helper assigns connection IDs from 1 on each start. Logs outlive the helper.
    private long _sessionId;
    private volatile bool _winDivert;
    private bool _savingRules;
    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;
    private DateTimeOffset _lastPollUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastTrafficPollUtc = DateTimeOffset.UtcNow;
    private ulong _lastTotalUp;
    private ulong _lastTotalDown;
    private ulong _nfEventCursor;
    private ulong _lastAssignedSeq;

    private readonly object _logWriterLock = new();
    private Channel<string>? _logChannel;
    private Task? _logWriterTask;

    public ConnectionTrackerService(string? logFilePathOverride = null)
    {
        _logFilePathOverride = logFilePathOverride;
        _etwMonitor.StateChanged += () => StateChanged?.Invoke();
    }

    public event Action? ConnectionsUpdated;

    public event Action<IReadOnlyList<ProcessConnectionEvent>>? EventsAppended;

    public event Action? StateChanged;

    public HotRuleOverlay PendingHotRules { get; } = new();

    public bool IsProcessModeActive { get; private set; }

    public bool IsWinDivertSession => _winDivert;
    private bool CanChangePendingRules => !_savingRules;
    public bool CanEditHotRules => CanChangePendingRules && IsProcessModeActive && _session != null;

    public bool IsPaused { get; set; }

    public bool TrackUnmatched { get; private set; }

    public string? EtwError => _etwMonitor.LastError;

    public Redirector? ActiveMode => _session?.CurrentMode;

    public IReadOnlyList<Redirector> ActiveSourceProcessModes =>
        MainController.SourceModes.OfType<Redirector>().ToArray();

    public bool HasUnsavedHotRules => PendingHotRules.HasChanges;

    private string? _interruptedSceneId;
    private IReadOnlyList<string>? _interruptedModeIds;

    // An automatic disconnect may leave unsaved exceptions. Scope them to
    // the scene and ordered modes that were actually forwarding traffic.
    public void RememberInterruptedRules(Scene? scene)
    {
        _interruptedSceneId = HasUnsavedHotRules ? scene?.Id : null;
        _interruptedModeIds = _interruptedSceneId == null ? null : scene?.GetEffectiveModeIds();
    }

    public bool CanResumeRules(Scene target) =>
        HasUnsavedHotRules && _interruptedModeIds != null && _interruptedSceneId == target.Id &&
        _interruptedModeIds.SequenceEqual(target.GetEffectiveModeIds(), StringComparer.OrdinalIgnoreCase);

    public string LogFilePath => _logFilePathOverride ?? Path.Combine(Global.NetchDir, "logging", "nf-connections.log");

    public ulong TotalUpBytes { get; private set; }

    public ulong TotalDownBytes { get; private set; }

    public ulong TotalUpSpeedBps { get; private set; }

    public ulong TotalDownSpeedBps { get; private set; }

    public ulong DirectUpSpeedBps { get; private set; }

    public ulong DirectDownSpeedBps { get; private set; }

    public IReadOnlyList<ProcessConnectionSnapshot> ActiveConnections
    {
        get
        {
            lock (_stateLock)
                return _activeConnections;
        }
    }

    public IReadOnlyList<ProcessConnectionSnapshot> ClosedConnections
    {
        get
        {
            lock (_stateLock)
                return _closedConnections;
        }
    }

    public int EventCount
    {
        get
        {
            lock (_stateLock)
                return _events.Count;
        }
    }

    public IReadOnlyList<ProcessConnectionEvent> Events => GetEventSnapshot(out _);

    public IReadOnlyList<ProcessConnectionEvent> GetEventSnapshot(out ulong lastSequence)
    {
        lock (_stateLock)
        {
            lastSequence = _lastAssignedSeq;
            return _events.ToArray();
        }
    }

    public void OnSessionStarted(NFController controller, Redirector mode)
    {
        ArgumentNullException.ThrowIfNull(controller);
        StartSessionCore(new NFProcessSessionAdapter(controller, () => _nfEventCursor), mode, isWinDivert: false);
    }

    internal void OnWinDivertStarted(IProcessSession controller, Redirector mode)
    {
        ArgumentNullException.ThrowIfNull(controller);
        StartSessionCore(controller, mode, isWinDivert: true);
    }

    private void StartSessionCore(IProcessSession session, Redirector mode, bool isWinDivert)
    {
        _ = mode;
        if (isWinDivert)
            _etwMonitor.Clear();

        lock (_pollExecLock)
        {
            lock (_stateLock)
            {
                _session = session;
                _sessionId++;
                _winDivert = isWinDivert;
                RemovePrevBytesLocked(id => isWinDivert || id < EtwNetworkMonitor.EtwIdBase);
                _recentNativeClosed.Clear();
                _recentNativeEvents.Clear();
                _lastTotalUp = 0;
                _lastTotalDown = 0;
                var now = DateTimeOffset.UtcNow;
                _lastPollUtc = now;
                _lastTrafficPollUtc = now;
                TotalUpBytes = 0;
                TotalDownBytes = 0;
                TotalUpSpeedBps = 0;
                TotalDownSpeedBps = 0;
                _nativeActiveConnections = Array.Empty<ProcessConnectionSnapshot>();
                _nativeClosedConnections = Array.Empty<ProcessConnectionSnapshot>();
                _routeLabelCache.Clear();
                if (isWinDivert)
                {
                    _etwActiveConnections = Array.Empty<ProcessConnectionSnapshot>();
                    _etwClosedConnections = Array.Empty<ProcessConnectionSnapshot>();
                    DirectUpSpeedBps = 0;
                    DirectDownSpeedBps = 0;
                }
                MergeAndComputeSpeedsLocked(1.0, now);
            }

            IsProcessModeActive = true;
        }

        if (isWinDivert && TrackUnmatched)
        {
            try
            {
                session.ApplyTrackingOptions(true, true);
            }
            catch (Exception e)
            {
                Log.Warning(e, "Failed to apply initial WinDivert unmatched tracking option");
            }
        }

        EnsureLogWriterState(Global.Settings.Redirector.LogConnectionsToFile);
        if (TrackUnmatched)
            _etwMonitor.Start();

        RestartPollingLoop();
        StateChanged?.Invoke();
    }

    public Task PausePollingAsync() => StopPollingAsync();

    public async Task OnSessionStoppedAsync()
    {
        if (IsProcessModeActive)
        {
            try
            {
                PollOnce(pollNative: true, pollEtw: TrackUnmatched);
            }
            catch (Exception e)
            {
                Log.Warning(e, "Final connection tracker drain failed");
            }
        }

        bool wasWinDivert;
        lock (_pollExecLock)
        {
            lock (_stateLock)
            {
                wasWinDivert = _winDivert;
                _session = null;
                _winDivert = false;
                RemovePrevBytesLocked(id => id < EtwNetworkMonitor.EtwIdBase);
                _nativeActiveConnections = Array.Empty<ProcessConnectionSnapshot>();
                TotalUpBytes = 0;
                TotalDownBytes = 0;
                TotalUpSpeedBps = 0;
                TotalDownSpeedBps = 0;
                if (wasWinDivert)
                {
                    _etwMonitor.Clear();
                    _etwActiveConnections = _etwClosedConnections = Array.Empty<ProcessConnectionSnapshot>();
                    DirectUpSpeedBps = 0;
                    DirectDownSpeedBps = 0;
                }
                MergeAndComputeSpeedsLocked(1.0, DateTimeOffset.UtcNow);
            }

            IsProcessModeActive = false;
        }

        if (TrackUnmatched)
        {
            if (wasWinDivert)
            {
                EnsureLogWriterState(Global.Settings.Redirector.LogConnectionsToFile);
                _etwMonitor.Start();
            }
            RestartPollingLoop();
        }
        else
        {
            await StopPollingAsync();
            await FlushAndStopLogWriterAsync();
        }

        ConnectionsUpdated?.Invoke();
        StateChanged?.Invoke();
    }

    public void SetTrackUnmatched(bool enabled)
    {
        IProcessSession? session;
        lock (_stateLock)
        {
            session = _session;
        }

        if (IsProcessModeActive && session != null)
            session.ApplyTrackingOptions(true, enabled);

        TrackUnmatched = enabled;

        if (enabled)
        {
            EnsureLogWriterState(Global.Settings.Redirector.LogConnectionsToFile);
            _etwMonitor.Start();
            EnsurePollingLoop();
        }
        else
        {
            _etwMonitor.Stop();
            lock (_stateLock)
            {
                _etwActiveConnections = Array.Empty<ProcessConnectionSnapshot>();
                _etwClosedConnections = Array.Empty<ProcessConnectionSnapshot>();
                RemovePrevBytesLocked(id => id >= EtwNetworkMonitor.EtwIdBase);
                DirectUpSpeedBps = 0;
                DirectDownSpeedBps = 0;
                MergeAndComputeSpeedsLocked(1.0, DateTimeOffset.UtcNow);
            }

            if (!IsProcessModeActive)
                _ = StopWhenIdleAsync();
        }

        ConnectionsUpdated?.Invoke();
        StateChanged?.Invoke();
    }

    public void Shutdown()
    {
        TrackUnmatched = false;
        IsProcessModeActive = false;
        _winDivert = false;
        _etwMonitor.Shutdown();

        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            _session = null;
            cts = _pollCts;
            _pollCts = null;
            _pollTask = null;
        }

        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _ = FlushAndStopLogWriterAsync();
    }

    public void SetLogToFile(bool enabled)
    {
        Global.Settings.Redirector.LogConnectionsToFile = enabled;
        EnsureLogWriterState(enabled);
        StateChanged?.Invoke();
    }

    public async Task FlushAndStopLogWriterAsync()
    {
        Channel<string>? channel;
        Task? writerTask;
        lock (_logWriterLock)
        {
            channel = _logChannel;
            writerTask = _logWriterTask;
            _logChannel = null;
            _logWriterTask = null;
        }

        if (channel != null)
        {
            channel.Writer.TryComplete();
            if (writerTask != null)
            {
                try
                {
                    await writerTask;
                }
                catch (Exception e)
                {
                    Log.Warning(e, "Connection log writer flush error");
                }
            }
        }
    }

    public static bool IsClosableConnection(ProcessConnectionSnapshot conn) =>
        conn.CanClose &&
        (string.IsNullOrEmpty(conn.Action) ||
         string.Equals(conn.Action, "PROXY", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(conn.Action, "DNS_PROXY", StringComparison.OrdinalIgnoreCase));

    public bool CloseConnection(ulong connId, long? sessionId = null)
    {
        if (connId == 0 || connId >= EtwNetworkMonitor.EtwIdBase)
            return false;

        IProcessSession? session;
        lock (_stateLock)
        {
            session = _session;
            if (!IsProcessModeActive || session == null)
                return false;

            var active = Array.Find(_activeConnections, c => c.Id == connId);
            if (active == null || !IsClosableConnection(active) ||
                (sessionId.HasValue && sessionId.Value != _sessionId))
                return false;
        }

        var closed = session.CloseConnection(connId);
        if (closed)
            RefreshConnectionsNow();
        return closed;
    }

    public void CloseAllConnections()
    {
        IProcessSession? session;
        lock (_stateLock)
            session = _session;

        if (!IsProcessModeActive || session == null)
            return;

        session.CloseAllConnections();
        RefreshConnectionsNow();
    }

    public void ClearClosedConnections()
    {
        IProcessSession? session;
        lock (_stateLock)
        {
            session = _session;
        }

        if (IsProcessModeActive && session != null)
            session.ClearClosedConnections();

        _etwMonitor.ClearClosed();

        lock (_stateLock)
        {
            _nativeClosedConnections = Array.Empty<ProcessConnectionSnapshot>();
            _etwClosedConnections = Array.Empty<ProcessConnectionSnapshot>();
            _closedConnections = Array.Empty<ProcessConnectionSnapshot>();
        }

        ConnectionsUpdated?.Invoke();
    }

    public void ClearEvents()
    {
        lock (_stateLock)
            _events.Clear();

        StateChanged?.Invoke();
    }

    public void RefreshConnectionsNow()
    {
        if (!IsProcessModeActive && !TrackUnmatched)
            return;

        try
        {
            PollOnce(IsProcessModeActive, TrackUnmatched);
        }
        catch (Exception e)
        {
            Log.Warning(e, "Connection tracker manual refresh failed");
        }
    }

    public static ProcessRuleSafety ClassifyProcessRuleSafety(string? processNameOrPattern)
    {
        if (string.IsNullOrWhiteSpace(processNameOrPattern))
            return ProcessRuleSafety.Blocked;

        var candidate = processNameOrPattern.Trim();
        if (candidate.StartsWith('^'))
            candidate = candidate[1..];
        if (candidate.EndsWith('$'))
            candidate = candidate[..^1];

        candidate = candidate.Replace(@"\\", @"\", StringComparison.Ordinal).Replace(@"\.", ".", StringComparison.Ordinal);
        var lastSlash = candidate.LastIndexOfAny(['\\', '/']);
        if (lastSlash >= 0 && lastSlash + 1 < candidate.Length)
            candidate = candidate[(lastSlash + 1)..];

        if (string.IsNullOrWhiteSpace(candidate))
            return ProcessRuleSafety.Blocked;

        if (BlockedSystemProcessNames.Contains(candidate))
            return ProcessRuleSafety.Blocked;

        if (CautionSystemProcessNames.Contains(candidate))
            return ProcessRuleSafety.Caution;

        return ProcessRuleSafety.Normal;
    }

    public bool TryApplyHotRule(HotRuleKind kind, string rawInput, string displayLabel, out string? errorMessage)
    {
        IProcessSession? session;
        lock (_stateLock)
            session = _session;

        if (!CanEditHotRules || session == null)
        {
            errorMessage = HotRuleError();
            return false;
        }
        errorMessage = null;
        string normalizedPattern;

        if (kind is HotRuleKind.HandleProcess or HotRuleKind.BypassProcess)
        {
            normalizedPattern = rawInput.Trim();
            if (string.IsNullOrEmpty(normalizedPattern))
            {
                errorMessage = "Empty process rule.";
                return false;
            }

            if (kind == HotRuleKind.HandleProcess &&
                (ClassifyProcessRuleSafety(displayLabel) == ProcessRuleSafety.Blocked ||
                 ClassifyProcessRuleSafety(normalizedPattern) == ProcessRuleSafety.Blocked))
            {
                errorMessage = i18N.Translate("Core Windows system processes cannot be added to proxy rules.");
                return false;
            }

            if (kind == HotRuleKind.HandleProcess && !session.CanHandleNewProcess(normalizedPattern))
            {
                errorMessage = i18N.Translate("The default route cannot relay UDP for new processes. Choose a UDP route first.");
                return false;
            }

            try { session.ValidateProcessRules([normalizedPattern]); }
            catch (Exception e) when (e is InvalidDataException or MessageException or ArgumentException)
            {
                errorMessage = e.Message;
                return false;
            }
        }
        else
        {
            if (!RouteUtils.TryNormalizeIpOrCidr(rawInput, out var normalizedIp))
            {
                errorMessage = NFController.GenerateInvalidIpRulesMessage([rawInput]);
                return false;
            }

            normalizedPattern = normalizedIp;
        }

        try
        {
            PendingHotRules.TryUpdate(next => next.Add(kind, normalizedPattern, displayLabel),
                proposed => HotReloadActiveController(proposed, requireActive: true));
            return true;
        }
        catch (Exception e)
        {
            errorMessage = e.Message;
            return false;
        }
    }

    private string HotRuleError() => i18N.Translate(_savingRules
        ? "Wait for the current rule save to finish."
        : "Connect in Process mode to apply live rules.");

    public bool RemoveHotRule(HotRuleEntry entry)
    {
        if (!CanChangePendingRules)
            throw new MessageException(HotRuleError());
        return PendingHotRules.TryUpdate(next => next.Remove(entry), proposed => HotReloadActiveController(proposed, requireActive: false));
    }

    public void DiscardHotRules()
    {
        if (!CanChangePendingRules)
            throw new MessageException(HotRuleError());
        PendingHotRules.TryUpdate(next => next.Clear(), proposed => HotReloadActiveController(proposed, requireActive: false));
    }

    public async Task SaveHotRulesAsync(Func<Task> save)
    {
        if (!CanEditHotRules)
            throw new MessageException(HotRuleError());
        _savingRules = true;
        try { await save(); }
        finally { _savingRules = false; }
    }

    public void CommitSavedBaseMode(Redirector updatedBaseMode)
    {
        IProcessSession? session;
        lock (_stateLock)
            session = _session;

        // The pending snapshot is already live. Saving moves it into the base mode;
        // re-dialling after the file commit could fail and leave a misleading UI.
        session?.CommitBaseModeUpdate(updatedBaseMode, PendingHotRules.Entries);
        PendingHotRules.Clear();
        StateChanged?.Invoke();
    }

    private void SetNativeConnectionsLocked(List<ProcessConnectionSnapshot> active, List<ProcessConnectionSnapshot> closed)
    {
        foreach (var connection in active)
            connection.SessionId = _sessionId;
        foreach (var connection in closed)
            connection.SessionId = _sessionId;
        _nativeActiveConnections = active.ToArray();
        _nativeClosedConnections = closed.ToArray();
    }

    public void ApplyConnectionSnapshot(ProcessConnectionsDump dump, double elapsedSeconds)
    {
        var active = dump.Active ?? new List<ProcessConnectionSnapshot>();
        var closed = dump.Closed ?? new List<ProcessConnectionSnapshot>();

        lock (_stateLock)
        {
            SetNativeConnectionsLocked(active, closed);
            MergeAndComputeSpeedsLocked(elapsedSeconds, DateTimeOffset.UtcNow, pruneRouteLabelCache: true);
        }
    }

    internal void ApplyEtwSnapshot(
        IReadOnlyList<ProcessConnectionSnapshot> etwActive,
        IReadOnlyList<ProcessConnectionSnapshot> etwClosed,
        double elapsedSeconds,
        DateTimeOffset nowUtc)
    {
        lock (_stateLock)
        {
            _etwActiveConnections = etwActive.ToArray();
            _etwClosedConnections = etwClosed.ToArray();
            MergeAndComputeSpeedsLocked(elapsedSeconds, nowUtc);
        }
    }

    public IReadOnlyList<ProcessConnectionEvent> IngestEvents(ProcessConnectionEventBatch batch, bool writeToFileLog)
    {
        if (batch.Events == null || batch.Events.Count == 0)
            return Array.Empty<ProcessConnectionEvent>();

        var nowUtc = DateTimeOffset.UtcNow;
        lock (_stateLock)
        {
            PruneRecentNativeEventsLocked(nowUtc);
            foreach (var ev in batch.Events)
            {
                if (ev.Seq <= _lastAssignedSeq)
                    ev.Seq = ++_lastAssignedSeq;
                else
                    _lastAssignedSeq = ev.Seq;

                ev.SessionId = _sessionId;
                ApplyRouteLabelsLocked(ev);
                _recentNativeEvents[NormalizeFlowTuple(ev.Pid, ev.Protocol, ev.RemoteIp, ev.RemotePort, ev.LocalPort)] = nowUtc;
            }

            _events.AddRange(batch.Events);
            if (_events.Count > MaxBufferedEvents)
                _events.RemoveRange(0, _events.Count - MaxBufferedEvents);
        }

        WriteLogEvents(batch.Events, writeToFileLog);
        return batch.Events;
    }

    internal IReadOnlyList<ProcessConnectionEvent> IngestDirectEvents(
        IReadOnlyList<ProcessConnectionEvent> directEvents,
        bool writeToFileLog,
        DateTimeOffset? nowUtcOverride = null)
    {
        if (directEvents.Count == 0)
            return Array.Empty<ProcessConnectionEvent>();

        var nowUtc = nowUtcOverride ?? DateTimeOffset.UtcNow;
        var accepted = new List<ProcessConnectionEvent>(directEvents.Count);

        lock (_stateLock)
        {
            PruneRecentNativeEventsLocked(nowUtc);
            var activeNativeKeys = BuildNativeActiveTupleSetLocked();

            foreach (var ev in directEvents)
            {
                var key = NormalizeFlowTuple(ev.Pid, ev.Protocol, ev.RemoteIp, ev.RemotePort, ev.LocalPort);
                if (activeNativeKeys.Contains(key))
                    continue;

                if (_recentNativeEvents.TryGetValue(key, out var seenAt) &&
                    (nowUtc - seenAt).TotalSeconds < 10)
                {
                    continue;
                }

                ev.Seq = ++_lastAssignedSeq;
                accepted.Add(ev);
            }

            if (accepted.Count > 0)
            {
                _events.AddRange(accepted);
                if (_events.Count > MaxBufferedEvents)
                    _events.RemoveRange(0, _events.Count - MaxBufferedEvents);
            }
        }

        if (accepted.Count > 0)
            WriteLogEvents(accepted, writeToFileLog);

        return accepted;
    }

    public static ulong ComputeSpeedBps(ulong currentBytes, ulong previousBytes, double elapsedSeconds)
    {
        if (currentBytes <= previousBytes)
            return 0;

        var dt = Math.Max(elapsedSeconds, 0.25);
        return (ulong)((currentBytes - previousBytes) / dt);
    }

    public static IReadOnlyList<ProcessConnectionSnapshot> FilterConnections(
        IEnumerable<ProcessConnectionSnapshot> items,
        string? query,
        string? protocolFilter) =>
        FilterConnections(items, query, protocolFilter, null);

    public static IReadOnlyList<ProcessConnectionSnapshot> FilterConnections(
        IEnumerable<ProcessConnectionSnapshot> items,
        string? query,
        string? protocolFilter,
        string? routeFilter)
    {
        var filtered = items.Where(conn =>
            (string.IsNullOrEmpty(protocolFilter) ||
             string.Equals(protocolFilter, "ALL", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(conn.Protocol, protocolFilter, StringComparison.OrdinalIgnoreCase)) &&
            MatchesRouteGroup(conn, routeFilter));

        if (!string.IsNullOrWhiteSpace(query))
        {
            var term = query.Trim();
            filtered = filtered.Where(conn => MatchesSnapshotQuery(conn, term));
        }

        return filtered.ToArray();
    }

    public static IReadOnlyList<FilteredConnectionEventRow> FilterEvents(
        IEnumerable<ProcessConnectionEvent> items,
        string? query,
        bool useRegex,
        string? actionFilter,
        bool deduplicateConsecutive,
        out string? regexError)
    {
        var filter = new EventFilter(query, useRegex);
        regexError = filter.RegexError;
        return filter.Filter(items, actionFilter, deduplicateConsecutive);
    }

    public sealed class EventFilter
    {
        private readonly string _query;
        private readonly Regex? _regex;

        public EventFilter(string? query, bool useRegex)
        {
            _query = query?.Trim() ?? string.Empty;
            if (!useRegex || _query.Length == 0)
                return;

            try
            {
                _regex = new Regex(_query, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            catch (ArgumentException e)
            {
                RegexError = e.Message;
            }
        }

        public string? RegexError { get; }

        public IReadOnlyList<FilteredConnectionEventRow> Filter(
            IEnumerable<ProcessConnectionEvent> items, string? actionFilter, bool deduplicateConsecutive)
        {
            var result = new List<FilteredConnectionEventRow>();
            foreach (var (ev, merge) in Match(items, actionFilter, deduplicateConsecutive))
            {
                if (merge)
                    result[^1] = new FilteredConnectionEventRow(ev, result[^1].Count + 1);
                else
                    result.Add(new FilteredConnectionEventRow(ev, 1));
            }
            return result;
        }

        // Incremental callers pass the last visible event so a repeat can span batches.
        public IEnumerable<(ProcessConnectionEvent Event, bool Merge)> Match(
            IEnumerable<ProcessConnectionEvent> items, string? actionFilter, bool deduplicateConsecutive,
            ProcessConnectionEvent? previous = null)
        {
            if (RegexError != null)
                yield break;

            foreach (var ev in items)
            {
                if (!MatchesActionGroup(ev.Action, actionFilter))
                    continue;
                var matches = _regex != null
                    ? MatchesEventRegex(ev, _regex)
                    : _query.Length == 0 || MatchesEventSubstring(ev, _query);
                if (!matches)
                    continue;

                yield return (ev, deduplicateConsecutive && previous != null && IsSameConsecutiveEvent(previous, ev));
                previous = ev;
            }
        }
    }

    public static string BuildProcessRegexFromName(string processName)
    {
        var fileName = Path.GetFileName(processName);
        if (string.IsNullOrEmpty(fileName))
            fileName = processName;
        return @"\\" + fileName.ToRegexString() + "$";
    }

    private void HotReloadActiveController(HotRuleOverlay proposed, bool requireActive)
    {
        IProcessSession? session;
        lock (_stateLock)
            session = _session;

        if (session != null && IsProcessModeActive)
            session.HotReloadRules(proposed);
        else if (requireActive)
            throw new MessageException(HotRuleError());
    }

    private void EnsurePollingLoop()
    {
        lock (_stateLock)
        {
            if (_pollTask is { IsCompleted: false })
                return;

            StartPollingLoopLocked();
        }
    }

    private void RestartPollingLoop()
    {
        CancellationTokenSource? oldCts;
        lock (_stateLock)
        {
            oldCts = _pollCts;
            _pollCts = null;
            _pollTask = null;
            StartPollingLoopLocked();
        }

        if (oldCts != null)
        {
            try
            {
                oldCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void StartPollingLoopLocked()
    {
        var cts = new CancellationTokenSource();
        _pollCts = cts;
        _lastPollUtc = DateTimeOffset.UtcNow;
        _pollTask = Task.Run(() => PollLoopAsync(cts));
    }

    private async Task StopPollingAsync()
    {
        CancellationTokenSource? cts;
        Task? pollTask;
        lock (_stateLock)
        {
            cts = _pollCts;
            pollTask = _pollTask;
            _pollCts = null;
            _pollTask = null;
        }

        if (cts != null)
        {
            try
            {
                await cts.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
            }

            if (pollTask != null)
            {
                try
                {
                    await pollTask;
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception e)
                {
                    Log.Warning(e, "ConnectionTracker poll loop stop error");
                }
            }
        }
    }

    private async Task StopWhenIdleAsync()
    {
        await StopPollingAsync();
        if (!IsProcessModeActive && !TrackUnmatched)
            await FlushAndStopLogWriterAsync();
    }

    private async Task PollLoopAsync(CancellationTokenSource cts)
    {
        using (cts)
        {
            var ct = cts.Token;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    try
                    {
                        PollOnce(IsProcessModeActive, TrackUnmatched, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception e)
                    {
                        Log.Warning(e, "ConnectionTracker poll error");
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private void PollOnce(bool pollNative, bool pollEtw, CancellationToken ct = default)
    {
        List<ProcessConnectionEvent> appended;
        bool shouldNotifyConnections;

        lock (_pollExecLock)
        {
            if (ct.IsCancellationRequested)
                return;

            IProcessSession? session;
            bool isWinDivert;
            lock (_stateLock)
            {
                session = _session;
                isWinDivert = _winDivert;
            }


            var now = DateTimeOffset.UtcNow;
            var dt = Math.Max((now - _lastPollUtc).TotalSeconds, 0.25);

            appended = new List<ProcessConnectionEvent>();
            var writeToFile = Global.Settings.Redirector.LogConnectionsToFile;
            var trafficUpdated = false;
            var nativeConnectionsUpdated = false;

            if (pollNative && IsProcessModeActive && session != null)
            {
                try
                {
                    var (down, up) = session.GetTrafficBytes();
                    if (down >= _lastTotalDown && up >= _lastTotalUp)
                    {
                        var trafficDt = Math.Max((now - _lastTrafficPollUtc).TotalSeconds, 0.25);
                        _lastTrafficPollUtc = now;
                        TotalDownBytes = down;
                        TotalUpBytes = up;
                        TotalDownSpeedBps = ComputeSpeedBps(down, _lastTotalDown, trafficDt);
                        TotalUpSpeedBps = ComputeSpeedBps(up, _lastTotalUp, trafficDt);
                        _lastTotalDown = down;
                        _lastTotalUp = up;
                        trafficUpdated = true;
                    }
                    else
                    {
                        Log.Debug("Ignoring regressed traffic sample ({Down}, {Up}) below ({PrevDown}, {PrevUp})",
                            down, up, _lastTotalDown, _lastTotalUp);
                    }
                }
                catch (Exception e)
                {
                    Log.Warning(e, "ConnectionTracker traffic poll failed");
                }

                if (!IsPaused)
                {
                    try
                    {
                        var json = session.GetConnectionsJson();
                        if (TryParseConnectionsDump(json, out var dump) && dump != null)
                        {
                            lock (_stateLock)
                            {
                                SetNativeConnectionsLocked(dump.Active ?? [], dump.Closed ?? []);
                            }
                            nativeConnectionsUpdated = true;
                        }
                    }
                    catch (Exception e)
                    {
                        Log.Warning(e, "ConnectionTracker connections poll failed");
                    }
                }

                try
                {
                    for (var i = 0; i < MaxDrainBatchesPerTick; i++)
                    {
                        var evJson = session.GetEventsJson();
                        if (!TryParseEventBatch(evJson, out var batch) || batch == null)
                            break;

                        if (!isWinDivert && batch.NextSeq > _nfEventCursor)
                            _nfEventCursor = batch.NextSeq;

                        var added = IngestEvents(batch, writeToFile);
                        if (added.Count > 0)
                            appended.AddRange(added);

                        if (!batch.HasMore)
                            break;
                    }
                }
                catch (Exception e)
                {
                    Log.Warning(e, "ConnectionTracker events poll failed");
                }
            }

            if (pollEtw)
            {
                var (etwActive, etwClosed, etwEvents) = _etwMonitor.TakeSnapshot(now, Environment.TickCount64);
                if (!IsPaused)
                {
                    lock (_stateLock)
                    {
                        _etwActiveConnections = etwActive.ToArray();
                        _etwClosedConnections = etwClosed.ToArray();
                    }
                }

                // WinDivert supplies direct decisions. ETW alone cannot tell a
                // reinjected packet from a direct connection.
                if (!isWinDivert)
                {
                    var addedDirect = IngestDirectEvents(etwEvents, writeToFile, now);
                    if (addedDirect.Count > 0)
                        appended.AddRange(addedDirect);
                }
            }

            var mergeConnections = !IsPaused && (nativeConnectionsUpdated || pollEtw);
            if (mergeConnections)
            {
                _lastPollUtc = now;
                lock (_stateLock)
                    MergeAndComputeSpeedsLocked(dt, now, pruneRouteLabelCache: nativeConnectionsUpdated);
            }

            shouldNotifyConnections = mergeConnections || (!IsPaused && trafficUpdated);
        }

        if (shouldNotifyConnections)
            ConnectionsUpdated?.Invoke();

        if (appended.Count > 0)
            EventsAppended?.Invoke(appended);
    }

    private static bool TryParseConnectionsDump(string? json, out ProcessConnectionsDump? dump)
    {
        dump = null;
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (HasErrorPayload(root))
                return false;

            var hasActive = root.TryGetProperty("active", out var activeProp);
            var hasClosed = root.TryGetProperty("closed", out var closedProp);
            if (!hasActive && !hasClosed)
                return false;
            if (hasActive && activeProp.ValueKind != JsonValueKind.Array)
                return false;
            if (hasClosed && closedProp.ValueKind != JsonValueKind.Array)
                return false;

            dump = JsonSerializer.Deserialize(json, CoreJson.Default.ProcessConnectionsDump);
            return dump != null;
        }
        catch (JsonException e)
        {
            Log.Warning(e, "Failed to parse connections JSON");
            return false;
        }
    }

    private static bool TryParseEventBatch(string? json, out ProcessConnectionEventBatch? batch)
    {
        batch = null;
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (HasErrorPayload(root))
                return false;

            if (!root.TryGetProperty("events", out var eventsProp) || eventsProp.ValueKind != JsonValueKind.Array)
                return false;

            batch = JsonSerializer.Deserialize(json, CoreJson.Default.ProcessConnectionEventBatch);
            return batch != null;
        }
        catch (JsonException e)
        {
            Log.Warning(e, "Failed to parse connection events JSON");
            return false;
        }
    }

    private static bool HasErrorPayload(JsonElement root)
    {
        if (root.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.False)
            return true;

        if (root.TryGetProperty("error", out var errProp))
        {
            return errProp.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False => false,
                JsonValueKind.String => !string.IsNullOrWhiteSpace(errProp.GetString()),
                _ => true
            };
        }

        return false;
    }

    // Admit byte counters only for a direct flow confirmed independently
    // by the forwarder. Never merge a second row or a second log event.
    internal static void MatchDirectTraffic(IReadOnlyList<ProcessConnectionSnapshot> active,
        IReadOnlyList<ProcessConnectionSnapshot> closed, IReadOnlyList<ProcessConnectionSnapshot> observed,
        IReadOnlyList<ProcessConnectionSnapshot> observedClosed)
    {
        static (uint, string, string, ushort, ushort) Key(ProcessConnectionSnapshot c) =>
            NormalizeFlowTuple(c.Pid, c.Protocol, c.RemoteIp, c.RemotePort, c.LocalPort);

        var measured = new Dictionary<(uint, string, string, ushort, ushort), ProcessConnectionSnapshot>();
        foreach (var item in observed)
            measured[Key(item)] = item;
        foreach (var item in observedClosed)
            measured.TryAdd(Key(item), item);
        // The TCP monitor groups parallel streams by process and destination.
        // Reject ambiguous samples if a proxy route shares that same key.
        foreach (var conn in active)
            if (!conn.IsDirect)
                measured.Remove(Key(conn));
        foreach (var conn in active.Concat(closed))
        {
            if (!conn.IsDirect)
                continue;
            conn.TrafficAvailable = measured.TryGetValue(Key(conn), out var sample) &&
                sample.StartUnixMs != 0 && conn.StartUnixMs != 0 &&
                Math.Abs((long)sample.StartUnixMs - (long)conn.StartUnixMs) <= 3000;
            if (conn.TrafficAvailable && sample != null)
            {
                conn.UpBytes = sample.UpBytes;
                conn.DownBytes = sample.DownBytes;
            }
        }
    }

    private void MergeAndComputeSpeedsLocked(double elapsedSeconds, DateTimeOffset nowUtc, bool pruneRouteLabelCache = false)
    {
        ApplyNativeSnapshotRouteLabelsLocked(pruneRouteLabelCache);
        PruneRecentNativeClosedLocked(nowUtc);
        // Native closed rows arrive newest first; apply recent transitions in chronological order.
        for (var i = _nativeClosedConnections.Length - 1; i >= 0; i--)
        {
            var closed = _nativeClosedConnections[i];
            if (closed.EndUnixMs == 0 ||
                (nowUtc - DateTimeOffset.FromUnixTimeMilliseconds((long)closed.EndUnixMs)).TotalSeconds > 3)
                continue;
            var key = NormalizeFlowTuple(closed.Pid, closed.Protocol, closed.RemoteIp, closed.RemotePort, closed.LocalPort);
            if (closed.CloseReason is "UDP IP rule changed" or "Process rules updated")
                _recentNativeClosed.Remove(key);
            else
                _recentNativeClosed[key] = nowUtc;
        }

        var suppressedKeys = BuildNativeActiveTupleSetLocked();
        foreach (var recent in _recentNativeClosed.Keys)
            suppressedKeys.Add(recent);

        var filteredEtwActive = new List<ProcessConnectionSnapshot>(_etwActiveConnections.Length);
        if (_winDivert)
        {
            MatchDirectTraffic(_nativeActiveConnections, _nativeClosedConnections,
                _etwActiveConnections, _etwClosedConnections);
        }
        else foreach (var conn in _etwActiveConnections)
        {
            if (!suppressedKeys.Contains(NormalizeFlowTuple(conn.Pid, conn.Protocol, conn.RemoteIp, conn.RemotePort, conn.LocalPort)))
                filteredEtwActive.Add(conn);
        }

        var mergedActive = new List<ProcessConnectionSnapshot>(_nativeActiveConnections.Length + filteredEtwActive.Count);
        mergedActive.AddRange(_nativeActiveConnections);
        mergedActive.AddRange(filteredEtwActive);

        var seenIds = new HashSet<ulong>(mergedActive.Count);
        ulong directUpBps = 0;
        ulong directDownBps = 0;
        foreach (var conn in mergedActive)
        {
            if (!conn.TrafficAvailable)
            {
                conn.UpSpeedBps = 0;
                conn.DownSpeedBps = 0;
                continue;
            }

            seenIds.Add(conn.Id);
            if (_prevBytesByConnId.TryGetValue(conn.Id, out var prev))
            {
                conn.UpSpeedBps = ComputeSpeedBps(conn.UpBytes, prev.Up, elapsedSeconds);
                conn.DownSpeedBps = ComputeSpeedBps(conn.DownBytes, prev.Down, elapsedSeconds);
            }
            else
            {
                conn.UpSpeedBps = ComputeSpeedBps(conn.UpBytes, 0, elapsedSeconds);
                conn.DownSpeedBps = ComputeSpeedBps(conn.DownBytes, 0, elapsedSeconds);
            }

            _prevBytesByConnId[conn.Id] = (conn.UpBytes, conn.DownBytes);

            if (conn.IsDirect)
            {
                directUpBps += conn.UpSpeedBps;
                directDownBps += conn.DownSpeedBps;
            }
        }

        DirectUpSpeedBps = directUpBps;
        DirectDownSpeedBps = directDownBps;

        foreach (var staleId in _prevBytesByConnId.Keys.Where(id => !seenIds.Contains(id)).ToArray())
            _prevBytesByConnId.Remove(staleId);

        var mergedClosed = new List<ProcessConnectionSnapshot>(_nativeClosedConnections.Length + _etwClosedConnections.Length);
        mergedClosed.AddRange(_nativeClosedConnections);
        if (!_winDivert)
            mergedClosed.AddRange(_etwClosedConnections);
        mergedClosed.Sort((a, b) =>
        {
            var endCmp = b.EndUnixMs.CompareTo(a.EndUnixMs);
            return endCmp != 0 ? endCmp : b.Id.CompareTo(a.Id);
        });

        _activeConnections = mergedActive.ToArray();
        _closedConnections = mergedClosed.ToArray();
    }

    private HashSet<(uint Pid, string Protocol, string RemoteIp, ushort RemotePort, ushort LocalPort)> BuildNativeActiveTupleSetLocked()
    {
        var keys = new HashSet<(uint, string, string, ushort, ushort)>(_nativeActiveConnections.Length);
        foreach (var conn in _nativeActiveConnections)
            keys.Add(NormalizeFlowTuple(conn.Pid, conn.Protocol, conn.RemoteIp, conn.RemotePort, conn.LocalPort));
        return keys;
    }

    private void ApplyNativeSnapshotRouteLabelsLocked(bool pruneRouteLabelCache)
    {
        var seenIds = new HashSet<ulong>(_nativeActiveConnections.Length + _nativeClosedConnections.Length);
        foreach (var conn in _nativeActiveConnections)
            ApplyNativeSnapshotRouteLabelsLocked(conn, seenIds);

        foreach (var conn in _nativeClosedConnections)
            ApplyNativeSnapshotRouteLabelsLocked(conn, seenIds);

        if (pruneRouteLabelCache)
        {
            foreach (var id in _routeLabelCache.Keys.Where(id => !seenIds.Contains(id)).ToArray())
                _routeLabelCache.Remove(id);
        }
    }

    private void ApplyNativeSnapshotRouteLabelsLocked(ProcessConnectionSnapshot conn, HashSet<ulong> seenIds)
    {
        seenIds.Add(conn.Id);
        if (conn.ModeId == 0)
        {
            conn.ModeLabel = string.Empty;
            conn.RouteLabel = string.Empty;
            return;
        }

        if (conn.Id != 0 &&
            _routeLabelCache.TryGetValue(conn.Id, out var cached) &&
            cached.ModeId == conn.ModeId &&
            cached.RoutePort == conn.RoutePort)
        {
            conn.ModeLabel = cached.ModeLabel;
            conn.RouteLabel = cached.RouteLabel;
            return;
        }

        var labels = ResolveRouteLabels(conn.ModeId, conn.RoutePort);
        conn.ModeLabel = labels.ModeLabel;
        conn.RouteLabel = labels.RouteLabel;
        if (conn.Id != 0)
            _routeLabelCache[conn.Id] = new RouteLabelCacheEntry(conn.ModeId, conn.RoutePort, labels.ModeLabel, labels.RouteLabel);
    }

    private void ApplyRouteLabelsLocked(ProcessConnectionEvent ev)
    {
        if (ev.ModeId == 0)
        {
            ev.ModeLabel = string.Empty;
            ev.RouteLabel = string.Empty;
            return;
        }

        if (ev.ConnectionId != 0 &&
            _routeLabelCache.TryGetValue(ev.ConnectionId, out var cached) &&
            cached.ModeId == ev.ModeId &&
            cached.RoutePort == ev.RoutePort)
        {
            ev.ModeLabel = cached.ModeLabel;
            ev.RouteLabel = cached.RouteLabel;
            return;
        }

        var labels = ResolveRouteLabels(ev.ModeId, ev.RoutePort);
        ev.ModeLabel = labels.ModeLabel;
        ev.RouteLabel = labels.RouteLabel;
    }

    private static (string ModeLabel, string RouteLabel) ResolveRouteLabels(uint modeId, ushort routePort)
    {
        if (modeId == 0)
            return (string.Empty, string.Empty);

        var (mode, route) = MainController.GetRouteLabels(unchecked((int)modeId), routePort);
        return (mode, route);
    }

    private void PruneRecentNativeClosedLocked(DateTimeOffset nowUtc)
    {
        foreach (var key in _recentNativeClosed
                     .Where(kv => (nowUtc - kv.Value).TotalSeconds > 3)
                     .Select(kv => kv.Key)
                     .ToArray())
        {
            _recentNativeClosed.Remove(key);
        }
    }

    private void PruneRecentNativeEventsLocked(DateTimeOffset nowUtc)
    {
        foreach (var key in _recentNativeEvents
                     .Where(kv => (nowUtc - kv.Value).TotalSeconds > 10)
                     .Select(kv => kv.Key)
                     .ToArray())
        {
            _recentNativeEvents.Remove(key);
        }
    }

    private void RemovePrevBytesLocked(Func<ulong, bool> predicate)
    {
        foreach (var key in _prevBytesByConnId.Keys.Where(predicate).ToArray())
            _prevBytesByConnId.Remove(key);
    }

    private void WriteLogEvents(IReadOnlyList<ProcessConnectionEvent> events, bool writeToFileLog)
    {
        if (!writeToFileLog)
            return;

        EnsureLogWriterState(true);
        Channel<string>? channel;
        lock (_logWriterLock)
            channel = _logChannel;

        if (channel != null)
        {
            foreach (var ev in events)
                channel.Writer.TryWrite(ev.FormatLogLine());
        }
    }

    private static (uint Pid, string Protocol, string RemoteIp, ushort RemotePort, ushort LocalPort) NormalizeFlowTuple(
        uint pid,
        string protocol,
        string remoteIp,
        ushort remotePort,
        ushort localPort) =>
        (pid, protocol.ToUpperInvariant(), remoteIp.ToLowerInvariant(), remotePort,
            string.Equals(protocol, "UDP", StringComparison.OrdinalIgnoreCase) ? localPort : (ushort)0);

    private void EnsureLogWriterState(bool enabled)
    {
        if (!enabled)
        {
            _ = FlushAndStopLogWriterAsync();
            return;
        }

        lock (_logWriterLock)
        {
            if (_logChannel != null)
                return;

            var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(8192)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
            _logChannel = channel;
            _logWriterTask = Task.Run(() => LogWriterLoopAsync(channel.Reader, LogFilePath));
        }
    }

    private static async Task LogWriterLoopAsync(ChannelReader<string> reader, string filePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            await using var stream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 8192, useAsync: true);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));

            while (await reader.WaitToReadAsync())
            {
                while (reader.TryRead(out var line))
                    await writer.WriteLineAsync(line);

                await writer.FlushAsync();
            }
        }
        catch (Exception e)
        {
            Log.Warning(e, "Connection log writer failed for {Path}", filePath);
        }
    }

    private static bool MatchesSnapshotQuery(ProcessConnectionSnapshot conn, string term) =>
        conn.ProcessName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        conn.ProcessPath.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        conn.ParentName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        conn.Endpoint.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        conn.MatchedRule.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        conn.RuleSource.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        conn.ModeLabel.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        conn.RouteLabel.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        conn.Pid.ToString().Contains(term, StringComparison.OrdinalIgnoreCase);

    private static bool MatchesRouteGroup(ProcessConnectionSnapshot conn, string? routeFilter) =>
        routeFilter?.ToUpperInvariant() switch
        {
            "PROXY" => !conn.IsDirect,
            "DIRECT" => conn.IsDirect,
            _ => true
        };

    private static bool MatchesActionGroup(string action, string? filter)
    {
        if (string.IsNullOrEmpty(filter) || string.Equals(filter, "ALL", StringComparison.OrdinalIgnoreCase))
            return true;

        return filter.ToUpperInvariant() switch
        {
            "PROXY" => action is "PROXY" or "DNS_PROXY",
            "BYPASS" => action is "BYPASS_IP" or "BYPASS_PROC" or "DNS_DIRECT" or "DIRECT",
            "CLOSE" => action is "CLOSE",
            "ERROR" => action is "ERROR",
            _ => string.Equals(action, filter, StringComparison.OrdinalIgnoreCase)
        };
    }

    private static bool MatchesEventSubstring(ProcessConnectionEvent ev, string term) =>
        ev.Action.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        ev.Protocol.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        ev.ProcessName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        ev.ProcessPath.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        ev.ParentName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        ev.Endpoint.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        ev.MatchedRule.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        ev.RuleSource.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        ev.ModeLabel.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        ev.RouteLabel.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        ev.Detail.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        ev.Pid.ToString().Contains(term, StringComparison.OrdinalIgnoreCase);

    private static bool MatchesEventRegex(ProcessConnectionEvent ev, Regex regex) =>
        regex.IsMatch(ev.Action) ||
        regex.IsMatch(ev.Protocol) ||
        regex.IsMatch(ev.ProcessName) ||
        regex.IsMatch(ev.ProcessPath) ||
        regex.IsMatch(ev.Endpoint) ||
        regex.IsMatch(ev.MatchedRule) ||
        regex.IsMatch(ev.ModeLabel) ||
        regex.IsMatch(ev.RouteLabel) ||
        regex.IsMatch(ev.Detail);

    private static bool IsSameConsecutiveEvent(ProcessConnectionEvent a, ProcessConnectionEvent b) =>
        a.Pid == b.Pid &&
        a.RemotePort == b.RemotePort &&
        a.ModeId == b.ModeId &&
        a.RoutePort == b.RoutePort &&
        string.Equals(a.Action, b.Action, StringComparison.Ordinal) &&
        string.Equals(a.Protocol, b.Protocol, StringComparison.Ordinal) &&
        string.Equals(a.RemoteIp, b.RemoteIp, StringComparison.Ordinal) &&
        string.Equals(a.MatchedRule, b.MatchedRule, StringComparison.Ordinal) &&
        string.Equals(a.ModeLabel, b.ModeLabel, StringComparison.Ordinal) &&
        string.Equals(a.RouteLabel, b.RouteLabel, StringComparison.Ordinal) &&
        string.Equals(a.ProcessName, b.ProcessName, StringComparison.Ordinal);

    private readonly record struct RouteLabelCacheEntry(uint ModeId, ushort RoutePort, string ModeLabel, string RouteLabel);
}
