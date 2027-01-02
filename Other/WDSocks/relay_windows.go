package main

import (
	"container/list"
	"context"
	"errors"
	"fmt"
	"net"
	"net/netip"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"golang.org/x/sys/windows"
)

type tcpRoute struct {
	ingress  address
	info     flowInfo
	port     uint16
	original tuple
	peer     netip.AddrPort
	sender   owner
	isn      uint32
	active   bool
	closed   *list.Element // neither active nor closed means the handshake is pending
	last     time.Time
}
type associationKey struct {
	local, remote netip.AddrPort
	id            owner
}
type datagram struct {
	body       []byte
	addr       address
	pool, flow *budget
	generation uint64
}
type association struct {
	info       flowInfo
	directDNS  bool
	ctx        context.Context
	cancel     context.CancelFunc
	port       uint16
	first, end int64
	opening    bool
	queue      chan *datagram
	bytes      budget
}
type counters struct {
	upBytes, downBytes                                       atomic.Uint64
	oversized, afterClose                                    atomic.Int64
	tcpOpen, udpOpen, tx, rx, pass, unknown, dropped, failed atomic.Int64
	shared, conflicts, deferred, resumed, blocked, stale     atomic.Int64
}

func (c *counters) show() {
	fmt.Printf("UDP sharedSender=%d senderConflict=%d deferred=%d resumed=%d returnBlocked=%d staleOwner=%d\n", c.shared.Load(), c.conflicts.Load(), c.deferred.Load(), c.resumed.Load(), c.blocked.Load(), c.stale.Load())
	fmt.Printf("TOTAL tcp=%d associations=%d udpSent=%d udpInjected=%d bypass=%d unresolved=%d dropped=%d errors=%d\n", c.tcpOpen.Load(), c.udpOpen.Load(), c.tx.Load(), c.rx.Load(), c.pass.Load(), c.unknown.Load(), c.dropped.Load(), c.failed.Load())
}

type proxy struct {
	// Only our connected UDP sockets can own these tuples. A loopback
	// relay's reply need not have its own SOCKET_CONNECT event.
	relaySockets              sync.Map
	tracker                   flowTracker
	policyMu                  sync.RWMutex
	waitTCP, waitUDP          ownerQueue
	ownerFailure              chan error
	recoveryMu                sync.Mutex
	syn                       synStats
	recovery                  map[tuple]uint64
	recoveryChecks, recovered int
	cfg                       options
	d                         *divert
	ctx                       context.Context
	stats                     counters
	work                      activity
	idx                       index
	ownerReads                [2]receiverTable
	rules                     processCache
	slots, tcpSlots           chan struct{}
	tcpWaits, udpWaits        atomic.Int64
	waits, peak               atomic.Int64
	peerPools                 [2]tcpPeerPool
	routeCache                [2][256]atomic.Pointer[tcpRoute]
	tcpMu, udpMu              sync.Mutex
	limits                    limits
	links                     map[tuple]*tcpRoute
	peers                     map[tuple]*tcpRoute
	closedTCP                 list.List
	sessions                  map[owner]map[tuple]*association
	activeUDP                 int
	retiredUDP, tailJoined    int
	wg, tcpWorkers            sync.WaitGroup
}

const maxHandshakes = 32
const udpReserve = 4

func takeSlot(ctx context.Context, slots chan struct{}, onWait func()) error {
	select {
	case slots <- struct{}{}:
		return nil
	default:
	}
	onWait()
	select {
	case slots <- struct{}{}:
		return nil
	case <-ctx.Done():
		return ctx.Err()
	}
}

// Limit connection setup, not the lifetime of CONNECT or UDP ASSOCIATE.
func (p *proxy) connect(parent context.Context, port uint16, cmd byte, dst netip.AddrPort) (net.Conn, netip.AddrPort, error) {
	ctx, cancel := context.WithTimeout(parent, 12*time.Second)
	defer cancel()
	// Limit TCP before it can fill the shared pool. UDP can still use all 32 slots.
	waited := false
	onWait := func() {
		if waited {
			return
		}
		waited = true
		p.waits.Add(1)
		if cmd == 1 {
			p.tcpWaits.Add(1)
		} else {
			p.udpWaits.Add(1)
		}
	}
	if cmd == 1 {
		if err := takeSlot(ctx, p.tcpSlots, onWait); err != nil {
			return nil, netip.AddrPort{}, err
		}
		defer func() { <-p.tcpSlots }()
	}
	if err := takeSlot(ctx, p.slots, onWait); err != nil {
		return nil, netip.AddrPort{}, err
	}
	defer func() { <-p.slots }()
	n := int64(len(p.slots))
	for old := p.peak.Load(); old < n && !p.peak.CompareAndSwap(old, n); old = p.peak.Load() {
	}
	return p.cfg.upstreamFor(port).dial(ctx, cmd, dst)
}

func (p *proxy) fail(e error) {
	if p.ctx.Err() == nil && p.stats.failed.Add(1) <= 10 {
		fmt.Println("proxy error:", e)
	}
}
func (p *proxy) serve(l *net.TCPListener) {
	defer p.tcpWorkers.Done()
	for {
		c, err := l.AcceptTCP()
		if err != nil {
			return
		}
		remote := c.RemoteAddr().(*net.TCPAddr).AddrPort()
		local := c.LocalAddr().(*net.TCPAddr).AddrPort()
		p.tcpMu.Lock()
		r := p.peers[tuple{local, remote, tcp}]
		if r == nil || r.active || r.closed != nil {
			p.tcpMu.Unlock()
			c.Close()
			continue
		}
		if !p.admitTCP() {
			p.setActive(r, false)
			p.tcpMu.Unlock()
			c.SetLinger(0)
			c.Close()
			continue
		}
		p.setActive(r, true)
		p.tcpMu.Unlock()
		p.tcpWorkers.Add(1)
		p.work.begin()
		go p.relayTCP(c, r)
	}
}
func (p *proxy) admitTCP() bool {
	if p.limits.pendingTCP.take(1, maxPending) {
		if p.limits.tcp.take(1, maxTCP) {
			return true
		}
		p.limits.pendingTCP.used.Add(-1)
	}
	p.limits.tcpRejected.Add(1)
	return false
}

func (p *proxy) relayTCP(c *net.TCPConn, r *tcpRoute) {
	defer p.limits.tcp.used.Add(-1)
	defer p.tcpWorkers.Done()
	defer p.work.end()
	defer func() { p.tcpMu.Lock(); p.setActive(r, false); p.tcpMu.Unlock() }()
	defer c.Close()
	ctx, cancel := context.WithCancel(p.ctx)
	defer cancel()
	flow := p.tracker.open(r.original, r.info, func() { cancel(); c.SetLinger(0); c.Close() })
	defer flow.finish("closed")
	up, _, e := p.connect(ctx, r.port, 1, p.cfg.destination(r.original.dst))
	p.limits.pendingTCP.used.Add(-1)
	if e != nil {
		c.SetLinger(0)
		flow.finish("connect failed")
		p.fail(e)
		return
	}
	defer up.Close()
	p.stats.tcpOpen.Add(1)
	p.pipeTCP(ctx, c, up.(*net.TCPConn), 15*time.Second, flow)
}

// A server FIN only ends the download. Keep the upload alive while it
// progresses, including when the relay is blocked writing to the server.
type tcpUpload struct {
	client, upstream *net.TCPConn
	idle             time.Duration
	serverEOF        atomic.Bool
}

func (u *tcpUpload) refresh() {
	until := time.Now().Add(u.idle)
	u.client.SetReadDeadline(until)
	u.upstream.SetWriteDeadline(until)
}

func (u *tcpUpload) Write(b []byte) (int, error) {
	n, err := u.upstream.Write(b)
	if n > 0 && u.serverEOF.Load() {
		u.refresh()
	}
	return n, err
}

func (p *proxy) pipeTCP(ctx context.Context, c, up *net.TCPConn, idle time.Duration, flow *trackedFlow) {
	var once sync.Once
	abort := func(err error) {
		once.Do(func() {
			c.SetLinger(0)
			up.SetLinger(0)
			c.Close()
			up.Close()
			if ctx.Err() == nil {
				p.fail(err)
			}
		})
	}
	stop := context.AfterFunc(ctx, func() { abort(ctx.Err()) })
	defer stop()
	upload := tcpUpload{client: c, upstream: up, idle: idle}
	done := make(chan struct{})
	go func() {
		defer close(done)
		if err := copyStream(trafficWriter{&upload, &p.stats.upBytes, flow.addUp}, c); err != nil {
			abort(err)
		} else if err := up.CloseWrite(); err != nil {
			abort(err)
		}
	}()
	if err := copyStream(trafficWriter{c, &p.stats.downBytes, flow.addDown}, up); err != nil {
		abort(err)
	} else if err := c.CloseWrite(); err != nil {
		abort(err)
	} else {
		upload.serverEOF.Store(true)
		upload.refresh()
	}
	<-done
}

func (p *proxy) tcpPacket(out *batch, a address, b []byte, t tuple, off int) error {
	// Within one ordered receive, contiguous data uses the immutable route
	// of the preceding segment. A SYN or any mismatch ends that opportunity.
	if prev := out.tail.route; prev != nil {
		if prev.matches(t, out.tail.back, p.cfg.listen) && out.joinTCP(a, b, off) {
			if out.tail.back {
				out.counts[1]++
			} else {
				out.counts[0]++
			}
			return nil
		}
		out.finishTCP()
	}
	out.listen = p.cfg.listen
	var r *tcpRoute
	var back bool
	syn := b[off+13]&0x12 == 2
	if !syn {
		if out.rejectedSYN {
			p.stats.dropped.Add(1)
			return nil
		}
		r, back = p.tcpMapping(t)
	}
	if r == nil {
		out.drainTCP()
		out.finishTCP()
		if p.ctx.Err() != nil {
			return nil
		}
		// Never emit a late listener reply to a synthetic address after the route retired.
		if p.cfg.netch.rules.AllDestinations && t.src.Port() == p.cfg.listen {
			return nil
		}
		// TCP ownership is available on SOCKET_CONNECT before FLOW_ESTABLISHED.
		if !syn {
			out.passTCP(a, b, off)
			return nil
		}
		who := p.idx.lookup(t, a.Stamp)
		if who.pid == 0 || who.ambiguous {
			if (!who.ambiguous || who.bindConflict) && out.arrived.IsZero() && out.d != nil {
				p.waitTCP.hold(p, out, t, a, b, true)
				return nil
			}
			who.owner = p.synOwner(t, a.Stamp, who, out)
		}
		if p.ctx.Err() != nil {
			return nil
		}
		var decision int
		p.policyMu.RLock()
		r, decision = p.mapSYN(t, be.Uint32(b[off+4:]), who.owner, a)
		p.policyMu.RUnlock()
		out.rejectedSYN = !out.arrived.IsZero() && decision == reject
		if decision == direct {
			out.passTCP(a, b, off)
			return nil
		}
		if decision == reject {
			return nil
		}
	}

	if back {
		out.counts[1]++
	} else {
		out.counts[0]++
	}
	if out.burst != nil && !out.burst.inline {
		if _, ok := dataHeader(b, off); ok {
			out.burst.add(a, b, off, r, back)
			return nil
		}
		out.drainTCP()
	}
	out.reflectTCP(a, b, off, r, back)
	return nil
}

func (p *proxy) udpPacket(out *batch, a address, b []byte, t tuple, off int) error {
	who := out.sender.lookup(&p.idx, t, a.Stamp)
	if !who.ambiguous && (who.pid == 0 || who.shared) && out.arrived.IsZero() && out.d != nil {
		p.waitUDP.hold(p, out, t, a, b, true)
		return nil
	}
	waited := who.pid == 0 && !who.ambiguous
	if waited {
		who = p.idx.waitOwner(t, a.Stamp, who, out.remaining(25*time.Millisecond), p.ctx.Done())
		if p.ctx.Err() != nil {
			return nil
		}
	}
	if p.recovery != nil {
		who = p.recoverSender(t, a.Stamp, who)
	}
	// The SOCKET and NETWORK readers are independent. Give the second
	// sender's CONNECT a chance to arrive, once per contested batch.
	if who.shared && who.pid != 0 && !out.settled {
		delay := out.remaining(time.Millisecond)
		if waited {
			delay = time.Millisecond
		}
		time.Sleep(delay)
		out.settled = true
		who = p.idx.lookup(t, a.Stamp)
	}
	if p.ctx.Err() != nil {
		return nil
	}
	if who.ambiguous {
		if !p.mayRedirect(t) {
			udpChecksums(b, off, &a)
			out.appendPacket(a, b)
			return nil
		}
		if p.cfg.pid != 4 && !strings.EqualFold(p.cfg.name, "System") {
			id := p.idx.directAfterInjection(t, a.Stamp)
			if result, _ := p.action(id, t); id.pid != 0 && result == direct {
				udpChecksums(b, off, &a)
				out.appendPacket(a, b)
				return nil
			}
		}
		p.stats.conflicts.Add(1)
		p.stats.dropped.Add(1)
		return nil
	}
	id := who.owner
	if who.shared && id.pid != 0 {
		p.stats.shared.Add(1)
	}
	p.policyMu.RLock()
	defer p.policyMu.RUnlock()
	d := p.decide(id, t)
	port := d.info.Port
	if (d.action != proxyIt || t.dst.Port() == 53) && d.info.PID != 0 {
		p.tracker.observe(t, d.info, d.event(), len(b)-off-8)
	}
	switch d.action {
	case direct:
		udpChecksums(b, off, &a)
		out.appendPacket(a, b)
		if !who.shared && id.pid != 4 {
			p.idx.markDirect(t, id, a.Stamp)
		}
		return nil
	case reject:
		return nil
	}
	q := p.limits.send.udpRequest(b[off+8:], a, p.cfg.udpTarget(t.dst))
	if q == nil {
		p.limits.sendFull.Add(1)
		p.stats.dropped.Add(1)
		return nil
	}
	q.generation = who.generation
	k := associationKey{t.src, t.dst, id}
	p.udpMu.Lock()
	s := p.queuedUDP(id, t, a.Stamp)
	if s != nil && s.port != port {
		p.udpMu.Unlock()
		q.release()
		p.stats.dropped.Add(1)
		return nil
	}
	start := s == nil
	if start {
		if p.activeUDP >= maxAssociations || !p.limits.pendingUDP.take(1, maxPending) {
			p.udpMu.Unlock()
			q.release()
			p.limits.udpRejected.Add(1)
			p.stats.dropped.Add(1)
			return nil
		}
		flows := p.sessions[id]
		if flows == nil {
			flows = make(map[tuple]*association)
			p.sessions[id] = flows
		}
		ctx, cancel := context.WithCancel(p.ctx)
		s = &association{ctx: ctx, cancel: cancel, info: d.info, directDNS: d.directDNS, port: port, queue: make(chan *datagram, 256), first: a.Stamp, opening: true}
		flows[t] = s
		p.activeUDP++
	}
	// Send and close use the same lock. Never block a NETWORK reader.
	if len(s.queue) == cap(s.queue) || !q.attach(&s.bytes) {
		p.udpMu.Unlock()
		q.release()
		p.limits.sendFull.Add(1)
		p.stats.dropped.Add(1)
		return nil
	}
	s.queue <- q

	if start {
		s.end = p.idx.closeStamp(k, a.Stamp)
		if s.end != 0 {
			p.retiredUDP++
		}
	} else if s.end != 0 {
		p.tailJoined++
	}
	p.udpMu.Unlock()
	// The NETWORK handle also receives direct traffic from unrelated apps.
	if !out.queuedUDP {
		p.d.udpUntil.Store((time.Since(networkStart) + udpWindow).Nanoseconds())
		out.queuedUDP = true
	}
	if start {
		p.wg.Add(1)
		p.work.begin()
		go p.relayUDP(out.h, k, s)
	}
	return nil
}
func (p *proxy) relayUDP(h uintptr, k associationKey, s *association) {
	defer p.wg.Done()
	defer s.cancel()
	defer func() {
		p.udpMu.Lock()
		p.detachUDP(k.id, tuple{k.local, k.remote, udp}, s)
		p.activeUDP--
		p.udpMu.Unlock()
		for q := range s.queue {
			q.release()
			p.stats.dropped.Add(1)
		}
		p.work.end()
	}()
	flow := tuple{k.local, k.remote, udp}
	var tracked *trackedFlow
	if !s.directDNS {
		tracked = p.tracker.open(flow, s.info, func() {
			s.cancel()
			p.udpMu.Lock()
			p.detachUDP(k.id, flow, s)
			p.udpMu.Unlock()
		})
		defer tracked.finish("closed")
	}
	var ctrl net.Conn
	relay := p.cfg.netch.dns
	if !s.directDNS {
		anyIP := netip.IPv4Unspecified()
		if p.cfg.upstreamFor(s.port).server.Addr().Is6() {
			anyIP = netip.IPv6Unspecified()
		}
		var err error
		ctrl, relay, err = p.connect(s.ctx, s.port, 3, netip.AddrPortFrom(anyIP, 0))
		if err != nil {
			p.limits.pendingUDP.used.Add(-1)
			tracked.finish("connect failed")
			p.fail(err)
			return
		}
		defer ctrl.Close()
	}
	p.limits.pendingUDP.used.Add(-1)
	sock, e := net.DialUDP("udp", nil, net.UDPAddrFromAddrPort(relay))
	if e != nil {
		tracked.finish("connect failed")
		p.fail(e)
		return
	}
	defer sock.Close()
	local := sock.LocalAddr().(*net.UDPAddr).AddrPort()
	relayFlow := tuple{local, relay, udp}
	p.relaySockets.Store(relayFlow, struct{}{})
	defer p.relaySockets.Delete(relayFlow)
	if p.cfg.netch.rules.Loopback && relay.Addr().IsLoopback() {
		reply := tuple{relay, local, udp}
		p.relaySockets.Store(reply, struct{}{})
		defer p.relaySockets.Delete(reply)
	}
	stopClose := context.AfterFunc(s.ctx, func() { sock.Close() })
	defer stopClose()
	p.stats.udpOpen.Add(1)
	p.udpMu.Lock()
	s.opening = false
	closed := s.end != 0
	if closed {
		p.detachUDP(k.id, flow, s)
	}
	p.udpMu.Unlock()

	var ingress address
	var pending int
	lastActivity := time.Now()
	bucket := p.idx.bucket(k.local.Port())
	dst := p.cfg.udpTarget(k.remote)
	dns := k.remote.Port() == 53 && p.cfg.netch.dns.IsValid()
	var queries dnsQueries
	send := func(q *datagram) bool {
		// Keep a datagram sent just before close. Reject metadata that
		// arrived late and contradicts ownership at capture time.
		if bucket.generation.Load() != q.generation && p.idx.lookup(flow, q.addr.Stamp).owner != k.id {
			q.release()
			p.stats.stale.Add(1)
			p.stats.dropped.Add(1)
			return false
		}
		ingress = q.addr
		payload := q.body[6+dst.Addr().BitLen()/8:]
		if dns && !queries.send(payload, time.Now()) {
			q.release()
			p.stats.dropped.Add(1)
			return true
		}
		wire := q.body
		if s.directDNS {
			wire = payload
		}
		if s.ctx.Err() != nil {
			q.release()
			return false
		}
		_, e := sock.Write(wire)
		q.release()
		if e != nil {
			if errors.Is(e, windows.WSAEMSGSIZE) {
				p.stats.oversized.Add(1)
				p.stats.dropped.Add(1)
				return true
			}
			p.fail(e)
			return false
		}
		if !s.directDNS {
			p.stats.upBytes.Add(uint64(len(payload)))
			tracked.addUp(len(payload))
		}
		pending++
		p.stats.tx.Add(1)
		lastActivity = time.Now()
		return true
	}
	if closed {
		// The application has already closed this endpoint. No reply
		// worker, timer pair or injection path is needed for this tail.
		for q := range s.queue {
			if !send(q) || p.ctx.Err() != nil {
				return
			}
		}
		p.discardTail(sock, pending, lastActivity)
		return
	}
	// The first packet was queued before this worker was started. Let the
	// relay process it while the response reader and timers are set up.
	first, ok := <-s.queue
	if !ok || !send(first) {
		return
	}
	stop := make(chan struct{})
	if ctrl != nil {
		go func() { var b [1]byte; ctrl.Read(b[:]); close(stop) }()
	}
	// Keep associations separate: a SOCKS server may route by the first datagram.
	current := func() bool { return p.idx.lookup(flow, 1<<63-1).owner == k.id }
	var gate udpReturn
	replies := make(chan *datagram, 128)
	var replyBytes budget
	finished := make(chan struct{})
	defer func() {
		close(finished)
		sock.Close()
		for q := range replies {
			q.release()
			p.stats.dropped.Add(1)
		}
	}()
	go func() {
		defer close(replies)
		buf := takeRead()
		defer putRead(buf)
		for {
			n, err := sock.Read(buf[:])
			if err != nil {
				return
			}
			q := p.limits.reply.copy(buf[:n], address{}, maxReplyBytes)
			if q == nil || !q.attach(&replyBytes) {
				if q != nil {
					q.release()
				}
				p.limits.replyFull.Add(1)
				p.stats.dropped.Add(1)
				continue
			}
			select {
			case replies <- q:
			case <-finished:
				q.release()
				return
			}
		}
	}()
	out := batch{d: p.d, h: h}
	const lifetime = 90 * time.Second
	idle := time.NewTimer(lifetime)
	defer idle.Stop()
	tick := time.NewTicker(2 * time.Second)
	defer tick.Stop()
	for {
		select {
		case <-s.ctx.Done():
			return
		case <-stop:
			return
		case <-idle.C:
			if left := lifetime - time.Since(lastActivity); left > 0 {
				idle.Reset(left)
				continue
			}
			return
		case <-tick.C:
			if !current() {
				return
			}
		case q, ok := <-s.queue:
			if !ok {
				if pending > 0 {
					p.finishUDP(replies, stop, pending, lastActivity)
				}
				return
			}
			if !send(q) {
				return
			}
		case b, ok := <-replies:
			if !ok {
				return
			}
			// Drain only replies already queued; never wait to fill a batch.
			payloadBytes := 0
			n := min(1+len(replies), batchSize)
			for i := 0; i < n; i++ {
				if i != 0 {
					b = <-replies
				}
				src, body := dst, b.body
				var err error
				if !s.directDNS {
					src, body, err = decodeUDP(b.body)
				}
				if err != nil || src != dst || (dns && !queries.receive(body, time.Now())) {
					b.release()
					p.stats.dropped.Add(1)
					continue
				}
				if pending > 0 {
					pending--
				}
				ok := out.appendUDPReply(ingress, flow, body)
				if ok {
					payloadBytes += len(body)
				}
				b.release()
				if !ok {
					p.stats.dropped.Add(1)
				}
			}
			count := len(out.addr)
			if count == 0 {
				continue
			}
			if ok, err := gate.allow(p, flow, k.id, stop, &out); !ok {
				p.stats.dropped.Add(int64(count))
				if err != nil {
					p.fail(err)
					return
				}
				if p.idx.closedUDP(k, ingress.Stamp) {
					// Deliver no replies to a closed socket, but retain earlier
					// requests already queued by its sender.
					out.addr = out.addr[:0]
					out.data = out.data[:0]
					continue
				}
				return
			}
			if e := out.flush(); e != nil {
				p.fail(e)
				return
			}
			if !s.directDNS {
				p.stats.downBytes.Add(uint64(payloadBytes))
				tracked.addDown(payloadBytes)
			}
			p.stats.rx.Add(int64(count))

			lastActivity = time.Now()

		}
	}
}
func (p *proxy) handle(out *batch, a address, b []byte) error {
	t, off, ok := parse(b)
	if !ok {
		out.drainTCP()
		out.finishTCP()
		p.stats.dropped.Add(1)
		return nil
	}
	if t.proto == tcp {
		if p.waitTCP.active.Load() != 0 && out.arrived.IsZero() && p.waitTCP.hold(p, out, t, a, b, false) {
			out.drainTCP()
			out.finishTCP()
			return nil
		}
		return p.tcpPacket(out, a, b, t, off)
	}
	if p.ctx.Err() != nil {
		return nil
	}
	if _, owned := p.relaySockets.Load(t); owned {
		out.drainTCP()
		out.finishTCP()
		udpChecksums(b, off, &a)
		out.appendPacket(a, b)
		return nil
	}
	if p.waitUDP.active.Load() != 0 && out.arrived.IsZero() && p.waitUDP.hold(p, out, t, a, b, false) {
		return nil
	}
	return p.udpPacket(out, a, b, t, off)
}
