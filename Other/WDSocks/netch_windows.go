package main

import (
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/netip"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"time"
	"unsafe"

	"github.com/tailscale/wf"
	"go4.org/netipx"
	"golang.org/x/sys/windows"
)

const netchGuardPrefix = "Local\\WDSocks-Hold-Netch-"

type netchSession struct {
	id, app, bin, core string
	rules              netchRules
	dns                netip.AddrPort
	matcher            *nativeRules
}

// The main listener is selected by port 0. Other ports are session-local
// Mihomo listeners on IPv4 loopback and must not inherit upstream credentials.
type netchRoute struct {
	Programs, Include, Exclude []string
	TCPPort, UDPPort           uint16
	TCPDirect, UDPDirect       bool
	ModeID                     int
	include, exclude           *netipx.IPSet
}
type netchRules struct {
	Routes                              []netchRoute
	Bypass                              []string
	DNS                                 string
	DNSPort                             uint16
	Parent, AllDestinations, DNSInScope bool
	TCP, UDP, ICMP, Loopback, Intranet  bool
	ICMPDelay                           int
	DNSOnly, DNSProxy, Unmatched        bool
}

func (o options) upstreamFor(port uint16) upstream {
	if port == 0 {
		return o.up
	}
	return upstream{server: netip.AddrPortFrom(netip.MustParseAddr("127.0.0.1"), port)}
}

// The same small driver-independent module is used by the editor, the
// startup process scan and this per-process cache. No calls on cache hits.
type nativeRules struct {
	dll         *windows.DLL
	set         uintptr
	match, free *windows.Proc
	entries     []ruleRef
}

func (m *nativeRules) close() {
	if m.set != 0 {
		m.free.Call(m.set)
	}
	m.dll.Release()
}

func (n *netchSession) compile(dir string) error {
	dll, err := windows.LoadDLL(filepath.Join(dir, "RouteHelper.bin"))
	if err != nil {
		return err
	}
	m := &nativeRules{dll: dll}
	defer func() {
		if n.matcher != m {
			m.close()
		}
	}()
	create, err := dll.FindProc("nr_create")
	if err != nil {
		return err
	}
	add, err := dll.FindProc("nr_add")
	if err != nil {
		return err
	}
	if m.match, err = dll.FindProc("nr_candidates"); err != nil {
		return err
	}
	if m.free, err = dll.FindProc("nr_free"); err != nil {
		return err
	}
	m.set, _, _ = create.Call()
	if m.set == 0 {
		return errors.New("cannot create process rules")
	}
	register := func(patterns []string, group int) error {
		for _, pattern := range patterns {
			p, err := windows.UTF16PtrFromString(pattern)
			if err != nil {
				return err
			}
			ok, _, _ := add.Call(m.set, uintptr(unsafe.Pointer(p)), uintptr(group))
			if ok != 1 {
				return errors.New("invalid process rule")
			}
			m.entries = append(m.entries, ruleRef{group: group, pattern: pattern})
		}
		return nil
	}
	if err := n.rules.prepare(); err != nil {
		return err
	}
	if err := register(n.rules.Bypass, 0); err != nil {
		return err
	}
	for i, route := range n.rules.Routes {
		if err := register(route.Programs, i+1); err != nil {
			return err
		}
	}
	n.matcher = m
	return nil
}

func (n netchSession) route(h windows.Handle, path string) (*netchRoute, error) {
	r, err := n.classify(h, path)
	if err != nil || len(r.candidates) == 0 {
		return nil, err
	}
	return r.candidates[0].route, nil
}

func (o *options) configureNetch(exe string) error {
	n := &o.netch
	n.app = os.Getenv("NETCH_APP")
	n.core = os.Getenv("NETCH_CORE")
	n.bin = filepath.Dir(exe) + string(filepath.Separator)
	_, err := hex.DecodeString(n.id)
	if err != nil || len(n.id) != 32 || !filepath.IsAbs(n.app) ||
		!o.guard || o.dns.IsValid() || o.pid != 0 || o.name != "" || o.path != "" ||
		o.listen == 0 || len(o.prefixes) == 0 {
		return errors.New("invalid Netch session")
	}
	var rules netchRules
	if err := json.Unmarshal([]byte(os.Getenv("NETCH_RULES")), &rules); err != nil || rules.Routes == nil {
		return errors.New("missing Netch rules")
	}
	if rules.ICMP && (rules.ICMPDelay < 0 || rules.ICMPDelay > 60000) {
		return errors.New("invalid ICMP delay")
	}
	n.rules = rules
	n.dns = netip.AddrPort{}
	for _, route := range rules.Routes {
		if route.TCPPort == o.listen || route.UDPPort == o.listen {
			return errors.New("invalid Netch route")
		}
		for _, name := range route.Programs {
			if name == "" {
				return errors.New("invalid process name")
			}
		}
	}
	if rules.DNS != "" {
		n.dns, err = netip.ParseAddrPort(rules.DNS)
		if err != nil || n.dns.Port() == 0 || n.dns.Addr().IsUnspecified() || rules.DNSPort == o.listen {
			return errors.New("invalid Netch DNS endpoint")
		}
	}
	for _, p := range o.prefixes {
		if !rules.AllDestinations && (p.Bits() <= 0 || p.Contains(o.up.server.Addr().Unmap())) {
			return errors.New("invalid Netch scope")
		}
	}
	return nil
}

func (n netchSession) excludes(path string) bool {
	return n.id != "" && (strings.EqualFold(path, n.app) || strings.EqualFold(path, n.core) ||
		len(path) >= len(n.bin) && strings.EqualFold(path[:len(n.bin)], n.bin))
}

func (o options) udpFilter() string {
	if o.netch.id != "" && !o.netch.rules.UDP && !o.netch.dns.IsValid() {
		return "false"
	}
	filter := o.filter() + " and udp"
	if o.netch.dns.IsValid() {
		// NF handles DNS before HandleIPs. This exception is UDP-only.
		if !o.netch.rules.UDP {
			return "outbound and " + o.nonLoopback() + "udp and udp.DstPort == 53"
		}
		if o.netch.rules.DNSInScope {
			return filter
		}
		return "(" + filter + ") or (outbound and " + o.nonLoopback() + "udp and udp.DstPort == 53)"
	}
	if o.netch.id != "" {
		// FilterDNS=false in NF always leaves UDP/53 alone, including unknown owners.
		filter += " and udp.DstPort != 53"
	}
	return filter
}

func netchDNSException() *wf.Match {
	return &wf.Match{Field: wf.FieldIPRemotePort, Op: wf.MatchTypeNotEqual, Value: uint16(53)}
}

func waitForTargets(targets []windows.Handle) {
	for _, h := range targets {
		_, _ = windows.WaitForSingleObject(h, windows.INFINITE)
	}
}

func (o options) udpTarget(dst netip.AddrPort) netip.AddrPort {
	if dst.Port() == 53 && o.netch.dns.IsValid() {
		return o.netch.dns
	}
	return o.destination(dst)
}

// DNS replies must match both the configured server and an outstanding query.
// Each association has one original destination and a single owner goroutine.
type dnsQuery struct {
	id      uint16
	expires time.Time
}
type dnsQueries struct {
	next    uint16
	pending map[uint16]dnsQuery
}

func (q *dnsQueries) send(packet []byte, now time.Time) bool {
	if len(packet) < 12 {
		return false
	}
	if q.pending == nil {
		q.pending = make(map[uint16]dnsQuery)
	}
	for id, x := range q.pending {
		if !x.expires.After(now) {
			delete(q.pending, id)
		}
	}
	if len(q.pending) >= 4096 {
		return false
	}
	for {
		q.next++
		if _, exists := q.pending[q.next]; !exists {
			break
		}
	}
	q.pending[q.next] = dnsQuery{be.Uint16(packet), now.Add(5 * time.Second)}
	be.PutUint16(packet, q.next)
	return true
}
func (q *dnsQueries) receive(packet []byte, now time.Time) bool {
	if len(packet) < 12 {
		return false
	}
	id := be.Uint16(packet)
	x, ok := q.pending[id]
	if !ok {
		return false
	}
	delete(q.pending, id)
	if !x.expires.After(now) {
		return false
	}
	be.PutUint16(packet, x.id)
	return true
}

type trafficWriter struct {
	dst     io.Writer
	total   *atomic.Uint64
	traffic func(int)
}

func (w trafficWriter) Write(b []byte) (int, error) {
	n, err := w.dst.Write(b)
	w.total.Add(uint64(n))
	if w.traffic != nil {
		w.traffic(n)
	}
	return n, err
}

// The reflected leg is entirely local, including on hosts without an
// IPv6 default route. The SOCKS request retains its original destination.
var localPeer4 = netip.MustParseAddr("127.0.0.1")
var localPeer6 = netip.IPv6Loopback()

func peerIP(v6 bool) netip.Addr {
	if v6 {
		return localPeer6
	}
	return localPeer4
}
func (o options) listenerPrefixes() []netip.Prefix {
	if !o.netch.rules.AllDestinations {
		return o.prefixes
	}
	var result []netip.Prefix
	var seen [2]bool
	for _, p := range o.prefixes {
		i := 0
		if p.Addr().Is6() {
			i = 1
		}
		if !seen[i] {
			ip := peerIP(i == 1)
			result = append(result, netip.PrefixFrom(ip, ip.BitLen()))
			seen[i] = true
		}
	}
	return result
}

// Merge adjacent prefixes before compiling WinDivert expressions. A single
// IPv6 exception can otherwise consume 128 separate filter clauses.
func scopeFilter(prefixes []netip.Prefix, metadata bool) string {
	var set netipx.IPSetBuilder
	for _, p := range prefixes {
		set.AddPrefix(p)
	}
	ips, err := set.IPSet()
	if err != nil {
		return "false"
	}
	var parts []string
	for _, span := range ips.Ranges() {
		family, addr := "ip", "ip.DstAddr"
		if span.From().Is6() {
			family, addr = "ipv6", "ipv6.DstAddr"
		}
		if metadata {
			parts = append(parts, fmt.Sprintf("(remoteAddr >= %s and remoteAddr <= %s)", span.From(), span.To()))
			continue
		}
		if span.From().IsUnspecified() && !span.To().Next().IsValid() {
			parts = append(parts, family)
		} else {
			parts = append(parts, fmt.Sprintf("(%s and %s >= %s and %s <= %s)", family, addr, span.From(), addr, span.To()))
		}
	}
	return "(" + strings.Join(parts, " or ") + ")"
}
