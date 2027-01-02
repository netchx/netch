package main

import (
	"net/netip"
	"sync/atomic"
)

const (
	maxPending      = 256 // per protocol, including the 32 shared handshake slots
	maxTCP          = 512
	maxRoutes       = 8192  // handshakes and active TCP routes
	maxClosedTCP    = 16384 // one default Windows dynamic port range
	maxAssociations = 512
	maxSendBytes    = 16 << 20
	maxReplyBytes   = 8 << 20
	maxFlowBytes    = 1 << 20
)

type budget struct {
	used atomic.Int64
	peak atomic.Int64
}

func (b *budget) take(n, limit int64) bool {
	for {
		prev := b.used.Load()
		if prev+n > limit {
			return false
		}
		if b.used.CompareAndSwap(prev, prev+n) {
			for old := b.peak.Load(); old < prev+n && !b.peak.CompareAndSwap(old, prev+n); old = b.peak.Load() {
			}
			return true
		}
	}
}

type limits struct {
	tcp, pendingTCP, pendingUDP                   budget
	send, reply                                   budget
	tcpRejected, udpRejected, sendFull, replyFull atomic.Int64
}

// Charge the retained payload buffer (at least one 2 KiB slab), including
// a datagram blocked on a channel. Large packets get exact-size storage.
func (b *budget) copy(body []byte, addr address, limit int64) *datagram {
	if !b.take(int64(max(2048, len(body))), limit) {
		return nil
	}
	q := packetCopy(body, addr)
	q.pool = b
	return q
}

// Include the SOCKS header in the bounded queue buffer. The writer
// retains ownership through Write instead of copying each payload again.
func (b *budget) udpRequest(body []byte, a address, dst netip.AddrPort) *datagram {
	size := len(body) + 6 + dst.Addr().BitLen()/8
	if !b.take(int64(max(size, 2048)), maxSendBytes) {
		return nil
	}
	q := takePacket(size, a)
	q.pool = b
	clear(q.body[:3])
	head := appendAddr(q.body[:3], dst)
	copy(q.body[len(head):], body)
	return q
}

func (q *datagram) attach(flow *budget) bool {
	if !flow.take(int64(cap(q.body)), maxFlowBytes) {
		return false
	}
	q.flow = flow
	return true
}
