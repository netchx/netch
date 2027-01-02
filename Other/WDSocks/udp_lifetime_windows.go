package main

import (
	"net"
	"net/netip"
	"time"
)

const drainGrace = 50 * time.Millisecond

// Evidence belongs to one specific injected flow. Its System event can
// outlive the application FLOW record but not a subsequent socket close or bind.
type directTwin struct {
	app, system owner
	start       int64
	sent        int64
}

func hasSocketClose(v eventView, id owner, from, to int64) bool {
	for j := range v.len() {
		m := &v.rows[v.pos(j)]
		if m.kind == socketClose && m.proto == udp && m.owner == id && m.stamp >= from && m.stamp <= to {
			return true
		}
	}
	return false
}

func (idx *index) evictDirectTwins(c event) {
	b := idx.bucket(c.src.Port())
	b.Lock()
	defer b.Unlock()
	for t, twin := range b.twins {
		if t.src.Port() == c.src.Port() && twin.app == c.owner && twin.sent <= c.stamp {
			delete(b.twins, t)
		}
	}
}

func (idx *index) markDirect(t tuple, id owner, stamp int64) {
	b := idx.bucket(t.src.Port())
	b.Lock()
	defer b.Unlock()
	// Keep the first proof (a delayed System CONNECT may follow it) and
	// the latest (a late FLOW_DELETED may invalidate the first). Both
	// timestamps are private to readers holding the bucket lock.
	v := b.view(t)
	events := v.rows
	first, last := -1, -1
	var injectionEnd int64
	for j := range v.len() {
		i := v.pos(j)
		m := &events[i]
		if m.kind == flowDeleted && m.pid == 4 && m.tuple == t && m.stamp <= stamp {
			injectionEnd = max(injectionEnd, m.stamp)
		}
		if m.kind != passedUDP || m.tuple != t || m.owner != id {
			continue
		}
		if m.stamp >= stamp {
			return
		}
		if first < 0 {
			first = i
		} else {
			last = i
		}
	}
	if last >= 0 {
		if events[first].stamp <= injectionEnd || !events[first].activeFor(t, stamp, v) {
			events[first].stamp = events[last].stamp
		}
		events[last].stamp = stamp
		return
	}
	b.appendEvent(event{t, id, passedUDP, stamp, time.Now()})
}

// Reinjecting a direct packet can produce another CONNECT/FLOW pair
// under System. Require the original live flow (with no competing owner or
// newer bind/close) and an earlier direct send. Pre-existing sockets that
// predated WinDivert lack a socketBind event and rely on socketClose checks.
// This exception never authorizes a proxy route.
func (idx *index) directAfterInjection(t tuple, stamp int64) owner {
	b := idx.bucket(t.src.Port())
	b.Lock()
	defer b.Unlock()
	v := b.view(t)
	events := v.rows
	var app, system owner
	var bound, flow bool
	var sent, firstSystem, bindStamp int64
	for j := range v.len() {
		i := v.pos(j)
		m := &events[i]
		if !m.activeFor(t, stamp, v) {
			continue
		}
		if m.pid == 4 {
			if m.kind == socketBind || m.kind == passedUDP || system.pid != 0 && system != m.owner {
				return owner{}
			}
			system = m.owner
			if firstSystem == 0 || m.stamp < firstSystem {
				firstSystem = m.stamp
			}
			continue
		}
		if app.pid != 0 && app != m.owner {
			return owner{}
		}
		app = m.owner
		switch m.kind {
		case socketBind:
			bound = true
			bindStamp = max(bindStamp, m.stamp)
		case passedUDP:
			if sent == 0 || m.stamp < sent {
				sent = m.stamp
			}
		default:
			flow = true
		}
	}
	if !flow || firstSystem == 0 || (bound && bindStamp > firstSystem) {
		return owner{}
	}
	if twin, ok := b.twins[t]; ok && twin.app == app && twin.system == system && twin.start == firstSystem {
		if !hasSocketClose(v, app, twin.sent, stamp) {
			return app
		}
		delete(b.twins, t)
	}
	// The application's old FLOW can expire before its injected twin.
	// A previous receipt must have been live when that twin appeared,
	// and must not survive a close of the original socket.
	if sent == 0 || sent >= firstSystem {
		for j := range v.len() {
			m := &events[v.pos(j)]
			if m.kind == passedUDP && m.owner == app && m.stamp < firstSystem && m.activeFor(t, firstSystem, v) {
				sent = m.stamp
				break
			}
		}
	}
	if sent != 0 && sent < firstSystem && !hasSocketClose(v, app, sent, stamp) {
		if b.twins == nil {
			b.twins = make(map[tuple]directTwin)
		}
		b.twins[t] = directTwin{app: app, system: system, start: firstSystem, sent: sent}
		return app
	}
	return owner{}
}

// Keep the control stream alive until the final datagrams have reached the
// relay, with the same absolute deadline as the normal close path.
func (p *proxy) discardTail(sock *net.UDPConn, pending int, last time.Time) {
	if pending == 0 || sock.SetReadDeadline(last.Add(drainGrace)) != nil {
		return
	}
	buf := takeRead()
	defer putRead(buf)
	for pending > 0 && p.ctx.Err() == nil {
		if _, err := sock.Read(buf[:]); err != nil {
			return
		}
		p.stats.afterClose.Add(1)
		pending--
	}
}

// Closing the SOCKS control connection immediately after a one-way send
// can reach the relay before the UDP datagram. Allow recent sends a short
// drain period. Replies cannot be injected after the application closes.
func (p *proxy) finishUDP(replies <-chan *datagram, stop <-chan struct{}, pending int, last time.Time) {
	remaining := drainGrace - time.Since(last)
	if remaining <= 0 {
		return
	}
	timer := time.NewTimer(remaining)
	defer timer.Stop()
	for pending > 0 {
		select {
		case <-p.ctx.Done():
			return
		case <-stop:
			return
		case <-timer.C:
			return
		case r, ok := <-replies:
			if !ok {
				return
			}
			r.release()
			p.stats.afterClose.Add(1)
			pending--
		}
	}
}

func (p *proxy) observe(b *batch, a address, buf []byte) error {
	if err := p.idx.observe(b, a, buf); err != nil {
		return err
	}
	if a.Data[56] == udp {
		switch a.Event {
		case socketClose:
			c := decode(a)
			p.closeUDP(c)
			p.idx.evictDirectTwins(c)
			p.onRecoveryUDPEvent(c)
		case socketBind:
			c := decode(a)
			if c.src.Addr().IsUnspecified() && a.Flags&16 == 0 {
				c.src = netip.AddrPortFrom(netip.IPv4Unspecified(), c.src.Port())
			}
			p.onRecoveryUDPEvent(c)
		}
	}
	return nil
}

func (idx *index) closedUDP(k associationKey, stamp int64) bool {
	return idx.closeStamp(k, stamp) != 0
}
func (idx *index) closeStamp(k associationKey, stamp int64) int64 {
	b := idx.bucket(k.local.Port())
	b.RLock()
	defer b.RUnlock()
	for _, c := range b.ports[k.local.Port()] {
		if c.kind == socketClose && c.proto == udp && c.owner == k.id && c.stamp >= stamp {
			return c.stamp
		}
	}
	return 0
}

func (p *proxy) closeUDP(c event) {
	p.udpMu.Lock()
	defer p.udpMu.Unlock()
	for t, s := range p.sessions[c.owner] {
		if t.src.Port() == c.src.Port() && s.first <= c.stamp && s.end == 0 {
			p.retiredUDP++
			if s.opening {
				// NETWORK may still have earlier sends for this precise endpoint.
				s.end = c.stamp
			} else {
				p.detachUDP(c.owner, t, s)
			}
		}
	}
}

// Never let a later incarnation inherit a half-open relay.
func (p *proxy) queuedUDP(id owner, t tuple, stamp int64) *association {
	s := p.sessions[id][t]
	if s != nil && s.end != 0 && stamp > s.end {
		p.detachUDP(id, t, s)
		return nil
	}
	return s
}

// The queue is closed under udpMu, exactly once. Buffered sends are still
// consumed; the worker counts against the live cap until it actually exits.
func (p *proxy) detachUDP(id owner, t tuple, s *association) {
	flows := p.sessions[id]
	if flows[t] != s {
		return
	}
	delete(flows, t)
	if len(flows) == 0 {
		delete(p.sessions, id)
	}
	close(s.queue)
}
