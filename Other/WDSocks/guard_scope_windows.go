package main

import (
	"encoding/binary"
	"net/netip"
	"slices"
	"strings"

	"github.com/tailscale/wf"
	"go4.org/netipx"
)

// guardScope describes the exact destination sets a guarded process must not
// reach directly while WDSocks is offline or handing off. DNS applies solely
// to UDP port 53; UDP excludes port 53; TCP covers all ports.
type guardScope struct {
	TCP      []netip.Prefix `json:"tcp,omitempty"`
	UDP      []netip.Prefix `json:"udp,omitempty"`
	DNS      []netip.Prefix `json:"dns,omitempty"`
	Loopback bool           `json:"loopback,omitempty"`
}

func normalizeGuardPrefixes(in []netip.Prefix) []netip.Prefix {
	if len(in) == 0 {
		return nil
	}
	var b netipx.IPSetBuilder
	for _, p := range in {
		if !p.IsValid() {
			continue
		}
		b.AddPrefix(p.Masked())
	}
	set, err := b.IPSet()
	if err != nil {
		return nil
	}
	out := set.Prefixes()
	if len(out) == 0 {
		return nil
	}
	return out
}

func (s guardScope) normalize() guardScope {
	return guardScope{
		TCP:      normalizeGuardPrefixes(s.TCP),
		UDP:      normalizeGuardPrefixes(s.UDP),
		DNS:      normalizeGuardPrefixes(s.DNS),
		Loopback: s.Loopback,
	}
}

func (s guardScope) empty() bool {
	return len(s.TCP) == 0 && len(s.UDP) == 0 && len(s.DNS) == 0
}

func (s guardScope) equal(other guardScope) bool {
	a, b := s.normalize(), other.normalize()
	return a.Loopback == b.Loopback &&
		slices.Equal(a.TCP, b.TCP) &&
		slices.Equal(a.UDP, b.UDP) &&
		slices.Equal(a.DNS, b.DNS)
}

func (s guardScope) canonicalKey() string {
	n := s.normalize()
	var buf strings.Builder
	buf.Grow(1 + 12 + (len(n.TCP)+len(n.UDP)+len(n.DNS))*8)
	if n.Loopback {
		buf.WriteByte(1)
	} else {
		buf.WriteByte(0)
	}
	writeList := func(list []netip.Prefix) {
		var hdr [4]byte
		binary.LittleEndian.PutUint32(hdr[:], uint32(len(list)))
		buf.Write(hdr[:])
		for _, p := range list {
			addr := p.Addr()
			if addr.Is4() {
				buf.WriteByte(4)
				buf.WriteByte(byte(p.Bits()))
				a := addr.As4()
				buf.Write(a[:])
			} else {
				buf.WriteByte(6)
				buf.WriteByte(byte(p.Bits()))
				a := addr.As16()
				buf.Write(a[:])
			}
		}
	}
	writeList(n.TCP)
	writeList(n.UDP)
	writeList(n.DNS)
	return buf.String()
}

func nonNetchGuardScope(prefixes []netip.Prefix) guardScope {
	norm := normalizeGuardPrefixes(prefixes)
	if len(norm) == 0 {
		return guardScope{}
	}
	return guardScope{
		TCP:      norm,
		UDP:      norm,
		DNS:      norm,
		Loopback: false,
	}
}

func (o options) effectiveGuardScope(scope guardScope) guardScope {
	norm := scope.normalize()
	if !norm.empty() {
		return norm
	}
	if o.netch.id != "" {
		// Direct or exempted Netch processes intentionally carry an empty scope.
		return guardScope{}
	}
	return nonNetchGuardScope(o.prefixes)
}

type guardScopeTable struct {
	scopes []guardScope
	index  map[string]int
}

func (t *guardScopeTable) add(s guardScope) (int, bool) {
	norm := s.normalize()
	if norm.empty() {
		return -1, false
	}
	key := norm.canonicalKey()
	if idx, ok := t.index[key]; ok {
		return idx, true
	}
	if t.index == nil {
		t.index = make(map[string]int)
	}
	idx := len(t.scopes)
	t.scopes = append(t.scopes, norm)
	t.index[key] = idx
	return idx, true
}

func unionGuardPrefixes(a, b []netip.Prefix) []netip.Prefix {
	if len(a) == 0 {
		return normalizeGuardPrefixes(b)
	}
	if len(b) == 0 {
		return normalizeGuardPrefixes(a)
	}
	var set netipx.IPSetBuilder
	for _, p := range a {
		if p.IsValid() {
			set.AddPrefix(p.Masked())
		}
	}
	for _, p := range b {
		if p.IsValid() {
			set.AddPrefix(p.Masked())
		}
	}
	ips, err := set.IPSet()
	if err != nil {
		return nil
	}
	out := ips.Prefixes()
	if len(out) == 0 {
		return nil
	}
	return out
}

type resolvedGuardTarget struct {
	pid   uint32
	app   string
	scope guardScope
}

type guardBucketKey struct {
	app      string
	loopback bool
	proto    wf.IPProto
	port     uint16
}

// buildGuardRules compiles per-application WFP block rules without widening
// direct routes, exemptions, loopback or UDP/53 beyond each target's scope.
func buildGuardRules(sub wf.SublayerID, targets []resolvedGuardTarget, ports []pidPort, existing bool) []*wf.Rule {
	buckets := make(map[guardBucketKey]*guardScope)
	addBucket := func(k guardBucketKey, s guardScope) {
		if existingBucket, ok := buckets[k]; ok {
			existingBucket.TCP = unionGuardPrefixes(existingBucket.TCP, s.TCP)
			existingBucket.UDP = unionGuardPrefixes(existingBucket.UDP, s.UDP)
			existingBucket.DNS = unionGuardPrefixes(existingBucket.DNS, s.DNS)
			return
		}
		cp := s
		buckets[k] = &cp
	}

	if existing {
		byPID := make(map[uint32][]resolvedGuardTarget, len(targets))
		for _, t := range targets {
			norm := t.scope.normalize()
			if norm.empty() {
				continue
			}
			byPID[t.pid] = append(byPID[t.pid], resolvedGuardTarget{pid: t.pid, app: t.app, scope: norm})
		}
		for _, ep := range ports {
			for _, t := range byPID[ep.pid] {
				var s guardScope
				s.Loopback = t.scope.Loopback
				if ep.proto == wf.IPProtoTCP {
					s.TCP = t.scope.TCP
				} else if ep.proto == wf.IPProtoUDP {
					s.UDP = t.scope.UDP
					s.DNS = t.scope.DNS
				}
				if s.empty() {
					continue
				}
				addBucket(guardBucketKey{app: t.app, loopback: s.Loopback, proto: ep.proto, port: ep.port}, s)
			}
		}
	} else {
		for _, t := range targets {
			norm := t.scope.normalize()
			if norm.empty() {
				continue
			}
			addBucket(guardBucketKey{app: t.app, loopback: norm.Loopback}, norm)
		}
	}

	keys := make([]guardBucketKey, 0, len(buckets))
	for k := range buckets {
		keys = append(keys, k)
	}
	slices.SortFunc(keys, func(a, b guardBucketKey) int {
		if c := strings.Compare(a.app, b.app); c != 0 {
			return c
		}
		if a.loopback != b.loopback {
			if !a.loopback {
				return -1
			}
			return 1
		}
		if a.proto != b.proto {
			if a.proto < b.proto {
				return -1
			}
			return 1
		}
		if a.port != b.port {
			if a.port < b.port {
				return -1
			}
			return 1
		}
		return 0
	})

	var rules []*wf.Rule
	appendRules := func(app string, loopback bool, proto wf.IPProto, localPort uint16, prefixes []netip.Prefix, portCond *wf.Match) {
		for _, network := range prefixes {
			at := wf.LayerALEAuthConnectV4
			if network.Addr().Is6() {
				at = wf.LayerALEAuthConnectV6
			}
			conds := make([]*wf.Match, 0, 6)
			conds = append(conds,
				&wf.Match{Field: wf.FieldALEAppID, Value: app},
				&wf.Match{Field: wf.FieldIPRemoteAddress, Value: network},
				&wf.Match{Field: wf.FieldIPProtocol, Value: proto},
			)
			if !loopback {
				conds = append(conds, &wf.Match{Field: wf.FieldFlags, Op: wf.MatchTypeFlagsNoneSet, Value: wf.ConditionFlagIsLoopback})
			}
			if portCond != nil {
				conds = append(conds, portCond)
			}
			if localPort != 0 {
				conds = append(conds, &wf.Match{Field: wf.FieldIPLocalPort, Value: localPort})
			}
			rules = append(rules, &wf.Rule{
				Name:       "WDSocks handoff",
				Layer:      at,
				Sublayer:   sub,
				Action:     wf.ActionBlock,
				Weight:     1,
				Conditions: conds,
			})
		}
	}

	dnsOnly := &wf.Match{Field: wf.FieldIPRemotePort, Op: wf.MatchTypeEqual, Value: uint16(53)}
	udpExceptDNS := netchDNSException()

	for _, k := range keys {
		scope := buckets[k]
		if len(scope.TCP) > 0 {
			appendRules(k.app, k.loopback, wf.IPProtoTCP, k.port, scope.TCP, nil)
		}
		if len(scope.UDP) > 0 {
			appendRules(k.app, k.loopback, wf.IPProtoUDP, k.port, scope.UDP, udpExceptDNS)
		}
		if len(scope.DNS) > 0 {
			appendRules(k.app, k.loopback, wf.IPProtoUDP, k.port, scope.DNS, dnsOnly)
		}
	}
	return rules
}
