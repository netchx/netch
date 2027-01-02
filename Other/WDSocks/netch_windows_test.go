package main

import (
	"bytes"
	"context"
	"io"
	"net"
	"net/netip"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"sync/atomic"
	"testing"
	"time"
	"unsafe"

	"github.com/tailscale/wf"
	"go4.org/netipx"
	"golang.org/x/sys/windows"
)

func TestNetchScope(t *testing.T) {
	t.Setenv("NETCH_RULES", `{"TCP":true,"UDP":true,"Intranet":true,"DNSOnly":true,"DNSProxy":true,"Routes":[{"Programs":["\\\\game\\.exe$"]}]}`)
	t.Setenv("NETCH_APP", "C:\\Netch\\Netch.App.exe")
	t.Setenv("NETCH_CORE", "D:\\external\\game.exe")
	o := options{listen: 39179, guard: true,
		prefixes: []netip.Prefix{netip.MustParsePrefix("198.51.100.0/24"), netip.MustParsePrefix("2001:db8::/64")}}
	o.up.server = netip.MustParseAddrPort("127.0.0.1:1080")
	o.netch.id = strings.Repeat("a", 32)
	exe := "C:\\Netch\\bin\\WDSocks.exe"
	if err := o.configureNetch(exe); err != nil {
		t.Fatal(err)
	}
	compileRules(t, &o.netch)
	selected := func(path string) bool {
		r, err := o.netch.route(0, path)
		if err != nil {
			t.Fatal(err)
		}
		return r != nil
	}
	if !selected("D:\\GAME.EXE") || selected("C:\\Netch\\Bin\\game.exe") ||
		selected("D:\\external\\game.exe") || selected("D:\\othergame.exe") ||
		!o.netch.excludes("c:\\netch\\Netch.App.exe") {
		t.Fatal("process exclusions")
	}
	if o.udpFilter() != o.filter()+" and udp and udp.DstPort != 53" ||
		!strings.Contains(o.filter(), "!loopback") || strings.Contains(o.filter(), "Port") ||
		!strings.HasPrefix(o.guardKey(), netchGuardPrefix) {
		t.Fatal("capture scope")
	}
	if m := netchDNSException(); m.Field != wf.FieldIPRemotePort || m.Op != wf.MatchTypeNotEqual || m.Value != uint16(53) {
		t.Fatal("UDP guard must exclude port 53")
	}
	for _, change := range []func(*options){
		func(x *options) { x.guard = false },
		func(x *options) { x.pid = 1 },
		func(x *options) { x.path = "D:\\game.exe" },
		func(x *options) { x.dns = netip.MustParseAddrPort("1.1.1.1:53") },
		func(x *options) { x.prefixes = nil },
		func(x *options) { x.prefixes = []netip.Prefix{netip.MustParsePrefix("::/0")} },
		func(x *options) { x.up.server = netip.MustParseAddrPort("198.51.100.8:1080") },
	} {
		x := o
		change(&x)
		if x.configureNetch(exe) == nil {
			t.Fatal("accepted invalid session")
		}
	}
}

func TestControlEOF(t *testing.T) {
	r, w := io.Pipe()
	defer r.Close()
	requests := readControl(r, nil)
	w.Close()
	select {
	case _, ok := <-requests:
		if ok {
			t.Fatal("parent exit returned a command")
		}
	case <-time.After(time.Second):
		t.Fatal("lost parent did not request protection")
	}
}

func TestNetchRouteSelection(t *testing.T) {
	t.Setenv("NETCH_APP", "C:\\Netch\\Netch.App.exe")
	t.Setenv("NETCH_RULES", `{"TCP":true,"UDP":true,"Intranet":true,"DNSOnly":true,"DNSProxy":true,"Routes":[{"Programs":["^C:\\\\Games\\\\game\\.exe$","store.exe"],"TcpPort":11201,"UdpPort":11202},{"Programs":["\\\\game\\.exe$"],"TcpPort":11202,"UdpPort":11201}],"Bypass":["^D:\\\\Ignore\\\\"],"Dns":"[2001:db8:2::8]:5353","DnsPort":11203}`)
	o := options{listen: 39179, guard: true, prefixes: []netip.Prefix{netip.MustParsePrefix("192.0.2.0/24")}}
	o.up.server = netip.MustParseAddrPort("127.0.0.1:11201")
	o.netch.id = strings.Repeat("d", 32)
	if err := o.configureNetch("C:\\Netch\\bin\\WDSocks.exe"); err != nil {
		t.Fatal(err)
	}
	compileRules(t, &o.netch)
	for _, v := range []struct {
		path     string
		tcp, udp uint16
	}{
		{"C:\\Games\\GAME.exe", 11201, 11202}, {"D:\\Other\\game.exe", 11202, 11201},
		{"C:\\Home\\Store.exe", 11201, 11202}, {"D:\\Ignore\\GAME.EXE", 0, 0},
		{"D:\\othergame.exe", 0, 0}, {"C:\\Netch\\bin\\game.exe", 0, 0},
	} {
		r, err := o.netch.route(0, v.path)
		if err != nil {
			t.Fatal(err)
		}
		if (r == nil) != (v.tcp == 0) || r != nil && (r.TCPPort != v.tcp || r.UDPPort != v.udp) {
			t.Fatalf("%s => %+v", v.path, r)
		}
	}
	if o.upstreamFor(11203).server.String() != "127.0.0.1:11203" {
		t.Fatal("DNS listener")
	}
	dns := netip.MustParseAddrPort("198.51.100.8:53")
	if o.destination(dns) != dns || o.udpTarget(dns) != netip.MustParseAddrPort("[2001:db8:2::8]:5353") {
		t.Fatal("DNS protocol or target")
	}
	plain := netip.MustParseAddrPort("192.0.2.100:1053")
	if o.udpTarget(plain) != plain || !strings.Contains(o.udpFilter(), "!loopback and udp and udp.DstPort == 53") {
		t.Fatal("DNS scope")
	}
	for _, layer := range []uintptr{2, 3} {
		if !strings.Contains(o.metadataFilter(layer), "protocol == 17 and remotePort == 53") {
			t.Fatal("missing DNS metadata")
		}
	}
}

func TestDNSReplyOwnership(t *testing.T) {
	var pending dnsQueries
	now := time.Now()
	a, b := make([]byte, 12), make([]byte, 12)
	be.PutUint16(a, 420)
	be.PutUint16(b, 420)
	if pending.send(a[:11], now) || !pending.send(a, now) || !pending.send(b, now) || bytes.Equal(a, b) {
		t.Fatal("wire IDs")
	}
	repeat := bytes.Clone(b)
	if !pending.receive(b, now) || be.Uint16(b) != 420 || pending.receive(repeat, now) || pending.receive(a, now.Add(5*time.Second)) {
		t.Fatal("duplicate, expired, or incorrect ID")
	}
}

func TestForwardedPayloadTotals(t *testing.T) {
	var sum atomic.Uint64
	var b bytes.Buffer
	if _, err := (trafficWriter{&b, &sum, nil}).Write([]byte("hello")); err != nil || sum.Load() != 5 {
		t.Fatal(err)
	}
	var p proxy
	p.ctx = context.Background()
	app, client := tcpTestPair(t)
	up, peer := tcpTestPair(t)
	done := make(chan struct{})
	go func() { p.pipeTCP(p.ctx, client, up, time.Second, nil); close(done) }()
	app.Write([]byte("hello"))
	app.CloseWrite()
	if got, err := io.ReadAll(peer); err != nil || string(got) != "hello" {
		t.Fatal(string(got), err)
	}
	peer.Write([]byte("reply123"))
	peer.CloseWrite()
	if got, err := io.ReadAll(app); err != nil || string(got) != "reply123" {
		t.Fatal(string(got), err)
	}
	<-done
	if p.stats.upBytes.Load() != 5 || p.stats.downBytes.Load() != 8 {
		t.Fatal("unexpected stream totals")
	}
}

func tcpTestPair(t *testing.T) (*net.TCPConn, *net.TCPConn) {
	t.Helper()
	l, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		t.Fatal(err)
	}
	defer l.Close()
	client, err := net.DialTCP("tcp4", nil, l.Addr().(*net.TCPAddr))
	if err != nil {
		t.Fatal(err)
	}
	server, err := l.AcceptTCP()
	if err != nil {
		t.Fatal(err)
	}
	client.SetDeadline(time.Now().Add(4 * time.Second))
	server.SetDeadline(time.Now().Add(4 * time.Second))
	t.Cleanup(func() { client.Close(); server.Close() })
	return client, server
}

func TestCloseAfterClientFinInterruptsSilentUpstream(t *testing.T) {
	p := &proxy{ctx: context.Background()}
	ctx, cancel := context.WithCancel(p.ctx)
	defer cancel()
	app, client := tcpTestPair(t)
	up, peer := tcpTestPair(t)
	done := make(chan struct{})
	go func() { p.pipeTCP(ctx, client, up, time.Second, nil); close(done) }()
	if err := app.CloseWrite(); err != nil {
		t.Fatal(err)
	}
	if _, err := io.ReadAll(peer); err != nil {
		t.Fatal(err)
	}
	// Simulate closing this flow only. The peer received our FIN but may never reply.
	cancel()
	client.Close()
	select {
	case <-done:
	case <-time.After(time.Second):
		t.Fatal("upstream read survived flow cancellation", ctx.Err())
	}
}

func compileRules(t *testing.T, n *netchSession) {
	t.Helper()
	dir, err := os.Getwd()
	if err != nil {
		t.Fatal(err)
	}
	if err = n.compile(dir); err != nil {
		t.Fatal(err)
	}
	t.Cleanup(n.matcher.close)
}

func TestNFCompatiblePatterns(t *testing.T) {
	n := netchSession{rules: netchRules{
		Bypass: []string{`\\excluded\\`},
		Routes: []netchRoute{
			{Programs: []string{`Discord`, `\\steamapps\\`, `(^|[\\/])ChatGPT\.exe$`, `\\(game|voice)(32|64)?\.exe$`, `\\启动器\\`}},
			{Programs: []string{`game\.exe$`}},
		},
	}}
	compileRules(t, &n)
	for path, want := range map[string]int{
		`C:\DiscordCanary\update.exe`: 1, `C:\STEAMAPPS\abc\abc.exe`: 1, `D:\steamapps2\app.exe`: 0,
		`C:\Tools\CHATGPT.exe`: 1, `C:\Tools\otherchatgpt.exe`: 0,
		`D:\games\voice64.exe`: 1, `D:\games\game.exe`: 1, `D:\games\othergame.exe`: 2,
		`C:\启动器\play.exe`: 1, `C:\excluded\Discord.exe`: 0,
	} {
		got, err := n.route(0, path)
		if err != nil || want == 0 && got != nil || want > 0 && got != &n.rules.Routes[want-1] {
			t.Errorf("%s: %v %v", path, got, err)
		}
	}
	dir, _ := os.Getwd()
	invalid := netchSession{rules: netchRules{Bypass: []string{"["}}}
	if err := invalid.compile(dir); err == nil {
		invalid.matcher.close()
		t.Fatal("invalid regex accepted")
	}
}

func TestProcessOnlyFilterCompilation(t *testing.T) {
	dir, err := os.Getwd()
	if err != nil {
		t.Fatal(err)
	}
	if err := verify(dir); err != nil {
		t.Fatal(err)
	}
	// Compile user-mode filter expressions only. Never open a driver handle.
	dll, err := windows.LoadDLL(filepath.Join(dir, "WinDivert.dll"))
	if err != nil {
		t.Fatal(err)
	}
	defer dll.Release()
	compile := dll.MustFindProc("WinDivertHelperCompileFilter")
	check := func(t *testing.T, expression string, layer uintptr) {
		exp, err := windows.BytePtrFromString(expression)
		if err != nil {
			t.Fatal(err)
		}
		var msg *byte
		var pos uint32
		ok, _, _ := compile.Call(uintptr(unsafe.Pointer(exp)), layer, 0, 0, uintptr(unsafe.Pointer(&msg)), uintptr(unsafe.Pointer(&pos)))
		if ok == 0 {
			t.Fatalf("filter %d at %d: %s: %s", layer, pos, windows.BytePtrToString(msg), expression)
		}
	}
	for _, except := range []bool{false, true} {
		var set netipx.IPSetBuilder
		for _, s := range []string{"0.0.0.0/0", "::/0"} {
			set.AddPrefix(netip.MustParsePrefix(s))
		}
		if except {
			for _, s := range []string{"10.0.0.0/8", "192.168.0.0/16", "fc00::/7", "fe80::/10", "2001:db8::1234/128", "198.51.100.77/32"} {
				set.RemovePrefix(netip.MustParsePrefix(s))
			}
		}
		ipset, err := set.IPSet()
		if err != nil {
			t.Fatal(err)
		}
		o := options{prefixes: ipset.Prefixes(), listen: 39179}
		o.netch.id = strings.Repeat("f", 32)
		o.netch.rules.TCP, o.netch.rules.UDP = true, true
		o.netch.rules.AllDestinations = true
		o.netch.dns = netip.MustParseAddrPort("198.51.100.8:5353")
		o.netch.rules.DNSInScope = except
		for _, f := range o.tcpFilters(nil) {
			check(t, f, 0)
		}
		check(t, o.udpFilter(), 0)
		for _, l := range []uintptr{2, 3} {
			filter := o.metadataFilter(l)
			if strings.Contains(filter, "ip or ipv6") {
				t.Fatal("SOCKET/FLOW events have no IP header", filter)
			}
			check(t, filter, l)
		}
		o.netch.dns = netip.AddrPort{}
		o.netch.rules.UDP, o.netch.rules.TCP = false, false
		for _, disabled := range append(o.tcpFilters(nil), o.udpFilter()) {
			if disabled != "false" {
				t.Fatal("disabled capture", disabled)
			}
			check(t, disabled, 0)
		}
		listen := o.listenerPrefixes()
		if len(listen) != 2 || listen[0].String() != "127.0.0.1/32" || listen[1].String() != "::1/128" {
			t.Fatal(listen)
		}
	}
}

func TestNativeParentChain(t *testing.T) {
	parent, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION, false, uint32(os.Getppid()))
	if err != nil {
		t.Fatal(err)
	}
	defer windows.CloseHandle(parent)
	image, err := processPath(parent)
	if err != nil {
		t.Fatal(err)
	}
	me := windows.CurrentProcess()
	path, err := processPath(me)
	if err != nil {
		t.Fatal(err)
	}
	n := netchSession{rules: netchRules{Routes: []netchRoute{{Programs: []string{"^" + regexp.QuoteMeta(image) + "$"}}}}}
	compileRules(t, &n)
	if got, e := n.route(me, path); e != nil || got != nil {
		t.Fatal("unexpected process match", got, e)
	}
	n.rules.Parent = true
	if got, e := n.route(me, path); e != nil || got == nil {
		t.Fatal("parent did not match", got, e)
	}
	excluded := netchSession{rules: netchRules{Parent: true, Bypass: []string{"^" + regexp.QuoteMeta(path) + "$"}, Routes: n.rules.Routes}}
	compileRules(t, &excluded)
	if got, e := excluded.route(me, path); e != nil || got != nil {
		t.Fatal("child exclusion lost", got, e)
	}
	if _, e := n.route(0, path); e == nil {
		t.Fatal("invalid parent handle was accepted")
	}
}

func TestProcessOnlyPacketSelection(t *testing.T) {
	dir, err := os.Getwd()
	if err != nil {
		t.Fatal(err)
	}
	if err := verify(dir); err != nil {
		t.Fatal(err)
	}
	dll, err := windows.LoadDLL(filepath.Join(dir, "WinDivert.dll"))
	if err != nil {
		t.Fatal(err)
	}
	defer dll.Release()
	eval := dll.MustFindProc("WinDivertHelperEvalFilter")
	match := func(expr string, proto byte, target string, sport, dport uint16, loop bool) bool {
		ip := netip.MustParseAddr(target)
		h := 20
		a := address{Flags: 2}
		if loop {
			a.Flags |= 4
		}
		if ip.Is6() {
			h = 40
			a.Flags |= 16
		}
		b := make([]byte, h+20)
		if ip.Is4() {
			b[0], b[8], b[9] = 0x45, 64, proto
			be.PutUint16(b[2:], uint16(len(b)))
			copy(b[12:], netip.MustParseAddr("192.0.2.42").AsSlice())
			copy(b[16:], ip.AsSlice())
		} else {
			b[0], b[6], b[7] = 0x60, proto, 64
			be.PutUint16(b[4:], 20)
			copy(b[8:], netip.MustParseAddr("2001:db8:7d2::42").AsSlice())
			copy(b[24:], ip.AsSlice())
		}
		be.PutUint16(b[h:], sport)
		be.PutUint16(b[h+2:], dport)
		if proto == tcp {
			b[h+12], b[h+13] = 0x50, 2
		} else {
			be.PutUint16(b[h+4:], 20)
		}
		src, err := windows.BytePtrFromString(expr)
		if err != nil {
			t.Fatal(err)
		}
		ok, _, _ := eval.Call(uintptr(unsafe.Pointer(src)), uintptr(unsafe.Pointer(&b[0])), uintptr(len(b)), uintptr(unsafe.Pointer(&a)))
		return ok != 0
	}
	var set netipx.IPSetBuilder
	for _, s := range []string{"0.0.0.0/0", "::/0"} {
		set.AddPrefix(netip.MustParsePrefix(s))
	}
	for _, s := range []string{"192.168.0.0/16", "2001:db8::73/128", "fc00::/7", "198.51.100.7/32"} {
		set.RemovePrefix(netip.MustParsePrefix(s))
	}
	ips, err := set.IPSet()
	if err != nil {
		t.Fatal(err)
	}
	o := options{listen: 39179, prefixes: ips.Prefixes()}
	o.netch.id = strings.Repeat("b", 32)
	o.netch.rules.TCP, o.netch.rules.UDP = true, true
	o.netch.rules.AllDestinations = true
	f := o.tcpFilters(nil)
	for dst, expected := range map[string]bool{"192.168.0.1": false, "198.51.100.6": true, "198.51.100.7": false, "198.51.100.8": true, "2001:db8::72": true, "2001:db8::73": false, "2001:db8::74": true, "fd00::1": false} {
		if match(f[1], tcp, dst, 41000, 53, false) != expected || match(o.udpFilter(), udp, dst, 41000, 4000, false) != expected {
			t.Fatal("bad destination filter", dst)
		}
		if match(o.udpFilter(), udp, dst, 41000, 53, false) || match(f[0], tcp, dst, 39179, 4000, false) {
			t.Fatal("DNS disabled or unexpected listener peer", dst)
		}
	}
	if match(f[1], tcp, "127.0.0.1", 41000, 80, true) || match(o.udpFilter(), udp, "::1", 41000, 80, true) {
		t.Fatal("loopback")
	}
	for _, ip := range []string{"127.0.0.1", "::1"} {
		if !match(f[0], tcp, ip, 39179, 42000, true) || match(f[1], tcp, ip, 39179, 42000, true) {
			t.Fatal("local leg", ip)
		}
	}
	o.netch.dns = netip.MustParseAddrPort("198.51.100.99:5353")
	if !match(o.udpFilter(), udp, "198.51.100.7", 41000, 53, false) {
		t.Fatal("DNS must precede IP rules")
	}
	o.netch.rules.DNSInScope = true
	if match(o.udpFilter(), udp, "192.168.1.1", 41000, 53, false) || !match(o.udpFilter(), udp, "203.0.113.9", 41000, 53, false) {
		t.Fatal("LAN exemption must precede DNS")
	}
}

func TestProcessOnlyRoutingAndReverseMap(t *testing.T) {
	// Attribute synthetic flows to this test's real parent. No driver or
	// external socket is needed to check classification and reverse mapping.
	id := owner{pid: uint32(os.Getppid()), ep: 17}
	h, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION, false, id.pid)
	if err != nil {
		t.Fatal(err)
	}
	defer windows.CloseHandle(h)
	path, err := processPath(h)
	if err != nil {
		t.Fatal(err)
	}
	o := options{listen: 39179, guard: true}
	o.netch.id = strings.Repeat("b", 32)
	o.netch.bin = `C:\Netch\bin\`
	o.up.server = netip.MustParseAddrPort("203.0.113.9:1080")
	o.netch.rules = netchRules{TCP: true, UDP: true, DNSOnly: true, DNSProxy: true, Intranet: true, Routes: []netchRoute{{Programs: []string{regexp.QuoteMeta(path) + "$"}, TCPPort: 11001, UDPPort: 11002}}, AllDestinations: true, DNSPort: 11003}
	o.netch.rules.DNS = "198.51.100.9:5353"
	o.netch.dns = netip.MustParseAddrPort(o.netch.rules.DNS)
	compileRules(t, &o.netch)
	p := &proxy{cfg: o, links: make(map[tuple]*tcpRoute), peers: make(map[tuple]*tcpRoute)}
	defer p.rules.prune(true)
	p.peerPools[0].next = 1
	p.peerPools[1].next = 1
	for _, v := range []struct{ src, dst string }{
		{"192.0.2.5:45500", "203.0.113.9:1080"},
		{"192.0.2.5:45500", "198.51.100.8:443"},
		{"[2001:db8:a::5]:45500", "[2001:db8:b::6]:443"},
	} {
		flow := tuple{netip.MustParseAddrPort(v.src), netip.MustParseAddrPort(v.dst), tcp}
		for _, pid := range []uint32{4, uint32(os.Getpid())} {
			if d, _ := p.action(owner{pid: pid}, flow); d != direct {
				t.Fatal("self or kernel proxied")
			}
		}
		if d, _ := p.action(owner{}, flow); d != reject {
			t.Fatal("unknown owner passed")
		}
		r, decision := p.mapSYN(flow, 123, id)
		if decision != proxyIt || r.port != 11001 || r.original != flow || r.peer.Addr() != peerIP(flow.dst.Addr().Is6()) {
			t.Fatal("unexpected mapping", r)
		}
		reverse := tuple{netip.AddrPortFrom(r.listenerIP(), o.listen), r.peer, tcp}
		if got, back := p.tcpMapping(reverse); got != r || !back {
			t.Fatal("reply went to another flow")
		}
		flow.proto = udp
		if d, port := p.action(id, flow); d != proxyIt || port != 11002 {
			t.Fatal("UDP route")
		}
		flow.dst = netip.AddrPortFrom(flow.dst.Addr(), 53)
		if d, port := p.action(id, flow); d != proxyIt || port != 11003 {
			t.Fatal("DNS route")
		}
	}
	if p.rules.queries != 1 || len(p.peers) != 3 {
		t.Fatal("process cache or peer reuse")
	}
}
