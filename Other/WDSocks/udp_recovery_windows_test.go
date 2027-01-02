package main

import (
	"context"
	"errors"
	"net"
	"net/netip"
	"os"
	"strings"
	"sync"
	"syscall"
	"testing"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

type fakeRecoveryWorld struct {
	mu      sync.Mutex
	guard   bool
	ale     []aleEntry
	byID    map[uint64]aleEntry
	v4Rows  []udpBindingRow
	v6Rows  []udpBindingRow
	procs   map[uint32]fakeProc
	enumErr error
	getErr  error
	modErr  error
}

type fakeProc struct {
	image     string
	app       string
	createdAt int64
	alive     bool
	err       error
}

func newFakeWorld() *fakeRecoveryWorld {
	return &fakeRecoveryWorld{
		byID:  make(map[uint64]aleEntry),
		procs: make(map[uint32]fakeProc),
	}
}

func (w *fakeRecoveryWorld) env() recoveryEnv {
	return recoveryEnv{
		hasGuard: func(string) (bool, error) {
			w.mu.Lock()
			defer w.mu.Unlock()
			return w.guard, nil
		},
		enumALE: func() ([]aleEntry, error) {
			w.mu.Lock()
			defer w.mu.Unlock()
			if w.enumErr != nil {
				return nil, w.enumErr
			}
			out := make([]aleEntry, len(w.ale))
			copy(out, w.ale)
			return out, nil
		},
		getALE: func(id uint64) (aleEntry, bool, error) {
			w.mu.Lock()
			defer w.mu.Unlock()
			if w.getErr != nil {
				return aleEntry{}, false, w.getErr
			}
			ep, ok := w.byID[id]
			return ep, ok, nil
		},
		moduleTable: func(ipv6 bool) ([]udpBindingRow, error) {
			w.mu.Lock()
			defer w.mu.Unlock()
			if w.modErr != nil {
				return nil, w.modErr
			}
			src := w.v4Rows
			if ipv6 {
				src = w.v6Rows
			}
			out := make([]udpBindingRow, len(src))
			copy(out, src)
			return out, nil
		},
		pidTable: func(ipv6 bool) ([]byte, error) {
			w.mu.Lock()
			defer w.mu.Unlock()
			return w.encodePIDTableLocked(ipv6), nil
		},
		inspectProc: func(pid uint32) (procSnapshot, error) {
			w.mu.Lock()
			defer w.mu.Unlock()
			fp, ok := w.procs[pid]
			if !ok {
				return procSnapshot{}, windows.ERROR_INVALID_PARAMETER
			}
			if fp.err != nil {
				return procSnapshot{}, fp.err
			}
			return procSnapshot{
				pid:       pid,
				image:     fp.image,
				app:       fp.app,
				createdAt: fp.createdAt,
				aliveFn: func() bool {
					w.mu.Lock()
					defer w.mu.Unlock()
					cur, ok := w.procs[pid]
					return ok && cur.alive && cur.createdAt == fp.createdAt
				},
			}, nil
		},
	}
}

func (w *fakeRecoveryWorld) encodePIDTableLocked(ipv6 bool) []byte {
	src := w.v4Rows
	off := 4
	if ipv6 {
		src = w.v6Rows
		off = 20
	}
	buf := le.AppendUint32(nil, uint32(len(src)))
	for _, r := range src {
		row := make([]byte, off+8)
		copy(row, r.addr.AsSlice())
		be.PutUint16(row[off:], r.port)
		le.PutUint32(row[off+4:], r.pid)
		buf = append(buf, row...)
	}
	return buf
}

func (w *fakeRecoveryWorld) attachReceiverTables(p *proxy) {
	read := func(ipv6 bool, _ []byte) ([]byte, error) {
		w.mu.Lock()
		defer w.mu.Unlock()
		return w.encodePIDTableLocked(ipv6), nil
	}
	p.ownerReads[0].readTable = read
	p.ownerReads[1].readTable = read
}

func makeUDPEventAddr(kind byte, id owner, local netip.AddrPort, stamp int64, ipv6 bool) address {
	var a address
	a.Event = kind
	a.Stamp = stamp
	if ipv6 {
		a.Flags = 16
	}
	le.PutUint64(a.Data[:8], id.ep)
	le.PutUint32(a.Data[16:20], id.pid)
	if local.Addr().IsValid() {
		raw := local.Addr().As16()
		for i, v := range raw {
			a.Data[20+15-i] = v
		}
	}
	le.PutUint16(a.Data[52:54], local.Port())
	a.Data[56] = udp
	return a
}

func netchOptions(allDest bool, prefixes ...string) options {
	var ps []netip.Prefix
	for _, s := range prefixes {
		ps = append(ps, netip.MustParsePrefix(s))
	}
	o := options{
		listen:   39179,
		guard:    true,
		prefixes: ps,
		up:       upstream{server: netip.MustParseAddrPort("127.0.0.1:1080")},
	}
	o.netch.id = strings.Repeat("a", 32)
	o.netch.rules.AllDestinations = allDest
	o.netch.rules.UDP = true
	return o
}

func TestRecoveryModuleTableLayoutAndLiveLoopback(t *testing.T) {
	var r4 udpModuleRow4
	var r6 udpModuleRow6
	if unsafe.Sizeof(r4) != 160 || unsafe.Offsetof(r4.localPort) != 4 ||
		unsafe.Offsetof(r4.owningPid) != 8 || unsafe.Offsetof(r4.createTimestamp) != 16 {
		t.Fatalf("MIB_UDPROW_OWNER_MODULE layout mismatch: size=%d", unsafe.Sizeof(r4))
	}
	if unsafe.Sizeof(r6) != 176 || unsafe.Offsetof(r6.localPort) != 20 ||
		unsafe.Offsetof(r6.owningPid) != 24 || unsafe.Offsetof(r6.createTimestamp) != 32 {
		t.Fatalf("MIB_UDP6ROW_OWNER_MODULE layout mismatch: size=%d", unsafe.Sizeof(r6))
	}
	var ep aleEndpoint
	if unsafe.Sizeof(ep) != 104 || unsafe.Offsetof(ep.local) != 12 || unsafe.Offsetof(ep.remote) != 28 ||
		unsafe.Offsetof(ep.protocol) != 44 || unsafe.Offsetof(ep.localPort) != 46 ||
		unsafe.Offsetof(ep.appSize) != 88 || unsafe.Offsetof(ep.app) != 96 {
		t.Fatal("FWPS_ALE_ENDPOINT_PROPERTIES0 ABI mismatch")
	}

	// Verify truncated inputs are rejected.
	if _, err := parseUDPModuleTable([]byte{1, 0, 0}, false); err == nil {
		t.Fatal("accepted <4 byte module table")
	}
	if _, err := parseUDPModuleTable([]byte{1, 0, 0, 0, 0, 0, 0, 0}, false); err == nil {
		t.Fatal("accepted truncated v4 module table")
	}
	if _, err := parseUDPModuleTable([]byte{1, 0, 0, 0, 0, 0, 0, 0}, true); err == nil {
		t.Fatal("accepted truncated v6 module table")
	}
	if rows, err := parseUDPModuleTable([]byte{0, 0, 0, 0}, false); err != nil || len(rows) != 0 {
		t.Fatalf("empty table: rows=%v err=%v", rows, err)
	}

	// Live unprivileged loopback sockets (IPv4, IPv6, and dual-stack) without
	// any driver or packet capture.
	pid := uint32(os.Getpid())
	c4, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		t.Fatal(err)
	}
	defer c4.Close()
	c6, err := net.ListenUDP("udp6", &net.UDPAddr{IP: net.IPv6loopback})
	if err != nil {
		t.Fatal(err)
	}
	defer c6.Close()
	lc := net.ListenConfig{Control: func(_, _ string, c syscall.RawConn) error {
		var serr error
		c.Control(func(fd uintptr) {
			serr = windows.SetsockoptInt(windows.Handle(fd), windows.IPPROTO_IPV6, windows.IPV6_V6ONLY, 0)
		})
		return serr
	}}
	dual, err := lc.ListenPacket(context.Background(), "udp", "[::]:0")
	if err != nil {
		t.Fatal(err)
	}
	defer dual.Close()

	rows4, err := queryUDPModuleRows(false)
	if err != nil {
		t.Fatal(err)
	}
	rows6, err := queryUDPModuleRows(true)
	if err != nil {
		t.Fatal(err)
	}
	p4 := c4.LocalAddr().(*net.UDPAddr).AddrPort()
	p6 := c6.LocalAddr().(*net.UDPAddr).AddrPort()
	pDual := dual.LocalAddr().(*net.UDPAddr).AddrPort()
	if row, ok := uniqueUDPModuleReceiver(rows4, p4, pid); !ok || row.createdAt == 0 {
		t.Fatalf("missing v4 loopback module row: ok=%v row=%+v", ok, row)
	}
	if row, ok := uniqueUDPModuleReceiver(rows6, p6, pid); !ok || row.createdAt == 0 {
		t.Fatalf("missing v6 loopback module row: ok=%v row=%+v", ok, row)
	}
	// Dual-stack socket must be visible in both v4 (wildcard) and v6 tables.
	if row, ok := uniqueUDPModuleReceiver(rows4, netip.AddrPortFrom(netip.MustParseAddr("127.0.0.1"), pDual.Port()), pid); !ok || !row.addr.IsUnspecified() || row.createdAt == 0 {
		t.Fatalf("dual-stack missing from v4 module table: ok=%v row=%+v", ok, row)
	}
	if row, ok := uniqueUDPModuleReceiver(rows6, netip.AddrPortFrom(netip.MustParseAddr("::1"), pDual.Port()), pid); !ok || !row.addr.IsUnspecified() || row.createdAt == 0 {
		t.Fatalf("dual-stack missing from v6 module table: ok=%v row=%+v", ok, row)
	}
}

func TestRecoveryScopeAndModeGating(t *testing.T) {
	// Netch CIDR mode (AllDestinations=false) MUST still enable recovery even
	// without a prior handoff guard event.
	w := newFakeWorld()
	o := netchOptions(false, "198.51.100.0/24")
	p := &proxy{cfg: o, ctx: context.Background()}
	if err := p.prepareRecoveryWith(w.env()); err != nil {
		t.Fatal(err)
	}
	if p.recovery == nil || p.ownerReads[0].rec.Load() == nil {
		t.Fatal("Netch CIDR mode failed to initialize recovery without guard")
	}

	// Non-Netch cold start (no guard) MUST keep recovery disabled.
	nonNetch := options{
		name:     "game.exe",
		prefixes: []netip.Prefix{netip.MustParsePrefix("198.51.100.0/24")},
	}
	p2 := &proxy{cfg: nonNetch, ctx: context.Background()}
	if err := p2.prepareRecoveryWith(w.env()); err != nil {
		t.Fatal(err)
	}
	if p2.recovery != nil || p2.ownerReads[0].rec.Load() != nil {
		t.Fatal("non-Netch cold start must not enable recovery without guard")
	}

	// Non-Netch handoff (guard present) MUST enable recovery.
	w.guard = true
	if err := p2.prepareRecoveryWith(w.env()); err != nil {
		t.Fatal(err)
	}
	if p2.recovery == nil || p2.ownerReads[0].rec.Load() == nil {
		t.Fatal("non-Netch handoff did not enable recovery")
	}

	// Scope helper matches udpFilter semantics for DNS and loopback.
	dnsOut := netip.MustParseAddrPort("203.0.113.53:53")
	inPrefix := netip.MustParseAddrPort("198.51.100.9:443")
	loopDst := netip.MustParseAddrPort("127.0.0.1:443")

	oNoDNS := netchOptions(false, "198.51.100.0/24")
	if oNoDNS.inUDPScope(dnsOut) || !oNoDNS.inUDPScope(inPrefix) || oNoDNS.inUDPScope(loopDst) {
		t.Fatal("bad scope without DNS hijack")
	}
	if oNoDNS.inUDPScope(netip.MustParseAddrPort("198.51.100.9:53")) {
		t.Fatal("Netch without DNS hijack must exclude UDP/53")
	}

	oDNS := netchOptions(false, "198.51.100.0/24")
	oDNS.netch.dns = netip.MustParseAddrPort("198.51.100.53:5353")
	if !oDNS.inUDPScope(dnsOut) || !oDNS.inUDPScope(inPrefix) {
		t.Fatal("Netch DNS hijack outside prefix must be in scope")
	}

	oDNSOnly := oDNS
	oDNSOnly.netch.rules.UDP = false
	if !oDNSOnly.inUDPScope(dnsOut) || oDNSOnly.inUDPScope(inPrefix) {
		t.Fatal("DNS-only mode must include only UDP/53")
	}

	oLoop := netchOptions(true, "0.0.0.0/0")
	oLoop.netch.rules.Loopback = true
	if !oLoop.inUDPScope(loopDst) {
		t.Fatal("Loopback-enabled Netch session must include loopback")
	}
}

func TestRecoverConnectedUDPAndWildcardAndLateALE(t *testing.T) {
	w := newFakeWorld()
	const pidApp = uint32(1001)
	const pidOther = uint32(1002)
	w.procs[pidApp] = fakeProc{image: `C:\Games\game.exe`, app: `\device\harddiskvolume3\games\game.exe`, createdAt: 5000, alive: true}
	w.procs[pidOther] = fakeProc{image: `C:\Apps\browser.exe`, app: `\device\harddiskvolume3\apps\browser.exe`, createdAt: 6000, alive: true}

	// 1. Exact IPv4 connected UDP.
	fExact := tuple{netip.MustParseAddrPort("192.168.1.10:41001"), netip.MustParseAddrPort("198.51.100.1:7777"), udp}
	// 2. Wildcard-local IPv6 connected UDP (local=[::]:41002, remote exact).
	fWild6 := tuple{netip.MustParseAddrPort("[2001:db8::10]:41002"), netip.MustParseAddrPort("[2001:db8:2::1]:443"), udp}
	// 3. Connected socket whose 5-tuple was NOT in startup ALE enum (appears live on send).
	fLate := tuple{netip.MustParseAddrPort("192.168.1.10:41003"), netip.MustParseAddrPort("198.51.100.2:9000"), udp}
	// 4. Unmatched app sending to upstream server IP in AllDestinations mode.
	fUp := tuple{netip.MustParseAddrPort("192.168.1.10:41004"), netip.MustParseAddrPort("203.0.113.9:1080"), udp}

	epExact := aleEntry{id: 101, v6: false, flow: fExact, app: w.procs[pidApp].app}
	epWild6 := aleEntry{
		id: 102, v6: true,
		flow: tuple{netip.AddrPortFrom(netip.IPv6Unspecified(), 41002), fWild6.dst, udp},
		app:  w.procs[pidOther].app,
	}
	epWild6Get := aleEntry{
		id: 102, v6: true,
		flow: tuple{netip.AddrPortFrom(netip.IPv6Unspecified(), 41002), netip.AddrPortFrom(netip.IPv6Unspecified(), 0), udp},
		app:  w.procs[pidOther].app,
	}
	epUp := aleEntry{id: 104, v6: false, flow: fUp, app: w.procs[pidOther].app}

	w.ale = []aleEntry{epExact, epWild6, epUp}
	w.byID[101] = epExact
	w.byID[102] = epWild6Get // GetById returns wildcard + empty peer as observed on Windows 10.
	w.byID[104] = epUp

	w.v4Rows = []udpBindingRow{
		{addr: netip.IPv4Unspecified(), port: 41001, pid: pidApp, createdAt: 9101},
		{addr: netip.MustParseAddr("192.168.1.10"), port: 41003, pid: pidApp, createdAt: 9103},
		{addr: netip.IPv4Unspecified(), port: 41004, pid: pidOther, createdAt: 9104},
	}
	w.v6Rows = []udpBindingRow{
		{addr: netip.IPv6Unspecified(), port: 41002, pid: pidOther, createdAt: 9102},
	}

	o := netchOptions(true, "0.0.0.0/0", "::/0")
	o.up.server = netip.MustParseAddrPort("203.0.113.9:1080")
	p := &proxy{cfg: o, ctx: context.Background()}
	w.attachReceiverTables(p)
	if err := p.prepareRecoveryWith(w.env()); err != nil {
		t.Fatal(err)
	}

	// Exact IPv4 connected UDP recovers.
	got := p.recoverSender(fExact, 100, p.idx.lookup(fExact, 100))
	if got.owner != (owner{pidApp, 101}) || got.ambiguous {
		t.Fatalf("exact connected UDP failed: %+v", got)
	}

	// Wildcard-local IPv6 connected UDP recovers (even for unmatched app so it goes direct).
	got = p.recoverSender(fWild6, 101, p.idx.lookup(fWild6, 101))
	if got.owner != (owner{pidOther, 102}) || got.ambiguous {
		t.Fatalf("wildcard IPv6 connected UDP failed: %+v", got)
	}

	// Late-appearing live ALE 5-tuple for pre-existing socket 41003 recovers.
	epLate := aleEntry{id: 103, v6: false, flow: fLate, app: w.procs[pidApp].app}
	w.mu.Lock()
	w.ale = append(w.ale, epLate)
	w.byID[103] = epLate
	w.mu.Unlock()
	got = p.recoverSender(fLate, 102, p.idx.lookup(fLate, 102))
	if got.owner != (owner{pidApp, 103}) || got.ambiguous {
		t.Fatalf("late live 5-tuple for pre-existing socket failed: %+v", got)
	}

	// AllDestinations mode does not skip recovery for packets to up.server.
	got = p.recoverSender(fUp, 103, p.idx.lookup(fUp, 103))
	if got.owner != (owner{pidOther, 104}) || got.ambiguous {
		t.Fatalf("AllDestinations up.server tuple failed: %+v", got)
	}

	// Brand-new post-startup socket (NOT in startupBindings) MUST NOT be recovered.
	fNew := tuple{netip.MustParseAddrPort("192.168.1.10:49999"), netip.MustParseAddrPort("198.51.100.9:8888"), udp}
	epNew := aleEntry{id: 199, v6: false, flow: fNew, app: w.procs[pidApp].app}
	w.mu.Lock()
	w.ale = append(w.ale, epNew)
	w.byID[199] = epNew
	w.v4Rows = append(w.v4Rows, udpBindingRow{addr: netip.IPv4Unspecified(), port: 49999, pid: pidApp, createdAt: 9999})
	w.mu.Unlock()
	if got := p.recoverSender(fNew, 104, p.idx.lookup(fNew, 104)); got.pid != 0 {
		t.Fatalf("post-startup socket must not be recovered via ALE fallback: %+v", got)
	}

	// Connected socket (only has 5-tuple for fExact, no remote=0:0) must NOT claim a different destination.
	fOtherDst := fExact
	fOtherDst.dst = netip.MustParseAddrPort("198.51.100.88:7777")
	if got := p.recoverSender(fOtherDst, 105, p.idx.lookup(fOtherDst, 105)); got.pid != 0 {
		t.Fatalf("connected socket falsely claimed another destination: %+v", got)
	}
}

func TestRecoverBindThenSendtoAndInvalidation(t *testing.T) {
	w := newFakeWorld()
	const pidApp = uint32(2001)
	w.procs[pidApp] = fakeProc{image: `C:\Games\game.exe`, app: `\device\harddiskvolume3\games\game.exe`, createdAt: 5000, alive: true}

	// Pre-existing bind(0.0.0.0:42000) with remote=0:0 in ALE.
	epBound := aleEntry{
		id: 201, v6: false,
		flow: tuple{netip.AddrPortFrom(netip.IPv4Unspecified(), 42000), netip.AddrPortFrom(netip.IPv4Unspecified(), 0), udp},
		app:  w.procs[pidApp].app,
	}
	w.ale = []aleEntry{epBound}
	w.byID[201] = epBound
	w.v4Rows = []udpBindingRow{
		{addr: netip.IPv4Unspecified(), port: 42000, pid: pidApp, createdAt: 9200},
	}

	p := &proxy{cfg: netchOptions(false, "198.51.100.0/24"), ctx: context.Background()}
	w.attachReceiverTables(p)
	if err := p.prepareRecoveryWith(w.env()); err != nil {
		t.Fatal(err)
	}

	// First sendto(dst1) and second sendto(dst2) on the same untouched bound socket both recover.
	f1 := tuple{netip.MustParseAddrPort("192.168.1.10:42000"), netip.MustParseAddrPort("198.51.100.1:3478"), udp}
	f2 := tuple{netip.MustParseAddrPort("192.168.1.10:42000"), netip.MustParseAddrPort("198.51.100.2:3478"), udp}
	if got := p.recoverSender(f1, 100, p.idx.lookup(f1, 100)); got.owner != (owner{pidApp, 201}) {
		t.Fatalf("bind+sendto dst1 failed: %+v", got)
	}
	if got := p.recoverSender(f2, 101, p.idx.lookup(f2, 101)); got.owner != (owner{pidApp, 201}) {
		t.Fatalf("bind+sendto dst2 failed: %+v", got)
	}

	// Reply validation proves original socket and allows reply.
	var gate udpReturn
	stop := make(chan struct{})
	if ok, err := gate.allow(p, f1, owner{pidApp, 201}, stop, nil); err != nil || !ok {
		t.Fatalf("recovered bind+sendto reply denied: ok=%v err=%v", ok, err)
	}

	// Once ANY socketBind arrives on port 42000, bound-only recovery for new destinations is permanently disabled.
	bindAddr := makeUDPEventAddr(socketBind, owner{3000, 999}, netip.AddrPortFrom(netip.IPv4Unspecified(), 42000), 102, false)
	if err := p.observe(nil, bindAddr, nil); err != nil {
		t.Fatal(err)
	}
	f3 := tuple{netip.MustParseAddrPort("192.168.1.10:42000"), netip.MustParseAddrPort("198.51.100.3:3478"), udp}
	if got := p.recoverSender(f3, 103, p.idx.lookup(f3, 103)); got.pid != 0 {
		t.Fatalf("bound-only recovery must stop after port bind event: %+v", got)
	}
}

func TestRecoverSharedPortRules(t *testing.T) {
	const pidGame = uint32(3001)
	const pidOther = uint32(3002)
	const pidGame2 = uint32(3003)
	const pidProtected = uint32(3004)
	appGame := `\device\harddiskvolume3\games\game.exe`
	appOther := `\device\harddiskvolume3\apps\other.exe`

	t.Run("disjoint local IPs on same port", func(t *testing.T) {
		w := newFakeWorld()
		w.procs[pidGame] = fakeProc{image: `C:\Games\game.exe`, app: appGame, createdAt: 100, alive: true}
		w.procs[pidOther] = fakeProc{image: `C:\Apps\other.exe`, app: appOther, createdAt: 200, alive: true}
		f1 := tuple{netip.MustParseAddrPort("192.168.1.10:5000"), netip.MustParseAddrPort("198.51.100.1:7000"), udp}
		f2 := tuple{netip.MustParseAddrPort("192.168.1.11:5000"), netip.MustParseAddrPort("198.51.100.1:7000"), udp}
		ep1 := aleEntry{id: 301, v6: false, flow: tuple{f1.src, netip.AddrPortFrom(netip.IPv4Unspecified(), 0), udp}, app: appGame}
		ep2 := aleEntry{id: 302, v6: false, flow: tuple{f2.src, netip.AddrPortFrom(netip.IPv4Unspecified(), 0), udp}, app: appOther}
		w.ale = []aleEntry{ep1, ep2}
		w.byID[301], w.byID[302] = ep1, ep2
		w.v4Rows = []udpBindingRow{
			{addr: f1.src.Addr(), port: 5000, pid: pidGame, createdAt: 1001},
			{addr: f2.src.Addr(), port: 5000, pid: pidOther, createdAt: 1002},
		}
		p := &proxy{cfg: netchOptions(true, "0.0.0.0/0"), ctx: context.Background()}
		w.attachReceiverTables(p)
		if err := p.prepareRecoveryWith(w.env()); err != nil {
			t.Fatal(err)
		}
		if got := p.recoverSender(f1, 10, p.idx.lookup(f1, 10)); got.owner != (owner{pidGame, 301}) {
			t.Fatalf("disjoint ip1 failed: %+v", got)
		}
		if got := p.recoverSender(f2, 11, p.idx.lookup(f2, 11)); got.owner != (owner{pidOther, 302}) {
			t.Fatalf("disjoint ip2 failed: %+v", got)
		}
		var g1, g2 udpReturn
		stop := make(chan struct{})
		if ok, err := g1.allow(p, f1, owner{pidGame, 301}, stop, nil); err != nil || !ok {
			t.Fatalf("disjoint ip1 reply failed: ok=%v err=%v", ok, err)
		}
		if ok, err := g2.allow(p, f2, owner{pidOther, 302}, stop, nil); err != nil || !ok {
			t.Fatalf("disjoint ip2 reply failed: ok=%v err=%v", ok, err)
		}
	})

	t.Run("exact+wildcard different apps connected to different destinations", func(t *testing.T) {
		w := newFakeWorld()
		w.procs[pidGame] = fakeProc{image: `C:\Games\game.exe`, app: appGame, createdAt: 100, alive: true}
		w.procs[pidOther] = fakeProc{image: `C:\Apps\other.exe`, app: appOther, createdAt: 200, alive: true}
		fExact := tuple{netip.MustParseAddrPort("192.168.1.10:5001"), netip.MustParseAddrPort("198.51.100.1:7001"), udp}
		fWild := tuple{netip.MustParseAddrPort("192.168.1.10:5001"), netip.MustParseAddrPort("198.51.100.2:7002"), udp}
		ep1 := aleEntry{id: 311, v6: false, flow: fExact, app: appGame}
		ep2 := aleEntry{id: 312, v6: false, flow: tuple{netip.AddrPortFrom(netip.IPv4Unspecified(), 5001), fWild.dst, udp}, app: appOther}
		w.ale = []aleEntry{ep1, ep2}
		w.byID[311], w.byID[312] = ep1, ep2
		w.v4Rows = []udpBindingRow{
			{addr: fExact.src.Addr(), port: 5001, pid: pidGame, createdAt: 1011},
			{addr: netip.IPv4Unspecified(), port: 5001, pid: pidOther, createdAt: 1012},
		}
		p := &proxy{cfg: netchOptions(true, "0.0.0.0/0"), ctx: context.Background()}
		w.attachReceiverTables(p)
		if err := p.prepareRecoveryWith(w.env()); err != nil {
			t.Fatal(err)
		}
		// Both sends are uniquely provable via distinct 5-tuple + distinct AppID.
		if got := p.recoverSender(fExact, 10, p.idx.lookup(fExact, 10)); got.owner != (owner{pidGame, 311}) {
			t.Fatalf("exact sender failed: %+v", got)
		}
		if got := p.recoverSender(fWild, 11, p.idx.lookup(fWild, 11)); got.owner != (owner{pidOther, 312}) {
			t.Fatalf("wildcard sender failed: %+v", got)
		}
		// Reply to exact bind succeeds (Windows delivers to exact bind over wildcard).
		var gExact udpReturn
		stop := make(chan struct{})
		if ok, err := gExact.allow(p, fExact, owner{pidGame, 311}, stop, nil); err != nil || !ok {
			t.Fatalf("exact reply should pass: ok=%v err=%v", ok, err)
		}
		// Reply to wildcard bind MUST be blocked while exact bind exists.
		ctx, cancel := context.WithTimeout(context.Background(), 40*time.Millisecond)
		defer cancel()
		p.ctx = ctx
		var gWild udpReturn
		if ok, _ := gWild.allow(p, fWild, owner{pidOther, 312}, stop, nil); ok {
			t.Fatal("wildcard reply must not pass while exact bind exists on same IP:port")
		}
	})

	t.Run("competing unconnected wildcard socket makes shared-port send undecidable", func(t *testing.T) {
		w := newFakeWorld()
		w.procs[pidGame] = fakeProc{image: `C:\Games\game.exe`, app: appGame, createdAt: 100, alive: true}
		w.procs[pidOther] = fakeProc{image: `C:\Apps\other.exe`, app: appOther, createdAt: 200, alive: true}
		fExact := tuple{netip.MustParseAddrPort("192.168.1.10:5002"), netip.MustParseAddrPort("198.51.100.1:7001"), udp}
		ep1 := aleEntry{id: 321, v6: false, flow: fExact, app: appGame}
		ep2 := aleEntry{id: 322, v6: false, flow: tuple{netip.AddrPortFrom(netip.IPv4Unspecified(), 5002), netip.AddrPortFrom(netip.IPv4Unspecified(), 0), udp}, app: appOther}
		w.ale = []aleEntry{ep1, ep2}
		w.byID[321], w.byID[322] = ep1, ep2
		w.v4Rows = []udpBindingRow{
			{addr: fExact.src.Addr(), port: 5002, pid: pidGame, createdAt: 1021},
			{addr: netip.IPv4Unspecified(), port: 5002, pid: pidOther, createdAt: 1022},
		}
		p := &proxy{cfg: netchOptions(true, "0.0.0.0/0"), ctx: context.Background()}
		if err := p.prepareRecoveryWith(w.env()); err != nil {
			t.Fatal(err)
		}
		if got := p.recoverSender(fExact, 10, p.idx.lookup(fExact, 10)); got.pid != 0 {
			t.Fatalf("competing unconnected socket must block recovery: %+v", got)
		}
	})

	t.Run("same AppID on overlapping addresses fails closed", func(t *testing.T) {
		w := newFakeWorld()
		w.procs[pidGame] = fakeProc{image: `C:\Games\game.exe`, app: appGame, createdAt: 100, alive: true}
		w.procs[pidGame2] = fakeProc{image: `C:\Games\game.exe`, app: appGame, createdAt: 101, alive: true}
		f := tuple{netip.MustParseAddrPort("192.168.1.10:5003"), netip.MustParseAddrPort("198.51.100.1:7001"), udp}
		ep1 := aleEntry{id: 331, v6: false, flow: f, app: appGame}
		ep2 := aleEntry{id: 332, v6: false, flow: tuple{netip.AddrPortFrom(netip.IPv4Unspecified(), 5003), netip.MustParseAddrPort("198.51.100.9:7009"), udp}, app: appGame}
		w.ale = []aleEntry{ep1, ep2}
		w.byID[331], w.byID[332] = ep1, ep2
		w.v4Rows = []udpBindingRow{
			{addr: f.src.Addr(), port: 5003, pid: pidGame, createdAt: 1031},
			{addr: netip.IPv4Unspecified(), port: 5003, pid: pidGame2, createdAt: 1032},
		}
		p := &proxy{cfg: netchOptions(true, "0.0.0.0/0"), ctx: context.Background()}
		if err := p.prepareRecoveryWith(w.env()); err != nil {
			t.Fatal(err)
		}
		if got := p.recoverSender(f, 10, p.idx.lookup(f, 10)); got.pid != 0 {
			t.Fatalf("duplicate AppID across two PIDs must fail closed: %+v", got)
		}
	})

	t.Run("unreadable competing process fails closed", func(t *testing.T) {
		w := newFakeWorld()
		w.procs[pidGame] = fakeProc{image: `C:\Games\game.exe`, app: appGame, createdAt: 100, alive: true}
		w.procs[pidProtected] = fakeProc{err: windows.ERROR_ACCESS_DENIED}
		f := tuple{netip.MustParseAddrPort("192.168.1.10:5004"), netip.MustParseAddrPort("198.51.100.1:7001"), udp}
		ep1 := aleEntry{id: 341, v6: false, flow: f, app: appGame}
		ep2 := aleEntry{id: 342, v6: false, flow: tuple{netip.AddrPortFrom(netip.IPv4Unspecified(), 5004), netip.MustParseAddrPort("198.51.100.9:7009"), udp}, app: appOther}
		w.ale = []aleEntry{ep1, ep2}
		w.byID[341], w.byID[342] = ep1, ep2
		w.v4Rows = []udpBindingRow{
			{addr: f.src.Addr(), port: 5004, pid: pidGame, createdAt: 1041},
			{addr: netip.IPv4Unspecified(), port: 5004, pid: pidProtected, createdAt: 1042},
		}
		p := &proxy{cfg: netchOptions(true, "0.0.0.0/0"), ctx: context.Background()}
		if err := p.prepareRecoveryWith(w.env()); err != nil {
			t.Fatal(err)
		}
		if got := p.recoverSender(f, 10, p.idx.lookup(f, 10)); got.pid != 0 {
			t.Fatalf("unreadable competing PID must fail closed: %+v", got)
		}
	})

	t.Run("duplicate 5-tuple in ALE fails closed", func(t *testing.T) {
		w := newFakeWorld()
		w.procs[pidGame] = fakeProc{image: `C:\Games\game.exe`, app: appGame, createdAt: 100, alive: true}
		f := tuple{netip.MustParseAddrPort("192.168.1.10:5005"), netip.MustParseAddrPort("198.51.100.1:7001"), udp}
		ep1 := aleEntry{id: 351, v6: false, flow: f, app: appGame}
		ep2 := aleEntry{id: 352, v6: false, flow: f, app: appGame}
		w.ale = []aleEntry{ep1, ep2}
		w.byID[351], w.byID[352] = ep1, ep2
		w.v4Rows = []udpBindingRow{
			{addr: f.src.Addr(), port: 5005, pid: pidGame, createdAt: 1051},
		}
		p := &proxy{cfg: netchOptions(true, "0.0.0.0/0"), ctx: context.Background()}
		if err := p.prepareRecoveryWith(w.env()); err != nil {
			t.Fatal(err)
		}
		if got := p.recoverSender(f, 10, p.idx.lookup(f, 10)); got.pid != 0 {
			t.Fatalf("duplicate 5-tuple must fail closed: %+v", got)
		}
	})
}

func TestRecoverPIDAndEndpointReuseAndReplyProof(t *testing.T) {
	const pid = uint32(4001)
	appGame := `\device\harddiskvolume3\games\game.exe`
	f := tuple{netip.MustParseAddrPort("192.168.1.10:5100"), netip.MustParseAddrPort("198.51.100.1:7001"), udp}

	t.Run("send rejects recycled PID creation time", func(t *testing.T) {
		w := newFakeWorld()
		w.procs[pid] = fakeProc{image: `C:\Games\game.exe`, app: appGame, createdAt: 1000, alive: true}
		ep := aleEntry{id: 401, v6: false, flow: f, app: appGame}
		w.ale = []aleEntry{ep}
		w.byID[401] = ep
		w.v4Rows = []udpBindingRow{{addr: f.src.Addr(), port: 5100, pid: pid, createdAt: 9001}}

		p := &proxy{cfg: netchOptions(true, "0.0.0.0/0"), ctx: context.Background()}
		if err := p.prepareRecoveryWith(w.env()); err != nil {
			t.Fatal(err)
		}
		// PID recycled to a new instance with newer createdAt.
		w.procs[pid] = fakeProc{image: `C:\Games\game.exe`, app: appGame, createdAt: 2000, alive: true}
		if got := p.recoverSender(f, 10, p.idx.lookup(f, 10)); got.pid != 0 {
			t.Fatalf("recycled PID must not recover: %+v", got)
		}
	})

	t.Run("send rejects socket closed and rebound with new liCreateTimestamp", func(t *testing.T) {
		w := newFakeWorld()
		w.procs[pid] = fakeProc{image: `C:\Games\game.exe`, app: appGame, createdAt: 1000, alive: true}
		ep := aleEntry{id: 402, v6: false, flow: f, app: appGame}
		w.ale = []aleEntry{ep}
		w.byID[402] = ep
		w.v4Rows = []udpBindingRow{{addr: f.src.Addr(), port: 5100, pid: pid, createdAt: 9001}}

		p := &proxy{cfg: netchOptions(true, "0.0.0.0/0"), ctx: context.Background()}
		if err := p.prepareRecoveryWith(w.env()); err != nil {
			t.Fatal(err)
		}
		// Same PID, same IP:port, but socket was recreated (new liCreateTimestamp).
		w.v4Rows[0].createdAt = 9999
		if got := p.recoverSender(f, 10, p.idx.lookup(f, 10)); got.pid != 0 {
			t.Fatalf("rebound socket with new createTimestamp must not recover: %+v", got)
		}
	})

	t.Run("send rejects candidate after socketClose event", func(t *testing.T) {
		w := newFakeWorld()
		w.procs[pid] = fakeProc{image: `C:\Games\game.exe`, app: appGame, createdAt: 1000, alive: true}
		ep := aleEntry{id: 403, v6: false, flow: f, app: appGame}
		w.ale = []aleEntry{ep}
		w.byID[403] = ep
		w.v4Rows = []udpBindingRow{{addr: f.src.Addr(), port: 5100, pid: pid, createdAt: 9001}}

		p := &proxy{cfg: netchOptions(true, "0.0.0.0/0"), ctx: context.Background()}
		if err := p.prepareRecoveryWith(w.env()); err != nil {
			t.Fatal(err)
		}
		closeAddr := makeUDPEventAddr(socketClose, owner{pid, 403}, f.src, 5, false)
		if err := p.observe(nil, closeAddr, nil); err != nil {
			t.Fatal(err)
		}
		if got := p.recoverSender(f, 10, p.idx.lookup(f, 10)); got.pid != 0 {
			t.Fatalf("closed endpoint must not recover: %+v", got)
		}
	})

	t.Run("reply fails immediately as stale on socket rebound or PID reuse even if SOCKET_CLOSE missed", func(t *testing.T) {
		for _, mode := range []string{"socket-rebound", "pid-recycled", "ale-gone"} {
			t.Run(mode, func(t *testing.T) {
				w := newFakeWorld()
				w.procs[pid] = fakeProc{image: `C:\Games\game.exe`, app: appGame, createdAt: 1000, alive: true}
				ep := aleEntry{id: 404, v6: false, flow: f, app: appGame}
				w.ale = []aleEntry{ep}
				w.byID[404] = ep
				w.v4Rows = []udpBindingRow{{addr: f.src.Addr(), port: 5100, pid: pid, createdAt: 9001}}

				p := &proxy{cfg: netchOptions(true, "0.0.0.0/0"), ctx: context.Background()}
				w.attachReceiverTables(p)
				if err := p.prepareRecoveryWith(w.env()); err != nil {
					t.Fatal(err)
				}
				got := p.recoverSender(f, 10, p.idx.lookup(f, 10))
				if got.owner != (owner{pid, 404}) {
					t.Fatalf("setup recovery failed: %+v", got)
				}

				switch mode {
				case "socket-rebound":
					w.v4Rows[0].createdAt = 9999
				case "pid-recycled":
					w.procs[pid] = fakeProc{image: `C:\Games\game.exe`, app: appGame, createdAt: 2000, alive: true}
				case "ale-gone":
					delete(w.byID, 404)
				}

				var gate udpReturn
				stop := make(chan struct{})
				start := time.Now()
				ok, err := gate.allow(p, f, owner{pid, 404}, stop, nil)
				elapsed := time.Since(start)
				if err != nil || ok {
					t.Fatalf("%s reply must be rejected: ok=%v err=%v", mode, ok, err)
				}
				if p.stats.stale.Load() != 1 || p.stats.deferred.Load() != 0 {
					t.Fatalf("%s expected immediate stale (stale=%d deferred=%d)", mode, p.stats.stale.Load(), p.stats.deferred.Load())
				}
				if elapsed >= receiveGrace/2 {
					t.Fatalf("%s waited %v instead of failing immediately", mode, elapsed)
				}
			})
		}
	})

	t.Run("reply defers for temporary competing receiver then resumes", func(t *testing.T) {
		w := newFakeWorld()
		w.procs[pid] = fakeProc{image: `C:\Games\game.exe`, app: appGame, createdAt: 1000, alive: true}
		ep := aleEntry{id: 405, v6: false, flow: f, app: appGame}
		w.ale = []aleEntry{ep}
		w.byID[405] = ep
		w.v4Rows = []udpBindingRow{{addr: netip.IPv4Unspecified(), port: 5100, pid: pid, createdAt: 9001}}

		p := &proxy{cfg: netchOptions(true, "0.0.0.0/0"), ctx: context.Background()}
		w.attachReceiverTables(p)
		if err := p.prepareRecoveryWith(w.env()); err != nil {
			t.Fatal(err)
		}
		if got := p.recoverSender(f, 10, p.idx.lookup(f, 10)); got.owner != (owner{pid, 405}) {
			t.Fatalf("setup recovery failed: %+v", got)
		}
		// Add competing wildcard receiver (different PID) on the same port.
		w.mu.Lock()
		w.v4Rows = append(w.v4Rows, udpBindingRow{addr: netip.IPv4Unspecified(), port: 5100, pid: 9999, createdAt: 9555})
		w.mu.Unlock()

		// Remove competitor after 35ms and emit its socketClose to bump revision.
		go func() {
			time.Sleep(35 * time.Millisecond)
			w.mu.Lock()
			w.v4Rows = w.v4Rows[:1]
			w.mu.Unlock()
			_ = p.observe(nil, makeUDPEventAddr(socketClose, owner{9999, 888}, netip.AddrPortFrom(netip.IPv4Unspecified(), 5100), 20, false), nil)
		}()

		var gate udpReturn
		stop := make(chan struct{})
		ok, err := gate.allow(p, f, owner{pid, 405}, stop, nil)
		if err != nil || !ok {
			t.Fatalf("expected reply to resume after competitor closed: ok=%v err=%v", ok, err)
		}
		if p.stats.deferred.Load() != 1 || p.stats.resumed.Load() != 1 {
			t.Fatalf("unexpected stats: deferred=%d resumed=%d", p.stats.deferred.Load(), p.stats.resumed.Load())
		}
	})
}

func TestDirectAfterInjectionPreexistingWithoutBind(t *testing.T) {
	f := tuple{netip.MustParseAddrPort("192.0.2.9:43123"), netip.MustParseAddrPort("192.0.2.1:443"), udp}
	app, sys := owner{5001, 51}, owner{4, 52}

	t.Run("recovered unmatched socket stays direct after System twin", func(t *testing.T) {
		var idx index
		idx.record(event{f, app, restoredUDP, 1, time.Now()})
		idx.markDirect(f, app, 2)
		idx.record(event{f, sys, flowEstablished, 3, time.Now()})
		if got := idx.directAfterInjection(f, 4); got != app {
			t.Fatalf("recovered direct socket dropped after System twin: got %+v", got)
		}
		// Renewal after app FLOW_DELETED still keeps the live System twin.
		idx.record(event{f, app, flowDeleted, 5, time.Now()})
		idx.record(event{f, app, flowEstablished, 6, time.Now()})
		if got := idx.directAfterInjection(f, 7); got != app {
			t.Fatalf("pre-existing direct socket lost on renewal: got %+v", got)
		}
	})

	t.Run("pre-existing bind+sendto (no socketBind) stays direct after System twin", func(t *testing.T) {
		var idx index
		idx.record(event{f, app, socketConnect, 1, time.Now()})
		idx.record(event{f, app, flowEstablished, 2, time.Now()})
		idx.markDirect(f, app, 3)
		idx.record(event{f, sys, socketConnect, 4, time.Now()})
		idx.record(event{f, sys, flowEstablished, 5, time.Now()})
		if got := idx.directAfterInjection(f, 6); got != app {
			t.Fatalf("pre-existing bind+sendto direct socket dropped: got %+v", got)
		}
	})

	t.Run("socketClose + endpoint reuse without socketBind is rejected before and after prune", func(t *testing.T) {
		p := &proxy{}
		old := time.Now().Add(-time.Minute)
		p.idx.record(event{f, app, restoredUDP, 1, old})
		p.idx.markDirect(f, app, 2)
		p.idx.record(event{f, sys, flowEstablished, 3, old})
		if got := p.idx.directAfterInjection(f, 4); got != app {
			t.Fatalf("expected initial direct twin, got %+v", got)
		}
		// App closes via p.observe (evicts cached twin too).
		if err := p.observe(nil, makeUDPEventAddr(socketClose, app, f.src, 5, false), nil); err != nil {
			t.Fatal(err)
		}
		// Same (pid, ep) reused without socketBind.
		p.idx.record(event{f, app, flowEstablished, 6, time.Now()})
		if got := p.idx.directAfterInjection(f, 7); got.pid != 0 {
			t.Fatalf("reused endpoint after socketClose must be rejected: %+v", got)
		}
		// Even after prune deletes old close events, evicted twin must stay rejected.
		p.idx.bucket(f.src.Port()).prune(time.Now().Add(-time.Second))
		if got := p.idx.directAfterInjection(f, 8); got.pid != 0 {
			t.Fatalf("reused endpoint after prune must stay rejected: %+v", got)
		}
	})

	t.Run("competing non-System socketBind blocks directAfterInjection", func(t *testing.T) {
		var idx index
		idx.record(event{f, app, restoredUDP, 1, time.Now()})
		idx.markDirect(f, app, 2)
		idx.record(event{f, sys, flowEstablished, 3, time.Now()})
		idx.record(event{f, owner{6001, 61}, socketBind, 4, time.Now()})
		if got := idx.directAfterInjection(f, 5); got.pid != 0 {
			t.Fatalf("competing socketBind must block directAfterInjection: %+v", got)
		}
	})

	t.Run("existing bound socket epoch rules preserved (gap, new-socket, burst)", func(t *testing.T) {
		for _, mode := range []string{"injected-still-open", "gap", "new-socket", "burst"} {
			var idx index
			record := func(id owner, kind byte, stamp int64) { idx.record(event{f, id, kind, stamp, time.Now()}) }
			record(app, socketBind, 1)
			record(app, socketConnect, 2)
			idx.markDirect(f, app, 3)
			if mode != "gap" {
				record(sys, flowEstablished, 4)
			}
			if mode == "burst" {
				record(sys, flowDeleted, 7)
				idx.markDirect(f, app, 12)
				idx.markDirect(f, app, 14)
				record(sys, flowEstablished, 13)
			}
			record(app, flowDeleted, 9)
			if mode == "gap" {
				record(sys, flowEstablished, 10)
			}
			if mode == "new-socket" {
				record(app, socketClose, 9)
				record(app, socketBind, 10)
			}
			record(app, flowEstablished, 11)
			want := app
			if mode == "gap" || mode == "new-socket" {
				want = owner{}
			}
			if got := idx.directAfterInjection(f, 15); got != want {
				t.Fatalf("%s got %+v want %+v", mode, got, want)
			}
		}
	})
}

func TestNonNetchHandoffSelectsOnlyTargetProcess(t *testing.T) {
	w := newFakeWorld()
	w.guard = true
	const pidTarget = uint32(7001)
	const pidOther = uint32(7002)
	w.procs[pidTarget] = fakeProc{image: `C:\Games\target.exe`, app: `\device\harddiskvolume3\games\target.exe`, createdAt: 1000, alive: true}
	w.procs[pidOther] = fakeProc{image: `C:\Apps\other.exe`, app: `\device\harddiskvolume3\apps\other.exe`, createdAt: 2000, alive: true}

	fTarget := tuple{netip.MustParseAddrPort("192.168.1.10:5201"), netip.MustParseAddrPort("198.51.100.1:443"), udp}
	fOther := tuple{netip.MustParseAddrPort("192.168.1.10:5202"), netip.MustParseAddrPort("198.51.100.1:443"), udp}
	epT := aleEntry{id: 701, v6: false, flow: fTarget, app: w.procs[pidTarget].app}
	epO := aleEntry{id: 702, v6: false, flow: fOther, app: w.procs[pidOther].app}
	w.ale = []aleEntry{epT, epO}
	w.byID[701], w.byID[702] = epT, epO
	w.v4Rows = []udpBindingRow{
		{addr: fTarget.src.Addr(), port: 5201, pid: pidTarget, createdAt: 7001},
		{addr: fOther.src.Addr(), port: 5202, pid: pidOther, createdAt: 7002},
	}

	o := options{
		name:     "target.exe",
		prefixes: []netip.Prefix{netip.MustParsePrefix("198.51.100.0/24")},
	}
	p := &proxy{cfg: o, ctx: context.Background()}
	if err := p.prepareRecoveryWith(w.env()); err != nil {
		t.Fatal(err)
	}
	if got := p.recoverSender(fTarget, 10, p.idx.lookup(fTarget, 10)); got.owner != (owner{pidTarget, 701}) {
		t.Fatalf("non-Netch handoff failed to recover selected target: %+v", got)
	}
	if got := p.recoverSender(fOther, 11, p.idx.lookup(fOther, 11)); got.pid != 0 {
		t.Fatalf("non-Netch handoff must not recover unselected process: %+v", got)
	}
}

func TestLegacyDirectRecoveryMapCompatibility(t *testing.T) {
	f := tuple{netip.MustParseAddrPort("[2001:db8::132]:58003"), netip.MustParseAddrPort("[2001:db8::2]:45200"), udp}
	p := proxy{recovery: map[tuple]uint64{f: 1234}}
	other := f
	other.dst = netip.MustParseAddrPort("[2001:db8::3]:45200")
	if p.recoverSender(other, 1, ownership{}).pid != 0 {
		t.Fatal("unknown destination")
	}
	if p.recoverSender(f, 1, ownership{shared: true}).pid != 0 {
		t.Fatal("shared port")
	}
	if !p.recoverSender(f, 1, ownership{ambiguous: true}).ambiguous {
		t.Fatal("ambiguous")
	}
	p.recovery[f] = 0
	if p.recoverSender(f, 1, ownership{}).pid != 0 || p.recoveryChecks != 0 {
		t.Fatal("conflicting candidate")
	}
	// Verify ALE error propagation fails closed on reply.
	w := newFakeWorld()
	w.procs[8001] = fakeProc{image: `C:\Games\game.exe`, app: `\device\harddiskvolume3\games\game.exe`, createdAt: 1000, alive: true}
	f2 := tuple{netip.MustParseAddrPort("192.168.1.10:5300"), netip.MustParseAddrPort("198.51.100.1:443"), udp}
	ep := aleEntry{id: 801, v6: false, flow: f2, app: w.procs[8001].app}
	w.ale = []aleEntry{ep}
	w.byID[801] = ep
	w.v4Rows = []udpBindingRow{{addr: f2.src.Addr(), port: 5300, pid: 8001, createdAt: 8001}}
	p2 := &proxy{cfg: netchOptions(true, "0.0.0.0/0"), ctx: context.Background()}
	w.attachReceiverTables(p2)
	if err := p2.prepareRecoveryWith(w.env()); err != nil {
		t.Fatal(err)
	}
	if got := p2.recoverSender(f2, 10, p2.idx.lookup(f2, 10)); got.owner != (owner{8001, 801}) {
		t.Fatalf("recovery failed: %+v", got)
	}
	w.getErr = errors.New("ale unavailable")
	var gate udpReturn
	if ok, err := gate.allow(p2, f2, owner{8001, 801}, make(chan struct{}), nil); ok || err == nil {
		t.Fatalf("ALE query error on reply must fail closed: ok=%v err=%v", ok, err)
	}
}

func TestEndToEndUDPPacketRecoveryDirectAndFailClosed(t *testing.T) {
	// Duplicate our own process handle to populate processCache with a live
	// handle, exercising the real relay_windows.go udpPacket -> recoverSender
	// -> decide -> direct/reject/directAfterInjection path without a driver.
	dupSelf := func() windows.Handle {
		var h windows.Handle
		if err := windows.DuplicateHandle(windows.CurrentProcess(), windows.CurrentProcess(), windows.CurrentProcess(), &h, 0, false, windows.DUPLICATE_SAME_ACCESS); err != nil {
			t.Fatal(err)
		}
		return h
	}
	const pidUnmatched = uint32(9001)
	const pidUndecidableA = uint32(9002)
	const pidUndecidableB = uint32(9003)

	w := newFakeWorld()
	appUnmatched := `\device\harddiskvolume3\apps\browser.exe`
	appTarget := `\device\harddiskvolume3\games\game.exe`
	w.procs[pidUnmatched] = fakeProc{image: `C:\Apps\browser.exe`, app: appUnmatched, createdAt: 1000, alive: true}
	w.procs[pidUndecidableA] = fakeProc{image: `C:\Games\game.exe`, app: appTarget, createdAt: 2000, alive: true}
	w.procs[pidUndecidableB] = fakeProc{image: `C:\Games\game.exe`, app: appTarget, createdAt: 2001, alive: true}

	fDirect := tuple{netip.MustParseAddrPort("192.168.1.10:54001"), netip.MustParseAddrPort("198.51.100.1:443"), udp}
	fAmbig := tuple{netip.MustParseAddrPort("192.168.1.10:54002"), netip.MustParseAddrPort("198.51.100.2:7777"), udp}

	epDirect := aleEntry{id: 901, v6: false, flow: tuple{netip.AddrPortFrom(netip.IPv4Unspecified(), 54001), netip.AddrPortFrom(netip.IPv4Unspecified(), 0), udp}, app: appUnmatched}
	epAmbig := aleEntry{id: 902, v6: false, flow: fAmbig, app: appTarget}
	w.ale = []aleEntry{epDirect, epAmbig}
	w.byID[901], w.byID[902] = epDirect, epAmbig
	w.v4Rows = []udpBindingRow{
		{addr: netip.IPv4Unspecified(), port: 54001, pid: pidUnmatched, createdAt: 9401},
		{addr: fAmbig.src.Addr(), port: 54002, pid: pidUndecidableA, createdAt: 9402},
		{addr: netip.IPv4Unspecified(), port: 54002, pid: pidUndecidableB, createdAt: 9403},
	}

	o := netchOptions(true, "0.0.0.0/0")
	o.netch.rules.Routes = []netchRoute{{Programs: []string{"game"}}}
	if err := o.netch.rules.prepare(); err != nil {
		t.Fatal(err)
	}
	p := &proxy{
		cfg: o,
		ctx: context.Background(),
		d:   &divert{},
		rules: processCache{
			byPID: map[uint32]processRule{
				pidUnmatched:    {handle: dupSelf(), selected: false, path: `C:\Apps\browser.exe`},
				pidUndecidableA: {handle: dupSelf(), selected: true, path: `C:\Games\game.exe`},
				pidUndecidableB: {handle: dupSelf(), selected: true, path: `C:\Games\game.exe`},
			},
		},
	}
	defer p.rules.prune(true)
	if err := p.prepareRecoveryWith(w.env()); err != nil {
		t.Fatal(err)
	}

	// Use arrived != 0 so udpPacket runs inline (no background waitUDP queue)
	// and completes immediately with zero driver handle.
	sendInline := func(f tuple, stamp int64, payload byte) int {
		b := &batch{arrived: time.Now().Add(-time.Second)}
		pkt := reply(tuple{f.dst, f.src, udp}, []byte{payload})
		if err := p.udpPacket(b, address{Stamp: stamp, Flags: 2}, pkt, f, 20); err != nil {
			t.Fatal(err)
		}
		return len(b.addr)
	}

	// 1. Pre-existing unmatched bind+sendto socket recovers and goes direct.
	if n := sendInline(fDirect, 10, 1); n != 1 {
		t.Fatalf("unmatched pre-existing socket packet 1 not passed direct: n=%d", n)
	}
	// Simulate Windows reinjection System(4) flow twin on packet 2.
	p.idx.record(event{fDirect, owner{4, 999}, flowEstablished, 11, time.Now()})
	if n := sendInline(fDirect, 12, 2); n != 1 {
		t.Fatalf("unmatched pre-existing socket packet 2 dropped after System twin: n=%d conflicts=%d", n, p.stats.conflicts.Load())
	}

	// 2. Undecidable shared-port target traffic MUST be rejected (never bypassed direct).
	if n := sendInline(fAmbig, 20, 3); n != 0 {
		t.Fatalf("undecidable target traffic leaked direct: n=%d", n)
	}
	if p.stats.unknown.Load() == 0 {
		t.Fatal("expected unknown counter increment for undecidable traffic")
	}
}

func TestRecoveredReplyDoesNotBypassViaFirstReplyBatch(t *testing.T) {
	w := newFakeWorld()
	const pid = uint32(9100)
	app := `\device\harddiskvolume3\games\game.exe`
	f := tuple{netip.MustParseAddrPort("192.168.1.10:55001"), netip.MustParseAddrPort("198.51.100.1:443"), udp}
	ep := aleEntry{id: 910, v6: false, flow: f, app: app}
	w.procs[pid] = fakeProc{image: `C:\Games\game.exe`, app: app, createdAt: 1000, alive: true}
	w.ale = []aleEntry{ep}
	w.byID[910] = ep
	w.v4Rows = []udpBindingRow{{addr: f.src.Addr(), port: 55001, pid: pid, createdAt: 9501}}

	p := &proxy{cfg: netchOptions(true, "0.0.0.0/0"), ctx: context.Background()}
	w.attachReceiverTables(p)
	if err := p.prepareRecoveryWith(w.env()); err != nil {
		t.Fatal(err)
	}
	if got := p.recoverSender(f, 10, p.idx.lookup(f, 10)); got.owner != (owner{pid, 910}) {
		t.Fatalf("setup recovery failed: %+v", got)
	}

	// Socket was closed and recreated with a new liCreateTimestamp (same PID & port).
	w.mu.Lock()
	w.v4Rows[0].createdAt = 9999
	w.mu.Unlock()

	// Supply a single-packet batch out (eligible for firstReply on normal sockets)
	// and verify recovered sockets never bypass via sendFirst.
	out := &batch{addr: []address{{}}, data: make([]byte, 64)}
	var gate udpReturn
	ok, err := gate.allow(p, f, owner{pid, 910}, make(chan struct{}), out)
	if err != nil || ok {
		t.Fatalf("rebound recovered socket bypassed reply check: ok=%v err=%v", ok, err)
	}
	if p.ownerReads[0].grouped != 0 || p.stats.stale.Load() != 1 {
		t.Fatalf("unexpected firstReply batching or missing stale stat: grouped=%d stale=%d", p.ownerReads[0].grouped, p.stats.stale.Load())
	}
}

func TestRecoveryConcurrentObserveAndReplyRaceFree(t *testing.T) {
	w := newFakeWorld()
	const pid = uint32(9200)
	app := `\device\harddiskvolume3\games\game.exe`
	f := tuple{netip.MustParseAddrPort("192.168.1.10:56001"), netip.MustParseAddrPort("198.51.100.1:443"), udp}
	ep := aleEntry{id: 920, v6: false, flow: f, app: app}
	w.procs[pid] = fakeProc{image: `C:\Games\game.exe`, app: app, createdAt: 1000, alive: true}
	w.ale = []aleEntry{ep}
	w.byID[920] = ep
	w.v4Rows = []udpBindingRow{{addr: f.src.Addr(), port: 56001, pid: pid, createdAt: 9601}}

	p := &proxy{cfg: netchOptions(true, "0.0.0.0/0"), ctx: context.Background()}
	w.attachReceiverTables(p)
	if err := p.prepareRecoveryWith(w.env()); err != nil {
		t.Fatal(err)
	}

	var wg sync.WaitGroup
	wg.Add(3)
	go func() {
		defer wg.Done()
		for i := int64(1); i <= 20; i++ {
			_ = p.recoverSender(f, i, p.idx.lookup(f, i))
		}
	}()
	go func() {
		defer wg.Done()
		for i := int64(1); i <= 20; i++ {
			_ = p.observe(nil, makeUDPEventAddr(socketBind, owner{9201, 999}, netip.MustParseAddrPort("192.168.1.11:56001"), i, false), nil)
		}
	}()
	go func() {
		defer wg.Done()
		stop := make(chan struct{})
		for range 10 {
			var gate udpReturn
			_, _ = gate.allow(p, f, owner{pid, 920}, stop, nil)
		}
	}()
	wg.Wait()
}
