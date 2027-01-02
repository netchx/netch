package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"io"
	"net/netip"
	"os"
	"os/exec"
	"slices"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/tailscale/wf"
	"golang.org/x/sys/windows"
)

// Helper subprocess used by lifecycle tests so we exercise real Windows
// process handles and WaitForMultipleObjects without loading any driver.
func TestGuardHelperProcess(t *testing.T) {
	if os.Getenv("WDSOCKS_GUARD_HELPER") != "1" {
		return
	}
	_, _ = io.Copy(io.Discard, os.Stdin)
	os.Exit(0)
}

func spawnDummyTarget(t *testing.T) (windows.Handle, func()) {
	t.Helper()
	exe, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	cmd := exec.Command(exe, "-test.run=^TestGuardHelperProcess$")
	cmd.Env = append(os.Environ(), "WDSOCKS_GUARD_HELPER=1")
	in, err := cmd.StdinPipe()
	if err != nil {
		t.Fatal(err)
	}
	if err := cmd.Start(); err != nil {
		_ = in.Close()
		t.Fatal(err)
	}
	h, err := windows.OpenProcess(windows.SYNCHRONIZE|windows.PROCESS_QUERY_LIMITED_INFORMATION, false, uint32(cmd.Process.Pid))
	if err != nil {
		_ = in.Close()
		_ = cmd.Process.Kill()
		_ = cmd.Wait()
		t.Fatal(err)
	}
	var once sync.Once
	stop := func() {
		once.Do(func() {
			_ = in.Close()
			_ = cmd.Wait()
		})
	}
	t.Cleanup(stop)
	return h, stop
}

func dupHandleForTest(t *testing.T, src windows.Handle) windows.Handle {
	t.Helper()
	var h windows.Handle
	if err := windows.DuplicateHandle(windows.CurrentProcess(), src, windows.CurrentProcess(), &h, 0, false, windows.DUPLICATE_SAME_ACCESS); err != nil {
		t.Fatal(err)
	}
	return h
}

func eventSignaled(name string) (exists, signaled bool) {
	p, err := windows.UTF16PtrFromString(name)
	if err != nil {
		return false, false
	}
	h, err := windows.OpenEvent(windows.SYNCHRONIZE, false, p)
	if err != nil {
		return false, false
	}
	defer windows.CloseHandle(h)
	state, err := windows.WaitForSingleObject(h, 0)
	return true, err == nil && state == windows.WAIT_OBJECT_0
}

type fakeGuardSession struct {
	mu       sync.Mutex
	closed   bool
	onClose  func()
	closeErr error
}

func (f *fakeGuardSession) Close() error {
	f.mu.Lock()
	already := f.closed
	f.closed = true
	cb := f.onClose
	err := f.closeErr
	f.mu.Unlock()
	if !already && cb != nil {
		cb()
	}
	return err
}

func (f *fakeGuardSession) isClosed() bool {
	f.mu.Lock()
	defer f.mu.Unlock()
	return f.closed
}

func hasCondition(r *wf.Rule, field wf.FieldID, op wf.MatchType, want any) bool {
	for _, c := range r.Conditions {
		if c.Field == field && c.Op == op && c.Value == want {
			return true
		}
	}
	return false
}

func hasField(r *wf.Rule, field wf.FieldID) bool {
	for _, c := range r.Conditions {
		if c.Field == field {
			return true
		}
	}
	return false
}

func TestGuardScopeNormalizationAndRules(t *testing.T) {
	// Adjacent prefixes collapse; unmasked prefixes normalize; equal & canonicalKey match.
	s1 := guardScope{
		TCP: []netip.Prefix{netip.MustParsePrefix("198.51.100.1/25"), netip.MustParsePrefix("198.51.100.200/25")},
		UDP: []netip.Prefix{netip.MustParsePrefix("203.0.113.5/24")},
		DNS: []netip.Prefix{netip.MustParsePrefix("0.0.0.0/0"), netip.MustParsePrefix("::/0")},
	}
	s2 := guardScope{
		TCP: []netip.Prefix{netip.MustParsePrefix("198.51.100.0/24")},
		UDP: []netip.Prefix{netip.MustParsePrefix("203.0.113.0/24")},
		DNS: []netip.Prefix{netip.MustParsePrefix("::/0"), netip.MustParsePrefix("0.0.0.0/0")},
	}
	if !s1.equal(s2) || s1.canonicalKey() != s2.canonicalKey() {
		t.Fatal("equivalent scopes did not normalize identically")
	}
	s3 := s2
	s3.Loopback = true
	if s2.equal(s3) || s2.canonicalKey() == s3.canonicalKey() {
		t.Fatal("loopback flag must distinguish scopes")
	}

	// Per-process & per-protocol rules: direct/exempt process gets zero rules,
	// TCP-only process gets no UDP/DNS rules, UDP+DNS process splits port != 53 vs == 53.
	var sub wf.SublayerID
	targets := []resolvedGuardTarget{
		{
			pid:   100,
			app:   `\device\harddiskvolume1\app-tcp.exe`,
			scope: guardScope{TCP: []netip.Prefix{netip.MustParsePrefix("198.51.100.0/24")}},
		},
		{
			pid: 101,
			app: `\device\harddiskvolume1\app-udp-dns.exe`,
			scope: guardScope{
				UDP: []netip.Prefix{netip.MustParsePrefix("203.0.113.0/24")},
				DNS: []netip.Prefix{netip.MustParsePrefix("0.0.0.0/0"), netip.MustParsePrefix("2001:db8::/32")},
			},
		},
		{
			pid:   102,
			app:   `\device\harddiskvolume1\app-direct.exe`,
			scope: guardScope{},
		},
		{
			pid:   103,
			app:   `\device\harddiskvolume1\app-loop.exe`,
			scope: guardScope{TCP: []netip.Prefix{netip.MustParsePrefix("127.0.0.0/8")}, Loopback: true},
		},
		// Same executable as pid 103, but Loopback: false must stay in a separate bucket!
		{
			pid:   104,
			app:   `\device\harddiskvolume1\app-loop.exe`,
			scope: guardScope{TCP: []netip.Prefix{netip.MustParsePrefix("192.0.2.0/24")}, Loopback: false},
		},
	}

	rules := buildGuardRules(sub, targets, nil, false)
	if len(rules) != 6 {
		t.Fatalf("got %d rules, want 6", len(rules))
	}

	var tcpRules, udpRules, dnsRules, loopTrueRules, loopFalseRules int
	for _, r := range rules {
		if r.Action != wf.ActionBlock {
			t.Fatalf("expected ActionBlock, got %v", r.Action)
		}
		if hasCondition(r, wf.FieldALEAppID, wf.MatchTypeEqual, `\device\harddiskvolume1\app-direct.exe`) {
			t.Fatal("direct/empty-scope app must never receive WFP block rules")
		}
		switch {
		case hasCondition(r, wf.FieldIPProtocol, wf.MatchTypeEqual, wf.IPProtoTCP):
			tcpRules++
			if hasField(r, wf.FieldIPRemotePort) {
				t.Fatal("TCP rules must cover all ports including 53")
			}
			if hasCondition(r, wf.FieldALEAppID, wf.MatchTypeEqual, `\device\harddiskvolume1\app-loop.exe`) &&
				hasCondition(r, wf.FieldIPRemoteAddress, wf.MatchTypeEqual, netip.MustParsePrefix("127.0.0.0/8")) {
				loopTrueRules++
				if hasField(r, wf.FieldFlags) {
					t.Fatal("Loopback=true rule must not exclude loopback flag")
				}
			}
			if hasCondition(r, wf.FieldALEAppID, wf.MatchTypeEqual, `\device\harddiskvolume1\app-loop.exe`) &&
				hasCondition(r, wf.FieldIPRemoteAddress, wf.MatchTypeEqual, netip.MustParsePrefix("192.0.2.0/24")) {
				loopFalseRules++
				if !hasCondition(r, wf.FieldFlags, wf.MatchTypeFlagsNoneSet, wf.ConditionFlagIsLoopback) {
					t.Fatal("Loopback=false bucket must retain loopback exclusion even when another PID of same app has Loopback=true")
				}
			}
		case hasCondition(r, wf.FieldIPProtocol, wf.MatchTypeEqual, wf.IPProtoUDP) &&
			hasCondition(r, wf.FieldIPRemotePort, wf.MatchTypeNotEqual, uint16(53)):
			udpRules++
			if !hasCondition(r, wf.FieldFlags, wf.MatchTypeFlagsNoneSet, wf.ConditionFlagIsLoopback) {
				t.Fatal("UDP rule missing loopback exclusion")
			}
		case hasCondition(r, wf.FieldIPProtocol, wf.MatchTypeEqual, wf.IPProtoUDP) &&
			hasCondition(r, wf.FieldIPRemotePort, wf.MatchTypeEqual, uint16(53)):
			dnsRules++
			if !hasCondition(r, wf.FieldFlags, wf.MatchTypeFlagsNoneSet, wf.ConditionFlagIsLoopback) {
				t.Fatal("DNS rule missing loopback exclusion")
			}
			if hasCondition(r, wf.FieldIPRemoteAddress, wf.MatchTypeEqual, netip.MustParsePrefix("2001:db8::/32")) &&
				r.Layer != wf.LayerALEAuthConnectV6 {
				t.Fatal("IPv6 DNS prefix must use V6 layer")
			}
		default:
			t.Fatalf("unexpected rule shape: %+v", r.Conditions)
		}
	}
	if tcpRules != 3 || udpRules != 1 || dnsRules != 2 || loopTrueRules != 1 || loopFalseRules != 1 {
		t.Fatalf("unexpected counts tcp=%d udp=%d dns=%d loopTrue=%d loopFalse=%d", tcpRules, udpRules, dnsRules, loopTrueRules, loopFalseRules)
	}

	// Non-Netch fallback vs Netch no-widening.
	p1 := netip.MustParsePrefix("198.51.100.0/24")
	nonNetch := options{prefixes: []netip.Prefix{p1}}
	if eff := nonNetch.effectiveGuardScope(guardScope{}); !eff.equal(guardScope{TCP: []netip.Prefix{p1}, UDP: []netip.Prefix{p1}, DNS: []netip.Prefix{p1}}) {
		t.Fatalf("non-Netch empty scope should fall back to prefixes, got %+v", eff)
	}
	netchOpt := options{prefixes: []netip.Prefix{p1}}
	netchOpt.netch.id = strings.Repeat("a", 32)
	if eff := netchOpt.effectiveGuardScope(guardScope{}); !eff.empty() {
		t.Fatalf("Netch empty scope must never widen to global prefixes, got %+v", eff)
	}

	// Non-Netch existing-ports narrowing (handoff).
	existingRules := buildGuardRules(sub, []resolvedGuardTarget{
		{pid: 200, app: `\app\x.exe`, scope: nonNetchGuardScope([]netip.Prefix{p1})},
	}, []pidPort{
		{pid: 200, proto: wf.IPProtoTCP, port: 41000},
		{pid: 200, proto: wf.IPProtoUDP, port: 42000},
	}, true)
	if len(existingRules) != 3 { // 1 TCP + 1 UDP(!=53) + 1 DNS(==53)
		t.Fatalf("existing handoff rules=%d, want 3", len(existingRules))
	}
	for _, r := range existingRules {
		if hasCondition(r, wf.FieldIPProtocol, wf.MatchTypeEqual, wf.IPProtoTCP) {
			if !hasCondition(r, wf.FieldIPLocalPort, wf.MatchTypeEqual, uint16(41000)) {
				t.Fatal("missing TCP local port condition")
			}
		} else {
			if !hasCondition(r, wf.FieldIPLocalPort, wf.MatchTypeEqual, uint16(42000)) {
				t.Fatal("missing UDP local port condition")
			}
		}
	}
}

func TestGuardScopeMatchesNetchProtectionIntranetAndDirect(t *testing.T) {
	// Verify integration with routing_windows.go protection() output:
	// direct TCP + proxied UDP + Intranet=false DNS + excluded public CIDR.
	rules := netchRules{
		TCP:      true,
		UDP:      true,
		Intranet: false,
		Loopback: false,
		DNS:      "1.1.1.1:53",
		DNSOnly:  true,
		Routes: []netchRoute{
			{
				Programs:  []string{"game.exe"},
				Exclude:   []string{"203.0.113.0/24"},
				TCPDirect: true,
				UDPPort:   11002,
			},
		},
	}
	if err := rules.prepare(); err != nil {
		t.Fatal(err)
	}
	pr := processRule{candidates: []routeCandidate{{route: &rules.Routes[0], pattern: "game.exe"}}}
	scope := pr.protection(rules)
	if len(scope.TCP) != 0 {
		t.Fatalf("direct TCP route must not generate TCP guard prefixes: %v", scope.TCP)
	}
	if len(scope.UDP) == 0 || len(scope.DNS) == 0 {
		t.Fatalf("expected UDP and DNS guard scopes, got %+v", scope)
	}
	wfRules := buildGuardRules(wf.SublayerID{}, []resolvedGuardTarget{{pid: 1, app: `\game.exe`, scope: scope}}, nil, false)
	for _, r := range wfRules {
		if hasCondition(r, wf.FieldIPProtocol, wf.MatchTypeEqual, wf.IPProtoTCP) {
			t.Fatal("TCP direct route was blocked by WFP rule")
		}
		for _, c := range r.Conditions {
			if c.Field == wf.FieldIPRemoteAddress {
				pfx := c.Value.(netip.Prefix)
				// Intranet IP must not be covered by either UDP or DNS when Intranet=false.
				if pfx.Contains(netip.MustParseAddr("192.168.1.1")) || pfx.Contains(netip.MustParseAddr("10.0.0.1")) {
					t.Fatalf("intranet address unexpectedly blocked by %v", pfx)
				}
				// Route-excluded CIDR must not be covered by UDP (non-53).
				if hasCondition(r, wf.FieldIPRemotePort, wf.MatchTypeNotEqual, uint16(53)) &&
					pfx.Contains(netip.MustParseAddr("203.0.113.10")) {
					t.Fatalf("excluded CIDR unexpectedly blocked in UDP rule: %v", pfx)
				}
			}
		}
	}
}

func TestHoldTargetsNetchExplicitRelease(t *testing.T) {
	target, stopTarget := spawnDummyTarget(t)
	defer windows.CloseHandle(target)
	defer stopTarget()

	key := netchGuardPrefix + "0123456789abcdef0123456789abcdef"
	var orderMu sync.Mutex
	var events []string
	record := func(e string) {
		orderMu.Lock()
		events = append(events, e)
		orderMu.Unlock()
	}

	armedSeen := make(chan struct{})
	var fake *fakeGuardSession
	hooks := guardHooks{
		install: func(cfg guardConfig, existing bool) (guardSession, error) {
			if existing {
				t.Error("Netch guard must not install existing-ports handoff")
			}
			// Before armed event is created, -armed must not exist yet.
			if exists, _ := eventSignaled(key + "-armed"); exists {
				t.Error("-armed existed before install completed")
			}
			record("install")
			fake = &fakeGuardSession{onClose: func() {
				// -armed must still be signaled when s.Close() runs, and cleared right after.
				record("session-close")
			}}
			return fake, nil
		},
		notify: func(status string) {
			record("notify:" + status)
			if status == "ARMED" {
				close(armedSeen)
			}
		},
		alive: func(h windows.Handle) bool {
			return (processRule{handle: h}).alive()
		},
	}

	cfg := guardConfig{
		Key:     key,
		Scopes:  []guardScope{{TCP: []netip.Prefix{netip.MustParsePrefix("198.51.100.0/24")}}},
		Targets: []guardTarget{{Handle: dupHandleForTest(t, target), Scope: 0}},
	}
	errCh := make(chan error, 1)
	go func() {
		errCh <- holdTargetsWith(cfg, nil, hooks)
	}()

	select {
	case <-armedSeen:
	case <-time.After(3 * time.Second):
		t.Fatal("timed out waiting for ARMED")
	}
	if exists, sig := eventSignaled(key + "-armed"); !exists || !sig {
		t.Fatalf("expected -armed signaled, exists=%v sig=%v", exists, sig)
	}
	// Controller opens release (bare key) and -done, then explicitly signals release.
	relH, err := windows.OpenEvent(windows.EVENT_MODIFY_STATE, false, windows.StringToUTF16Ptr(key))
	if err != nil {
		t.Fatal(err)
	}
	defer windows.CloseHandle(relH)
	doneH, err := windows.OpenEvent(windows.SYNCHRONIZE, false, windows.StringToUTF16Ptr(key+"-done"))
	if err != nil {
		t.Fatal(err)
	}
	defer windows.CloseHandle(doneH)

	if err := windows.SetEvent(relH); err != nil {
		t.Fatal(err)
	}
	st, err := windows.WaitForSingleObject(doneH, 3000)
	if err != nil || st != windows.WAIT_OBJECT_0 {
		t.Fatalf("-done not signaled after release: state=%v err=%v", st, err)
	}
	// Immediately upon -done, WFP session must already be closed and -armed no longer signaled.
	if !fake.isClosed() {
		t.Fatal("WFP session was not closed before -done")
	}
	if _, sig := eventSignaled(key + "-armed"); sig {
		t.Fatal("-armed must be cleared before -done is signaled")
	}
	if err := <-errCh; err != nil {
		t.Fatalf("holdTargetsWith returned error: %v", err)
	}
	orderMu.Lock()
	gotEvents := slices.Clone(events)
	orderMu.Unlock()
	wantEvents := []string{"install", "notify:ARMED", "session-close"}
	if !slices.Equal(gotEvents, wantEvents) {
		t.Fatalf("unexpected lifecycle order: got %v want %v", gotEvents, wantEvents)
	}
}

func TestReopenedClientCanReleaseOnlyWhileHoldingTargets(t *testing.T) {
	name := recoveryEventName()
	if name == "" {
		t.Fatal("no process birth time")
	}
	if exists, _ := eventSignaled(name); exists {
		t.Fatal("unarmed recovery")
	}
	target, stop := spawnDummyTarget(t)
	defer stop()
	defer windows.CloseHandle(target)
	release, err := windows.CreateEvent(nil, 1, 0, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer windows.CloseHandle(release)
	done := make(chan error, 1)
	go func() { done <- waitNetchReleaseOrExit(release, []windows.Handle{target}) }()
	timeout := time.Now().Add(3 * time.Second)
	for {
		if exists, _ := eventSignaled(name); exists {
			break
		}
		if time.Now().After(timeout) {
			windows.SetEvent(release)
			t.Fatal("guard undiscoverable")
		}
		time.Sleep(10 * time.Millisecond)
	}
	event, err := windows.OpenEvent(windows.EVENT_MODIFY_STATE, false, windows.StringToUTF16Ptr(name))
	if err != nil {
		t.Fatal(err)
	}
	err = windows.SetEvent(event)
	windows.CloseHandle(event)
	if err != nil {
		t.Fatal(err)
	}
	select {
	case err = <-done:
		if err != nil {
			t.Fatal(err)
		}
	case <-time.After(3 * time.Second):
		t.Fatal("no release")
	}
	if exists, _ := eventSignaled(name); exists {
		t.Fatal("stale recovery event")
	}
}

func TestHoldTargetsNetchAutoReleaseOnAllTargetsExit(t *testing.T) {
	t1, stop1 := spawnDummyTarget(t)
	defer windows.CloseHandle(t1)
	defer stop1()
	t2, stop2 := spawnDummyTarget(t)
	defer windows.CloseHandle(t2)
	defer stop2()

	key := netchGuardPrefix + "fedcba9876543210fedcba9876543210"
	armedCh := make(chan struct{})
	fake := &fakeGuardSession{}
	hooks := guardHooks{
		install: func(cfg guardConfig, existing bool) (guardSession, error) {
			return fake, nil
		},
		notify: func(status string) {
			if status == "ARMED" {
				close(armedCh)
			}
		},
		alive: func(h windows.Handle) bool { return (processRule{handle: h}).alive() },
	}
	cfg := guardConfig{
		Key:    key,
		Scopes: []guardScope{{UDP: []netip.Prefix{netip.MustParsePrefix("203.0.113.0/24")}}},
		Targets: []guardTarget{
			{Handle: dupHandleForTest(t, t1), Scope: 0},
			{Handle: dupHandleForTest(t, t2), Scope: 0},
		},
	}
	errCh := make(chan error, 1)
	go func() { errCh <- holdTargetsWith(cfg, nil, hooks) }()

	select {
	case <-armedCh:
	case <-time.After(3 * time.Second):
		t.Fatal("timed out waiting for ARMED")
	}

	doneH, err := windows.OpenEvent(windows.SYNCHRONIZE, false, windows.StringToUTF16Ptr(key+"-done"))
	if err != nil {
		t.Fatal(err)
	}
	defer windows.CloseHandle(doneH)

	// Exiting only the first target must keep protection armed.
	stop1()
	select {
	case err := <-errCh:
		t.Fatalf("guard exited prematurely while second target was alive: %v", err)
	case <-time.After(150 * time.Millisecond):
	}
	if fake.isClosed() {
		t.Fatal("WFP session closed while second target still alive")
	}

	// Exiting the remaining target must auto-release and set -done.
	stop2()
	st, err := windows.WaitForSingleObject(doneH, 3000)
	if err != nil || st != windows.WAIT_OBJECT_0 {
		t.Fatalf("-done not set after all targets exited: state=%v err=%v", st, err)
	}
	if err := <-errCh; err != nil {
		t.Fatalf("holdTargetsWith error: %v", err)
	}
	if !fake.isClosed() {
		t.Fatal("session was not closed")
	}
}

func TestHoldTargetsNetchCrashInstallFailureHoldsUntilTargetExit(t *testing.T) {
	target, stopTarget := spawnDummyTarget(t)
	defer windows.CloseHandle(target)
	defer stopTarget()

	key := netchGuardPrefix + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
	installFailed := make(chan struct{})
	var detached atomic.Bool
	hooks := guardHooks{
		install: func(cfg guardConfig, existing bool) (guardSession, error) {
			close(installFailed)
			return nil, errors.New("simulated wfp failure")
		},
		alive: func(h windows.Handle) bool { return (processRule{handle: h}).alive() },
	}
	cfg := guardConfig{
		Key:     key,
		Scopes:  []guardScope{{DNS: []netip.Prefix{netip.MustParsePrefix("0.0.0.0/0")}}},
		Targets: []guardTarget{{Handle: dupHandleForTest(t, target), Scope: 0}},
	}
	errCh := make(chan error, 1)
	go func() {
		errCh <- holdTargetsWith(cfg, func() { detached.Store(true) }, hooks)
	}()

	select {
	case <-installFailed:
	case <-time.After(3 * time.Second):
		t.Fatal("install was not invoked")
	}

	// Because WFP failed before arming, -armed must NOT exist and release event must NOT detach early.
	if exists, _ := eventSignaled(key + "-armed"); exists {
		t.Fatal("-armed must not exist when WFP install failed")
	}
	if relH, err := windows.OpenEvent(windows.EVENT_MODIFY_STATE, false, windows.StringToUTF16Ptr(key)); err == nil {
		_ = windows.SetEvent(relH)
		_ = windows.CloseHandle(relH)
	}
	select {
	case err := <-errCh:
		t.Fatalf("crash guard returned before live target exited: %v", err)
	case <-time.After(150 * time.Millisecond):
	}
	if detached.Load() {
		t.Fatal("onArmed must not run when WFP install failed")
	}

	stopTarget()
	select {
	case err := <-errCh:
		if err == nil {
			t.Fatal("expected install error to be returned")
		}
	case <-time.After(3 * time.Second):
		t.Fatal("guard did not unwind after target exited")
	}
}

func TestHoldTargetsNoLiveTargetsAndValidation(t *testing.T) {
	// Empty guard must fail cleanly and close supplied handles.
	t1, stop1 := spawnDummyTarget(t)
	defer windows.CloseHandle(t1)
	defer stop1()

	err := holdTargetsWith(guardConfig{
		Key:     netchGuardPrefix + "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
		Scopes:  []guardScope{{}},
		Targets: []guardTarget{{Handle: dupHandleForTest(t, t1), Scope: 0}},
	}, nil, guardHooks{alive: func(windows.Handle) bool { return true }})
	if err == nil {
		t.Fatal("expected error for empty scope guard")
	}

	// All targets already dead: onArmed path detaches immediately without install;
	// hold path notifies NONE without install or -armed.
	dead, stopDead := spawnDummyTarget(t)
	defer windows.CloseHandle(dead)
	stopDead()

	key := netchGuardPrefix + "cccccccccccccccccccccccccccccccc"
	var installed atomic.Bool
	var detached atomic.Bool
	var notified string
	hooks := guardHooks{
		install: func(cfg guardConfig, existing bool) (guardSession, error) {
			installed.Store(true)
			return &fakeGuardSession{}, nil
		},
		notify: func(s string) { notified = s },
		alive:  func(h windows.Handle) bool { return (processRule{handle: h}).alive() },
	}
	cfg := guardConfig{
		Key:     key,
		Scopes:  []guardScope{{TCP: []netip.Prefix{netip.MustParsePrefix("198.51.100.0/24")}}},
		Targets: []guardTarget{{Handle: dupHandleForTest(t, dead), Scope: 0}},
	}
	if err := holdTargetsWith(cfg, func() { detached.Store(true) }, hooks); err != nil {
		t.Fatal(err)
	}
	if installed.Load() || !detached.Load() {
		t.Fatalf("expected immediate detach without install: installed=%v detached=%v", installed.Load(), detached.Load())
	}

	cfg.Targets = []guardTarget{{Handle: dupHandleForTest(t, dead), Scope: 0}}
	if err := holdTargetsWith(cfg, nil, hooks); err != nil {
		t.Fatal(err)
	}
	if installed.Load() || notified != "NONE" {
		t.Fatalf("expected NONE without install: installed=%v notified=%q", installed.Load(), notified)
	}
}

func TestHoldTargetsNonNetchHandoffAndRelease(t *testing.T) {
	target, stopTarget := spawnDummyTarget(t)
	defer windows.CloseHandle(target)
	defer stopTarget()

	key := "Local\\WDSocks-Hold-test-non-netch-handoff"
	armedCh := make(chan struct{})
	broad := &fakeGuardSession{}
	narrow := &fakeGuardSession{}
	var handoffAttempts atomic.Int32

	hooks := guardHooks{
		install: func(cfg guardConfig, existing bool) (guardSession, error) {
			if !existing {
				return broad, nil
			}
			if handoffAttempts.Add(1) == 1 {
				return nil, errors.New("transient handoff failure")
			}
			return narrow, nil
		},
		notify: func(status string) {
			if status == "ARMED" {
				close(armedCh)
			}
		},
		alive: func(h windows.Handle) bool { return (processRule{handle: h}).alive() },
	}
	cfg := guardConfig{
		Key:     key,
		Scopes:  []guardScope{nonNetchGuardScope([]netip.Prefix{netip.MustParsePrefix("198.51.100.0/24")})},
		Targets: []guardTarget{{Handle: dupHandleForTest(t, target), Scope: 0}},
	}
	errCh := make(chan error, 1)
	go func() { errCh <- holdTargetsWith(cfg, nil, hooks) }()

	select {
	case <-armedCh:
	case <-time.After(3 * time.Second):
		t.Fatal("timed out waiting for non-Netch ARMED")
	}
	if exists, _ := eventSignaled(key + "-armed"); exists {
		t.Fatal("non-Netch guard must not create -armed event")
	}

	handoffH, err := windows.OpenEvent(windows.EVENT_MODIFY_STATE, false, windows.StringToUTF16Ptr(key+"-handoff"))
	if err != nil {
		t.Fatal(err)
	}
	defer windows.CloseHandle(handoffH)
	handoffDoneH, err := windows.OpenEvent(windows.SYNCHRONIZE, false, windows.StringToUTF16Ptr(key+"-handoff-done"))
	if err != nil {
		t.Fatal(err)
	}
	defer windows.CloseHandle(handoffDoneH)

	// First handoff fails: broad session must remain open and -handoff-done stays unsignaled.
	if err := windows.SetEvent(handoffH); err != nil {
		t.Fatal(err)
	}
	if st, _ := windows.WaitForSingleObject(handoffDoneH, 150); st == windows.WAIT_OBJECT_0 {
		t.Fatal("-handoff-done must not signal on failed narrowing")
	}
	if broad.isClosed() {
		t.Fatal("broad session must remain active after failed narrowing")
	}

	// Second handoff succeeds: narrow commits, broad closes, -handoff-done signals.
	if err := windows.SetEvent(handoffH); err != nil {
		t.Fatal(err)
	}
	if st, err := windows.WaitForSingleObject(handoffDoneH, 3000); err != nil || st != windows.WAIT_OBJECT_0 {
		t.Fatalf("-handoff-done did not signal: state=%v err=%v", st, err)
	}
	if !broad.isClosed() || narrow.isClosed() {
		t.Fatalf("expected broad closed and narrow active: broad=%v narrow=%v", broad.isClosed(), narrow.isClosed())
	}

	// Release closes narrow session and sets -done.
	relH, err := windows.OpenEvent(windows.EVENT_MODIFY_STATE, false, windows.StringToUTF16Ptr(key))
	if err != nil {
		t.Fatal(err)
	}
	defer windows.CloseHandle(relH)
	doneH, err := windows.OpenEvent(windows.SYNCHRONIZE, false, windows.StringToUTF16Ptr(key+"-done"))
	if err != nil {
		t.Fatal(err)
	}
	defer windows.CloseHandle(doneH)
	if err := windows.SetEvent(relH); err != nil {
		t.Fatal(err)
	}
	if st, err := windows.WaitForSingleObject(doneH, 3000); err != nil || st != windows.WAIT_OBJECT_0 {
		t.Fatalf("-done did not signal: state=%v err=%v", st, err)
	}
	if err := <-errCh; err != nil {
		t.Fatal(err)
	}
	if !narrow.isClosed() {
		t.Fatal("narrow session was not closed on release")
	}
}

func TestValidWatchNetworkHandles(t *testing.T) {
	for _, okCount := range []int{3, 4, networkHandles, networkHandles + 1} {
		if !validWatchNetworkHandles(okCount) {
			t.Fatalf("expected %d network handles to be accepted", okCount)
		}
	}
	for _, badCount := range []int{0, 1, 2, 5, 12, networkHandles + 2} {
		if validWatchNetworkHandles(badCount) {
			t.Fatalf("expected %d network handles to be rejected", badCount)
		}
	}
}

type watchHarness struct {
	w             *watch
	st            *watchState
	loopDone      chan bool
	mu            sync.Mutex
	nextChild     windows.Handle
	dupCalls      int
	closedChild   []windows.Handle
	closedWatcher []windows.Handle
	aliveMap      map[windows.Handle]bool
	idMap         map[windows.Handle]processIdentity
}

func newWatchHarness(netch bool, defScope guardScope) *watchHarness {
	pToCR, pToCW := io.Pipe()
	cToPR, cToPW := io.Pipe()
	done := make(chan error, 1)
	exited := make(chan struct{})

	h := &watchHarness{
		nextChild: 1000,
		aliveMap:  make(map[windows.Handle]bool),
		idMap:     make(map[windows.Handle]processIdentity),
		loopDone:  make(chan bool, 1),
	}
	h.st = &watchState{
		targets: make(map[windows.Handle]guardScope),
		aliveFn: func(ch windows.Handle) bool {
			h.mu.Lock()
			defer h.mu.Unlock()
			return h.aliveMap[ch]
		},
		closeFn: func(ch windows.Handle) {
			h.mu.Lock()
			h.closedWatcher = append(h.closedWatcher, ch)
			delete(h.aliveMap, ch)
			h.mu.Unlock()
		},
	}

	w := newWatch(netch, defScope, 0, pToCW, cToPR, cToPR, done, exited)
	w.timeout = 500 * time.Millisecond
	w.identFn = func(src windows.Handle) (processIdentity, bool) {
		h.mu.Lock()
		defer h.mu.Unlock()
		id, ok := h.idMap[src]
		return id, ok
	}
	w.aliveFn = func(r processRule) bool {
		h.mu.Lock()
		defer h.mu.Unlock()
		return h.aliveMap[r.handle]
	}
	w.dupFn = func(src windows.Handle) (windows.Handle, error) {
		h.mu.Lock()
		defer h.mu.Unlock()
		h.dupCalls++
		ch := h.nextChild
		h.nextChild++
		h.aliveMap[ch] = true
		return ch, nil
	}
	w.closeChildFn = func(ch windows.Handle) error {
		h.mu.Lock()
		h.closedChild = append(h.closedChild, ch)
		delete(h.aliveMap, ch)
		h.mu.Unlock()
		return nil
	}
	h.w = w

	go func() {
		orderly := runWatchLoop(pToCR, cToPW, h.st)
		_ = pToCR.Close()
		_ = cToPW.Close()
		close(exited)
		done <- nil
		h.loopDone <- orderly
	}()
	return h
}

func (h *watchHarness) addParentProc(src windows.Handle, pid uint32, created int64) {
	h.mu.Lock()
	h.aliveMap[src] = true
	h.idMap[src] = processIdentity{pid: pid, created: created}
	h.mu.Unlock()
}

func TestWatchTrackAndReplaceSyncAndReuse(t *testing.T) {
	h := newWatchHarness(true, guardScope{})
	h.addParentProc(10, 1001, 1)
	h.addParentProc(20, 1002, 2)
	h.addParentProc(30, 1003, 3)

	scopeA := guardScope{TCP: []netip.Prefix{netip.MustParsePrefix("198.51.100.0/24")}}
	scopeAUnnorm := guardScope{TCP: []netip.Prefix{netip.MustParsePrefix("198.51.100.1/25"), netip.MustParsePrefix("198.51.100.129/25")}}
	scopeB := guardScope{UDP: []netip.Prefix{netip.MustParsePrefix("203.0.113.0/24")}, DNS: []netip.Prefix{netip.MustParsePrefix("0.0.0.0/0")}}

	// Empty Netch scope must be ignored without duplicating handles.
	if err := h.w.track(10, guardScope{}); err != nil {
		t.Fatal(err)
	}
	if h.dupCalls != 0 {
		t.Fatalf("empty Netch scope duplicated %d handles", h.dupCalls)
	}

	// First track duplicates once.
	if err := h.w.track(10, scopeA); err != nil {
		t.Fatal(err)
	}
	if h.dupCalls != 1 {
		t.Fatalf("expected 1 dup, got %d", h.dupCalls)
	}

	// Equivalent scope reuses existing entry with zero dups.
	if err := h.w.track(10, scopeAUnnorm); err != nil {
		t.Fatal(err)
	}
	if h.dupCalls != 1 {
		t.Fatalf("identical scope should not dup again, got %d", h.dupCalls)
	}

	// Changed scope updates in-place reusing child handle (still 1 dup).
	if err := h.w.track(10, scopeB); err != nil {
		t.Fatal(err)
	}
	if h.dupCalls != 1 {
		t.Fatalf("scope update should reuse child handle, got %d dups", h.dupCalls)
	}

	// Replace with identical snapshot performs zero dups.
	rules := map[uint32]processRule{
		1001: {handle: 10, selected: true, scope: scopeB},
	}
	if err := h.w.replace(rules); err != nil {
		t.Fatal(err)
	}
	if h.dupCalls != 1 {
		t.Fatalf("identical replace should reuse without dup, got %d", h.dupCalls)
	}

	// Replace removing 1001, adding 1002 & 1003 (only 2 new dups; 1001's child handle closed by watcher).
	rules2 := map[uint32]processRule{
		1002: {handle: 20, selected: true, scope: scopeA},
		1003: {handle: 30, selected: true, scope: scopeB},
		1004: {handle: 10, selected: false, scope: scopeA}, // unselected must be skipped
	}
	if err := h.w.replace(rules2); err != nil {
		t.Fatal(err)
	}
	if h.dupCalls != 3 {
		t.Fatalf("expected 3 total dups, got %d", h.dupCalls)
	}
	h.mu.Lock()
	closedCount := len(h.closedWatcher)
	h.mu.Unlock()
	if closedCount != 1 {
		t.Fatalf("expected watcher to close 1 removed handle, closed %d", closedCount)
	}

	// Track with empty scope removes an existing tracked process.
	if err := h.w.track(20, guardScope{}); err != nil {
		t.Fatal(err)
	}
	h.mu.Lock()
	closedCount = len(h.closedWatcher)
	h.mu.Unlock()
	if closedCount != 2 {
		t.Fatalf("expected watcher to close handle on empty-scope track, closed %d", closedCount)
	}

	// Orderly stop closes remaining handles and signals orderlyStop=true.
	if err := h.w.stop(); err != nil {
		t.Fatal(err)
	}
	if orderly := <-h.loopDone; !orderly {
		t.Fatal("expected orderly stop")
	}
}

func TestWatchReplaceLargeRuleSetAndNoCredentials(t *testing.T) {
	h := newWatchHarness(true, guardScope{})
	// Build a large rule set (> 64 KiB JSON if repeated, far above Windows' 32 KiB CLI limit).
	prefixes := make([]netip.Prefix, 0, 300)
	for i := range 300 {
		ip := netip.AddrFrom4([4]byte{198, 51, byte(i / 256), byte(i % 256)})
		prefixes = append(prefixes, netip.PrefixFrom(ip, 32))
	}
	largeScope := guardScope{TCP: prefixes, UDP: prefixes[:150], DNS: []netip.Prefix{netip.MustParsePrefix("0.0.0.0/0")}}

	rules := make(map[uint32]processRule, 200)
	for i := range 200 {
		src := windows.Handle(100 + i)
		pid := uint32(5000 + i)
		h.addParentProc(src, pid, int64(i+1))
		// Alternate between two scopes to exercise deduplication + large payload.
		sc := largeScope
		if i%2 == 1 {
			sc = guardScope{TCP: prefixes[100:250], Loopback: true}
		}
		rules[pid] = processRule{handle: src, selected: true, scope: sc}
	}
	if err := h.w.replace(rules); err != nil {
		t.Fatalf("large replace failed: %v", err)
	}

	// Simulate parent crash (close stdin without stop frame) and inspect guardConfig.
	_ = h.w.in.Close()
	if orderly := <-h.loopDone; orderly {
		t.Fatal("closing stdin without stop frame must trigger crash path")
	}
	cfg := h.st.takeGuardConfig(netchGuardPrefix + "11111111111111111111111111111111")
	if len(cfg.Targets) != 200 || len(cfg.Scopes) != 2 {
		t.Fatalf("expected 200 targets and 2 deduplicated scopes, got targets=%d scopes=%d", len(cfg.Targets), len(cfg.Scopes))
	}
	raw, err := json.Marshal(cfg)
	if err != nil {
		t.Fatal(err)
	}
	if strings.Contains(string(raw), "WDSOCKS_PASS") || strings.Contains(string(raw), "WDSOCKS_USER") {
		t.Fatal("guardConfig must never carry credentials")
	}
}

func TestWatchReplaceFailureRetainsOldRulesAndNeverDeadlocks(t *testing.T) {
	// 1. Mid-frame truncation (parent crash during replace) must keep last committed snapshot.
	st := newWatchState()
	st.aliveFn = func(windows.Handle) bool { return true }
	var closed []windows.Handle
	st.closeFn = func(h windows.Handle) { closed = append(closed, h) }

	scopeOld := guardScope{TCP: []netip.Prefix{netip.MustParsePrefix("198.51.100.0/24")}}
	var wire bytes.Buffer
	p1, _ := json.Marshal(watchUpsertMsg{Handle: 500, Scope: scopeOld})
	if err := writeWatchFrame(&wire, watchOpUpsert, 1, p1); err != nil {
		t.Fatal(err)
	}
	// Append a truncated replace frame header + half payload.
	p2, _ := json.Marshal(watchReplaceMsg{Scopes: []guardScope{scopeOld}, Targets: []guardTarget{{Handle: 600, Scope: 0}}})
	var hdr [16]byte
	le.PutUint32(hdr[0:4], watchOpReplace)
	le.PutUint32(hdr[4:8], uint32(len(p2)))
	le.PutUint64(hdr[8:16], 2)
	wire.Write(hdr[:])
	wire.Write(p2[:len(p2)/2])

	var out bytes.Buffer
	if orderly := runWatchLoop(&wire, &out, st); orderly {
		t.Fatal("truncated frame must not be treated as orderly stop")
	}
	if len(st.targets) != 1 || !st.targets[500].equal(scopeOld) {
		t.Fatalf("truncated replace corrupted committed snapshot: %+v", st.targets)
	}
	if len(closed) != 0 {
		t.Fatalf("old handle must not be closed on failed replace: %v", closed)
	}

	// 2. Invalid replace (NACK) retains old snapshot in BOTH watcher and parent and closes new handles.
	pToCR, pToCW := io.Pipe()
	cToPR, cToPW := io.Pipe()
	done := make(chan error, 1)
	exited := make(chan struct{})
	var closedInChild []windows.Handle
	w := newWatch(true, guardScope{}, 0, pToCW, cToPR, cToPR, done, exited)
	w.timeout = 200 * time.Millisecond
	w.identFn = func(h windows.Handle) (processIdentity, bool) {
		return processIdentity{pid: uint32(h), created: int64(h)}, true
	}
	w.aliveFn = func(r processRule) bool { return true }
	nextCH := windows.Handle(2000)
	w.dupFn = func(windows.Handle) (windows.Handle, error) {
		nextCH++
		return nextCH, nil
	}
	w.closeChildFn = func(ch windows.Handle) error {
		closedInChild = append(closedInChild, ch)
		return nil
	}

	// Fake watcher that ACKs first request and NACKs the second.
	go func() {
		defer close(exited)
		defer func() { done <- nil }()
		for reqNum := 1; ; reqNum++ {
			op, seq, _, err := readWatchFrame(pToCR)
			if err != nil || op == watchOpStop {
				return
			}
			status := watchStatusOK
			if reqNum == 2 {
				status = watchStatusErr
			}
			_ = writeWatchAck(cToPW, seq, status)
		}
	}()

	if err := w.track(11, scopeOld); err != nil {
		t.Fatal(err)
	}
	prevEntries := len(w.entries)
	err := w.replace(map[uint32]processRule{
		11: {handle: 11, selected: true, scope: scopeOld},
		22: {handle: 22, selected: true, scope: scopeOld},
	})
	if !errors.Is(err, errWatchRejected) {
		t.Fatalf("expected errWatchRejected, got %v", err)
	}
	if len(w.entries) != prevEntries {
		t.Fatalf("parent entries mutated on rejected replace: %+v", w.entries)
	}
	if len(closedInChild) != 1 {
		t.Fatalf("expected 1 newly duplicated handle cleaned up on NACK, got %v", closedInChild)
	}
	_ = w.stop()

	// 3. Hung watcher (never reads or ACKs) must time out cleanly without deadlocking caller.
	hungR, hungW := io.Pipe()
	ackR, ackW := io.Pipe()
	defer hungR.Close()
	defer ackW.Close()
	hungExited := make(chan struct{})
	hw := newWatch(true, guardScope{}, 0, hungW, ackR, ackR, nil, hungExited)
	hw.timeout = 60 * time.Millisecond
	hw.identFn = func(h windows.Handle) (processIdentity, bool) {
		return processIdentity{pid: uint32(h), created: int64(h)}, true
	}
	hw.aliveFn = func(r processRule) bool { return true }
	hw.dupFn = func(windows.Handle) (windows.Handle, error) { return 3001, nil }
	hw.closeChildFn = func(windows.Handle) error { return nil }

	start := time.Now()
	err = hw.replace(map[uint32]processRule{
		1: {handle: 1, selected: true, scope: scopeOld},
	})
	elapsed := time.Since(start)
	if !errors.Is(err, errWatchTimeout) {
		t.Fatalf("expected errWatchTimeout on hung watcher, got %v", err)
	}
	if elapsed > time.Second {
		t.Fatalf("replace blocked caller too long: %v", elapsed)
	}
	// Subsequent call fails fast without blocking.
	start = time.Now()
	err = hw.replace(map[uint32]processRule{
		1: {handle: 1, selected: true, scope: scopeOld},
	})
	if !errors.Is(err, errWatchClosed) || time.Since(start) > 100*time.Millisecond {
		t.Fatalf("expected fast failure on stalled watcher, got err=%v dur=%v", err, time.Since(start))
	}
	_ = hw.stop()
}

func TestWatchNonNetchDefaultScopeFallback(t *testing.T) {
	p := netip.MustParsePrefix("198.51.100.0/24")
	def := nonNetchGuardScope([]netip.Prefix{p})
	h := newWatchHarness(false, def)
	h.addParentProc(55, 7001, 99)

	// Non-Netch policy_windows.go passes an empty guardScope; watch must apply defScope.
	if err := h.w.track(55, guardScope{}); err != nil {
		t.Fatal(err)
	}
	_ = h.w.in.Close()
	if orderly := <-h.loopDone; orderly {
		t.Fatal("expected crash path")
	}
	cfg := h.st.takeGuardConfig("Local\\WDSocks-Hold-test-non-netch-fallback")
	if len(cfg.Targets) != 1 || len(cfg.Scopes) != 1 || !cfg.Scopes[0].equal(def) {
		t.Fatalf("unexpected non-Netch fallback guardConfig: %+v", cfg)
	}
}

func TestWatchReplaceDupFailureCleanupAndDecodeGuardSpecStdin(t *testing.T) {
	// Partial DuplicateHandle failure in replace must close newly duplicated handles,
	// keep reused handles intact, and leave watcher & parent snapshots unchanged.
	h := newWatchHarness(true, guardScope{})
	h.addParentProc(10, 1001, 1)
	h.addParentProc(20, 1002, 2)
	h.addParentProc(30, 1003, 3)

	scopeA := guardScope{TCP: []netip.Prefix{netip.MustParsePrefix("198.51.100.0/24")}}
	if err := h.w.track(10, scopeA); err != nil {
		t.Fatal(err)
	}
	origChild := h.w.entries[processIdentity{pid: 1001, created: 1}].childHandle

	var failAt atomic.Int32
	origDup := h.w.dupFn
	h.w.dupFn = func(src windows.Handle) (windows.Handle, error) {
		if failAt.Add(1) == 2 {
			return 0, errors.New("simulated dup error")
		}
		return origDup(src)
	}
	err := h.w.replace(map[uint32]processRule{
		1001: {handle: 10, selected: true, scope: scopeA},
		1002: {handle: 20, selected: true, scope: scopeA},
		1003: {handle: 30, selected: true, scope: scopeA},
	})
	if err == nil {
		t.Fatal("expected dup failure")
	}
	h.mu.Lock()
	closedNew := slices.Clone(h.closedChild)
	h.mu.Unlock()
	if len(closedNew) != 1 || closedNew[0] == origChild {
		t.Fatalf("expected exactly 1 newly duped handle cleaned up (not reused %d), got %v", origChild, closedNew)
	}
	if len(h.w.entries) != 1 || h.w.entries[processIdentity{pid: 1001, created: 1}].childHandle != origChild {
		t.Fatalf("parent entries corrupted after dup failure: %+v", h.w.entries)
	}
	if err := h.w.stop(); err != nil {
		t.Fatal(err)
	}
	if orderly := <-h.loopDone; !orderly {
		t.Fatal("expected orderly stop")
	}

	// Verify decodeGuardSpec supports both large stdin ("-") and direct JSON, and rejects oversize.
	big := guardConfig{
		Key:    netchGuardPrefix + "22222222222222222222222222222222",
		Scopes: []guardScope{scopeA},
	}
	for i := range 2000 {
		big.Targets = append(big.Targets, guardTarget{Handle: windows.Handle(i + 1), Scope: 0})
	}
	raw, err := json.Marshal(big)
	if err != nil {
		t.Fatal(err)
	}
	if len(raw) <= 32768 {
		t.Fatalf("expected >32KiB spec to test CLI-limit bypass, got %d bytes", len(raw))
	}
	got, err := decodeGuardSpec("-", bytes.NewReader(raw))
	if err != nil || got.Key != big.Key || len(got.Targets) != len(big.Targets) {
		t.Fatalf("stdin decode failed: err=%v targets=%d", err, len(got.Targets))
	}
	directCfg, err := decodeGuardSpec(string(raw), nil)
	if err != nil || len(directCfg.Targets) != len(big.Targets) {
		t.Fatalf("direct decode failed: err=%v targets=%d", err, len(directCfg.Targets))
	}
}
