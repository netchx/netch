package main

import (
	"fmt"
	"net/netip"
	"strings"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

const (
	appLanes       = 8
	replyLanes     = 4
	stripeBands    = 7
	compactBands   = 4
	replyPorts     = 65536 / replyLanes
	networkHandles = 1 + appLanes + replyLanes
)

// Narrow the search by the first port in the right half. Each right
// branch already establishes the lower bound for its leftmost leaf.
func stripeTree(field string, lane, bands int) string {
	groups := appLanes * bands
	start := func(i int) int { return (i*appLanes + lane) * 256 / groups }
	var search func(int, int) string
	search = func(lo, hi int) string {
		if hi-lo == 1 {
			end := (lo*appLanes+lane+1)*256/groups - 1
			if lo == 0 {
				return fmt.Sprintf("(%s>=%d&&%s<=%d)", field, start(0), field, end)
			}
			return fmt.Sprintf("%s<=%d", field, end)
		}
		mid := (lo + hi) / 2
		// Separate ':' from numeric literals in the WinDivert grammar.
		return fmt.Sprintf("(%s<%d?%s : %s)", field, start(mid), search(lo, mid), search(mid, hi))
	}
	return search(0, bands)
}

// Divide the low byte into 56 ranges of four or five ports, then distribute
// adjacent ranges round-robin. Integer division on both endpoints leaves no
// gaps. The port offset follows the IPv4 IHL, even when options change.
func portStripe(lane, bands int, tree bool) string {
	at := func(offset int) string {
		f := fmt.Sprintf("packet[%d]", offset+1)
		// Trees at every IHL exceed the filter compiler's token budget.
		// Use them for plain IPv4 and IPv6. Keep the same stripes for options.
		if tree && (offset == 20 || offset == 40) {
			return stripeTree(f, lane, bands)
		}
		parts := make([]string, 0, bands)
		groups := appLanes * bands
		for i := lane; i < groups; i += appLanes {
			lo, hi := i*256/groups, (i+1)*256/groups-1
			parts = append(parts, fmt.Sprintf("%s>=%d&&%s<=%d", f, lo, f, hi))
		}
		return "(" + strings.Join(parts, "||") + ")"
	}
	// A 40-byte IPv4 header and plain IPv6 share an offset.
	expr := at(40)
	for n := 15; n >= 5; n-- {
		if n != 10 {
			expr = fmt.Sprintf("(ip.HdrLength==%d?%s:%s)", n, at(4*n), expr)
		}
	}
	return expr
}

func (d *divert) compiles(expr string) bool {
	p, err := windows.BytePtrFromString(expr)
	if err != nil {
		return false
	}
	ok, _, _ := d.dll.MustFindProc("WinDivertHelperCompileFilter").Call(uintptr(unsafe.Pointer(p)), 0, 0, 0, 0, 0)
	return ok != 0
}

// Compile the complete plan before capturing traffic. Long CIDR lists can
// exhaust WinDivert's expression limit. Keep the original scope intact.
func (o options) tcpFilters(accept func(string) bool) []string {
	if o.netch.id != "" && !o.netch.rules.TCP {
		return []string{"false", "false"}
	}
	scope := o.filter()
	peerScope := "!loopback and " + scopeFilter(o.listenerPrefixes(), false)
	if o.netch.rules.AllDestinations {
		peerScope = "loopback"
	}
	listener := fmt.Sprintf("tcp and tcp.SrcPort==%d and outbound and %s", o.listen, peerScope)
	app := fmt.Sprintf("tcp and tcp.SrcPort!=%d and %s", o.listen, scope)
	if !o.parallelTCP {
		return []string{listener, app}
	}
	filters := make([]string, 0, replyLanes+appLanes)
	for i := range replyLanes {
		filters = append(filters, fmt.Sprintf("%s and tcp.DstPort>=%d and tcp.DstPort<=%d", listener, i*replyPorts, (i+1)*replyPorts-1))
	}
	// A long CIDR list can leave too little room for the finer stripes.
	// Try wider ranges before giving up parallelism. No handles are open yet.
	for _, f := range filters {
		if !accept(f) {
			return []string{listener, app}
		}
	}
	// At either width, try the smaller linear program before reducing
	// the number of stripes or dropping to the two directional queues.
	for _, plan := range []struct {
		bands int
		tree  bool
	}{{stripeBands, true}, {stripeBands, false}, {compactBands, true}, {compactBands, false}} {
		filters = filters[:replyLanes]
		for i := range appLanes {
			f := app + " and " + portStripe(i, plan.bands, plan.tree)
			if !accept(f) {
				break
			}
			filters = append(filters, f)
		}
		if len(filters) == appLanes+replyLanes {
			return filters
		}
	}
	return []string{listener, app}
}

type tcpPeerPool struct {
	next uint16
	busy map[netip.AddrPort]bool
}

// TIME_WAIT can outlive the closed list and even the previous listener.
// Check Windows on the first SYN of each family and once per full turn.
func (p *proxy) reservePeer(t tuple, listener netip.AddrPort) netip.AddrPort {
	v6 := t.dst.Addr().Is6()
	pool := &p.peerPools[0]
	if v6 {
		pool = &p.peerPools[1]
	}
	for range 1 << 16 {
		if pool.next == 0 {
			data, err := ownerTable(v6, true)
			if err != nil {
				p.fail(err)
				return netip.AddrPort{}
			}
			pool.busy = listenerPeers(data, v6, listener.Port())
		}
		// The odd stride visits every port once and spreads consecutive
		// handshakes across reply lanes regardless of client port spacing.
		port := pool.next*(replyPorts+1) + 1
		pool.next++
		if port == 0 || port == p.cfg.listen || port == t.src.Port() {
			continue
		}
		addr := t.dst.Addr()
		if p.cfg.netch.rules.AllDestinations {
			addr = peerIP(v6)
		}
		peer := netip.AddrPortFrom(addr, port)
		if !pool.busy[peer] && p.peers[tuple{listener, peer, tcp}] == nil {
			return peer
		}
	}
	return netip.AddrPort{}
}

func (r *tcpRoute) listenerIP() netip.Addr {
	if r.peer.Addr().IsLoopback() {
		return r.peer.Addr()
	}
	return r.original.src.Addr()
}
func (r *tcpRoute) matches(t tuple, back bool, listen uint16) bool {
	if !back {
		return t == r.original
	}
	return t.proto == tcp && t.src.Port() == listen && t.src.Addr() == r.listenerIP() && t.dst == r.peer
}

func clientSlot(t tuple) byte {
	src, dst := t.src.Port(), t.dst.Port()
	return byte(src ^ src>>8 ^ dst ^ dst>>8)
}

// A collision only loses a cache hit. Both directions are published while
// the route is active and invalidated under tcpMu before it becomes reusable.
func (p *proxy) setActive(r *tcpRoute, active bool) {
	r.active = active
	a := &p.routeCache[0][clientSlot(r.original)]
	b := &p.routeCache[1][byte(r.peer.Port())]
	if active {
		if r.closed != nil {
			p.closedTCP.Remove(r.closed)
			r.closed = nil
		}
		a.Store(r)
		b.Store(r)
	} else {
		a.CompareAndSwap(r, nil)
		b.CompareAndSwap(r, nil)
		r.last = time.Now()
		r.closed = p.closedTCP.PushBack(r)
		if p.closedTCP.Len() > maxClosedTCP {
			p.removeTCP(p.closedTCP.Front().Value.(*tcpRoute))
		}
	}
}

// Only inactive routes can be removed. Both indexes and the closed list
// change together under tcpMu.
func (p *proxy) removeTCP(r *tcpRoute) {
	if r.closed != nil {
		p.closedTCP.Remove(r.closed)
		r.closed = nil
	}
	delete(p.links, r.original)
	listener := netip.AddrPortFrom(r.listenerIP(), p.cfg.listen)
	delete(p.peers, tuple{listener, r.peer, tcp})
}

func (p *proxy) pruneTCP(now time.Time) {
	p.tcpMu.Lock()
	defer p.tcpMu.Unlock()
	for _, r := range p.links {
		if !r.active && now.Sub(r.last) > 2*time.Minute {
			p.removeTCP(r)
		}
	}
}

func (p *proxy) mapSYN(t tuple, isn uint32, id owner, original ...address) (*tcpRoute, int) {
	d := p.decide(id, t)
	decision, port := d.action, d.info.Port
	if decision != proxyIt && d.info.PID != 0 {
		p.tracker.observe(t, d.info, d.event(), 0)
	}
	if decision == reject {
		return nil, reject
	}
	p.tcpMu.Lock()
	defer p.tcpMu.Unlock()
	old := p.links[t]
	if r := old; r != nil {
		// The TCP table fallback supplies a PID but no endpoint ID.
		same := r.sender.pid == id.pid && (r.sender.ep == id.ep || r.sender.ep == 0 || id.ep == 0)
		if decision == proxyIt && r.closed == nil && r.isn == isn && same && r.port == port {
			if r.sender.ep == 0 {
				r.sender = id
			}
			r.last = time.Now()
			return r, proxyIt
		}
		if r.active {
			// A new incarnation must not take over a worker still draining.
			p.stats.dropped.Add(1)
			return nil, reject
		}
	}
	if decision == direct {
		if old != nil {
			p.removeTCP(old)
		}
		return nil, direct
	}
	if (old == nil || old.closed != nil) && len(p.links)-p.closedTCP.Len() >= maxRoutes {
		p.limits.tcpRejected.Add(1)
		p.stats.dropped.Add(1)
		return nil, reject
	}
	listener := netip.AddrPortFrom(t.src.Addr(), p.cfg.listen)
	// Keep the old peer reserved until the replacement has its own port.
	if p.cfg.netch.rules.AllDestinations {
		listener = netip.AddrPortFrom(peerIP(t.src.Addr().Is6()), p.cfg.listen)
	}
	peer := p.reservePeer(t, listener)
	if !peer.IsValid() {
		p.limits.tcpRejected.Add(1)
		p.stats.dropped.Add(1)
		return nil, reject
	}
	if old != nil {
		p.removeTCP(old)
	}
	r := &tcpRoute{info: d.info, port: port, original: t, peer: peer, sender: id, isn: isn, last: time.Now()}
	if len(original) > 0 {
		r.ingress = original[0]
	}
	p.links[t] = r
	p.peers[tuple{listener, peer, tcp}] = r
	return r, proxyIt
}

func (p *proxy) tcpMapping(t tuple) (*tcpRoute, bool) {
	back := t.src.Port() == p.cfg.listen
	var r *tcpRoute
	if back {
		r = p.routeCache[1][byte(t.dst.Port())].Load()
	} else {
		r = p.routeCache[0][clientSlot(t)].Load()
	}
	if r != nil && r.matches(t, back, p.cfg.listen) {
		return r, back
	}
	p.tcpMu.Lock()
	defer p.tcpMu.Unlock()
	r = p.peers[t]
	back = r != nil
	if !back {
		r = p.links[t]
	}
	if r != nil && !r.active {
		if r.closed != nil {
			p.closedTCP.MoveToBack(r.closed)
		}
		r.last = time.Now()
	}
	return r, back
}
