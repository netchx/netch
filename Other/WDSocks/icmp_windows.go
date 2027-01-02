package main

import (
	"bytes"
	"container/heap"
	"context"
	"net/netip"
	"sync"
	"sync/atomic"
	"time"

	"go4.org/netipx"
)

const (
	icmpv4Proto       = 1
	icmpv6Proto       = 58
	icmpv4EchoRequest = 8
	icmpv4EchoReply   = 0
	icmpv6EchoRequest = 128
	icmpv6EchoReply   = 129

	maxICMPDelayMs      = 60000
	maxPendingICMP      = 1024
	maxPendingICMPBytes = 4 << 20
	minICMPBudgetCost   = 256

	addrFlagSniffed     uint16 = 1 << 0
	addrFlagOutbound    uint16 = 1 << 1
	addrFlagLoopback    uint16 = 1 << 2
	addrFlagImpostor    uint16 = 1 << 3
	addrFlagIPv6        uint16 = 1 << 4
	addrFlagIPChecksum  uint16 = 1 << 5
	addrFlagTCPChecksum uint16 = 1 << 6
	addrFlagUDPChecksum uint16 = 1 << 7
)

var (
	icmpBroadcast4 = netip.MustParseAddr("255.255.255.255")

	// Keep in sync with Redirector/Redirector.cpp NF_ALLOW rules.
	icmpLoopbackPrefixes = []netip.Prefix{
		netip.MustParsePrefix("127.0.0.0/8"),
		netip.MustParsePrefix("::1/128"),
	}
	icmpIntranetPrefixes = []netip.Prefix{
		netip.MustParsePrefix("10.0.0.0/8"),
		netip.MustParsePrefix("100.64.0.0/10"),
		netip.MustParsePrefix("169.254.0.0/16"),
		netip.MustParsePrefix("172.16.0.0/12"),
		netip.MustParsePrefix("192.0.0.0/24"),
		netip.MustParsePrefix("192.168.0.0/16"),
		netip.MustParsePrefix("198.18.0.0/15"),
		netip.MustParsePrefix("fe80::/10"),
		netip.MustParsePrefix("fc00::/7"),
	}
	icmpNonUnicastPrefixes = []netip.Prefix{
		netip.MustParsePrefix("0.0.0.0/32"),
		netip.MustParsePrefix("224.0.0.0/4"),
		netip.MustParsePrefix("255.255.255.255/32"),
		netip.MustParsePrefix("::/128"),
		netip.MustParsePrefix("ff00::/8"),
	}
)

func clampICMPDelay(ms int) time.Duration {
	if ms <= 0 {
		return 0
	}
	if ms > maxICMPDelayMs {
		ms = maxICMPDelayMs
	}
	return time.Duration(ms) * time.Millisecond
}

func removeICMPPrefixes(set *netipx.IPSetBuilder, prefixes []netip.Prefix) {
	for _, p := range prefixes {
		set.RemovePrefix(p)
		if p.Addr().Is4() {
			a4 := p.Addr().As4()
			mapped := netip.AddrFrom16([16]byte{
				0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xff, 0xff,
				a4[0], a4[1], a4[2], a4[3],
			})
			set.RemovePrefix(netip.PrefixFrom(mapped, 96+p.Bits()))
		}
	}
}

func icmpScopePrefixes(loopback, intranet bool) []netip.Prefix {
	var set netipx.IPSetBuilder
	set.AddPrefix(netip.MustParsePrefix("0.0.0.0/0"))
	set.AddPrefix(netip.MustParsePrefix("::/0"))
	removeICMPPrefixes(&set, icmpNonUnicastPrefixes)
	if !loopback {
		removeICMPPrefixes(&set, icmpLoopbackPrefixes)
	}
	if !intranet {
		removeICMPPrefixes(&set, icmpIntranetPrefixes)
	}
	ips, err := set.IPSet()
	if err != nil {
		return nil
	}
	return ips.Prefixes()
}

func icmpFilter(loopback, intranet bool) string {
	expr := "outbound and !impostor"
	if !loopback {
		expr += " and !loopback"
	}
	echo := "((icmp and !ip.MF and ip.FragOff == 0 and icmp.Type == 8 and icmp.Code == 0) or (icmpv6 and ipv6.NextHdr == 58 and icmpv6.Type == 128 and icmpv6.Code == 0))"
	return expr + " and " + echo + " and " + scopeFilter(icmpScopePrefixes(loopback, intranet), false)
}

func (o options) icmpFilter() string {
	return icmpFilter(o.netch.rules.Loopback, o.netch.rules.Intranet)
}

func isICMPLoopback(ip netip.Addr) bool {
	ip = ip.Unmap()
	return ip.IsLoopback()
}

func isICMPIntranet(ip netip.Addr) bool {
	ip = ip.Unmap()
	for _, p := range icmpIntranetPrefixes {
		if p.Contains(ip) {
			return true
		}
	}
	return false
}

func icmpAllowed(a address, src, dst netip.Addr, loopback, intranet bool) bool {
	src, dst = src.Unmap(), dst.Unmap()
	if !src.IsValid() || !dst.IsValid() || src.Is4() != dst.Is4() {
		return false
	}
	if src.IsUnspecified() || src.IsMulticast() || src == icmpBroadcast4 {
		return false
	}
	if dst.IsUnspecified() || dst.IsMulticast() || dst == icmpBroadcast4 {
		return false
	}
	if !loopback {
		if a.Flags&addrFlagLoopback != 0 || isICMPLoopback(dst) || isICMPLoopback(src) {
			return false
		}
	}
	if !intranet && isICMPIntranet(dst) {
		return false
	}
	return true
}

// Build a standalone simulated Echo Reply for an eligible IPv4 or IPv6 Echo
// Request. Non-echo, fragmented, malformed, or excluded packets return false
// so the caller passes the original packet through unchanged.
func buildICMPEchoReply(a address, b []byte, loopback, intranet bool) (address, []byte, bool) {
	if a.Flags&addrFlagOutbound == 0 || a.Flags&addrFlagImpostor != 0 || len(b) < 28 || len(b) > 65535 {
		return address{}, nil, false
	}
	switch b[0] >> 4 {
	case 4:
		ihl := int(b[0]&0x0f) * 4
		if ihl < 20 || int(be.Uint16(b[2:4])) != len(b) || len(b) < ihl+8 ||
			be.Uint16(b[6:8])&0x3fff != 0 || b[9] != icmpv4Proto ||
			b[ihl] != icmpv4EchoRequest || b[ihl+1] != 0 {
			return address{}, nil, false
		}
		src, _ := netip.AddrFromSlice(b[12:16])
		dst, _ := netip.AddrFromSlice(b[16:20])
		if !icmpAllowed(a, src, dst, loopback, intranet) {
			return address{}, nil, false
		}
		pkt := bytes.Clone(b)
		copy(pkt[12:16], b[16:20])
		copy(pkt[16:20], b[12:16])
		if pkt[8] == 0 || (a.Flags&addrFlagLoopback != 0 && pkt[8] < 2) {
			pkt[8] = 64
		}
		be.PutUint16(pkt[10:12], 0)
		be.PutUint16(pkt[10:12], finishSum(sumWords(pkt[:ihl])))

		pkt[ihl] = icmpv4EchoReply
		pkt[ihl+1] = 0
		be.PutUint16(pkt[ihl+2:ihl+4], 0)
		be.PutUint16(pkt[ihl+2:ihl+4], finishSum(sumWords(pkt[ihl:])))

		replyAddr := a
		replyAddr.Flags &^= addrFlagSniffed | addrFlagImpostor | addrFlagIPv6 | addrFlagTCPChecksum | addrFlagUDPChecksum
		replyAddr.Flags |= addrFlagIPChecksum
		// WinDivert treats loopback packets as outbound-only; non-loopback replies inject inbound.
		if replyAddr.Flags&addrFlagLoopback != 0 {
			replyAddr.Flags |= addrFlagOutbound
		} else {
			replyAddr.Flags &^= addrFlagOutbound
		}
		return replyAddr, pkt, true

	case 6:
		if len(b) < 48 || 40+int(be.Uint16(b[4:6])) != len(b) ||
			b[6] != icmpv6Proto || b[40] != icmpv6EchoRequest || b[41] != 0 {
			return address{}, nil, false
		}
		src, _ := netip.AddrFromSlice(b[8:24])
		dst, _ := netip.AddrFromSlice(b[24:40])
		if !icmpAllowed(a, src, dst, loopback, intranet) {
			return address{}, nil, false
		}
		pkt := bytes.Clone(b)
		copy(pkt[8:24], b[24:40])
		copy(pkt[24:40], b[8:24])
		if pkt[7] == 0 || (a.Flags&addrFlagLoopback != 0 && pkt[7] < 2) {
			pkt[7] = 64
		}
		seg := pkt[40:]
		seg[0] = icmpv6EchoReply
		seg[1] = 0
		be.PutUint16(seg[2:4], 0)
		sum := finishSum(uint64(icmpv6Proto+len(seg)) + sumWords(pkt[8:40]) + sumWords(seg))
		be.PutUint16(seg[2:4], sum)

		replyAddr := a
		replyAddr.Flags &^= addrFlagSniffed | addrFlagImpostor | addrFlagIPChecksum | addrFlagTCPChecksum | addrFlagUDPChecksum
		replyAddr.Flags |= addrFlagIPv6
		if replyAddr.Flags&addrFlagLoopback != 0 {
			replyAddr.Flags |= addrFlagOutbound
		} else {
			replyAddr.Flags &^= addrFlagOutbound
		}
		return replyAddr, pkt, true

	default:
		return address{}, nil, false
	}
}

type delayedICMP struct {
	due  time.Time
	seq  uint64
	h    uintptr
	addr address
	pkt  []byte
	cost int64
}

type icmpHeap []delayedICMP

func (h icmpHeap) Len() int { return len(h) }
func (h icmpHeap) Less(i, j int) bool {
	if !h[i].due.Equal(h[j].due) {
		return h[i].due.Before(h[j].due)
	}
	return h[i].seq < h[j].seq
}
func (h icmpHeap) Swap(i, j int) { h[i], h[j] = h[j], h[i] }
func (h *icmpHeap) Push(x any)   { *h = append(*h, x.(delayedICMP)) }
func (h *icmpHeap) Pop() any {
	old := *h
	n := len(old)
	item := old[n-1]
	old[n-1] = delayedICMP{}
	*h = old[:n-1]
	return item
}

type icmpScheduler struct {
	ctx        context.Context
	now        func() time.Time
	deliver    func([]delayedICMP) error
	onErr      func(error)
	maxPackets int
	maxBytes   int64
	dropped    atomic.Int64

	mu           sync.Mutex
	closed       bool
	nextSeq      uint64
	pendingBytes int64
	queue        icmpHeap
	wake         chan struct{}
}

func newICMPScheduler(ctx context.Context, maxPackets int, maxBytes int64, deliver func([]delayedICMP) error, onErr func(error)) *icmpScheduler {
	if maxPackets <= 0 {
		maxPackets = maxPendingICMP
	}
	if maxBytes <= 0 {
		maxBytes = maxPendingICMPBytes
	}
	return &icmpScheduler{
		ctx:        ctx,
		now:        time.Now,
		deliver:    deliver,
		onErr:      onErr,
		maxPackets: maxPackets,
		maxBytes:   maxBytes,
		wake:       make(chan struct{}, 1),
	}
}

func (s *icmpScheduler) signal() {
	select {
	case s.wake <- struct{}{}:
	default:
	}
}

func (s *icmpScheduler) enqueue(h uintptr, addr address, pkt []byte, delay time.Duration) bool {
	if len(pkt) == 0 || s.ctx.Err() != nil {
		return false
	}
	cost := int64(max(minICMPBudgetCost, len(pkt)))
	s.mu.Lock()
	if s.closed || s.ctx.Err() != nil || len(s.queue) >= s.maxPackets || s.pendingBytes+cost > s.maxBytes {
		s.mu.Unlock()
		s.dropped.Add(1)
		return false
	}
	due := s.now().Add(delay)
	seq := s.nextSeq
	s.nextSeq++
	hadItems := len(s.queue) > 0
	prevEarliest := time.Time{}
	if hadItems {
		prevEarliest = s.queue[0].due
	}
	heap.Push(&s.queue, delayedICMP{due: due, seq: seq, h: h, addr: addr, pkt: pkt, cost: cost})
	s.pendingBytes += cost
	shouldWake := !hadItems || due.Before(prevEarliest)
	s.mu.Unlock()
	if shouldWake {
		s.signal()
	}
	return true
}

func (s *icmpScheduler) close() {
	s.mu.Lock()
	s.closed = true
	clear(s.queue)
	s.queue = nil
	s.pendingBytes = 0
	s.mu.Unlock()
	s.signal()
}

func (s *icmpScheduler) pending() (int, int64) {
	s.mu.Lock()
	defer s.mu.Unlock()
	return len(s.queue), s.pendingBytes
}

func (s *icmpScheduler) run() {
	var timer *time.Timer
	defer func() {
		if timer != nil {
			timer.Stop()
		}
		s.close()
	}()
	var ready []delayedICMP
	for {
		s.mu.Lock()
		if s.closed || s.ctx.Err() != nil {
			s.mu.Unlock()
			return
		}
		if len(s.queue) == 0 {
			s.mu.Unlock()
			select {
			case <-s.ctx.Done():
				return
			case <-s.wake:
				continue
			}
		}
		now := s.now()
		if wait := s.queue[0].due.Sub(now); wait > 0 {
			s.mu.Unlock()
			if timer == nil {
				timer = time.NewTimer(wait)
			} else {
				timer.Reset(wait)
			}
			select {
			case <-s.ctx.Done():
				return
			case <-s.wake:
				timer.Stop()
				continue
			case <-timer.C:
				continue
			}
		}
		ready = ready[:0]
		for len(s.queue) > 0 && len(ready) < batchSize && !s.queue[0].due.After(now) {
			item := heap.Pop(&s.queue).(delayedICMP)
			s.pendingBytes -= item.cost
			ready = append(ready, item)
		}
		s.mu.Unlock()

		if err := s.deliver(ready); err != nil && s.onErr != nil && s.ctx.Err() == nil {
			s.onErr(err)
		}
		clear(ready)
	}
}

func (p *proxy) sendICMPBatch(items []delayedICMP) error {
	if len(items) == 0 || p.ctx.Err() != nil {
		return nil
	}
	out := batch{d: p.d}
	for i, item := range items {
		if i == 0 {
			out.h = item.h
		} else if item.h != out.h {
			if err := out.flush(); err != nil {
				return err
			}
			out.h = item.h
		}
		out.appendPacket(item.addr, item.pkt)
	}
	return out.flush()
}

func (p *proxy) handleICMP(out *batch, a address, b []byte, delay time.Duration, sched *icmpScheduler) error {
	if p.ctx.Err() != nil {
		return nil
	}
	replyAddr, replyPkt, ok := buildICMPEchoReply(a, b, p.cfg.netch.rules.Loopback, p.cfg.netch.rules.Intranet)
	if !ok {
		p.stats.pass.Add(1)
		out.appendPacket(a, b)
		return nil
	}
	if delay <= 0 || sched == nil {
		out.appendPacket(replyAddr, replyPkt)
		return nil
	}
	if !sched.enqueue(out.h, replyAddr, replyPkt, delay) {
		p.stats.dropped.Add(1)
	}
	return nil
}

func (p *proxy) startICMP(fail chan<- error) error {
	if !p.cfg.netch.rules.ICMP {
		return nil
	}
	delay := clampICMPDelay(p.cfg.netch.rules.ICMPDelay)
	filter := p.cfg.icmpFilter()
	var sched *icmpScheduler
	if delay > 0 {
		sched = newICMPScheduler(p.ctx, maxPendingICMP, maxPendingICMPBytes, p.sendICMPBatch, p.fail)
	}
	err := p.d.start(filter, 0, false, func(out *batch, a address, b []byte) error {
		return p.handleICMP(out, a, b, delay, sched)
	}, fail)
	if err != nil {
		if sched != nil {
			sched.close()
		}
		return err
	}
	if sched != nil {
		p.wg.Add(1)
		go func() {
			defer p.wg.Done()
			sched.run()
		}()
	}
	return nil
}
