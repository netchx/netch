package main

import (
	"context"
	"fmt"
	"net/netip"
	"sync"
	"sync/atomic"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

var udpTable = windows.NewLazySystemDLL("iphlpapi.dll").NewProc("GetExtendedUdpTable")

var tcpTable = windows.NewLazySystemDLL("iphlpapi.dll").NewProc("GetExtendedTcpTable")

func ownerTable(ipv6, stream bool) ([]byte, error) { return readOwnerTable(ipv6, stream, nil) }
func readOwnerTable(ipv6, stream bool, buf []byte) ([]byte, error) {
	family := uintptr(windows.AF_INET)
	if ipv6 {
		family = windows.AF_INET6
	}
	api, class := udpTable, uintptr(1) // UDP_TABLE_OWNER_PID
	if stream {
		api, class = tcpTable, 4
	} // TCP_TABLE_OWNER_PID_CONNECTIONS
	if len(buf) == 0 {
		buf = make([]byte, 4096)
	}
	for {
		size := uint32(len(buf))
		code, _, _ := api.Call(uintptr(unsafe.Pointer(&buf[0])), uintptr(unsafe.Pointer(&size)), 0, family, class, 0)
		if code == uintptr(windows.ERROR_INSUFFICIENT_BUFFER) && size > uint32(len(buf)) {
			buf = make([]byte, int(size)+4096)
			continue
		}
		if code != 0 {
			return nil, fmt.Errorf("endpoint table: %w", windows.Errno(code))
		}
		return buf, nil
	}
}

// Per-caller state. Several sockets can share a local port without sharing
// an address or a destination process.
type receiverCheck struct {
	local                netip.AddrPort
	pid                  uint32
	exact, wild, samePID int
	exactPID, wildPID    uint32
	next                 *receiverCheck
	first                *firstReply
}

func (c *receiverCheck) allowed() bool {
	if c.samePID != 1 {
		return false
	}
	if c.exact != 0 {
		return c.exact == 1 && c.exactPID == c.pid
	}
	return c.wild == 1 && c.wildPID == c.pid
}

// Index the waiting checks instead of scanning every row for every client.
// This table is only receiver evidence. Sending still requires an exact flow.
type tableRead struct {
	ready  chan struct{}
	checks map[uint16]*receiverCheck
	err    error
}

func (q *tableRead) add(c *receiverCheck) {
	port := c.local.Port()
	c.next = q.checks[port]
	q.checks[port] = c
}
func (q *tableRead) inspect(data []byte, ipv6 bool) error {
	addrSize, off := 4, 4
	if ipv6 {
		addrSize, off = 16, 20
	}
	rowSize := off + 8
	if len(data) < 4 || int(le.Uint32(data)) > (len(data)-4)/rowSize {
		return fmt.Errorf("short UDP binding table")
	}
	rows := int(le.Uint32(data))
	for i := 0; i < rows; i++ {
		row := data[4+i*rowSize:]
		c := q.checks[be.Uint16(row[off:])]
		if c == nil {
			continue
		}
		ip, _ := netip.AddrFromSlice(row[:addrSize])
		pid := le.Uint32(row[off+4:])
		for ; c != nil; c = c.next {
			if ip == c.local.Addr() {
				c.exact++
				c.exactPID = pid
			} else if ip.IsUnspecified() {
				c.wild++
				c.wildPID = pid
			} else {
				continue
			}
			if pid == c.pid {
				c.samePID++
			}
		}
	}
	return nil
}

const receiveGrace = 180 * time.Millisecond

type receiverTable struct {
	mu, serial       sync.Mutex
	pending          *tableRead
	requests, calls  int
	buf              []byte
	group            batch
	grouped, flushes int
	rec              atomic.Pointer[recoveryState]
	readTable        func(ipv6 bool, buf []byte) ([]byte, error)
}

func (r *receiverTable) check(p *proxy, local netip.AddrPort, pid uint32, burst bool, first *firstReply) (bool, error) {
	c := receiverCheck{local: local, pid: pid, first: first}
	r.mu.Lock()
	r.requests++
	if q := r.pending; q != nil {
		q.add(&c)
		r.mu.Unlock()
		<-q.ready
		return q.err == nil && c.allowed(), q.err
	}
	q := &tableRead{ready: make(chan struct{}), checks: make(map[uint16]*receiverCheck)}
	q.add(&c)
	r.pending = q
	r.calls++
	r.mu.Unlock()

	r.serial.Lock()
	// Merge only cold-start bursts. Isolated replies need no timer.
	if burst {
		time.Sleep(3 * time.Millisecond)
	}
	// Seal this group before entering IP Helper. Never share its results
	// with a later arrival, even if that arrival uses the same port.
	r.mu.Lock()
	r.pending = nil
	r.mu.Unlock()
	v6 := local.Addr().Is6()
	if r.readTable != nil {
		r.buf, q.err = r.readTable(v6, r.buf)
	} else {
		r.buf, q.err = readOwnerTable(v6, false, r.buf)
	}
	if q.err == nil {
		q.err = q.inspect(r.buf, v6)
	}
	if q.err == nil && len(q.checks) > 1 {
		r.sendFirst(p, q, r.group.flush)
	}
	close(q.ready)
	r.serial.Unlock()
	return q.err == nil && c.allowed(), q.err
}

func (p *proxy) checkReceiver(local netip.AddrPort, pid uint32, first *firstReply) (bool, error) {
	family := 0
	if local.Addr().Is6() {
		family = 1
	}
	return p.ownerReads[family].check(p, local, pid, p.limits.pendingUDP.used.Load() > 8, first)
}

type udpReturn struct {
	checked              bool
	revision, generation uint64
}

// Called once per reply batch. An ambiguous sender revokes the association
// immediately. Only a competing binding can defer this one association.
// Recovered pre-existing sockets additionally re-verify their original ALE
// endpoint, socket creation timestamp, and process identity before delivery.
func (u *udpReturn) allow(p *proxy, flow tuple, id owner, stop <-chan struct{}, out *batch) (bool, error) {
	// The same association and unchanged event list give the same verdict.
	if u.checked && u.generation == p.idx.bucket(flow.src.Port()).generation.Load() {
		return true, nil
	}
	var until time.Time
	var observed uint64
	var retry *time.Ticker
	for {
		now := p.idx.lookup(flow, 1<<63-1)
		if now.owner != id {
			p.stats.stale.Add(1)
			return false, nil
		}
		if u.checked && u.revision == now.revision {
			u.generation = now.generation
			return true, nil
		}
		expired := retry != nil && !time.Now().Before(until)
		if retry == nil || now.revision != observed || expired {
			observed = now.revision
			meta, recovered := p.recoveredReceiver(id)
			var first *firstReply
			if !recovered && !u.checked && retry == nil && out != nil && len(out.addr) == 1 && len(out.data) <= 2048 {
				first = &firstReply{out: out, flow: flow, id: id, revision: now.revision, generation: now.generation, stop: stop}
			}
			ok, err := p.checkReceiver(flow.src, id.pid, first)
			if first != nil && first.sent {
				if first.err != nil {
					return false, first.err
				}
				u.checked, u.revision, u.generation = true, first.revision, first.generation
				return true, nil
			}
			if err != nil {
				return false, err
			}
			if recovered {
				live, unique, rerr := p.verifyRecoveredReceiver(flow, id, meta)
				if rerr != nil {
					return false, rerr
				}
				if !live {
					p.invalidateRecovered(id)
					p.stats.stale.Add(1)
					return false, nil
				}
				ok = ok && unique
			}
			if ok {
				latest := p.idx.lookup(flow, 1<<63-1)
				if latest.owner == id && latest.revision == now.revision {
					u.checked, u.revision, u.generation = true, now.revision, latest.generation
					if retry != nil {
						p.stats.resumed.Add(1)
					}
					return true, nil
				}
			}
		}
		if expired {
			p.stats.blocked.Add(1)
			return false, nil
		}
		if retry == nil {
			p.stats.deferred.Add(1)
			until = time.Now().Add(receiveGrace)
			retry = time.NewTicker(15 * time.Millisecond)
			defer retry.Stop()
		}
		select {
		case <-p.ctx.Done():
			return false, context.Canceled
		case <-stop:
			return false, nil
		case <-retry.C:
		}
	}
}
