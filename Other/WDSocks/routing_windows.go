package main

import (
	"errors"
	"net/netip"
	"unsafe"

	"go4.org/netipx"
	"golang.org/x/sys/windows"
)

type ruleRef struct {
	group   int
	pattern string
}
type routeCandidate struct {
	route   *netchRoute
	pattern string
}
type flowDecision struct {
	action    int
	info      flowInfo
	directDNS bool
}

// These addresses are exempted by NF before process and DNS classification.
var privateDestinations = []string{"10.0.0.0/8", "100.64.0.0/10", "169.254.0.0/16", "172.16.0.0/12", "192.0.0.0/24", "192.168.0.0/16", "198.18.0.0/15", "fe80::/10", "fc00::/7"}
var allIPs = []netip.Prefix{netip.MustParsePrefix("0.0.0.0/0"), netip.MustParsePrefix("::/0")}

func compileIPs(raw []string, unrestricted bool) (*netipx.IPSet, error) {
	var b netipx.IPSetBuilder
	if unrestricted && len(raw) == 0 {
		for _, p := range allIPs {
			b.AddPrefix(p)
		}
	}
	for _, s := range raw {
		p, err := netip.ParsePrefix(s)
		if err != nil || p.Addr().Is4In6() {
			return nil, errors.New("invalid route CIDR")
		}
		b.AddPrefix(p)
	}
	return b.IPSet()
}

func (r *netchRules) prepare() error {
	for i := range r.Routes {
		g := &r.Routes[i]
		var err error
		if g.include, err = compileIPs(g.Include, true); err != nil {
			return err
		}
		if g.exclude, err = compileIPs(g.Exclude, false); err != nil {
			return err
		}
	}
	return nil
}

func (n *netchSession) classify(h windows.Handle, path string) (processRule, error) {
	r := processRule{handle: h, path: path}
	if n.excludes(path) {
		r.bypass = "Netch"
		return r, nil
	}
	name, err := windows.UTF16PtrFromString(path)
	if err != nil {
		return r, err
	}
	m := n.matcher
	indices := make([]int32, len(n.rules.Routes)+1)
	var parents uintptr
	var parent []uint16
	if n.rules.Parent {
		parents = 1
		parent = make([]uint16, 32768)
	}
	count, _, _ := m.match.Call(m.set, uintptr(h), uintptr(unsafe.Pointer(name)), parents, uintptr(unsafe.Pointer(&indices[0])), uintptr(len(indices)), uintptr(unsafe.Pointer(unsafe.SliceData(parent))), uintptr(len(parent)))
	if count > uintptr(len(indices)) {
		return r, errors.New("unknown process or parent")
	}
	if parents == 1 {
		r.parent = windows.UTF16ToString(parent)
	}
	for _, index := range indices[:count] {
		if index < 0 || int(index) >= len(m.entries) {
			return r, errors.New("bad rule index")
		}
		ref := m.entries[index]
		if ref.group == 0 {
			r.bypass = ref.pattern
			return r, nil
		}
		r.candidates = append(r.candidates, routeCandidate{&n.rules.Routes[ref.group-1], ref.pattern})
	}
	if len(r.candidates) != 0 || (n.dns.IsValid() && !n.rules.DNSOnly) {
		r.scope = r.protection(n.rules)
		r.selected = len(r.scope.TCP)+len(r.scope.UDP)+len(r.scope.DNS) > 0
	}
	return r, nil
}

func (r netchRules) baseSet() *netipx.IPSet {
	var b netipx.IPSetBuilder
	for _, p := range allIPs {
		b.AddPrefix(p)
	}
	if !r.Intranet {
		for _, s := range privateDestinations {
			b.RemovePrefix(netip.MustParsePrefix(s))
		}
	}
	// The guard uses the WFP loopback flag, avoiding 136 redundant CIDRs.
	set, _ := b.IPSet()
	return set
}

// Resolve a union only *after* applying per-group exclusions, first-match
// priority and direct routes. A later group cannot claim an earlier bypass.
func (r processRule) protection(s netchRules) guardScope {
	scope := guardScope{Loopback: s.Loopback}
	var rest, tcpSet, udpSet netipx.IPSetBuilder
	base := s.baseSet()
	if s.DNS != "" && (!s.DNSOnly || len(r.candidates) > 0) && r.bypass == "" {
		scope.DNS = base.Prefixes()
	}
	rest.AddSet(base)
	for _, c := range r.candidates {
		g := c.route
		rest.RemoveSet(g.exclude)
		available, _ := rest.IPSet()
		var group netipx.IPSetBuilder
		group.AddSet(available)
		group.Intersect(g.include)
		covered, _ := group.IPSet()
		rest.RemoveSet(covered)
		if s.TCP && !g.TCPDirect {
			tcpSet.AddSet(covered)
		}
		if s.UDP && !g.UDPDirect {
			udpSet.AddSet(covered)
		}
	}
	tcpIPs, _ := tcpSet.IPSet()
	udpIPs, _ := udpSet.IPSet()
	scope.TCP = tcpIPs.Prefixes()
	scope.UDP = udpIPs.Prefixes()
	return scope
}

func (r processRule) decide(pid uint32, t tuple, s netchRules) flowDecision {
	ip := t.dst.Addr().Unmap()
	d := flowDecision{action: direct, info: flowInfo{PID: pid, Path: r.path, Parent: r.parent, Pattern: r.bypass, Source: "Process.Unmatched"}}
	if r.bypass != "" {
		d.info.Source = "Process.Bypass"
		if r.parent != "" {
			d.info.Source = "Parent.Bypass"
		}
		return d
	}
	if (!s.Loopback && ip.IsLoopback()) || (!s.Intranet && intranetSet.Contains(ip)) {
		d.info.Source = "IP.Bypass"
		return d
	}
	if t.proto == udp && t.dst.Port() == 53 {
		d.info.Source = "DNS.Direct"
		if s.DNS != "" && (!s.DNSOnly || len(r.candidates) > 0) {
			d.action = proxyIt
			d.directDNS = !s.DNSProxy
			d.info.Pattern = "DNS"
			if s.DNSProxy {
				d.info.Port = s.DNSPort
				d.info.Source = "DNS.Proxy"
			}
		}
		return d
	}
	if t.proto == tcp && !s.TCP || t.proto == udp && !s.UDP {
		return d
	}
	for _, c := range r.candidates {
		g := c.route
		if g.exclude.Contains(ip) {
			d.info.Source = "IP.Bypass"
			d.info.Pattern = matchingIP(g.Exclude, ip)
			return d
		}
		if !g.include.Contains(ip) {
			d.info.Source = "IP.Handle"
			d.info.Pattern = "!HandleIPs"
			continue
		}
		d.info.ModeID = g.ModeID
		d.info.Pattern = c.pattern
		d.info.Source = "Process.Handle"
		if r.parent != "" {
			d.info.Source = "Parent.Handle"
		}
		if t.proto == tcp {
			if g.TCPDirect {
				d.info.Source = "TCP.Direct"
				return d
			}
			d.info.Port = g.TCPPort
		} else {
			if g.UDPDirect {
				d.info.Source = "UDP.Direct"
				return d
			}
			d.info.Port = g.UDPPort
		}
		d.action = proxyIt
		return d
	}
	return d
}

var intranetSet, _ = compileIPs(privateDestinations, false)

func matchingIP(list []string, ip netip.Addr) string {
	for _, s := range list {
		if prefix, err := netip.ParsePrefix(s); err == nil && prefix.Contains(ip) {
			return s
		}
	}
	return ""
}

// Unknown ownership must fail closed for any potentially selected path.
// Disabled protocols and destinations outside every candidate need no owner.
func (p *proxy) mayRedirect(t tuple) bool {
	if p.cfg.netch.id == "" {
		return true
	}
	p.rules.RLock()
	defer p.rules.RUnlock()
	n := p.rules.current
	if n == nil {
		n = &p.cfg.netch
	}
	r := n.rules
	if r.Routes == nil {
		return true // missing policy can never prove an exemption
	}
	ip := t.dst.Addr().Unmap()
	if (!r.Loopback && ip.IsLoopback()) || (!r.Intranet && intranetSet.Contains(ip)) {
		return false
	}
	if t.proto == udp && t.dst.Port() == 53 {
		return r.DNS != "" && (!r.DNSOnly || len(r.Routes) > 0)
	}
	if t.proto == tcp && !r.TCP || t.proto == udp && !r.UDP {
		return false
	}
	for _, g := range r.Routes {
		if t.proto == tcp && g.TCPDirect || t.proto == udp && g.UDPDirect {
			continue
		}
		if g.include == nil || g.exclude == nil || g.include.Contains(ip) && !g.exclude.Contains(ip) {
			return true
		}
	}
	return false
}
