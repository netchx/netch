package main

import (
	"encoding/json"
	"math"
	"net/netip"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

func mustTuple(src, dst string, proto byte) tuple {
	return tuple{
		src:   netip.MustParseAddrPort(src),
		dst:   netip.MustParseAddrPort(dst),
		proto: proto,
	}
}

func marshalDump(t *testing.T, tr *flowTracker) (trackedConnectionsDump, []byte) {
	t.Helper()
	raw, err := json.Marshal(tr.connections())
	if err != nil {
		t.Fatalf("marshal connections: %v", err)
	}
	var dump trackedConnectionsDump
	if err := json.Unmarshal(raw, &dump); err != nil {
		t.Fatalf("unmarshal connections: %v", err)
	}
	return dump, raw
}

func marshalEvents(t *testing.T, tr *flowTracker, after uint64) (trackedEventBatch, []byte) {
	t.Helper()
	raw, err := json.Marshal(tr.events(after))
	if err != nil {
		t.Fatalf("marshal events: %v", err)
	}
	var batch trackedEventBatch
	if err := json.Unmarshal(raw, &batch); err != nil {
		t.Fatalf("unmarshal events: %v", err)
	}
	return batch, raw
}

func TestFlowTrackerZeroValueAndNilSafety(t *testing.T) {
	var zero flowTracker
	dump, dumpRaw := marshalDump(t, &zero)
	if string(dumpRaw) != `{"active":[],"closed":[]}` {
		t.Fatalf("unexpected zero dump json: %s", dumpRaw)
	}
	if len(dump.Active) != 0 || len(dump.Closed) != 0 {
		t.Fatalf("expected empty dump: %+v", dump)
	}

	batch, batchRaw := marshalEvents(t, &zero, 0)
	if string(batchRaw) != `{"nextSeq":0,"hasMore":false,"events":[]}` {
		t.Fatalf("unexpected zero events json: %s", batchRaw)
	}
	if batch.NextSeq != 0 || batch.HasMore || len(batch.Events) != 0 {
		t.Fatalf("expected empty batch: %+v", batch)
	}

	if zero.closeOne(0) || zero.closeOne(1) {
		t.Fatal("closeOne on zero tracker must return false")
	}
	zero.closeAll()
	zero.clearClosed()
	zero.setUnmatched(true)
	zero.setUnmatched(false)

	var nilFlow *trackedFlow
	nilFlow.addUp(100)
	nilFlow.addDown(200)
	nilFlow.finish("EOF")

	var nilTracker *flowTracker
	if f := nilTracker.open(tuple{}, flowInfo{}, nil); f != nil {
		t.Fatalf("nil tracker open returned %v", f)
	}
	nilTracker.observe(tuple{}, flowInfo{}, "DIRECT", 10)
	if nilTracker.closeOne(1) {
		t.Fatal("nil tracker closeOne must return false")
	}
	nilTracker.closeAll()
	nilTracker.clearClosed()
	nilTracker.setUnmatched(true)
	if _, raw := marshalDump(t, nilTracker); string(raw) != `{"active":[],"closed":[]}` {
		t.Fatalf("nil tracker dump json: %s", raw)
	}
	if _, raw := marshalEvents(t, nilTracker, 9); string(raw) != `{"nextSeq":9,"hasMore":false,"events":[]}` {
		t.Fatalf("nil tracker events json: %s", raw)
	}
}

func TestFlowTrackerJSONContractAndLifecycle(t *testing.T) {
	base := time.UnixMilli(1700000000000).UTC()
	cur := base
	tr := flowTracker{now: func() time.Time { return cur }}

	k := mustTuple("192.0.2.10:51234", "[::ffff:1.1.1.1]:443", tcp)
	info := flowInfo{
		PID:     4242,
		Path:    `C:\Games\启动器\game.exe`,
		Parent:  `C:\Program Files\Steam\steam.exe`,
		Pattern: `game\.exe$`,
		Source:  "Process.Handle",
		ModeID:  2,
		Port:    41001,
	}
	f := tr.open(k, info, func() {})
	if f == nil {
		t.Fatal("open returned nil")
	}
	f.addUp(1200)
	f.addUp(-50)
	f.addUp(0)
	f.addDown(3400)
	f.addDown(-1)

	dump, rawDump := marshalDump(t, &tr)
	if len(dump.Active) != 1 || len(dump.Closed) != 0 {
		t.Fatalf("unexpected counts: %+v", dump)
	}

	// Verify exact JSON keys match Netch.Core/Models/ProcessConnection.cs.
	var rawMap map[string]any
	if err := json.Unmarshal(rawDump, &rawMap); err != nil {
		t.Fatal(err)
	}
	activeRow := rawMap["active"].([]any)[0].(map[string]any)
	wantConnKeys := []string{
		"id", "protocol", "state", "action", "pid",
		"processName", "processPath", "parentName",
		"remoteIp", "remotePort", "localPort",
		"upBytes", "downBytes", "startUnixMs", "endUnixMs",
		"matchedRule", "ruleSource", "modeId", "routePort", "closeReason",
	}
	if len(activeRow) != len(wantConnKeys) {
		t.Fatalf("snapshot key count mismatch: got %d (%v), want %d", len(activeRow), activeRow, len(wantConnKeys))
	}
	for _, key := range wantConnKeys {
		if _, ok := activeRow[key]; !ok {
			t.Fatalf("missing snapshot json key %q", key)
		}
	}

	a := dump.Active[0]
	if a.ID != 1 || a.Protocol != "TCP" || a.State != "Active" || a.Action != "PROXY" ||
		a.PID != 4242 || a.ProcessName != "game.exe" || a.ProcessPath != info.Path || a.ParentName != "steam.exe" ||
		a.RemoteIP != "1.1.1.1" || a.RemotePort != 443 || a.LocalPort != 51234 ||
		a.UpBytes != 1200 || a.DownBytes != 3400 ||
		a.StartUnixMs != uint64(base.UnixMilli()) || a.EndUnixMs != 0 ||
		a.MatchedRule != `game\.exe$` || a.RuleSource != "Process.Handle" ||
		a.ModeID != 2 || a.RoutePort != 41001 || a.CloseReason != "" {
		t.Fatalf("unexpected active snapshot: %+v", a)
	}

	// Finish after 1250ms, then call finish again and late addUp/addDown.
	cur = base.Add(1250 * time.Millisecond)
	f.finish("EOF")
	f.finish("error: duplicate finish must be ignored")
	f.addUp(9999)
	f.addDown(9999)

	dump, _ = marshalDump(t, &tr)
	if len(dump.Active) != 0 || len(dump.Closed) != 1 {
		t.Fatalf("unexpected post-finish dump: %+v", dump)
	}
	c := dump.Closed[0]
	if c.State != "Closed" || c.EndUnixMs != uint64(cur.UnixMilli()) || c.CloseReason != "EOF" ||
		c.UpBytes != 1200 || c.DownBytes != 3400 {
		t.Fatalf("unexpected closed snapshot: %+v", c)
	}

	batch, rawBatch := marshalEvents(t, &tr, 0)
	if batch.NextSeq != 2 || batch.HasMore || len(batch.Events) != 2 {
		t.Fatalf("unexpected events batch: %+v", batch)
	}
	var batchMap map[string]any
	if err := json.Unmarshal(rawBatch, &batchMap); err != nil {
		t.Fatal(err)
	}
	evRow := batchMap["events"].([]any)[1].(map[string]any)
	wantEventKeys := []string{
		"seq", "timestampMs", "connectionId", "action", "protocol",
		"pid", "processName", "processPath", "parentName",
		"remoteIp", "remotePort", "localPort",
		"matchedRule", "ruleSource", "modeId", "routePort",
		"upBytes", "downBytes", "durationMs", "detail",
	}
	if len(evRow) != len(wantEventKeys) {
		t.Fatalf("event key count mismatch: got %d, want %d", len(evRow), len(wantEventKeys))
	}
	for _, key := range wantEventKeys {
		if _, ok := evRow[key]; !ok {
			t.Fatalf("missing event json key %q", key)
		}
	}
	openEv, closeEv := batch.Events[0], batch.Events[1]
	if openEv.Seq != 1 || openEv.Action != "PROXY" || openEv.ConnectionID != 1 || openEv.DurationMs != 0 {
		t.Fatalf("unexpected open event: %+v", openEv)
	}
	if closeEv.Seq != 2 || closeEv.Action != "CLOSE" || closeEv.ConnectionID != 1 ||
		closeEv.DurationMs != 1250 || closeEv.UpBytes != 1200 || closeEv.DownBytes != 3400 || closeEv.Detail != "EOF" {
		t.Fatalf("unexpected close event: %+v", closeEv)
	}
}

func TestFlowTrackerDNSProxyAndErrorFinishRedactsCredentials(t *testing.T) {
	base := time.UnixMilli(1700000010000).UTC()
	cur := base
	tr := flowTracker{now: func() time.Time { return cur }}

	dnsFlow := tr.open(
		mustTuple("192.0.2.5:55000", "[fe80::1%12]:53", udp),
		flowInfo{PID: 500, Path: "C:/Apps/app.exe", Source: "DNS.Proxy", ModeID: 1, Port: 11003},
		func() {},
	)
	cur = base.Add(300 * time.Millisecond)
	dnsFlow.finish("dial socks5://alice:s3cr3t@127.0.0.1:1080 failed: connection refused")

	dump, _ := marshalDump(t, &tr)
	if len(dump.Closed) != 1 {
		t.Fatalf("expected 1 closed row, got %d", len(dump.Closed))
	}
	got := dump.Closed[0]
	if got.State != "Error" || got.RemoteIP != "fe80::1" || got.Protocol != "UDP" {
		t.Fatalf("unexpected error snapshot: %+v", got)
	}
	if strings.Contains(got.CloseReason, "alice") || strings.Contains(got.CloseReason, "s3cr3t") {
		t.Fatalf("credentials leaked in closeReason: %q", got.CloseReason)
	}
	if !strings.Contains(got.CloseReason, "socks5://***@127.0.0.1:1080") {
		t.Fatalf("expected redacted url in closeReason: %q", got.CloseReason)
	}

	batch, _ := marshalEvents(t, &tr, 0)
	if len(batch.Events) != 2 || batch.Events[0].Action != "DNS_PROXY" || batch.Events[1].Action != "ERROR" {
		t.Fatalf("unexpected DNS/error events: %+v", batch.Events)
	}
	if strings.Contains(batch.Events[1].Detail, "s3cr3t") {
		t.Fatalf("credentials leaked in event detail: %q", batch.Events[1].Detail)
	}
}

func TestFlowTrackerCloseCallbacksRunUnlockedAndDirectNotClosable(t *testing.T) {
	tr := flowTracker{}
	tr.setUnmatched(true)

	// Unmatched direct flow: must appear in active with Action=DIRECT, RoutePort=0, non-closable.
	tr.observe(
		mustTuple("192.0.2.5:60000", "8.8.8.8:443", tcp),
		flowInfo{PID: 777, Path: `C:\Apps\curl.exe`, Source: "Process.Unmatched"},
		"DIRECT",
		512,
	)

	// Proxied flow with no closeFn: non-closable.
	noCloseFlow := tr.open(
		mustTuple("192.0.2.5:60001", "1.1.1.1:443", tcp),
		flowInfo{PID: 888, Path: `C:\Apps\game.exe`, Source: "Process.Handle", ModeID: 1, Port: 11001},
		nil,
	)

	// Routed-direct opened flow (ModeID != 0, Port == 0): non-closable even if closeFn supplied.
	var routedDirectClosed atomic.Int32
	routedDirectFlow := tr.open(
		mustTuple("192.0.2.5:60002", "1.1.1.2:443", tcp),
		flowInfo{PID: 888, Path: `C:\Apps\game.exe`, Source: "Process.Handle", ModeID: 1, Port: 0},
		func() { routedDirectClosed.Add(1) },
	)

	// Normal closable proxied flows: callbacks re-enter tracker synchronously to prove lock is NOT held.
	var closeCalls1, closeCalls2 atomic.Int32
	var f1, f2 *trackedFlow
	f1 = tr.open(
		mustTuple("192.0.2.5:60003", "9.9.9.9:443", tcp),
		flowInfo{PID: 900, Path: `C:\Apps\game.exe`, Source: "Process.Handle", ModeID: 1, Port: 11001},
		func() {
			closeCalls1.Add(1)
			_ = tr.connections()
			_ = tr.events(0)
			if tr.closeOne(f1.id) {
				t.Error("re-entrant closeOne must return false")
			}
			f1.finish("error: closed socket error must be ignored after closeOne")
		},
	)
	f2 = tr.open(
		mustTuple("192.0.2.5:60004", "9.9.9.10:443", udp),
		flowInfo{PID: 901, Path: `C:\Apps\game.exe`, Source: "Process.Handle", ModeID: 1, Port: 11002},
		func() {
			closeCalls2.Add(1)
			_ = tr.connections()
			f2.finish("error: closed socket error must be ignored after closeAll")
		},
	)

	dump, _ := marshalDump(t, &tr)
	var directID uint64
	for _, a := range dump.Active {
		if a.Action == "DIRECT" {
			directID = a.ID
		}
	}
	if directID == 0 {
		t.Fatal("missing unmatched direct snapshot")
	}

	if tr.closeOne(directID) {
		t.Fatal("direct unmatched snapshot must not be closable")
	}
	if tr.closeOne(noCloseFlow.id) {
		t.Fatal("flow without closeFn must not be closable")
	}
	if tr.closeOne(routedDirectFlow.id) || routedDirectClosed.Load() != 0 {
		t.Fatal("routed-direct flow must not be closable")
	}

	if !tr.closeOne(f1.id) {
		t.Fatal("closeOne on closable proxied flow failed")
	}
	if tr.closeOne(f1.id) {
		t.Fatal("second closeOne on same flow must return false")
	}
	if closeCalls1.Load() != 1 {
		t.Fatalf("expected 1 close callback for f1, got %d", closeCalls1.Load())
	}

	tr.closeAll()
	if closeCalls2.Load() != 1 || routedDirectClosed.Load() != 0 {
		t.Fatalf("unexpected closeAll callback counts: f2=%d routedDirect=%d", closeCalls2.Load(), routedDirectClosed.Load())
	}

	dump, _ = marshalDump(t, &tr)
	// Direct, noCloseFlow, and routedDirectFlow stay active; f1 and f2 are closed.
	if len(dump.Active) != 3 || len(dump.Closed) != 2 {
		t.Fatalf("unexpected active/closed after closeAll: active=%d closed=%d", len(dump.Active), len(dump.Closed))
	}
	for _, c := range dump.Closed {
		if c.State != "Closed" {
			t.Fatalf("user-closed flow should have State=Closed, got %+v", c)
		}
	}

	tr.clearClosed()
	dump, _ = marshalDump(t, &tr)
	if len(dump.Closed) != 0 || len(dump.Active) != 3 {
		t.Fatalf("clearClosed failed: active=%d closed=%d", len(dump.Active), len(dump.Closed))
	}
}

func TestFlowTrackerObserveUnmatchedDedupBytesAndExpiry(t *testing.T) {
	base := time.UnixMilli(1700000020000).UTC()
	cur := base
	tr := flowTracker{
		now:                 func() time.Time { return cur },
		dedupWindow:         10 * time.Second,
		unmatchedTCPTimeout: 90 * time.Second,
		unmatchedUDPTimeout: 45 * time.Second,
	}

	kDirectTCP := mustTuple("192.0.2.10:50001", "93.184.216.34:443", tcp)
	kDirectUDP1 := mustTuple("192.0.2.10:50101", "8.8.4.4:443", udp)
	kDirectUDP2 := mustTuple("192.0.2.10:50102", "8.8.4.4:443", udp)

	// Default unmatched=false: unmatched DIRECT / Process.Unmatched suppressed; BYPASS_IP & ERROR still recorded.
	tr.observe(kDirectTCP, flowInfo{PID: 100, Path: `C:\Apps\curl.exe`, Source: "Process.Unmatched"}, "DIRECT", 300)
	tr.observe(kDirectTCP, flowInfo{PID: 100, Path: `C:\Apps\curl.exe`, Source: "Process.Unmatched"}, "BYPASS_PROC", 300)
	tr.observe(kDirectTCP, flowInfo{PID: 101, Path: `C:\Apps\game.exe`, Pattern: "192.168.0.0/16", Source: "IP.Bypass", ModeID: 2, Port: 11001}, "BYPASS_IP", 200)
	tr.observe(kDirectTCP, flowInfo{PID: 101, Path: `C:\Apps\game.exe`, Pattern: "192.168.0.0/16", Source: "IP.Bypass", ModeID: 2, Port: 11001}, "BYPASS_IP", 200) // deduped
	tr.observe(kDirectUDP1, flowInfo{PID: 0, Source: "Process.Unknown", ModeID: 1, Port: 11002}, "ERROR", -10)

	dump, _ := marshalDump(t, &tr)
	if len(dump.Active) != 0 {
		t.Fatalf("expected 0 active snapshots when unmatched=false, got %+v", dump.Active)
	}
	batch, _ := marshalEvents(t, &tr, 0)
	if len(batch.Events) != 2 {
		t.Fatalf("expected 2 events (BYPASS_IP + ERROR), got %+v", batch.Events)
	}
	if batch.Events[0].Action != "BYPASS_IP" || batch.Events[0].RoutePort != 0 || batch.Events[0].ModeID != 2 || batch.Events[0].UpBytes != 200 {
		t.Fatalf("unexpected BYPASS_IP event: %+v", batch.Events[0])
	}
	if batch.Events[1].Action != "ERROR" || batch.Events[1].RoutePort != 11002 || batch.Events[1].UpBytes != 0 {
		t.Fatalf("unexpected ERROR event: %+v", batch.Events[1])
	}

	// Enable unmatched tracking: bytes accumulate on snapshot even when event is deduped.
	tr.setUnmatched(true)
	tr.observe(kDirectTCP, flowInfo{PID: 100, Path: `C:\Apps\curl.exe`}, "DIRECT", 500)
	cur = base.Add(2 * time.Second)
	tr.observe(kDirectTCP, flowInfo{PID: 100, Path: `C:\Apps\curl.exe`}, "DIRECT", 700)
	// Same TCP peer from another local port merges into the same TCP unmatched snapshot.
	tr.observe(mustTuple("192.0.2.10:50002", "93.184.216.34:443", tcp), flowInfo{PID: 100, Path: `C:\Apps\curl.exe`}, "DIRECT", 300)
	// Separate UDP local ports stay distinct snapshots.
	tr.observe(kDirectUDP1, flowInfo{PID: 100, Path: `C:\Apps\curl.exe`, Source: "Process.Unmatched"}, "DIRECT", 100)
	tr.observe(kDirectUDP2, flowInfo{PID: 100, Path: `C:\Apps\curl.exe`, Source: "Process.Unmatched"}, "DIRECT", 250)

	dump, _ = marshalDump(t, &tr)
	if len(dump.Active) != 3 {
		t.Fatalf("expected 3 unmatched active snapshots (1 TCP + 2 UDP), got %d: %+v", len(dump.Active), dump.Active)
	}
	for _, s := range dump.Active {
		if s.Action != "DIRECT" || s.RoutePort != 0 || s.DownBytes != 0 {
			t.Fatalf("direct snapshot must be DIRECT with RoutePort=0 and DownBytes=0: %+v", s)
		}
		if s.Protocol == "TCP" {
			if s.UpBytes != 1500 || s.MatchedRule != "DIRECT" || s.RuleSource != "WDSocks.Direct" {
				t.Fatalf("unexpected TCP unmatched snapshot: %+v", s)
			}
		}
	}

	// Dedup window check: after 10s, another event for the same tuple is emitted.
	prevEvents, _ := marshalEvents(t, &tr, 0)
	cur = base.Add(15 * time.Second)
	tr.observe(kDirectTCP, flowInfo{PID: 100, Path: `C:\Apps\curl.exe`}, "DIRECT", 100)
	afterEvents, _ := marshalEvents(t, &tr, prevEvents.NextSeq)
	if len(afterEvents.Events) != 1 || afterEvents.Events[0].Action != "DIRECT" || afterEvents.Events[0].ConnectionID == 0 {
		t.Fatalf("expected 1 new event after dedup window, got %+v", afterEvents.Events)
	}

	// Advance past UDP idle timeout (45s) but before TCP idle timeout (90s).
	cur = base.Add(50 * time.Second)
	dump, _ = marshalDump(t, &tr)
	if len(dump.Active) != 1 || dump.Active[0].Protocol != "TCP" || dump.Active[0].UpBytes != 1600 {
		t.Fatalf("expected only TCP unmatched active after 50s, got %+v", dump.Active)
	}
	if len(dump.Closed) != 2 {
		t.Fatalf("expected 2 expired UDP unmatched rows in closed, got %+v", dump.Closed)
	}
	for _, c := range dump.Closed {
		if c.CloseReason != "UDP idle timeout" || c.Action != "DIRECT" {
			t.Fatalf("unexpected expired UDP snapshot: %+v", c)
		}
	}

	// Disabling unmatched clears unmatched active and closed snapshots without affecting proxied flows.
	proxied := tr.open(mustTuple("192.0.2.10:52000", "1.1.1.1:443", tcp), flowInfo{PID: 200, Path: `C:\Apps\game.exe`}, func() {})
	proxied.finish("EOF")
	tr.setUnmatched(false)
	dump, _ = marshalDump(t, &tr)
	if len(dump.Active) != 0 || len(dump.Closed) != 1 || dump.Closed[0].ID != proxied.id {
		t.Fatalf("setUnmatched(false) should keep proxied closed and clear unmatched: %+v", dump)
	}
}

func TestFlowTrackerBoundsEvictionAndEventPagination(t *testing.T) {
	base := time.UnixMilli(1700000030000).UTC()
	cur := base
	tr := flowTracker{
		now:                func() time.Time { return cur },
		maxActive:          3,
		maxClosed:          2,
		maxClosedUnmatched: 2,
		maxEvents:          5,
		maxDrain:           2,
		maxUnmatched:       2,
		maxDedup:           2,
		dedupWindow:        10 * time.Second,
	}

	var evictedClosed atomic.Int32
	fTCP := tr.open(mustTuple("192.0.2.1:40001", "1.1.1.1:443", tcp), flowInfo{PID: 1, Path: "a.exe"}, func() { evictedClosed.Add(1) })
	cur = base.Add(time.Second)
	fUDP1 := tr.open(mustTuple("192.0.2.1:40002", "1.1.1.2:443", udp), flowInfo{PID: 1, Path: "a.exe"}, func() { evictedClosed.Add(1) })
	cur = base.Add(2 * time.Second)
	fUDP2 := tr.open(mustTuple("192.0.2.1:40003", "1.1.1.3:443", udp), flowInfo{PID: 1, Path: "a.exe"}, func() { evictedClosed.Add(1) })

	// Opening 4th active flow must evict oldest UDP (fUDP1) rather than TCP, without calling closeFn.
	cur = base.Add(3 * time.Second)
	fTCP2 := tr.open(mustTuple("192.0.2.1:40004", "1.1.1.4:443", tcp), flowInfo{PID: 1, Path: "a.exe"}, func() {})
	if evictedClosed.Load() != 0 {
		t.Fatal("eviction must not call closeFn")
	}
	dump, _ := marshalDump(t, &tr)
	if len(dump.Active) != 3 || len(dump.Closed) != 1 || dump.Closed[0].ID != fUDP1.id || dump.Closed[0].CloseReason != "Active tracker limit reached" {
		t.Fatalf("unexpected active eviction result: %+v", dump)
	}
	// Calling finish on already-evicted flow is a no-op.
	fUDP1.finish("late finish")

	// Close remaining flows to verify maxClosed=2 bound.
	cur = base.Add(4 * time.Second)
	fTCP.finish("EOF")
	cur = base.Add(5 * time.Second)
	fUDP2.finish("EOF")
	cur = base.Add(6 * time.Second)
	fTCP2.finish("EOF")

	dump, _ = marshalDump(t, &tr)
	if len(dump.Active) != 0 || len(dump.Closed) != 2 {
		t.Fatalf("expected maxClosed=2, got active=%d closed=%d", len(dump.Active), len(dump.Closed))
	}
	if dump.Closed[0].ID != fTCP2.id || dump.Closed[1].ID != fUDP2.id {
		t.Fatalf("closed ordering/retention mismatch: %+v", dump.Closed)
	}

	// Verify maxEvents=5 ring buffer and maxDrain=2 pagination.
	var drained []trackedConnectionEvent
	cursor := uint64(0)
	for pages := 0; pages < 10; pages++ {
		b, _ := marshalEvents(t, &tr, cursor)
		drained = append(drained, b.Events...)
		cursor = b.NextSeq
		if !b.HasMore {
			break
		}
		if len(b.Events) != 2 {
			t.Fatalf("expected full page size 2 when HasMore=true, got %d", len(b.Events))
		}
	}
	if len(drained) != 5 {
		t.Fatalf("expected 5 retained events, got %d", len(drained))
	}
	for i := 1; i < len(drained); i++ {
		if drained[i].Seq != drained[i-1].Seq+1 {
			t.Fatalf("non-monotonic seq: %+v", drained)
		}
	}
	// Boundary after values.
	endBatch, _ := marshalEvents(t, &tr, cursor)
	if endBatch.NextSeq != cursor || endBatch.HasMore || len(endBatch.Events) != 0 {
		t.Fatalf("unexpected end batch: %+v", endBatch)
	}
	maxBatch, _ := marshalEvents(t, &tr, math.MaxUint64)
	if maxBatch.NextSeq != math.MaxUint64 || maxBatch.HasMore || len(maxBatch.Events) != 0 {
		t.Fatalf("unexpected MaxUint64 batch: %+v", maxBatch)
	}

	// Verify maxUnmatched=2 and maxDedup=2 bounds.
	tr.setUnmatched(true)
	for i := range 4 {
		cur = cur.Add(time.Second)
		dst := netip.AddrPortFrom(netip.AddrFrom4([4]byte{198, 51, 100, byte(i + 1)}), 443)
		tr.observe(tuple{src: netip.MustParseAddrPort("192.0.2.1:50000"), dst: dst, proto: tcp}, flowInfo{PID: 50, Path: "u.exe"}, "DIRECT", 64)
	}
	dump, _ = marshalDump(t, &tr)
	if len(dump.Active) != 2 {
		t.Fatalf("expected maxUnmatched=2 active, got %d", len(dump.Active))
	}
	// Closed has 2 proxy + 2 unmatched evicted = 4.
	if len(dump.Closed) != 4 {
		t.Fatalf("expected 4 closed (2 proxy + 2 unmatched), got %d", len(dump.Closed))
	}
	if len(tr.dedup) > 2 {
		t.Fatalf("dedup map exceeded maxDedup=2: %d", len(tr.dedup))
	}
}

func TestFlowTrackerParameterBoundaries(t *testing.T) {
	tr := flowTracker{}

	// Negative ModeID, zero tuple, unknown protocol, trailing slashes, oversized detail.
	fNeg := tr.open(tuple{}, flowInfo{PID: 1, Path: `C:\Dir\`, Parent: `\\`, ModeID: -42, Port: 0}, nil)
	longReason := strings.Repeat("风", 300) // 900 UTF-8 bytes
	fNeg.finish(longReason)

	fHuge := tr.open(tuple{proto: 58}, flowInfo{PID: 2, Path: "plain.exe", ModeID: math.MaxInt}, nil)
	fHuge.finish("")

	// Observe with zero tuple and unknown action must not panic or create active snapshot.
	tr.setUnmatched(true)
	tr.observe(tuple{}, flowInfo{ModeID: -1}, "   ", -999)
	tr.observe(tuple{}, flowInfo{ModeID: 1}, "CUSTOM_ACTION", 0)

	dump, _ := marshalDump(t, &tr)
	if len(dump.Active) != 0 {
		t.Fatalf("expected 0 active, got %+v", dump.Active)
	}
	if len(dump.Closed) != 2 {
		t.Fatalf("expected 2 closed, got %+v", dump.Closed)
	}
	for _, c := range dump.Closed {
		switch c.ID {
		case fNeg.id:
			if c.ModeID != 0 || c.Protocol != "" || c.ProcessName != "Dir" || c.ParentName != "" {
				t.Fatalf("unexpected negative/zero boundary snapshot: %+v", c)
			}
			if len(c.CloseReason) > maxTrackerDetailLen {
				t.Fatalf("closeReason not bounded: len=%d", len(c.CloseReason))
			}
		case fHuge.id:
			if c.ModeID != math.MaxUint32 || c.Protocol != "58" || c.ProcessName != "plain.exe" {
				t.Fatalf("unexpected huge modeID snapshot: %+v", c)
			}
		}
	}

	// Ensure non-credential URLs with '@' in query are preserved intact.
	if got := redactURLCredentials("http://example.com/path?email=a@b.com"); got != "http://example.com/path?email=a@b.com" {
		t.Fatalf("false-positive redaction: %q", got)
	}
	if got := redactURLCredentials("socks5://u:p@ss@127.0.0.1:1080/x"); got != "socks5://***@127.0.0.1:1080/x" {
		t.Fatalf("failed password-with-@ redaction: %q", got)
	}
}

func TestFlowTrackerConcurrentRaceStress(t *testing.T) {
	tr := flowTracker{
		maxActive:    64,
		maxClosed:    64,
		maxEvents:    256,
		maxDrain:     32,
		maxUnmatched: 64,
		maxDedup:     128,
		dedupWindow:  time.Millisecond,
	}

	var wg sync.WaitGroup
	// Flow writers: open, addUp/addDown, duplicate finish.
	for g := range 6 {
		wg.Add(1)
		go func(worker int) {
			defer wg.Done()
			for i := range 80 {
				var closed atomic.Int32
				k := tuple{
					src:   netip.AddrPortFrom(netip.AddrFrom4([4]byte{192, 0, 2, byte(worker + 1)}), uint16(30000+i)),
					dst:   netip.AddrPortFrom(netip.AddrFrom4([4]byte{198, 51, 100, byte(i%16 + 1)}), 443),
					proto: byte(tcp),
				}
				if i%2 == 1 {
					k.proto = udp
				}
				var fp atomic.Pointer[trackedFlow]
				f := tr.open(k, flowInfo{
					PID:     uint32(1000 + worker),
					Path:    `C:\Games\game.exe`,
					Pattern: `game\.exe$`,
					Source:  "Process.Handle",
					ModeID:  1,
					Port:    11001,
				}, func() {
					closed.Add(1)
					fp.Load().finish("callback finish")
				})
				fp.Store(f)
				var ioWG sync.WaitGroup
				ioWG.Add(2)
				go func() {
					defer ioWG.Done()
					for range 10 {
						f.addUp(64)
					}
					f.finish("EOF")
				}()
				go func() {
					defer ioWG.Done()
					for range 10 {
						f.addDown(128)
					}
					f.finish("EOF")
				}()
				ioWG.Wait()
				if closed.Load() > 1 {
					t.Errorf("closeFn invoked more than once: %d", closed.Load())
				}
			}
		}(g)
	}

	// Observers.
	for g := range 3 {
		wg.Add(1)
		go func(worker int) {
			defer wg.Done()
			actions := []string{"DIRECT", "BYPASS_PROC", "BYPASS_IP", "DNS_DIRECT", "ERROR"}
			for i := range 120 {
				k := tuple{
					src:   netip.AddrPortFrom(netip.AddrFrom4([4]byte{192, 0, 2, 99}), uint16(40000+i%32)),
					dst:   netip.AddrPortFrom(netip.AddrFrom4([4]byte{203, 0, 113, byte(i%20 + 1)}), 443),
					proto: udp,
				}
				if i%3 == 0 {
					k.proto = tcp
				}
				tr.observe(k, flowInfo{
					PID:    uint32(2000 + worker),
					Path:   `C:\Apps\other.exe`,
					Source: "Process.Unmatched",
				}, actions[i%len(actions)], i*17)
			}
		}(g)
	}

	// Readers & control plane: connections, events, closeOne, closeAll, clearClosed, setUnmatched.
	wg.Add(2)
	go func() {
		defer wg.Done()
		var seq uint64
		for i := range 120 {
			if _, err := json.Marshal(tr.connections()); err != nil {
				t.Errorf("marshal connections: %v", err)
			}
			b, ok := tr.events(seq).(trackedEventBatch)
			if !ok {
				t.Errorf("unexpected events return type")
				return
			}
			if _, err := json.Marshal(b); err != nil {
				t.Errorf("marshal events: %v", err)
			}
			seq = b.NextSeq
			tr.setUnmatched(i%2 == 0)
		}
	}()
	go func() {
		defer wg.Done()
		for i := range 80 {
			tr.closeOne(uint64(i + 1))
			if i%20 == 0 {
				tr.closeAll()
			}
			if i%25 == 0 {
				tr.clearClosed()
			}
		}
	}()

	wg.Wait()
}
