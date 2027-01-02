#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch;
using Netch.Interfaces;
using Netch.Models;
using Netch.Models.Modes.ProcessMode;
using Netch.Services;

namespace Tests;

[TestClass]
[DoNotParallelize]
public sealed class WinDivertTrackingTests
{
    private sealed class FakeProcessSession : IProcessSession
    {
        public Redirector? CurrentMode { get; set; }
        public Func<string, bool>? CanHandleNewProcessHandler { get; set; }
        public Action<IEnumerable<string>>? ValidateProcessRulesHandler { get; set; }
        public Action<HotRuleOverlay>? HotReloadRulesHandler { get; set; }
        public Action<Redirector, IReadOnlyList<HotRuleEntry>>? CommitBaseModeUpdateHandler { get; set; }
        public Func<(ulong Down, ulong Up)>? GetTrafficBytesHandler { get; set; }
        public Func<string>? GetConnectionsJsonHandler { get; set; }
        public Func<string>? GetEventsJsonHandler { get; set; }
        public Func<ulong, bool>? CloseConnectionHandler { get; set; }
        public Action? CloseAllConnectionsHandler { get; set; }
        public Action? ClearClosedConnectionsHandler { get; set; }
        public Action<bool, bool>? ApplyTrackingOptionsHandler { get; set; }

        public List<ulong> ClosedIds { get; } = [];
        public int CloseAllCalls { get; private set; }
        public int ClearClosedCalls { get; private set; }
        public List<(bool Track, bool Unmatched)> TrackingOptionsCalls { get; } = [];
        public List<IReadOnlyList<HotRuleEntry>> ReloadedSnapshots { get; } = [];
        public IReadOnlyList<HotRuleEntry>? CommittedSavedEntries { get; private set; }

        public bool CanHandleNewProcess(string pattern) =>
            CanHandleNewProcessHandler?.Invoke(pattern) ?? true;

        public void ValidateProcessRules(IEnumerable<string> rules) =>
            ValidateProcessRulesHandler?.Invoke(rules);

        public void HotReloadRules(HotRuleOverlay overlay)
        {
            HotReloadRulesHandler?.Invoke(overlay);
            ReloadedSnapshots.Add(overlay.Entries);
        }

        public void CommitBaseModeUpdate(Redirector updatedBase, IReadOnlyList<HotRuleEntry> saved)
        {
            CommitBaseModeUpdateHandler?.Invoke(updatedBase, saved);
            CurrentMode = updatedBase;
            CommittedSavedEntries = saved.ToArray();
        }

        public (ulong Down, ulong Up) GetTrafficBytes() =>
            GetTrafficBytesHandler?.Invoke() ?? (0UL, 0UL);

        public string GetConnectionsJson() =>
            GetConnectionsJsonHandler?.Invoke() ?? """{"active":[],"closed":[]}""";

        public string GetEventsJson() =>
            GetEventsJsonHandler?.Invoke() ?? """{"nextSeq":0,"hasMore":false,"events":[]}""";

        public bool CloseConnection(ulong id)
        {
            ClosedIds.Add(id);
            return CloseConnectionHandler?.Invoke(id) ?? true;
        }

        public void CloseAllConnections()
        {
            CloseAllCalls++;
            CloseAllConnectionsHandler?.Invoke();
        }

        public void ClearClosedConnections()
        {
            ClearClosedCalls++;
            ClearClosedConnectionsHandler?.Invoke();
        }

        public void ApplyTrackingOptions(bool track, bool unmatched)
        {
            TrackingOptionsCalls.Add((track, unmatched));
            ApplyTrackingOptionsHandler?.Invoke(track, unmatched);
        }
    }

    [TestMethod]
    public async Task WinDivertLifecycleTracksStateAndStopsCleanly()
    {
        var mode = new Redirector { FullName = "game.json", Handle = ["game\\.exe$"] };
        var finalEventsDrained = false;
        var session = new FakeProcessSession
        {
            CurrentMode = mode,
            GetTrafficBytesHandler = () => (4096UL, 1024UL),
            GetConnectionsJsonHandler = () => """
                {
                  "active": [
                    { "id": 1, "protocol": "TCP", "state": "Active", "action": "PROXY", "pid": 1000, "processName": "game.exe", "remoteIp": "198.51.100.10", "remotePort": 443, "upBytes": 1024, "downBytes": 4096, "matchedRule": "game\\.exe$", "ruleSource": "Process.Handle" }
                  ],
                  "closed": []
                }
                """,
            GetEventsJsonHandler = () =>
            {
                if (finalEventsDrained)
                    return """{"nextSeq":1,"hasMore":false,"events":[]}""";
                finalEventsDrained = true;
                return """
                    {
                      "nextSeq": 1,
                      "hasMore": false,
                      "events": [
                        { "seq": 1, "timestampMs": 1700000000000, "connectionId": 1, "action": "PROXY", "protocol": "TCP", "pid": 1000, "processName": "game.exe", "remoteIp": "198.51.100.10", "remotePort": 443, "matchedRule": "game\\.exe$", "ruleSource": "Process.Handle" }
                      ]
                    }
                    """;
            }
        };

        var tracker = new ConnectionTrackerService();
        try
        {
            Assert.IsFalse(tracker.IsProcessModeActive);
            Assert.IsFalse(tracker.IsWinDivertSession);
            Assert.IsFalse(tracker.CanEditHotRules);
            Assert.IsNull(tracker.ActiveMode);

            tracker.OnWinDivertStarted(session, mode);
            Assert.IsTrue(tracker.IsProcessModeActive);
            Assert.IsTrue(tracker.IsWinDivertSession);
            Assert.IsTrue(tracker.CanEditHotRules);
            Assert.AreSame(mode, tracker.ActiveMode);
            Assert.AreEqual(0UL, tracker.DirectUpSpeedBps);
            Assert.AreEqual(0UL, tracker.DirectDownSpeedBps);

            await tracker.PausePollingAsync();
            await tracker.OnSessionStoppedAsync();

            Assert.IsFalse(tracker.IsProcessModeActive);
            Assert.IsFalse(tracker.IsWinDivertSession);
            Assert.IsFalse(tracker.CanEditHotRules);
            Assert.IsNull(tracker.ActiveMode);
            Assert.IsEmpty(tracker.ActiveConnections);
            Assert.AreEqual(0UL, tracker.TotalUpBytes);
            Assert.AreEqual(0UL, tracker.TotalDownBytes);
            Assert.AreEqual(1, tracker.EventCount);
        }
        finally
        {
            tracker.Shutdown();
        }
    }

    [TestMethod]
    public async Task WinDivertPollsTrafficConnectionsMultiBatchEventsSearchAndLogFile()
    {
        var tempLog = Path.Combine(Path.GetTempPath(), $"netch-wdlog-{Guid.NewGuid():N}.log");
        var previousLogToFile = Global.Settings.Redirector.LogConnectionsToFile;
        var trafficStep = 0;
        var connStep = 0;
        var eventBatchQueue = new Queue<string>(
        [
            """
            {
              "nextSeq": 2,
              "hasMore": true,
              "events": [
                { "seq": 1, "timestampMs": 1700000000000, "connectionId": 10, "action": "PROXY", "protocol": "TCP", "pid": 4242, "processName": "game.exe", "remoteIp": "198.51.100.1", "remotePort": 443, "matchedRule": "game\\.exe$", "ruleSource": "Process.Handle" },
                { "seq": 2, "timestampMs": 1700000000500, "connectionId": 0, "action": "BYPASS_PROC", "protocol": "UDP", "pid": 8888, "processName": "browser.exe", "remoteIp": "203.0.113.5", "remotePort": 443, "matchedRule": "unmatched", "ruleSource": "WinDivert" }
              ]
            }
            """,
            """
            {
              "nextSeq": 3,
              "hasMore": false,
              "events": [
                { "seq": 3, "timestampMs": 1700000001000, "connectionId": 11, "action": "CLOSE", "protocol": "UDP", "pid": 4242, "processName": "game.exe", "remoteIp": "198.51.100.2", "remotePort": 7777, "matchedRule": "game\\.exe$", "ruleSource": "Process.Handle", "detail": "Closed by user" }
              ]
            }
            """
        ]);

        var mode = new Redirector { FullName = "game.json", Handle = ["game\\.exe$"] };
        var session = new FakeProcessSession
        {
            CurrentMode = mode,
            GetTrafficBytesHandler = () => (++trafficStep) switch
            {
                1 => (2000UL, 1000UL),
                _ => (5000UL, 2500UL)
            },
            GetConnectionsJsonHandler = () => (++connStep) switch
            {
                1 => """
                    {
                      "active": [
                        { "id": 10, "protocol": "TCP", "state": "Active", "action": "PROXY", "pid": 4242, "processName": "game.exe", "remoteIp": "198.51.100.1", "remotePort": 443, "upBytes": 1000, "downBytes": 2000, "matchedRule": "game\\.exe$", "ruleSource": "Process.Handle" }
                      ],
                      "closed": []
                    }
                    """,
                _ => """
                    {
                      "active": [
                        { "id": 10, "protocol": "TCP", "state": "Active", "action": "PROXY", "pid": 4242, "processName": "game.exe", "remoteIp": "198.51.100.1", "remotePort": 443, "upBytes": 2500, "downBytes": 5000, "matchedRule": "game\\.exe$", "ruleSource": "Process.Handle" }
                      ],
                      "closed": [
                        { "id": 11, "protocol": "UDP", "state": "Closed", "action": "PROXY", "pid": 4242, "processName": "game.exe", "remoteIp": "198.51.100.2", "remotePort": 7777, "upBytes": 100, "downBytes": 200, "closeReason": "Closed by user" }
                      ]
                    }
                    """
            },
            GetEventsJsonHandler = () => eventBatchQueue.Count > 0
                ? eventBatchQueue.Dequeue()
                : """{"nextSeq":3,"hasMore":false,"events":[]}"""
        };

        var tracker = new ConnectionTrackerService(tempLog);
        var appendedCount = 0;
        tracker.EventsAppended += batch => appendedCount += batch.Count;
        try
        {
            Global.Settings.Redirector.LogConnectionsToFile = true;
            tracker.OnWinDivertStarted(session, mode);
            await tracker.PausePollingAsync();

            tracker.RefreshConnectionsNow();
            Assert.AreEqual(2000UL, tracker.TotalDownBytes);
            Assert.AreEqual(1000UL, tracker.TotalUpBytes);
            Assert.AreEqual(0UL, tracker.DirectUpSpeedBps);
            Assert.AreEqual(0UL, tracker.DirectDownSpeedBps);
            Assert.HasCount(1, tracker.ActiveConnections);
            Assert.AreEqual(3, tracker.EventCount);
            Assert.AreEqual(3, appendedCount);

            tracker.RefreshConnectionsNow();
            Assert.AreEqual(5000UL, tracker.TotalDownBytes);
            Assert.AreEqual(2500UL, tracker.TotalUpBytes);
            Assert.IsTrue(tracker.TotalDownSpeedBps > 0);
            Assert.IsTrue(tracker.TotalUpSpeedBps > 0);
            Assert.AreEqual(0UL, tracker.DirectUpSpeedBps);
            Assert.AreEqual(0UL, tracker.DirectDownSpeedBps);
            Assert.HasCount(1, tracker.ClosedConnections);

            var tcpMatches = ConnectionTrackerService.FilterConnections(tracker.ActiveConnections, "198.51.100.1", "TCP");
            Assert.HasCount(1, tcpMatches);
            Assert.IsEmpty(ConnectionTrackerService.FilterConnections(tracker.ActiveConnections, "198.51.100.1", "UDP"));

            var bypassRows = ConnectionTrackerService.FilterEvents(tracker.Events, "browser", false, "BYPASS", false, out var err);
            Assert.IsNull(err);
            Assert.HasCount(1, bypassRows);
            Assert.AreEqual("BYPASS_PROC", bypassRows[0].Event.Action);

            await tracker.OnSessionStoppedAsync();
            Assert.IsTrue(File.Exists(tempLog));
            var content = await File.ReadAllTextAsync(tempLog);
            StringAssert.Contains(content, "PROXY TCP game.exe(4242) -> 198.51.100.1:443");
            StringAssert.Contains(content, "BYPASS_PROC UDP browser.exe(8888) -> 203.0.113.5:443");
        }
        finally
        {
            tracker.Shutdown();
            Global.Settings.Redirector.LogConnectionsToFile = previousLogToFile;
            if (File.Exists(tempLog))
                File.Delete(tempLog);
        }
    }

    [TestMethod]
    public async Task WinDivertPollFailuresPreservePreviousTrafficConnectionsAndEvents()
    {
        var mode = new Redirector { FullName = "game.json", Handle = ["game\\.exe$"] };
        var pollMode = 0;
        var session = new FakeProcessSession
        {
            CurrentMode = mode,
            GetTrafficBytesHandler = () => pollMode switch
            {
                0 => (4000UL, 1500UL),
                1 => (0UL, 0UL), // Regressed zero on failure
                2 => throw new IOException("pipe error"),
                3 => (3999UL, 2000UL), // Partial regression on down
                _ => (6000UL, 2500UL)
            },
            GetConnectionsJsonHandler = () => pollMode switch
            {
                0 => """
                    {
                      "active": [
                        { "id": 10, "protocol": "TCP", "state": "Active", "action": "PROXY", "pid": 4242, "processName": "game.exe", "remoteIp": "198.51.100.10", "remotePort": 443, "upBytes": 1500, "downBytes": 4000 }
                      ],
                      "closed": [
                        { "id": 9, "protocol": "UDP", "state": "Closed", "action": "PROXY", "pid": 4242, "processName": "game.exe", "remoteIp": "198.51.100.9", "remotePort": 7777, "upBytes": 100, "downBytes": 200 }
                      ]
                    }
                    """,
                1 => """{"error":"helper busy"}""",
                2 => """{}""",
                3 => throw new TimeoutException("ipc timeout"),
                _ => """
                    {
                      "active": [],
                      "closed": [
                        { "id": 10, "protocol": "TCP", "state": "Closed", "action": "PROXY", "pid": 4242, "processName": "game.exe", "remoteIp": "198.51.100.10", "remotePort": 443, "upBytes": 2500, "downBytes": 6000 }
                      ]
                    }
                    """
            },
            GetEventsJsonHandler = () => pollMode switch
            {
                0 => """{"nextSeq":1,"hasMore":false,"events":[{"seq":1,"timestampMs":1700000000000,"connectionId":10,"action":"PROXY","protocol":"TCP","pid":4242,"processName":"game.exe","remoteIp":"198.51.100.10","remotePort":443}]}""",
                1 => """{"error":"events unavailable"}""",
                2 => "not valid json",
                3 => throw new IOException("events pipe broken"),
                _ => """{"nextSeq":2,"hasMore":false,"events":[{"seq":2,"timestampMs":1700000002000,"connectionId":10,"action":"CLOSE","protocol":"TCP","pid":4242,"processName":"game.exe","remoteIp":"198.51.100.10","remotePort":443}]}"""
            }
        };

        var tracker = new ConnectionTrackerService();
        try
        {
            tracker.OnWinDivertStarted(session, mode);
            await tracker.PausePollingAsync();

            // Initial healthy poll
            tracker.RefreshConnectionsNow();
            Assert.AreEqual(4000UL, tracker.TotalDownBytes);
            Assert.AreEqual(1500UL, tracker.TotalUpBytes);
            Assert.HasCount(1, tracker.ActiveConnections);
            Assert.AreEqual(10UL, tracker.ActiveConnections[0].Id);
            Assert.HasCount(1, tracker.ClosedConnections);
            Assert.AreEqual(9UL, tracker.ClosedConnections[0].Id);
            Assert.AreEqual(1, tracker.EventCount);
            var prevConnUpSpeed = tracker.ActiveConnections[0].UpSpeedBps;
            var prevConnDownSpeed = tracker.ActiveConnections[0].DownSpeedBps;

            // Failure polls 1, 2, 3 must NOT overwrite totals, speeds, connections, or events
            foreach (var step in new[] { 1, 2, 3 })
            {
                pollMode = step;
                tracker.RefreshConnectionsNow();
                Assert.AreEqual(4000UL, tracker.TotalDownBytes, $"step {step}");
                Assert.AreEqual(1500UL, tracker.TotalUpBytes, $"step {step}");
                Assert.HasCount(1, tracker.ActiveConnections, $"step {step}");
                Assert.AreEqual(10UL, tracker.ActiveConnections[0].Id, $"step {step}");
                Assert.AreEqual(prevConnUpSpeed, tracker.ActiveConnections[0].UpSpeedBps, $"step {step}");
                Assert.AreEqual(prevConnDownSpeed, tracker.ActiveConnections[0].DownSpeedBps, $"step {step}");
                Assert.HasCount(1, tracker.ClosedConnections, $"step {step}");
                Assert.AreEqual(9UL, tracker.ClosedConnections[0].Id, $"step {step}");
                Assert.AreEqual(1, tracker.EventCount, $"step {step}");
            }

            // Recovery poll updates cleanly
            pollMode = 4;
            tracker.RefreshConnectionsNow();
            Assert.AreEqual(6000UL, tracker.TotalDownBytes);
            Assert.AreEqual(2500UL, tracker.TotalUpBytes);
            Assert.IsEmpty(tracker.ActiveConnections);
            Assert.HasCount(1, tracker.ClosedConnections);
            Assert.AreEqual(10UL, tracker.ClosedConnections[0].Id);
            Assert.AreEqual(2, tracker.EventCount);
        }
        finally
        {
            await tracker.OnSessionStoppedAsync();
            tracker.Shutdown();
        }
    }

    [TestMethod]
    public void InterruptedBypassRulesCannotFollowAnUnrelatedSceneOrEditedModeList()
    {
        var tracker = new ConnectionTrackerService();
        var original = new Scene { Id = "game", ModeIds = ["game.json", "chat.json"] };
        tracker.PendingHotRules.Add(HotRuleKind.BypassProcess, @"\\game\.exe$");
        tracker.RememberInterruptedRules(original);

        Assert.IsTrue(tracker.CanResumeRules(original));
        Assert.IsFalse(tracker.CanResumeRules(new Scene { Id = "another", ModeIds = [.. original.ModeIds] }));
        original.ModeIds.Reverse();
        Assert.IsFalse(tracker.CanResumeRules(original));
        Assert.HasCount(1, tracker.PendingHotRules.Entries);
        original.ModeIds.Reverse();
        tracker.DiscardHotRules();
        Assert.IsFalse(tracker.CanResumeRules(original));
        tracker.Shutdown();
    }

    [TestMethod]
    public void QuickProcessRuleMatchesTheChosenExecutableOnly()
    {
        var rule = ConnectionTrackerService.BuildProcessRegexFromName(@"C:\Games\game [1].exe");
        var match = new System.Text.RegularExpressions.Regex(rule, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        Assert.IsTrue(match.IsMatch(@"D:\tools\GAME [1].EXE"));
        Assert.IsFalse(match.IsMatch(@"D:\tools\othergame [1].exe"));
        Assert.IsFalse(match.IsMatch(@"D:\game [1].exe\tool.exe"));
        Assert.IsFalse(match.IsMatch(@"D:\tools\game 1.exe"));
        Assert.AreEqual(ProcessRuleSafety.Blocked, ConnectionTrackerService.ClassifyProcessRuleSafety(
            ConnectionTrackerService.BuildProcessRegexFromName("lsass.exe")));
    }

    [TestMethod]
    public async Task ReusedConnectionNumberDoesNotLetAnOldLogCloseANewSession()
    {
        var tracker = new ConnectionTrackerService();
        var first = new FakeProcessSession();
        var next = new FakeProcessSession();
        var mode = new Redirector();
        const string snapshot = """{"active":[{"id":1,"action":"PROXY","state":"Active","protocol":"TCP"}],"closed":[]}""";
        first.GetConnectionsJsonHandler = next.GetConnectionsJsonHandler = () => snapshot;
        try
        {
            tracker.OnWinDivertStarted(first, mode);
            await tracker.PausePollingAsync();
            tracker.RefreshConnectionsNow();
            var old = tracker.ActiveConnections.Single();
            var log = new ProcessConnectionEvent { ConnectionId = old.Id };
            tracker.IngestEvents(new() { Events = [log] }, false);
            Assert.AreEqual(old.SessionId, log.SessionId);
            await tracker.OnSessionStoppedAsync();

            tracker.OnWinDivertStarted(next, mode);
            await tracker.PausePollingAsync();
            tracker.RefreshConnectionsNow();
            var current = tracker.ActiveConnections.Single();
            Assert.AreNotEqual(log.SessionId, current.SessionId);
            Assert.IsFalse(tracker.CloseConnection(log.ConnectionId, log.SessionId));
            Assert.IsEmpty(next.ClosedIds);
            Assert.IsTrue(tracker.CloseConnection(current.Id, current.SessionId));
            CollectionAssert.AreEqual(new[] { 1UL }, next.ClosedIds);
        }
        finally
        {
            await tracker.OnSessionStoppedAsync();
            tracker.Shutdown();
        }
    }

    [TestMethod]
    public async Task UnknownConnectionCannotBeClosedBeforeTheFirstSnapshot()
    {
        var tracker = new ConnectionTrackerService();
        var session = new FakeProcessSession();
        try
        {
            tracker.OnWinDivertStarted(session, new Redirector());
            await tracker.PausePollingAsync();
            Assert.IsFalse(tracker.CloseConnection(1));
            Assert.IsEmpty(session.ClosedIds);
        }
        finally
        {
            await tracker.OnSessionStoppedAsync();
            tracker.Shutdown();
        }
    }

    [TestMethod]
    public async Task WinDivertCloseOnlyAllowsForwardedConnectionsAndClearPreservesOnFailure()
    {
        var mode = new Redirector { FullName = "game.json", Handle = ["game\\.exe$"] };
        var failClear = true;
        var session = new FakeProcessSession
        {
            CurrentMode = mode,
            GetConnectionsJsonHandler = () => """
                {
                  "active": [
                    { "id": 10, "protocol": "TCP", "state": "Active", "action": "PROXY", "pid": 100, "processName": "game.exe", "remoteIp": "198.51.100.1", "remotePort": 443 },
                    { "id": 11, "protocol": "UDP", "state": "Active", "action": "DNS_PROXY", "pid": 100, "processName": "game.exe", "remoteIp": "1.1.1.1", "remotePort": 53 },
                    { "id": 12, "protocol": "TCP", "state": "Active", "action": "DIRECT", "pid": 200, "processName": "other.exe", "remoteIp": "203.0.113.1", "remotePort": 443, "upBytes": 512, "downBytes": 1024 },
                    { "id": 13, "protocol": "UDP", "state": "Active", "action": "BYPASS_PROC", "pid": 201, "processName": "other.exe", "remoteIp": "203.0.113.2", "remotePort": 443 },
                    { "id": 14, "protocol": "TCP", "state": "Active", "action": "PROXY", "modeId": 1, "routePort": 0, "pid": 202, "processName": "direct.exe", "remoteIp": "203.0.113.3", "remotePort": 443 }
                  ],
                  "closed": [
                    { "id": 20, "protocol": "TCP", "state": "Closed", "action": "PROXY", "pid": 100, "processName": "game.exe", "remoteIp": "198.51.100.2", "remotePort": 443 }
                  ]
                }
                """,
            ClearClosedConnectionsHandler = () =>
            {
                if (failClear)
                    throw new MessageException("clear failed");
            }
        };

        var tracker = new ConnectionTrackerService();
        try
        {
            tracker.OnWinDivertStarted(session, mode);
            await tracker.PausePollingAsync();
            tracker.RefreshConnectionsNow();

            var activeById = tracker.ActiveConnections.ToDictionary(c => c.Id);
            Assert.IsTrue(ConnectionTrackerService.IsClosableConnection(activeById[10]));
            Assert.IsTrue(ConnectionTrackerService.IsClosableConnection(activeById[11]));
            Assert.IsFalse(ConnectionTrackerService.IsClosableConnection(activeById[12]));
            Assert.IsFalse(ConnectionTrackerService.IsClosableConnection(activeById[13]));
            Assert.IsFalse(ConnectionTrackerService.IsClosableConnection(activeById[14]));
            Assert.IsFalse(ConnectionTrackerService.IsClosableConnection(tracker.ClosedConnections[0]));
            Assert.AreEqual(0UL, activeById[12].UpSpeedBps);
            Assert.AreEqual(0UL, activeById[12].DownSpeedBps);
            Assert.AreEqual(0UL, tracker.DirectUpSpeedBps);
            Assert.AreEqual(0UL, tracker.DirectDownSpeedBps);

            // Non-forwarded, closed, zero, and ETW IDs must never reach the backend
            foreach (var blockedId in new[] { 0UL, 12UL, 13UL, 14UL, 20UL, EtwNetworkMonitor.EtwIdBase + 1 })
                Assert.IsFalse(tracker.CloseConnection(blockedId), $"id {blockedId}");
            Assert.IsEmpty(session.ClosedIds);

            Assert.IsTrue(tracker.CloseConnection(10));
            Assert.IsTrue(tracker.CloseConnection(11));
            CollectionAssert.AreEqual(new[] { 10UL, 11UL }, session.ClosedIds);

            tracker.CloseAllConnections();
            Assert.AreEqual(1, session.CloseAllCalls);

            // Failed ClearClosedConnections must preserve existing closed list
            Assert.ThrowsExactly<MessageException>(tracker.ClearClosedConnections);
            Assert.HasCount(1, tracker.ClosedConnections);

            // Succeeding ClearClosedConnections empties closed list
            failClear = false;
            tracker.ClearClosedConnections();
            Assert.AreEqual(2, session.ClearClosedCalls);
            Assert.IsEmpty(tracker.ClosedConnections);
        }
        finally
        {
            await tracker.OnSessionStoppedAsync();
            tracker.Shutdown();
        }
    }

    [TestMethod]
    public async Task WinDivertTrackUnmatchedUsesBackendAndPreservesStateOnFailure()
    {
        var mode = new Redirector { FullName = "game.json", Handle = ["game\\.exe$"] };
        var rejectTracking = false;
        var session = new FakeProcessSession
        {
            CurrentMode = mode,
            ApplyTrackingOptionsHandler = (_, _) =>
            {
                if (rejectTracking)
                    throw new MessageException("ipc rejected");
            }
        };

        var tracker = new ConnectionTrackerService();
        try
        {
            // Seed a pre-existing ETW direct snapshot before WinDivert starts; starting WD must clear it.
            tracker.ApplyEtwSnapshot(
                [new ProcessConnectionSnapshot { Id = EtwNetworkMonitor.EtwIdBase + 5, Protocol = "TCP", State = "Active", Action = "DIRECT", Pid = 900, ProcessName = "curl.exe", RemoteIp = "8.8.8.8", RemotePort = 443, UpBytes = 1000, DownBytes = 2000, RuleSource = "ETW.Direct" }],
                [],
                1.0,
                DateTimeOffset.UtcNow);
            Assert.IsTrue(tracker.DirectUpSpeedBps > 0);

            tracker.OnWinDivertStarted(session, mode);
            await tracker.PausePollingAsync();
            Assert.IsEmpty(tracker.ActiveConnections);
            Assert.AreEqual(0UL, tracker.DirectUpSpeedBps);
            Assert.AreEqual(0UL, tracker.DirectDownSpeedBps);

            tracker.SetTrackUnmatched(true);
            Assert.IsTrue(tracker.TrackUnmatched);
            CollectionAssert.AreEqual(new[] { (true, true) }, session.TrackingOptionsCalls);
            Assert.AreEqual(0UL, tracker.DirectUpSpeedBps);
            Assert.AreEqual(0UL, tracker.DirectDownSpeedBps);

            // Failed backend call must leave TrackUnmatched unchanged
            rejectTracking = true;
            Assert.ThrowsExactly<MessageException>(() => tracker.SetTrackUnmatched(false));
            Assert.IsTrue(tracker.TrackUnmatched);

            // Succeeding disable commits
            rejectTracking = false;
            tracker.SetTrackUnmatched(false);
            Assert.IsFalse(tracker.TrackUnmatched);
            CollectionAssert.AreEqual(new[] { (true, true), (true, false), (true, false) }, session.TrackingOptionsCalls);
        }
        finally
        {
            await tracker.OnSessionStoppedAsync();
            tracker.Shutdown();
        }
    }

    [TestMethod]
    public async Task WinDivertHotRulesSupportAddRemoveDiscardSaveAndRollbackOnFailure()
    {
        var baseMode = new Redirector { FullName = "game.json", Handle = ["game\\.exe$"] };
        var canHandle = true;
        var invalidRule = false;
        var rejectReload = false;
        var rejectCommit = false;
        var session = new FakeProcessSession
        {
            CurrentMode = baseMode,
            CanHandleNewProcessHandler = _ => canHandle,
            ValidateProcessRulesHandler = _ =>
            {
                if (invalidRule)
                    throw new InvalidDataException("bad regex");
            },
            HotReloadRulesHandler = _ =>
            {
                if (rejectReload)
                    throw new MessageException("reload rejected");
            },
            CommitBaseModeUpdateHandler = (_, _) =>
            {
                if (rejectCommit)
                    throw new MessageException("commit rejected");
            }
        };

        var tracker = new ConnectionTrackerService();
        var overlayChanges = 0;
        tracker.PendingHotRules.Changed += () => overlayChanges++;

        try
        {
            // Idle cannot apply live rules
            Assert.IsFalse(tracker.TryApplyHotRule(HotRuleKind.BypassIp, "198.51.100.5", "198.51.100.5", out var idleError));
            Assert.IsFalse(string.IsNullOrWhiteSpace(idleError));

            tracker.OnWinDivertStarted(session, baseMode);
            await tracker.PausePollingAsync();

            // Route cannot handle new process
            canHandle = false;
            Assert.IsFalse(tracker.TryApplyHotRule(HotRuleKind.HandleProcess, @"extra\.exe$", "extra.exe", out var routeErr));
            Assert.IsFalse(string.IsNullOrWhiteSpace(routeErr));
            Assert.IsFalse(tracker.HasUnsavedHotRules);
            Assert.AreEqual(0, overlayChanges);
            canHandle = true;

            // Invalid process regex
            invalidRule = true;
            Assert.IsFalse(tracker.TryApplyHotRule(HotRuleKind.BypassProcess, "[invalid", "[invalid", out var regexErr));
            Assert.AreEqual("bad regex", regexErr);
            Assert.IsFalse(tracker.HasUnsavedHotRules);
            invalidRule = false;

            // Backend rejects HotReloadRules -> PendingHotRules & UI unchanged
            rejectReload = true;
            Assert.IsFalse(tracker.TryApplyHotRule(HotRuleKind.BypassIp, "198.51.100.5", "198.51.100.5", out var reloadErr));
            Assert.AreEqual("reload rejected", reloadErr);
            Assert.IsFalse(tracker.HasUnsavedHotRules);
            Assert.AreEqual(0, overlayChanges);

            // Succeed on add IP & add Process
            rejectReload = false;
            Assert.IsTrue(tracker.TryApplyHotRule(HotRuleKind.BypassIp, "198.51.100.5", "198.51.100.5", out var err1));
            Assert.IsNull(err1);
            Assert.IsTrue(tracker.TryApplyHotRule(HotRuleKind.HandleProcess, @"extra\.exe$", "extra.exe", out var err2));
            Assert.IsNull(err2);
            Assert.AreEqual(2, tracker.PendingHotRules.Count);
            Assert.AreEqual(2, overlayChanges);
            Assert.HasCount(2, session.ReloadedSnapshots);

            // Failed RemoveHotRule preserves overlay
            var ipEntry = tracker.PendingHotRules.Entries.Single(e => e.Kind == HotRuleKind.BypassIp);
            rejectReload = true;
            Assert.ThrowsExactly<MessageException>(() => tracker.RemoveHotRule(ipEntry));
            Assert.AreEqual(2, tracker.PendingHotRules.Count);
            Assert.AreEqual(2, overlayChanges);

            // Succeeding RemoveHotRule updates overlay
            rejectReload = false;
            Assert.IsTrue(tracker.RemoveHotRule(ipEntry));
            Assert.AreEqual(1, tracker.PendingHotRules.Count);
            Assert.AreEqual(3, overlayChanges);

            // Failed DiscardHotRules preserves overlay
            rejectReload = true;
            Assert.ThrowsExactly<MessageException>(tracker.DiscardHotRules);
            Assert.AreEqual(1, tracker.PendingHotRules.Count);

            // SaveHotRulesAsync blocks concurrent edits and preserves pending rules if commit fails
            rejectReload = false;
            rejectCommit = true;
            var updatedBase = new Redirector { FullName = "game.json", Handle = ["game\\.exe$", @"extra\.exe$"] };
            await Assert.ThrowsExactlyAsync<MessageException>(() => tracker.SaveHotRulesAsync(() =>
            {
                Assert.IsFalse(tracker.CanEditHotRules);
                Assert.IsFalse(tracker.TryApplyHotRule(HotRuleKind.BypassIp, "203.0.113.9", "203.0.113.9", out _));
                Assert.ThrowsExactly<MessageException>(tracker.DiscardHotRules);
                tracker.CommitSavedBaseMode(updatedBase);
                return Task.CompletedTask;
            }));
            Assert.IsTrue(tracker.CanEditHotRules);
            Assert.AreEqual(1, tracker.PendingHotRules.Count);
            Assert.AreSame(baseMode, tracker.ActiveMode);

            // Succeeding save commits base mode and clears pending overlay
            rejectCommit = false;
            await tracker.SaveHotRulesAsync(() =>
            {
                tracker.CommitSavedBaseMode(updatedBase);
                return Task.CompletedTask;
            });
            Assert.IsFalse(tracker.HasUnsavedHotRules);
            Assert.AreSame(updatedBase, tracker.ActiveMode);
            Assert.IsNotNull(session.CommittedSavedEntries);
            Assert.HasCount(1, session.CommittedSavedEntries);
            Assert.AreEqual(@"extra\.exe$", session.CommittedSavedEntries[0].Pattern);

            // Add another rule and discard cleanly
            Assert.IsTrue(tracker.TryApplyHotRule(HotRuleKind.BypassIp, "203.0.113.10", "203.0.113.10", out _));
            Assert.AreEqual(1, tracker.PendingHotRules.Count);
            tracker.DiscardHotRules();
            Assert.IsFalse(tracker.HasUnsavedHotRules);
            Assert.IsEmpty(session.ReloadedSnapshots[^1]);
        }
        finally
        {
            await tracker.OnSessionStoppedAsync();
            tracker.Shutdown();
        }
    }

    [TestMethod]
    public void DirectBytesNeedAnUnambiguousForwarderDecisionAndAMatchingEtwSample()
    {
        ProcessConnectionSnapshot Row(ulong start, string action, uint pid = 100) =>
            new() { Protocol = "UDP", Pid = pid, LocalPort = 45501, RemoteIp = "192.0.2.42",
                RemotePort = 1234, Action = action, StartUnixMs = start, UpBytes = 65, DownBytes = 94 };
        var direct = Row(10000, "DIRECT");
        var observed = Row(10001, "DIRECT");
        observed.UpBytes = 254;
        ConnectionTrackerService.MatchDirectTraffic([direct], [], [observed], []);
        Assert.IsTrue(direct.TrafficAvailable);
        Assert.AreEqual(254UL, direct.UpBytes);
        ConnectionTrackerService.MatchDirectTraffic([direct, Row(10000, "PROXY")], [], [observed], []);
        Assert.IsFalse(direct.TrafficAvailable);
        ConnectionTrackerService.MatchDirectTraffic([direct], [], [Row(10000, "DIRECT", 200)], []);
        Assert.IsFalse(direct.TrafficAvailable);
        ConnectionTrackerService.MatchDirectTraffic([direct], [], [Row(500, "DIRECT")], []);
        Assert.IsFalse(direct.TrafficAvailable);
    }
}
