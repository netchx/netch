package main

import (
	"net/netip"
	"sync"
	"sync/atomic"
	"time"
)

const tcp = 6
const udp = 17

type tuple struct {
	src, dst netip.AddrPort
	proto    byte
}

func parse(b []byte) (tuple, int, bool) {
	var z tuple
	if len(b) < 28 {
		return z, 0, false
	}
	var n, h int
	var proto byte
	switch b[0] >> 4 {
	case 4:
		n = 4
		h = int(b[0]&15) * 4
		proto = b[9]
		if h < 20 || int(be.Uint16(b[2:])) != len(b) || be.Uint16(b[6:])&0x3fff != 0 {
			return z, 0, false
		}
	case 6:
		n = 16
		h = 40
		proto = b[6]
		if int(be.Uint16(b[4:]))+40 != len(b) {
			return z, 0, false
		}
	default:
		return z, 0, false
	}
	if len(b) < h+8 {
		return z, 0, false
	}
	switch proto {
	case tcp:
		if len(b) < h+20 || b[h+12]>>4 < 5 || int(b[h+12]>>4)*4+h > len(b) {
			return z, 0, false
		}
	case udp:
		if int(be.Uint16(b[h+4:])) != len(b)-h {
			return z, 0, false
		}
	default:
		return z, 0, false
	}
	offset := 12
	if n == 16 {
		offset = 8
	}
	a, _ := netip.AddrFromSlice(b[offset : offset+n])
	r, _ := netip.AddrFromSlice(b[offset+n : offset+2*n])
	return tuple{netip.AddrPortFrom(a, be.Uint16(b[h:])), netip.AddrPortFrom(r, be.Uint16(b[h+2:])), proto}, h, true
}
func rewrite(b []byte, h int, src, dst netip.AddrPort) {
	off := 12
	if src.Addr().Is6() {
		off = 8
	}
	copy(b[off:], src.Addr().AsSlice())
	copy(b[off+src.Addr().BitLen()/8:], dst.Addr().AsSlice())
	be.PutUint16(b[h:], src.Port())
	be.PutUint16(b[h+2:], dst.Port())
}
func reply(t tuple, p []byte) []byte { return makeReply(nil, t, p) }
func makeReply(buf []byte, t tuple, p []byte) []byte {
	h := 20
	if t.src.Addr().Is6() {
		h = 40
	}
	if len(p) > 65535-h-8 {
		return nil
	}
	size := h + 8 + len(p)
	if cap(buf) < size {
		buf = make([]byte, size)
	}
	b := buf[:size]
	clear(b[:h+8])
	if h == 20 {
		b[0] = 0x45
		be.PutUint16(b[2:], uint16(len(b)))
		b[8] = 64
		b[9] = udp
	} else {
		b[0] = 0x60
		be.PutUint16(b[4:], uint16(len(b)-40))
		b[6] = udp
		b[7] = 64
	}
	rewrite(b, h, t.dst, t.src)
	be.PutUint16(b[h+4:], uint16(len(p)+8))
	copy(b[h+8:], p)
	return b
}
func addr16(b []byte) netip.Addr {
	var a [16]byte
	for i := range a {
		a[i] = b[15-i]
	}
	return netip.AddrFrom16(a).Unmap()
}

type owner struct {
	pid uint32
	ep  uint64
}
type event struct {
	tuple
	owner
	kind  byte
	stamp int64
	at    time.Time
}

func decode(a address) event {
	b := a.Data[:]
	local := netip.AddrPortFrom(addr16(b[20:36]), le.Uint16(b[52:]))
	remote := netip.AddrPortFrom(addr16(b[36:52]), le.Uint16(b[54:]))
	return event{tuple{local, remote, b[56]}, owner{le.Uint32(b[16:]), le.Uint64(b)}, a.Event, a.Stamp, time.Now()}
}

const (
	flowEstablished = 1
	flowDeleted     = 2
	socketBind      = 3
	socketConnect   = 4
	socketClose     = 7
	restoredUDP     = 8 // internal connected endpoint recovered through ALE
	passedUDP       = 9 // first direct send for this socket and destination
)

type index [64]portBucket

func (x *index) bucket(port uint16) *portBucket { return &x[int(port)%len(x)] }

// Small histories stay flat. For a busy port only its socket-wide
// events and the requested destination can affect ownership.
const portIndexThreshold = 8

type portIndex struct {
	socket []int
	target map[netip.AddrPort][]int
}

func (pi *portIndex) add(i int, m event) {
	if m.kind == socketBind || m.kind == socketClose {
		pi.socket = append(pi.socket, i)
	} else {
		pi.target[m.dst] = append(pi.target[m.dst], i)
	}
}
func (x *portBucket) reindex(k uint16) {
	entries := x.ports[k]
	if len(entries) <= portIndexThreshold {
		delete(x.indexed, k)
		return
	}
	if x.indexed == nil {
		x.indexed = make(map[uint16]*portIndex)
	}
	pi := &portIndex{target: make(map[netip.AddrPort][]int)}
	for i, m := range entries {
		pi.add(i, m)
	}
	x.indexed[k] = pi
}

// Writers append or replace slices. Only direct receipt timestamps can
// change in place. Readers outside the lock skip those rows by kind.
type eventView struct {
	rows           []event
	socket, target []int
	indexed        bool
}

func (x *portBucket) view(t tuple) eventView {
	k := t.src.Port()
	v := eventView{rows: x.ports[k]}
	if pi := x.indexed[k]; pi != nil {
		v.socket, v.target, v.indexed = pi.socket, pi.target[t.dst], true
	}
	return v
}
func (v *eventView) len() int {
	if !v.indexed {
		return len(v.rows)
	}
	return len(v.socket) + len(v.target)
}
func (v *eventView) pos(i int) int {
	if !v.indexed {
		return i
	}
	if i < len(v.socket) {
		return v.socket[i]
	}
	return v.target[i-len(v.socket)]
}

type portBucket struct {
	indexed map[uint16]*portIndex
	closes  map[uint16]time.Time
	twins   map[tuple]directTwin
	sync.RWMutex
	ports      map[uint16][]event
	binding    map[uint16]uint64
	seq        uint64
	generation atomic.Uint64
	changed    chan struct{}
}

func (x *index) observe(_ *batch, a address, _ []byte) error {
	m := decode(a)
	if m.proto == udp {
		// An inbound flow can belong to a receiver that never sent anything.
		switch m.kind {
		case flowEstablished, flowDeleted, socketConnect:
			if a.Flags&2 == 0 {
				return nil
			}
		case socketBind:
			// WinDivert reports the IPv4 wildcard as 16 zero bytes too.
			if m.src.Addr().IsUnspecified() && a.Flags&16 == 0 {
				m.src = netip.AddrPortFrom(netip.IPv4Unspecified(), m.src.Port())
			}
		case socketClose:
		default:
			return nil
		}
	}
	x.record(m)
	return nil
}

func (idx *index) record(m event) {
	k := m.src.Port()
	x := idx.bucket(k)
	x.Lock()
	defer x.Unlock()
	x.appendEvent(m)
}
func (x *portBucket) appendEvent(m event) {
	k := m.src.Port()
	if x.ports == nil {
		x.ports = make(map[uint16][]event)
	}
	if m.proto == udp && (m.kind == socketBind || m.kind == socketClose) {
		if x.binding == nil {
			x.binding = make(map[uint16]uint64)
		}
		x.seq++
		x.binding[k] = x.seq
	}
	x.ports[k] = append(x.ports[k], m)
	if m.kind == socketClose || m.kind == flowDeleted {
		if x.closes == nil {
			x.closes = make(map[uint16]time.Time)
		}
		if at, ok := x.closes[k]; !ok || m.at.Before(at) {
			x.closes[k] = m.at
		}
	}
	if pi := x.indexed[k]; pi != nil {
		pi.add(len(x.ports[k])-1, m)
	} else if len(x.ports[k]) > portIndexThreshold {
		x.reindex(k)
	}
	x.generation.Add(1)
	if x.changed != nil {
		close(x.changed)
		x.changed = nil
	}
}

func ended(m, c event, stamp int64) bool {
	return c.owner == m.owner && c.proto == m.proto && c.stamp >= m.stamp && c.stamp <= stamp &&
		(c.kind == socketClose || c.kind == flowDeleted && m.kind != socketBind && m.tuple == c.tuple)
}

type ownership struct {
	owner
	ambiguous, shared, bindConflict bool
	revision, generation            uint64
}

func (m *event) activeFor(t tuple, stamp int64, v eventView) bool {
	if m.proto != t.proto || m.stamp > stamp || m.pid == 0 {
		return false
	}
	if m.kind != socketBind && m.kind != flowEstablished && m.kind != socketConnect && m.kind != restoredUDP && m.kind != passedUDP {
		return false
	}
	if m.src.Addr() != t.src.Addr() && (!m.src.Addr().IsUnspecified() || (t.proto == udp && m.src.Addr().Is4() != t.src.Addr().Is4())) {
		return false
	}
	if m.kind != socketBind && m.dst != t.dst {
		return false
	}
	for i := range v.len() {
		c := &v.rows[v.pos(i)]
		// Don't copy unrelated events (including mutable direct receipts).
		if (c.kind == socketClose || c.kind == flowDeleted) && ended(*m, *c, stamp) {
			return false
		}
	}
	return true
}

func (idx *index) lookup(t tuple, stamp int64) ownership {
	return idx.lookupAt(t, stamp, nil)
}

// Per reader, cache only positive, exclusive ownership. The PID rule
// and the socket's liveness are still checked on the normal path.
type udpSenderHint struct {
	flow  tuple
	since int64
	who   ownership
}

func (h *udpSenderHint) lookup(idx *index, t tuple, stamp int64) ownership {
	if h.flow == t && stamp >= h.since && idx.bucket(t.src.Port()).generation.Load() == h.who.generation {
		return h.who
	}
	return idx.lookupAt(t, stamp, h)
}

func (idx *index) lookupAt(t tuple, stamp int64, hint *udpSenderHint) ownership {
	k := t.src.Port()
	x := idx.bucket(k)
	x.RLock()
	entries := x.view(t)
	result := ownership{revision: x.binding[k], generation: x.generation.Load()}
	x.RUnlock()
	var bound owner
	for i := range entries.len() {
		m := &entries.rows[entries.pos(i)]
		if m.kind == passedUDP {
			continue
		}
		// A future CONNECT or CLOSE can change a later lookup without a
		// generation change, even if we already have a valid owner now.
		if m.stamp > stamp {
			hint = nil
			continue
		}
		if !m.activeFor(t, stamp, entries) {
			continue
		}
		if m.kind == socketBind {
			if bound.pid != 0 && bound != m.owner {
				if t.proto == tcp && bound.pid != m.pid {
					result.bindConflict = true
				}
				result.shared = true
			}
			bound = m.owner
			continue
		}
		// CONNECT and FLOW for the same endpoint are one sender. Different
		// UDP sockets in the same process can still share a five-tuple.
		if result.pid != 0 && (result.pid != m.pid || (t.proto == udp && result.owner != m.owner)) {
			return ownership{ambiguous: true}
		}
		result.owner = m.owner
	}
	if bound.pid != 0 && result.pid != 0 && result.owner != bound {
		if t.proto == tcp && result.pid != bound.pid {
			result.bindConflict = true
		}
		result.shared = true
	}
	result.ambiguous = result.bindConflict
	if hint != nil && result.pid != 0 && !result.shared && !result.ambiguous {
		*hint = udpSenderHint{t, stamp, result}
	}
	return result
}

func (x *index) resolve(t tuple, stamp int64) ownership {
	found := x.lookup(t, stamp)
	if found.pid != 0 || found.ambiguous {
		return found
	}
	return x.waitOwner(t, stamp, found, 25*time.Millisecond, nil)
}

func (x *index) waitOwner(t tuple, stamp int64, found ownership, limit time.Duration, done <-chan struct{}) ownership {
	if limit <= 0 {
		return x.lookup(t, stamp)
	}
	// NETWORK may beat the SOCKET reader. Wake on metadata, not a 1 ms
	// sleep on the single packet reader. Re-check under lock to avoid a lost wake.
	b := x.bucket(t.src.Port())
	deadline := time.Now().Add(limit)
	timeout := time.NewTimer(limit)
	defer timeout.Stop()
	for time.Now().Before(deadline) {
		b.Lock()
		if b.generation.Load() == found.generation {
			if b.changed == nil {
				b.changed = make(chan struct{})
			}
			changed := b.changed
			b.Unlock()
			select {
			case <-changed:
			case <-done:
				return ownership{}
			case <-timeout.C:
				return x.lookup(t, stamp)
			}
		} else {
			b.Unlock()
		}
		found = x.lookup(t, stamp)
		if found.pid != 0 || found.ambiguous {
			return found
		}
	}
	return found
}
func (idx *index) prune() {
	cutoff := time.Now().Add(-5 * time.Second)
	for i := range idx {
		idx[i].prune(cutoff)
	}
}
func (x *portBucket) prune(cutoff time.Time) {
	x.Lock()
	defer x.Unlock()
	// Only a close older than the grace period can make history obsolete.
	// Its greatest timestamp also covers earlier closes of the same key.
	type socketKey struct {
		owner
		proto byte
	}
	type flowKey struct {
		owner
		tuple
	}
	for k, first := range x.closes {
		if !first.Before(cutoff) {
			continue
		}
		sockets := make(map[socketKey]int64)
		flows := make(map[flowKey]int64)
		entries := x.ports[k]
		for _, m := range entries {
			if !m.at.Before(cutoff) {
				continue
			}
			switch m.kind {
			case socketClose:
				key := socketKey{m.owner, m.proto}
				if prev, ok := sockets[key]; !ok || prev < m.stamp {
					sockets[key] = m.stamp
				}
			case flowDeleted:
				key := flowKey{m.owner, m.tuple}
				if prev, ok := flows[key]; !ok || prev < m.stamp {
					flows[key] = m.stamp
				}
			}
		}
		delete(x.closes, k)
		var keep []event
		for _, m := range entries {
			s, closed := sockets[socketKey{m.owner, m.proto}]
			f, deleted := flows[flowKey{m.owner, m.tuple}]
			if closed && m.stamp <= s || deleted && m.kind != socketBind && m.stamp <= f {
				if m.pid == 4 && m.proto == udp {
					if twin, ok := x.twins[m.tuple]; ok && twin.system == m.owner && twin.start == m.stamp {
						delete(x.twins, m.tuple)
					}
				}
				continue
			}
			if m.kind == socketClose || m.kind == flowDeleted {
				if at, ok := x.closes[k]; !ok || m.at.Before(at) {
					x.closes[k] = m.at
				}
			}
			keep = append(keep, m)
		}
		x.generation.Add(1)
		if len(keep) == 0 {
			delete(x.ports, k)
			delete(x.binding, k)
		} else {
			x.ports[k] = keep
		}
		x.reindex(k)
	}
}
