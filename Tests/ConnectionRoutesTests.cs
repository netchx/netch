#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Controllers;
using Netch.Models;
using Netch.Services;
using Netch.Utils;

namespace Tests;

[TestClass]
[DoNotParallelize]
public sealed class ConnectionRoutesTests
{
    [TestMethod]
    public void NativeJsonRoundTripsRouteFieldsAndDefaults()
    {
        var dump = JsonSerializer.Deserialize<ProcessConnectionsDump>("""
            {
              "active": [
                { "id": 10, "protocol": "TCP", "state": "Active", "pid": 42, "remoteIp": "1.1.1.1", "remotePort": 443, "modeId": 2, "routePort": 41001 },
                { "id": 11, "protocol": "UDP", "state": "Active", "pid": 42, "remoteIp": "8.8.8.8", "remotePort": 53 }
              ],
              "closed": [
                { "id": 12, "protocol": "TCP", "state": "Closed", "pid": 42, "remoteIp": "1.1.1.1", "remotePort": 443, "modeId": 1, "routePort": 0 }
              ]
            }
            """)!;
        Assert.AreEqual(2u, dump.Active[0].ModeId);
        Assert.AreEqual((ushort)41001, dump.Active[0].RoutePort);
        Assert.AreEqual(0u, dump.Active[1].ModeId);
        Assert.AreEqual((ushort)0, dump.Active[1].RoutePort);
        Assert.IsFalse(dump.Active[1].IsDirect);
        Assert.IsTrue(dump.Closed[0].IsRoutedDirect);
        Assert.IsTrue(dump.Closed[0].IsDirect);
        Assert.IsFalse(dump.Closed[0].IsEtwDirect);

        var batch = JsonSerializer.Deserialize<ProcessConnectionEventBatch>("""
            {
              "nextSeq": 2,
              "events": [
                { "seq": 1, "action": "PROXY", "protocol": "TCP", "pid": 42, "remoteIp": "1.1.1.1", "remotePort": 443, "modeId": 2, "routePort": 41001 }
              ]
            }
            """)!;
        Assert.AreEqual(2u, batch.Events[0].ModeId);
        Assert.AreEqual((ushort)41001, batch.Events[0].RoutePort);
        Assert.IsFalse(batch.Events[0].IsDirect);
    }

    [TestMethod]
    public void TrackerCapturesRouteLabelsOnceAndKeepsOldSessionLabels()
    {
        const BindingFlags fieldFlags = BindingFlags.Static | BindingFlags.NonPublic;
        var routeField = typeof(MainController).GetField("_routeLabels", fieldFlags)!;
        var modeField = typeof(MainController).GetField("_modeLabels", fieldFlags)!;
        var previousRoutes = routeField.GetValue(null);
        var previousModes = modeField.GetValue(null);
        try
        {
            SetRouteLabels(modeField, routeField, "Mode A", "Node A");
            var tracker = new ConnectionTrackerService();
            tracker.ApplyConnectionSnapshot(new ProcessConnectionsDump
            {
                Active =
                [
                    new ProcessConnectionSnapshot
                    {
                        Id = 10, Protocol = "TCP", State = "Active", Action = "PROXY", Pid = 42,
                        RemoteIp = "1.1.1.1", RemotePort = 443, ModeId = 1, RoutePort = 41001
                    }
                ]
            }, 1.0);
            var oldRow = tracker.ActiveConnections.Single(c => c.Id == 10);
            Assert.AreEqual("Mode A", oldRow.ModeLabel);
            Assert.AreEqual("Node A", oldRow.RouteLabel);

            SetRouteLabels(modeField, routeField, "Mode B", "Node B");
            tracker.ApplyConnectionSnapshot(new ProcessConnectionsDump
            {
                Active =
                [
                    new ProcessConnectionSnapshot
                    {
                        Id = 11, Protocol = "TCP", State = "Active", Action = "PROXY", Pid = 42,
                        RemoteIp = "1.1.1.1", RemotePort = 443, ModeId = 1, RoutePort = 41001
                    },
                    new ProcessConnectionSnapshot
                    {
                        Id = 12, Protocol = "TCP", State = "Active", Action = "PROXY", Pid = 42,
                        RemoteIp = "1.1.1.1", RemotePort = 443, ModeId = 1, RoutePort = 0
                    }
                ],
                Closed =
                [
                    new ProcessConnectionSnapshot
                    {
                        Id = 10, Protocol = "TCP", State = "Closed", Action = "PROXY", Pid = 42,
                        RemoteIp = "1.1.1.1", RemotePort = 443, ModeId = 1, RoutePort = 41001
                    }
                ]
            }, 1.0);

            var retainedClosed = tracker.ClosedConnections.Single(c => c.Id == 10);
            Assert.AreEqual("Mode A", retainedClosed.ModeLabel);
            Assert.AreEqual("Node A", retainedClosed.RouteLabel);

            var currentActive = tracker.ActiveConnections.Single(c => c.Id == 11);
            Assert.AreEqual("Mode B", currentActive.ModeLabel);
            Assert.AreEqual("Node B", currentActive.RouteLabel);

            var direct = tracker.ActiveConnections.Single(c => c.Id == 12);
            Assert.AreEqual("Mode B", direct.ModeLabel);
            Assert.AreEqual(i18N.Translate("Direct"), direct.RouteLabel);
            Assert.IsTrue(direct.IsRoutedDirect);
            Assert.IsTrue(direct.IsDirect);
            Assert.IsFalse(direct.IsEtwDirect);
            Assert.IsFalse(direct.CanClose);

            var directOnly = ConnectionTrackerService.FilterConnections(tracker.ActiveConnections, null, "ALL", "DIRECT");
            Assert.IsTrue(directOnly.Any(c => c.Id == 12));
            var proxiedOnly = ConnectionTrackerService.FilterConnections(tracker.ActiveConnections, null, "ALL", "PROXY");
            Assert.IsTrue(proxiedOnly.Any(c => c.Id == 11));
            Assert.IsFalse(proxiedOnly.Any(c => c.Id == 12));
            Assert.HasCount(1, ConnectionTrackerService.FilterConnections(tracker.ActiveConnections, "Node B", "ALL", "ALL"));
            Assert.HasCount(1, ConnectionTrackerService.FilterConnections(tracker.ClosedConnections, "Node A", "ALL", "ALL"));

            var now = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
            tracker.ApplyEtwSnapshot(
            [
                new ProcessConnectionSnapshot
                {
                    Id = EtwNetworkMonitor.EtwIdBase + 1, Protocol = "TCP", State = "Active", Action = "DIRECT",
                    Pid = 99, RemoteIp = "8.8.8.8", RemotePort = 443, MatchedRule = "DIRECT", RuleSource = "ETW.Direct"
                }
            ], [], 1.0, now);
            var etwRow = tracker.ActiveConnections.Single(c => c.Id == EtwNetworkMonitor.EtwIdBase + 1);
            Assert.IsTrue(etwRow.IsEtwDirect);
            Assert.IsTrue(etwRow.IsDirect);
            Assert.AreEqual(string.Empty, etwRow.ModeLabel);
            Assert.AreEqual(string.Empty, etwRow.RouteLabel);
            Assert.IsFalse(etwRow.CanClose);

            var addedDirect = tracker.IngestDirectEvents(
            [
                new ProcessConnectionEvent
                {
                    TimestampMs = (ulong)now.ToUnixTimeMilliseconds(), Action = "DIRECT", Protocol = "UDP",
                    Pid = 100, ProcessName = "curl.exe", RemoteIp = "9.9.9.9", RemotePort = 443,
                    MatchedRule = "DIRECT", RuleSource = "ETW.Direct"
                }
            ], writeToFileLog: false, nowUtcOverride: now);
            Assert.HasCount(1, addedDirect);
            Assert.AreEqual(string.Empty, addedDirect[0].ModeLabel);
            Assert.AreEqual(string.Empty, addedDirect[0].RouteLabel);

            var addedNative = tracker.IngestEvents(new ProcessConnectionEventBatch
            {
                NextSeq = 1,
                Events =
                [
                    new ProcessConnectionEvent
                    {
                        Seq = 1, TimestampMs = (ulong)now.ToUnixTimeMilliseconds(), ConnectionId = 11,
                        Action = "PROXY", Protocol = "TCP", Pid = 42, RemoteIp = "1.1.1.1", RemotePort = 443,
                        ModeId = 1, RoutePort = 41001
                    }
                ]
            }, writeToFileLog: false);
            Assert.HasCount(1, addedNative);
            Assert.AreEqual("Node B", addedNative[0].RouteLabel);
        }
        finally
        {
            routeField.SetValue(null, previousRoutes);
            modeField.SetValue(null, previousModes);
        }
    }

    private static void SetRouteLabels(FieldInfo modeField, FieldInfo routeField, string mode, string route)
    {
        modeField.SetValue(null, new Dictionary<int, string> { [1] = mode });
        routeField.SetValue(null, new Dictionary<int, string> { [41001] = route });
    }
}
