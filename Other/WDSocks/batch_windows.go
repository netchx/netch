package main

import (
	"fmt"
	"runtime"
	"slices"
	"sync/atomic"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

var networkStart = time.Now()

const udpWindow = 20 * time.Millisecond

func (d *divert) mixedLoad() bool {
	return d.udpUntil.Load() > time.Since(networkStart).Nanoseconds()
}

const batchSize = 64
const addressSize = uint32(unsafe.Sizeof(address{}))

type ioCounts struct{ packets, calls, multi atomic.Uint64 }

func (c *ioCounts) add(n int) {
	c.calls.Add(1)
	c.packets.Add(uint64(n))
	if n > 1 {
		c.multi.Add(1)
	}
}

// RecvEx packs consecutive IP datagrams without padding.
func splitPackets(data []byte, addrs []address, handle func(address, []byte) error) error {
	for _, a := range addrs {
		if len(data) < 20 {
			return fmt.Errorf("short batch")
		}
		n := int(be.Uint16(data[2:]))
		switch data[0] >> 4 {
		case 4:
			if n < 20 {
				return fmt.Errorf("short IPv4 datagram")
			}
		case 6:
			n = 40 + int(be.Uint16(data[4:]))
		default:
			return fmt.Errorf("unexpected IP version")
		}
		if n > len(data) {
			return fmt.Errorf("truncated datagram in batch")
		}
		if err := handle(a, data[:n:n]); err != nil {
			return err
		}
		data = data[n:]
	}
	if len(data) != 0 {
		return fmt.Errorf("packet/address count mismatch")
	}
	return nil
}

type batch struct {
	sender udpSenderHint
	// WinDivert writes these counts synchronously. Reuse the storage with
	// this batch instead of allocating new output arguments on every call.
	received, addressBytes, sent uint32
	burst                        *tcpBurst
	listen                       uint16
	counts                       [2]uint64
	tail                         tcpTail
	merged                       uint64
	d                            *divert
	h                            uintptr
	data                         []byte
	addr                         []address
	settled                      bool // shared UDP senders need at most one metadata wait per receive batch
	queuedUDP                    bool // only the first accepted datagram refreshes the mixed window
	ready                        chan struct{}
	arrived                      time.Time
	rejectedSYN                  bool // only used by a deferred, single-flow batch
}

// parse has already validated the IP and TCP headers, including IHL.
func (b *batch) passTCP(a address, p []byte, h int) {
	b.finishTCP()
	tcpChecksums(p, h, &a)
	b.appendPacket(a, p)
}

// Build the return packet in its final batch, without a second payload
// copy or a DLL call per datagram. A computed zero UDP checksum is 0xffff.
func (b *batch) appendUDPReply(a address, t tuple, body []byte) bool {
	n := len(b.data)
	b.data = slices.Grow(b.data, len(body)+48)
	pkt := makeReply(b.data[n:], t, body)
	if pkt == nil {
		return false
	}
	if a.Flags&4 == 0 {
		a.Flags &^= 2
	}
	h := 40
	if pkt[0]>>4 == 4 {
		h = 20
	}
	udpChecksums(pkt, h, &a)
	b.data = b.data[:n+len(pkt)]
	b.addr = append(b.addr, a)
	return true
}
func (b *batch) appendPacket(a address, p []byte) {
	b.data = append(b.data, p...)
	b.addr = append(b.addr, a)
}
func (b *batch) countTCP() {
	for dir, n := range b.counts {
		if n > 0 {
			b.d.tcpPackets[dir].Add(n)
			b.counts[dir] = 0
		}
	}
}

func (b *batch) flush() error {
	b.drainTCP()
	b.finishTCP()
	if b.merged != 0 {
		b.d.merged.Add(b.merged)
		b.merged = 0
	}
	if len(b.addr) != 0 {
		b.sent = 0
		ok, _, e := b.d.send.Call(b.h, uintptr(unsafe.Pointer(&b.data[0])), uintptr(len(b.data)), uintptr(unsafe.Pointer(&b.sent)), 0, uintptr(unsafe.Pointer(&b.addr[0])), uintptr(len(b.addr))*uintptr(addressSize), 0)
		if ok == 0 || int(b.sent) != len(b.data) {
			return fmt.Errorf("send batch %d/%d: %w", b.sent, len(b.data), e)
		}
		b.d.tx.add(len(b.addr))
		b.addr = b.addr[:0]
		b.data = b.data[:0]
	}
	if b.ready != nil {
		close(b.ready)
		b.ready = nil
	}
	return nil
}

// Each TCP handle has an ordered reader. SendEx must return
// before the next receive may overwrite its payload or address array.
func (d *divert) network(h uintptr, tcpNetwork bool, callback func(*batch, address, []byte) error) error {
	if !tcpNetwork {
		return d.udpNetwork(h, callback)
	}
	out := newTCPBatch(d, h)
	defer func() { d.reorderedRuns.Add(out.burst.reorderedRuns) }()
	for {
		if err := d.receive(out, callback); err != nil {
			if err == windows.ERROR_NO_DATA {
				return nil
			}
			return err
		}
		out.countTCP()
		if err := out.flush(); err != nil {
			return err
		}
		// Let runnable relay workers proceed without sleeping or waiting
		// for more traffic. The next RecvEx may block in the driver.
		if d.mixedLoad() {
			runtime.Gosched()
		}
	}
}

func newTCPBatch(d *divert, h uintptr) *batch {
	return &batch{d: d, h: h,
		burst: &tcpBurst{},
		addr:  make([]address, 0, tcpBatchSize),
		data:  make([]byte, 0, batchSize<<11),
	}
}
func newBatch(d *divert, h uintptr) *batch {
	return &batch{d: d, h: h, data: make([]byte, 0, batchSize<<11), addr: make([]address, 0, batchSize)}
}

func (b *batch) receiveBuffers() ([]byte, []address) {
	// A single packet borrowed the receive buffer for its synchronous send.
	// Multi-packet receives must again have independent input and output.
	if g := b.burst; g != nil && g.savedOutput != nil {
		b.data, g.savedOutput = g.savedOutput, nil
	}
	limit := batchSize
	buf := b.data[:batchSize<<11]
	if g := b.burst; g != nil {
		// A bulk stream may arrive out of sequence even on a single lane.
		// Keep receive bytes intact until the whole run has been checked.
		// Idle queues and a single mixed stream retain the in-place path.
		active := b.d.tcpActive.Load()
		mixed := b.d.mixedLoad()
		g.inline = active == 0 || (mixed && active == 1)
		if !g.inline {
			if g.input == nil {
				g.input = make([]byte, tcpBatchBytes)
			}
			buf = g.input
			// ACK-heavy lanes rarely use a full data buffer. Always offer
			// at least WINDIVERT_MTU_MAX, including an IPv6 header.
			if b.received > 0 && b.received <= 128 {
				buf = buf[:40+65535]
			}
			if !mixed {
				limit = tcpBatchSize
			}
		}
	}
	addresses := b.addr[:limit]
	b.data = b.data[:0]
	b.addr = addresses[:0]
	b.settled = false
	b.queuedUDP = false
	return buf, addresses
}

// A single packet cannot be reordered or coalesced with siblings. Borrow
// the input only after RecvEx has told us how many packets it contains.
func (b *batch) selectTCPOutput(packets int) {
	if g := b.burst; g != nil && !g.inline && packets == 1 {
		g.inline = true
		g.savedOutput, b.data = b.data, g.input[:0]
	}
}

func (d *divert) receive(out *batch, callback func(*batch, address, []byte) error) error {
	h := out.h
	buf, addresses := out.receiveBuffers()
	handle := func(a address, p []byte) error { return callback(out, a, p) }
	maxAddr := uint32(len(addresses)) * addressSize
	out.received, out.addressBytes = 0, maxAddr
	ok, _, err := d.recvEx.Call(h, uintptr(unsafe.Pointer(&buf[0])), uintptr(len(buf)), uintptr(unsafe.Pointer(&out.received)), 0, uintptr(unsafe.Pointer(&addresses[0])), uintptr(unsafe.Pointer(&out.addressBytes)), 0)
	if ok == 0 {
		if err == windows.ERROR_NO_DATA {
			return err
		}
		return fmt.Errorf("receive batch: %w", err)
	}
	n, size := out.received, out.addressBytes
	if size == 0 || size%addressSize != 0 || size > maxAddr || n > uint32(len(buf)) {
		return fmt.Errorf("invalid receive counts %d/%d", size, n)
	}
	packets := int(size / addressSize)
	d.rx.add(packets)
	out.selectTCPOutput(packets)
	if err := splitPackets(buf[:n], addresses[:size/addressSize], handle); err != nil {
		return err
	}
	return nil
}

func (d *divert) udpNetwork(h uintptr, callback func(*batch, address, []byte) error) (result error) {
	const slots = 2
	free := make(chan *batch, slots)
	work := make(chan *batch, slots)
	done := make(chan error, 1)
	for i := 0; i < slots; i++ {
		free <- newBatch(d, h)
	}
	go func() {
		var err error
		for b := range work {
			if err == nil {
				err = b.flush()
				if err != nil {
					d.shutdown.Call(h, 1)
				}
			}
			free <- b
		}
		done <- err
	}()
	defer func() {
		close(work)
		if e := <-done; e != nil {
			result = e
		}
	}()

	for {
		out := <-free
		if err := d.receive(out, callback); err != nil {
			if err == windows.ERROR_NO_DATA {
				return nil
			}
			return err
		}
		if len(out.addr) == 0 && out.ready == nil {
			free <- out
		} else if len(out.addr) <= 2 && len(free) == slots-1 {
			if err := out.flush(); err != nil {
				return err
			}
			free <- out
		} else {
			d.pipelined.Add(1)
			work <- out
		}
	}
}
