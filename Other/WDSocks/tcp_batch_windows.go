package main

import (
	"bytes"
	"net/netip"
	"slices"
)

// Coalesce data only on the reflected local leg, only within a single
// received batch. Never hold an ACK or wait for a second packet.
type tcpTail struct {
	route                *tcpRoute
	back                 bool
	start, ipLen, tcpLen int
	inputFlags           uint16
	inputInterface       uint64
}

func (b *batch) finishTCP() {
	if b.tail.route == nil {
		return
	}
	tcpChecksums(b.data[b.tail.start:], b.tail.ipLen, &b.addr[len(b.addr)-1])
	b.tail.route = nil
}

func dataHeader(p []byte, h int) (int, bool) {
	th := int(p[h+12]>>4) * 4
	flags := p[h+13]
	return th, len(p) > h+th && (flags == 0x10 || flags == 0x18) && (h == 20 || p[0]>>4 == 6) && p[h+12]&15 == 0
}

// The route, direction and tuple have already been checked. Only append
// payload, never the unmodified header.
func (b *batch) joinTCP(a address, p []byte, h int) bool {
	th, ok := dataHeader(p, h)
	if !ok || b.tail.ipLen != h || b.tail.tcpLen != th {
		return false
	}
	flags := p[h+13]
	data := len(p) - h - th
	prev := b.data[b.tail.start:]
	// Compare the two input addresses. The queued packet already carries
	// the reflected direction, loopback flag and output interface.
	if len(prev)+data <= 65535 && b.tail.inputFlags == a.Flags &&
		b.tail.inputInterface == le.Uint64(a.Data[:8]) && compatibleSegments(prev, p, h, th) {
		b.data = append(b.data, p[h+th:]...)
		prev = b.data[b.tail.start:]
		if h == 20 {
			be.PutUint16(prev[2:], uint16(len(prev)))
		} else {
			be.PutUint16(prev[4:], uint16(len(prev)-40))
		}
		prev[h+13] = flags
		b.merged++
		if flags == 0x18 {
			b.finishTCP()
		}
		return true
	}
	return false
}

func (b *batch) reflectTCP(a address, p []byte, h int, r *tcpRoute, back bool) {
	if b.tail.route == r && b.tail.back == back && b.joinTCP(a, p, h) {
		return
	}
	b.finishTCP()
	// Only the first header of a merged segment needs rewriting.
	if back {
		rewrite(p, h, r.original.dst, r.original.src)
	} else {
		rewrite(p, h, r.peer, netip.AddrPortFrom(r.listenerIP(), b.listen))
	}
	inputFlags, inputInterface := a.Flags, le.Uint64(a.Data[:8])
	if r.peer.Addr().IsLoopback() {
		if back && r.ingress.Flags&4 == 0 {
			a.Flags &^= 6
			copy(a.Data[:8], r.ingress.Data[:8])
		} else {
			a.Flags |= 6
		}
	} else if a.Flags&4 == 0 {
		a.Flags &^= 2
	}
	th, joinable := dataHeader(p, h)
	if joinable && p[h+13] == 0x10 {
		b.tail = tcpTail{r, back, len(b.data), h, th, inputFlags, inputInterface}
	} else {
		tcpChecksums(p, h, &a)
	}
	b.appendPacket(a, p)
}

func compatibleSegments(prev, next []byte, h, th int) bool {
	return be.Uint32(prev[h+4:])+uint32(len(prev)-h-th) == be.Uint32(next[h+4:]) && sameDataHeaders(prev, next, h, th)
}
func sameDataHeaders(prev, next []byte, h, th int) bool {
	// IP endpoints and ports are fixed by the route and direction.
	if h == 20 {
		if prev[1] != next[1] || be.Uint32(prev[6:]) != be.Uint32(next[6:]) {
			return false
		}
	} else if be.Uint32(prev) != be.Uint32(next) || be.Uint16(prev[6:]) != be.Uint16(next[6:]) {
		return false
	}
	a, b := prev[h:], next[h:]
	return be.Uint32(a[8:]) == be.Uint32(b[8:]) && be.Uint16(a[14:]) == be.Uint16(b[14:]) &&
		bytes.Equal(a[18:th], b[18:th])
}

// Group reflected TCP data only in this receive. A pure ACK, control or
// unhandled packet is a barrier. No segment waits for another receive.
// Keep the receive bytes separate: compacting a later flow in place could
// overwrite an earlier flow that hasn't been emitted yet.
const (
	tcpBatchSize  = 255       // WinDivert 2.2 WINDIVERT_BATCH_MAX
	tcpBatchBytes = 384 << 10 // fits 255 full 1500-byte packets
	tcpGroupSlots = 512
	tcpGroupMask  = tcpGroupSlots - 1
)

type tcpSegment struct {
	a    address
	data []byte
	h    int
	next uint8
}

type tcpGroup struct {
	route       *tcpRoute
	slot        uint16
	first, last uint8
	back        bool
	inverted    bool
}

// Indices are one-based, with zero as the end of each chain or an empty
// table slot. WinDivert permits at most 255 packets in a batch.
type tcpBurst struct {
	inline        bool
	input         []byte
	savedOutput   []byte
	reorderedRuns uint64
	segments      [tcpBatchSize]tcpSegment
	groups        [tcpBatchSize]tcpGroup
	table         [tcpGroupSlots]uint8
	count, used   int
}

func (g *tcpBurst) add(a address, data []byte, h int, r *tcpRoute, back bool) {
	segIdx := uint8(g.count + 1)
	// Route and direction belong to the group, not each packet in it.
	g.segments[g.count] = tcpSegment{a: a, data: data, h: h}
	g.count++

	// The allocated peer walks every port before wrapping. Its low bits
	// spread common batches cheaply. Group identity is still the route and direction.
	slot := int(r.peer.Port()) & tcpGroupMask
	for {
		idx := g.table[slot]
		if idx == 0 {
			grpIdx := uint8(g.used + 1)
			g.groups[g.used] = tcpGroup{
				route: r,
				slot:  uint16(slot),
				first: segIdx,
				last:  segIdx,
				back:  back,
			}
			g.used++
			g.table[slot] = grpIdx
			return
		}
		q := &g.groups[idx-1]
		if q.route == r && q.back == back {
			prev := &g.segments[q.last-1]
			if int32(g.segments[segIdx-1].seq()-prev.seq()) < 0 {
				q.inverted = true
			}
			prev.next = segIdx
			q.last = segIdx
			return
		}
		slot = (slot + 1) & tcpGroupMask
	}
}

func (b *batch) drainTCP() {
	g := b.burst
	if g == nil || g.count == 0 {
		return
	}
	for i := range g.used {
		q := &g.groups[i]
		g.table[q.slot] = 0
		if q.inverted {
			q.first = g.ordered(q.first)
			q.inverted = false
		}
		for idx := q.first; idx != 0; {
			s := &g.segments[idx-1]
			b.reflectTCP(s.a, s.data, s.h, q.route, q.back)
			idx = s.next
		}
	}
	b.finishTCP()
	clear(g.groups[:g.used])
	clear(g.segments[:g.count])
	g.count, g.used = 0, 0
}

func (s *tcpSegment) seq() uint32 {
	return be.Uint32(s.data[s.h+4:])
}

// WinDivert may return a run out of sequence even with one reader.
// Only repair a complete, non-overlapping run in this receive.
func (g *tcpBurst) ordered(first uint8) uint8 {
	// The bounded relative offset fits in 24 signed bits. Keep the
	// one-based segment index in the low byte so sorting touches only
	// this array instead of repeatedly reading scattered TCP headers.
	var indexes [tcpBatchSize]int32
	order := indexes[:0]
	head := &g.segments[first-1]
	base := head.seq()
	th, ok := dataHeader(head.data, head.h)
	if !ok {
		return first
	}
	for i := first; i != 0; {
		s := &g.segments[i-1]
		length, ok := dataHeader(s.data, s.h)
		if !ok || s.h != head.h || length != th ||
			s.a.Flags != head.a.Flags || !bytes.Equal(s.a.Data[:8], head.a.Data[:8]) ||
			!sameDataHeaders(head.data, s.data, head.h, th) {
			return first
		}
		// Signed distances from one origin handle a 32-bit wrap. Reject
		// ambiguous comparisons far outside a single capture buffer.
		delta := int32(s.seq() - base)
		if delta < -tcpBatchBytes || delta > tcpBatchBytes {
			return first
		}
		order = append(order, delta<<8|int32(i))
		i = s.next
	}
	slices.Sort(order)
	for j := 1; j < len(order); j++ {
		a := &g.segments[uint8(order[j-1])-1]
		if int(order[j]>>8)-int(order[j-1]>>8) != len(a.data)-a.h-th {
			return first
		}
	}
	// Commit only after checking all intervals. Until here the arrival
	// chain remains intact, including every duplicate or retransmission.
	for j, i := range order[1:] {
		g.segments[uint8(order[j])-1].next = uint8(i)
	}
	g.segments[uint8(order[len(order)-1])-1].next = 0
	g.reorderedRuns++
	return uint8(order[0])
}
