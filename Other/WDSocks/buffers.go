package main

import (
	"io"
	"runtime/debug"
	"sync"
	"sync/atomic"
	"time"
)

// Avoid allocating two fresh stream buffers per connection. The wrappers
// keep io.CopyBuffer from dispatching to TCPConn's own allocating path.
var streamBuffers = sync.Pool{New: func() any { return new([32 << 10]byte) }}

func copyStream(dst io.Writer, src io.Reader) error {
	b := streamBuffers.Get().(*[32 << 10]byte)
	defer streamBuffers.Put(b)
	_, err := io.CopyBuffer(struct{ io.Writer }{dst}, struct{ io.Reader }{src}, b[:])
	return err
}

// Keep the full UDP size for long datagrams. Do not keep hundreds of
// large buffers after a wave of short-lived associations.
var reads = make(chan *[65535]byte, 16)

func takeRead() *[65535]byte {
	select {
	case b := <-reads:
		return b
	default:
		return new([65535]byte)
	}
}
func putRead(b *[65535]byte) {
	select {
	case reads <- b:
	default:
	}
}

var smallPackets = sync.Pool{New: func() any { return &datagram{body: make([]byte, 0, 2048)} }}

func takePacket(size int, a address) *datagram {
	if size > 2048 {
		return &datagram{body: make([]byte, size), addr: a}
	}
	q := smallPackets.Get().(*datagram)
	q.addr = a
	q.body = q.body[:size]
	return q
}
func packetCopy(b []byte, a address) *datagram {
	q := takePacket(len(b), a)
	copy(q.body, b)
	return q
}
func (q *datagram) release() {
	if q.pool != nil {
		q.pool.used.Add(-int64(cap(q.body)))
		q.pool = nil
	}
	if q.flow != nil {
		q.flow.used.Add(-int64(cap(q.body)))
		q.flow = nil
	}
	if cap(q.body) <= 2048 {
		smallPackets.Put(q)
	}
}

// Only request scavenging after a high-concurrency wave fully drains.
// A running relay, including a pending handshake, cancels the idle period.
type activity struct {
	active   atomic.Int64
	burst    atomic.Bool
	reclaims atomic.Int64
}

func (a *activity) begin() {
	if a.active.Add(1) >= 64 {
		a.burst.Store(true)
	}
}
func (a *activity) end() { a.active.Add(-1) }
func (a *activity) scavenge() {
	if a.active.Load() == 0 && a.burst.CompareAndSwap(true, false) {
	drain:
		for {
			select {
			case <-reads:
			default:
				break drain
			}
		}
		debug.FreeOSMemory()
		a.reclaims.Add(1)
	}
}

const idlePoll = 5 * time.Second
