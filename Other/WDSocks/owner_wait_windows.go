package main

import (
	"sync"
	"sync/atomic"
	"time"
)

// Only uncertain flows leave the ordered NETWORK reader. Copy their bytes
// before the driver can reuse the input, and fence earlier in-batch sends.
type heldPacket struct {
	*datagram
	arrived time.Time
}

type ownerQueue struct {
	mu             sync.Mutex
	flows          map[tuple]chan heldPacket
	active         atomic.Int32
	bytes          budget
	enqueued, full atomic.Int64
}

// The reader calls this first for followers and again only if the head
// needs metadata. A full queue drops the packet, never falls back to direct.
func (w *ownerQueue) hold(p *proxy, b *batch, t tuple, a address, data []byte, start bool) bool {

	w.mu.Lock()
	defer w.mu.Unlock()
	q := w.flows[t]
	if q == nil && !start {
		return false
	}
	if (q == nil && len(w.flows) >= maxPending) || (q != nil && len(q) == cap(q)) {
		w.full.Add(1)
		p.stats.dropped.Add(1)
		return true
	}
	packet := w.bytes.copy(data, a, maxReplyBytes)
	if packet == nil {
		w.full.Add(1)
		p.stats.dropped.Add(1)
		return true
	}
	if q == nil {
		if b.ready == nil {
			b.ready = make(chan struct{})
		}
		if w.flows == nil {
			w.flows = make(map[tuple]chan heldPacket)
		}
		q = make(chan heldPacket, batchSize)
		w.flows[t] = q
		w.active.Add(1)
		p.wg.Add(1)
		go w.drain(p, t, q, b.ready, b.h)
	}
	q <- heldPacket{packet, time.Now()}
	w.enqueued.Add(1)
	return true
}

func (w *ownerQueue) drain(p *proxy, t tuple, q chan heldPacket, ready <-chan struct{}, h uintptr) {
	defer p.wg.Done()
	select {
	case <-ready:
	case <-p.ctx.Done():
	}
	out := batch{d: p.d, h: h}
	var failure error
	for {
		x := <-q
		if failure == nil && p.ctx.Err() == nil {
			out.arrived = x.arrived
			out.settled, out.queuedUDP = false, false
			failure = p.handle(&out, x.addr, x.body)
			if failure == nil && p.ctx.Err() == nil {
				out.countTCP()
				failure = out.flush()
			}
			if failure != nil {
				select {
				case p.ownerFailure <- failure:
				default:
				}
			}
		}
		x.release()
		w.mu.Lock()
		if len(q) == 0 {
			delete(w.flows, t)
			w.active.Add(-1)
			w.mu.Unlock()
			return
		}
		w.mu.Unlock()
	}
}

// Queueing time counts towards the metadata deadline, including followers.
func (b *batch) remaining(limit time.Duration) time.Duration {
	if b.arrived.IsZero() {
		return limit
	}
	return max(0, limit-time.Since(b.arrived))
}
