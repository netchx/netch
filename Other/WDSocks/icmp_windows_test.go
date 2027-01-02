package main

import (
	"bytes"
	"context"
	"net/netip"
	"os"
	"path/filepath"
	"sync"
	"testing"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

// Independent RFC 1071 one's-complement checksum verifier (never shares sumWords).
func refChecksum(parts ...[]byte) uint16 {
	var sum uint32
	for _, b := range parts {
		for i := 0; i+1 < len(b); i += 2 {
			sum += uint32(b[i])<<8 | uint32(b[i+1])
		}
		if len(b)%2 == 1 {
			sum += uint32(b[len(b)-1]) << 8
		}
	}
	for sum > 0xffff {
		sum = (sum & 0xffff) + (sum >> 16)
	}
	return ^uint16(sum)
}

func refICMPv6Checksum(pkt []byte) uint16 {
	var pseudo [40]byte
	copy(pseudo[0:16], pkt[8:24])
	copy(pseudo[16:32], pkt[24:40])
	be.PutUint32(pseudo[32:36], uint32(len(pkt)-40))
	pseudo[39] = icmpv6Proto
	return refChecksum(pseudo[:], pkt[40:])
}

func makeIPv4ICMP(src, dst string, typ, code byte, id, seq uint16, payload []byte, opts []byte, frag uint16, ttl byte) []byte {
	ihl := 20 + len(opts)
	total := ihl + 8 + len(payload)
	b := make([]byte, total)
	b[0] = byte(0x40 | (ihl / 4))
	be.PutUint16(b[2:4], uint16(total))
	be.PutUint16(b[4:6], 0x1234)
	be.PutUint16(b[6:8], frag)
	b[8] = ttl
	b[9] = icmpv4Proto
	copy(b[12:16], netip.MustParseAddr(src).AsSlice())
	copy(b[16:20], netip.MustParseAddr(dst).AsSlice())
	copy(b[20:ihl], opts)
	be.PutUint16(b[10:12], refChecksum(b[:ihl]))

	b[ihl] = typ
	b[ihl+1] = code
	be.PutUint16(b[ihl+4:ihl+6], id)
	be.PutUint16(b[ihl+6:ihl+8], seq)
	copy(b[ihl+8:], payload)
	be.PutUint16(b[ihl+2:ihl+4], refChecksum(b[ihl:]))
	return b
}

func makeIPv6ICMP(src, dst string, nextHdr, typ, code byte, id, seq uint16, payload []byte, hopLimit byte) []byte {
	segLen := 8 + len(payload)
	b := make([]byte, 40+segLen)
	b[0] = 0x60
	be.PutUint16(b[4:6], uint16(segLen))
	b[6] = nextHdr
	b[7] = hopLimit
	copy(b[8:24], netip.MustParseAddr(src).AsSlice())
	copy(b[24:40], netip.MustParseAddr(dst).AsSlice())
	b[40] = typ
	b[41] = code
	be.PutUint16(b[44:46], id)
	be.PutUint16(b[46:48], seq)
	copy(b[48:], payload)
	if nextHdr == icmpv6Proto {
		be.PutUint16(b[42:44], refICMPv6Checksum(b))
	}
	return b
}

func TestICMPEchoReplyIPv4(t *testing.T) {
	cases := []struct {
		name     string
		src, dst string
		payload  []byte
		opts     []byte
		frag     uint16
		ttl      byte
		wantTTL  byte
		loopFlag bool
		loopRule bool
	}{
		{
			name: "standard even payload with DF",
			src:  "192.168.1.5", dst: "1.1.1.1",
			payload: []byte("abcdefgh"), frag: 0x4000, ttl: 128, wantTTL: 128,
		},
		{
			name: "odd payload with IPv4 options",
			src:  "10.0.0.2", dst: "8.8.8.8",
			payload: []byte("odd-len-payload"), opts: []byte{1, 1, 1, 0}, ttl: 64, wantTTL: 64,
		},
		{
			name: "empty payload and zero TTL normalized",
			src:  "198.51.100.2", dst: "203.0.113.9",
			payload: nil, ttl: 0, wantTTL: 64,
		},
		{
			name: "loopback echo enabled keeps outbound flag",
			src:  "127.0.0.1", dst: "127.0.0.1",
			payload: []byte("loop"), ttl: 1, wantTTL: 64, loopFlag: true, loopRule: true,
		},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			req := makeIPv4ICMP(tc.src, tc.dst, icmpv4EchoRequest, 0, 0x4242, 7, tc.payload, tc.opts, tc.frag, tc.ttl)
			orig := bytes.Clone(req)
			a := address{Flags: addrFlagOutbound}
			if tc.loopFlag {
				a.Flags |= addrFlagLoopback
			}
			a.Data[0] = 9 // interface index marker

			ra, rep, ok := buildICMPEchoReply(a, req, tc.loopRule, false)
			if !ok {
				t.Fatal("expected echo reply")
			}
			if !bytes.Equal(req, orig) {
				t.Fatal("input buffer was mutated")
			}
			ihl := 20 + len(tc.opts)
			if len(rep) != len(req) || rep[8] != tc.wantTTL || rep[ihl] != icmpv4EchoReply || rep[ihl+1] != 0 {
				t.Fatalf("unexpected header: len=%d ttl=%d type=%d code=%d", len(rep), rep[8], rep[ihl], rep[ihl+1])
			}
			if !bytes.Equal(rep[12:16], req[16:20]) || !bytes.Equal(rep[16:20], req[12:16]) {
				t.Fatal("IPv4 addresses not swapped")
			}
			if !bytes.Equal(rep[20:ihl], tc.opts) || !bytes.Equal(rep[ihl+4:], req[ihl+4:]) {
				t.Fatal("options or echo identifier/seq/payload changed")
			}
			if got := refChecksum(rep[:ihl]); got != 0 {
				t.Fatalf("invalid IPv4 header checksum residual: 0x%04x", got)
			}
			if got := refChecksum(rep[ihl:]); got != 0 {
				t.Fatalf("invalid ICMPv4 checksum residual: 0x%04x", got)
			}
			if ra.Data[0] != 9 || ra.Flags&addrFlagIPChecksum == 0 || ra.Flags&addrFlagIPv6 != 0 {
				t.Fatalf("unexpected reply address: %+v", ra)
			}
			wantOutbound := tc.loopFlag
			if (ra.Flags&addrFlagOutbound != 0) != wantOutbound {
				t.Fatalf("outbound flag = %v, want %v", ra.Flags&addrFlagOutbound != 0, wantOutbound)
			}
		})
	}
}

func TestICMPEchoReplyIPv6(t *testing.T) {
	cases := []struct {
		name     string
		src, dst string
		payload  []byte
		hop      byte
		wantHop  byte
		loopFlag bool
		loopRule bool
	}{
		{
			name: "public IPv6 even payload",
			src:  "2001:db8:1::10", dst: "2606:4700:4700::1111",
			payload: []byte("0123456789abcdef"), hop: 128, wantHop: 128,
		},
		{
			name: "public IPv6 odd payload and zero hop limit",
			src:  "fe80::10", dst: "2606:4700:4700::1001",
			payload: []byte("abc"), hop: 0, wantHop: 64,
		},
		{
			name: "public IPv6 empty payload",
			src:  "2001:db8:1::10", dst: "2001:4860:4860::8888",
			payload: nil, hop: 64, wantHop: 64,
		},
		{
			name: "loopback IPv6 enabled",
			src:  "::1", dst: "::1",
			payload: []byte("v6loop!"), hop: 1, wantHop: 64, loopFlag: true, loopRule: true,
		},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			req := makeIPv6ICMP(tc.src, tc.dst, icmpv6Proto, icmpv6EchoRequest, 0, 0x1357, 11, tc.payload, tc.hop)
			orig := bytes.Clone(req)
			a := address{Flags: addrFlagOutbound | addrFlagIPv6}
			if tc.loopFlag {
				a.Flags |= addrFlagLoopback
			}
			a.Data[0] = 5

			ra, rep, ok := buildICMPEchoReply(a, req, tc.loopRule, false)
			if !ok {
				t.Fatal("expected IPv6 echo reply")
			}
			if !bytes.Equal(req, orig) {
				t.Fatal("input buffer was mutated")
			}
			if len(rep) != len(req) || rep[7] != tc.wantHop || rep[40] != icmpv6EchoReply || rep[41] != 0 {
				t.Fatalf("unexpected IPv6 header: len=%d hop=%d type=%d code=%d", len(rep), rep[7], rep[40], rep[41])
			}
			if !bytes.Equal(rep[8:24], req[24:40]) || !bytes.Equal(rep[24:40], req[8:24]) {
				t.Fatal("IPv6 addresses not swapped")
			}
			if !bytes.Equal(rep[44:], req[44:]) {
				t.Fatal("echo identifier/seq/payload changed")
			}
			if got := refICMPv6Checksum(rep); got != 0 {
				t.Fatalf("invalid ICMPv6 checksum residual: 0x%04x", got)
			}
			if ra.Data[0] != 5 || ra.Flags&addrFlagIPv6 == 0 || ra.Flags&addrFlagIPChecksum != 0 {
				t.Fatalf("unexpected reply address: %+v", ra)
			}
			wantOutbound := tc.loopFlag
			if (ra.Flags&addrFlagOutbound != 0) != wantOutbound {
				t.Fatalf("outbound flag = %v, want %v", ra.Flags&addrFlagOutbound != 0, wantOutbound)
			}
		})
	}
}

func TestICMPNegativeAndPassThrough(t *testing.T) {
	outAddr := address{Flags: addrFlagOutbound}
	outAddr6 := address{Flags: addrFlagOutbound | addrFlagIPv6}

	// Build malformed and non-echo cases that must pass through untouched.
	truncatedV4 := makeIPv4ICMP("192.168.1.5", "1.1.1.1", icmpv4EchoRequest, 0, 1, 1, []byte("hello"), nil, 0, 64)
	truncatedV4 = truncatedV4[:len(truncatedV4)-1]

	badProtoV4 := makeIPv4ICMP("192.168.1.5", "1.1.1.1", icmpv4EchoRequest, 0, 1, 1, []byte("hello"), nil, 0, 64)
	badProtoV4[9] = udp

	badIHL := makeIPv4ICMP("192.168.1.5", "1.1.1.1", icmpv4EchoRequest, 0, 1, 1, []byte("hello"), nil, 0, 64)
	badIHL[0] = 0x44 // IHL=4 (16 bytes)

	truncatedV6 := makeIPv6ICMP("2001:db8::1", "2606:4700:4700::1111", icmpv6Proto, icmpv6EchoRequest, 0, 1, 1, []byte("hi"), 64)
	truncatedV6 = truncatedV6[:len(truncatedV6)-1]

	cases := []struct {
		name string
		a    address
		pkt  []byte
	}{
		{"v4 echo reply", outAddr, makeIPv4ICMP("192.168.1.5", "1.1.1.1", icmpv4EchoReply, 0, 1, 1, []byte("x"), nil, 0, 64)},
		{"v4 dest unreachable", outAddr, makeIPv4ICMP("192.168.1.5", "1.1.1.1", 3, 3, 1, 1, []byte("x"), nil, 0, 64)},
		{"v4 time exceeded", outAddr, makeIPv4ICMP("192.168.1.5", "1.1.1.1", 11, 0, 1, 1, []byte("x"), nil, 0, 64)},
		{"v4 non-zero echo code", outAddr, makeIPv4ICMP("192.168.1.5", "1.1.1.1", icmpv4EchoRequest, 1, 1, 1, []byte("x"), nil, 0, 64)},
		{"v4 MF fragment", outAddr, makeIPv4ICMP("192.168.1.5", "1.1.1.1", icmpv4EchoRequest, 0, 1, 1, []byte("x"), nil, 0x2000, 64)},
		{"v4 non-zero frag offset", outAddr, makeIPv4ICMP("192.168.1.5", "1.1.1.1", icmpv4EchoRequest, 0, 1, 1, []byte("x"), nil, 0x0008, 64)},
		{"v4 truncated length mismatch", outAddr, truncatedV4},
		{"v4 short packet", outAddr, make([]byte, 24)},
		{"v4 bad proto", outAddr, badProtoV4},
		{"v4 bad IHL", outAddr, badIHL},
		{"v4 inbound direction", address{Flags: 0}, makeIPv4ICMP("192.168.1.5", "1.1.1.1", icmpv4EchoRequest, 0, 1, 1, []byte("x"), nil, 0, 64)},
		{"v4 impostor packet", address{Flags: addrFlagOutbound | addrFlagImpostor}, makeIPv4ICMP("192.168.1.5", "1.1.1.1", icmpv4EchoRequest, 0, 1, 1, []byte("x"), nil, 0, 64)},
		{"v4 multicast dst", outAddr, makeIPv4ICMP("192.168.1.5", "224.0.0.1", icmpv4EchoRequest, 0, 1, 1, []byte("x"), nil, 0, 64)},
		{"v4 broadcast dst", outAddr, makeIPv4ICMP("192.168.1.5", "255.255.255.255", icmpv4EchoRequest, 0, 1, 1, []byte("x"), nil, 0, 64)},
		{"v4 unspecified dst", outAddr, makeIPv4ICMP("192.168.1.5", "0.0.0.0", icmpv4EchoRequest, 0, 1, 1, []byte("x"), nil, 0, 64)},
		{"v6 echo reply", outAddr6, makeIPv6ICMP("2001:db8::1", "2606:4700:4700::1111", icmpv6Proto, icmpv6EchoReply, 0, 1, 1, []byte("x"), 64)},
		{"v6 packet too big", outAddr6, makeIPv6ICMP("2001:db8::1", "2606:4700:4700::1111", icmpv6Proto, 2, 0, 1, 1, []byte("x"), 64)},
		{"v6 neighbor solicitation", outAddr6, makeIPv6ICMP("fe80::1", "fe80::2", icmpv6Proto, 135, 0, 1, 1, []byte("x"), 255)},
		{"v6 non-zero echo code", outAddr6, makeIPv6ICMP("2001:db8::1", "2606:4700:4700::1111", icmpv6Proto, icmpv6EchoRequest, 1, 1, 1, []byte("x"), 64)},
		{"v6 fragment extension header", outAddr6, makeIPv6ICMP("2001:db8::1", "2606:4700:4700::1111", 44, icmpv6EchoRequest, 0, 1, 1, []byte("x"), 64)},
		{"v6 truncated", outAddr6, truncatedV6},
		{"v6 multicast dst", outAddr6, makeIPv6ICMP("fe80::1", "ff02::1", icmpv6Proto, icmpv6EchoRequest, 0, 1, 1, []byte("x"), 64)},
		{"v6 unspecified dst", outAddr6, makeIPv6ICMP("2001:db8::1", "::", icmpv6Proto, icmpv6EchoRequest, 0, 1, 1, []byte("x"), 64)},
	}

	p := &proxy{ctx: context.Background()}
	p.cfg.netch.rules.ICMP = true
	p.cfg.netch.rules.Loopback = true
	p.cfg.netch.rules.Intranet = true

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			var out batch
			before := p.stats.pass.Load()
			if err := p.handleICMP(&out, tc.a, tc.pkt, 0, nil); err != nil {
				t.Fatal(err)
			}
			if p.stats.pass.Load() != before+1 {
				t.Fatal("expected pass-through counter increment")
			}
			if len(out.addr) != 1 || out.addr[0] != tc.a || !bytes.Equal(out.data, tc.pkt) {
				t.Fatal("packet was not passed through unchanged")
			}
		})
	}
}

func TestICMPExceptionSemantics(t *testing.T) {
	intranetDsts := []string{
		"10.0.0.1", "100.64.0.1", "100.127.255.254", "169.254.1.1",
		"172.16.0.1", "172.31.255.254", "192.0.0.1", "192.168.1.1",
		"198.18.0.1", "198.19.255.254", "fe80::1", "fc00::1", "fd12:3456::1",
	}
	publicDsts := []string{
		"1.1.1.1", "9.255.255.255", "100.63.255.255", "100.128.0.1",
		"172.15.255.255", "172.32.0.1", "192.0.1.1", "198.17.255.255",
		"198.20.0.1", "2606:4700:4700::1111", "fbff::1", "fe00::1", "fe7f::1", "fec0::1",
	}
	loopbackDsts := []string{"127.0.0.1", "127.1.2.3", "::1"}

	check := func(dst string, loopFlag, loopback, intranet bool) bool {
		ip := netip.MustParseAddr(dst)
		a := address{Flags: addrFlagOutbound}
		if loopFlag {
			a.Flags |= addrFlagLoopback
		}
		var pkt []byte
		if ip.Is4() {
			src := "192.168.1.10"
			if ip.IsLoopback() {
				src = "127.0.0.1"
			}
			pkt = makeIPv4ICMP(src, dst, icmpv4EchoRequest, 0, 1, 1, []byte("ping"), nil, 0, 64)
		} else {
			a.Flags |= addrFlagIPv6
			src := "fe80::10"
			if ip.IsLoopback() {
				src = "::1"
			}
			pkt = makeIPv6ICMP(src, dst, icmpv6Proto, icmpv6EchoRequest, 0, 1, 1, []byte("ping"), 64)
		}
		_, _, ok := buildICMPEchoReply(a, pkt, loopback, intranet)
		return ok
	}

	for _, loopback := range []bool{false, true} {
		for _, intranet := range []bool{false, true} {
			for _, dst := range publicDsts {
				if !check(dst, false, loopback, intranet) {
					t.Fatalf("public %s blocked for loopback=%v intranet=%v", dst, loopback, intranet)
				}
			}
			for _, dst := range intranetDsts {
				if got := check(dst, false, loopback, intranet); got != intranet {
					t.Fatalf("intranet %s got %v want %v (loopback=%v intranet=%v)", dst, got, intranet, loopback, intranet)
				}
			}
			for _, dst := range loopbackDsts {
				if got := check(dst, true, loopback, intranet); got != loopback {
					t.Fatalf("loopback %s got %v want %v (loopback=%v intranet=%v)", dst, got, loopback, loopback, intranet)
				}
			}
			// Host-local ping to own LAN IP carries Loopback flag even though IP is non-127.
			if got := check("192.168.1.10", true, loopback, intranet); got != (loopback && intranet) {
				t.Fatalf("local LAN loopback got %v want %v", got, loopback && intranet)
			}
		}
	}
}

func TestICMPDelayClampAndDisabledStart(t *testing.T) {
	for _, tc := range []struct {
		in   int
		want time.Duration
	}{
		{-10, 0},
		{0, 0},
		{1, time.Millisecond},
		{25, 25 * time.Millisecond},
		{60000, 60 * time.Second},
		{120000, 60 * time.Second},
	} {
		if got := clampICMPDelay(tc.in); got != tc.want {
			t.Fatalf("clampICMPDelay(%d) = %v, want %v", tc.in, got, tc.want)
		}
	}

	// Disabled ICMP must be a no-op without touching driver state.
	p := &proxy{ctx: context.Background()}
	if err := p.startICMP(nil); err != nil {
		t.Fatalf("disabled startICMP failed: %v", err)
	}

	// Zero-delay echo replies inject immediately in the current batch.
	p.cfg.netch.rules.ICMP = true
	var out batch
	req := makeIPv4ICMP("192.168.1.5", "1.1.1.1", icmpv4EchoRequest, 0, 10, 20, []byte("fast"), nil, 0, 64)
	if err := p.handleICMP(&out, address{Flags: addrFlagOutbound}, req, 0, nil); err != nil {
		t.Fatal(err)
	}
	if len(out.addr) != 1 || out.data[20] != icmpv4EchoReply || out.addr[0].Flags&addrFlagOutbound != 0 {
		t.Fatal("expected immediate inbound echo reply in batch")
	}

	// Canceled proxy context stops both immediate handling and batch sending cleanly.
	cctx, cancel := context.WithCancel(context.Background())
	cancel()
	cp := &proxy{ctx: cctx}
	cp.cfg.netch.rules.ICMP = true
	var canceledOut batch
	if err := cp.handleICMP(&canceledOut, address{Flags: addrFlagOutbound}, req, 0, nil); err != nil {
		t.Fatal(err)
	}
	if len(canceledOut.addr) != 0 {
		t.Fatal("canceled context must not emit packets")
	}
	if err := cp.sendICMPBatch([]delayedICMP{{h: 1, pkt: req}}); err != nil {
		t.Fatalf("sendICMPBatch after cancel failed: %v", err)
	}
}

func TestICMPSchedulerFIFOTieBreak(t *testing.T) {
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()

	fixed := time.Unix(1700000000, 0)
	var mu sync.Mutex
	var order []uint16
	doneCh := make(chan struct{}, 1)

	sched := newICMPScheduler(ctx, maxPendingICMP, maxPendingICMPBytes, func(items []delayedICMP) error {
		mu.Lock()
		for _, item := range items {
			order = append(order, be.Uint16(item.pkt[26:28]))
		}
		if len(order) == 4 {
			select {
			case doneCh <- struct{}{}:
			default:
			}
		}
		mu.Unlock()
		return nil
	}, nil)
	sched.now = func() time.Time { return fixed }

	for seq := uint16(1); seq <= 4; seq++ {
		req := makeIPv4ICMP("10.0.0.2", "1.1.1.1", icmpv4EchoRequest, 0, 1, seq, []byte("fifo"), nil, 0, 64)
		_, rep, _ := buildICMPEchoReply(address{Flags: addrFlagOutbound}, req, false, false)
		if !sched.enqueue(1, address{}, rep, 0) {
			t.Fatalf("enqueue %d failed", seq)
		}
	}

	exited := make(chan struct{})
	go func() {
		defer close(exited)
		sched.run()
	}()

	select {
	case <-doneCh:
	case <-time.After(time.Second):
		t.Fatal("timed out waiting for FIFO batch delivery")
	}
	cancel()
	<-exited

	mu.Lock()
	defer mu.Unlock()
	if len(order) != 4 || order[0] != 1 || order[1] != 2 || order[2] != 3 || order[3] != 4 {
		t.Fatalf("FIFO tie-break violated: %v", order)
	}
}

func TestICMPSchedulerDelayOrderingAndCancel(t *testing.T) {
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()

	var mu sync.Mutex
	type delivery struct {
		seq uint16
		at  time.Time
	}
	var got []delivery
	delivered := make(chan struct{}, 8)

	sched := newICMPScheduler(ctx, maxPendingICMP, maxPendingICMPBytes, func(items []delayedICMP) error {
		now := time.Now()
		mu.Lock()
		for _, item := range items {
			got = append(got, delivery{seq: be.Uint16(item.pkt[26:28]), at: now})
		}
		mu.Unlock()
		for range items {
			delivered <- struct{}{}
		}
		return nil
	}, nil)

	done := make(chan struct{})
	go func() {
		defer close(done)
		sched.run()
	}()

	mkReply := func(seq uint16) []byte {
		req := makeIPv4ICMP("10.0.0.2", "1.1.1.1", icmpv4EchoRequest, 0, 1, seq, []byte("ping"), nil, 0, 64)
		_, rep, ok := buildICMPEchoReply(address{Flags: addrFlagOutbound}, req, false, false)
		if !ok {
			t.Fatal("build reply failed")
		}
		return rep
	}

	start := time.Now()
	if !sched.enqueue(1, address{}, mkReply(1), 140*time.Millisecond) {
		t.Fatal("enqueue slow failed")
	}
	if !sched.enqueue(1, address{}, mkReply(2), 20*time.Millisecond) {
		t.Fatal("enqueue fast failed")
	}

	for range 2 {
		select {
		case <-delivered:
		case <-time.After(3 * time.Second):
			t.Fatal("timed out waiting for delayed replies")
		}
	}

	mu.Lock()
	if len(got) != 2 || got[0].seq != 2 || got[1].seq != 1 {
		mu.Unlock()
		t.Fatalf("unexpected delivery order: %+v", got)
	}
	fastElapsed := got[0].at.Sub(start)
	slowElapsed := got[1].at.Sub(start)
	mu.Unlock()
	if fastElapsed < 10*time.Millisecond || slowElapsed < 100*time.Millisecond {
		t.Fatalf("delays collapsed: fast=%v slow=%v", fastElapsed, slowElapsed)
	}

	// Queue a 5s reply and verify context cancellation exits and drains immediately.
	if !sched.enqueue(1, address{}, mkReply(9), 5*time.Second) {
		t.Fatal("enqueue long failed")
	}
	cancelStart := time.Now()
	cancel()
	select {
	case <-done:
	case <-time.After(500 * time.Millisecond):
		t.Fatal("scheduler did not exit promptly on cancel")
	}
	if time.Since(cancelStart) >= 500*time.Millisecond {
		t.Fatal("cancel took too long")
	}
	if n, bytesPending := sched.pending(); n != 0 || bytesPending != 0 {
		t.Fatalf("queue not drained on exit: count=%d bytes=%d", n, bytesPending)
	}
	mu.Lock()
	countAfterCancel := len(got)
	mu.Unlock()
	if countAfterCancel != 2 {
		t.Fatalf("canceled packet was delivered: total=%d", countAfterCancel)
	}
	if sched.enqueue(1, address{}, mkReply(10), 10*time.Millisecond) {
		t.Fatal("accepted packet after cancel")
	}
}

func TestICMPSchedulerQuotasAndDropAccounting(t *testing.T) {
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()

	// Packet count quota.
	schedCount := newICMPScheduler(ctx, 3, maxPendingICMPBytes, func([]delayedICMP) error { return nil }, nil)
	p := &proxy{ctx: ctx}
	p.cfg.netch.rules.ICMP = true
	req := makeIPv4ICMP("192.168.1.5", "1.1.1.1", icmpv4EchoRequest, 0, 1, 1, []byte("quota"), nil, 0, 64)
	var out batch
	for i := range 5 {
		if err := p.handleICMP(&out, address{Flags: addrFlagOutbound}, req, time.Second, schedCount); err != nil {
			t.Fatalf("iter %d: %v", i, err)
		}
	}
	if n, _ := schedCount.pending(); n != 3 {
		t.Fatalf("pending count = %d, want 3", n)
	}
	if p.stats.dropped.Load() != 2 || schedCount.dropped.Load() != 2 {
		t.Fatalf("dropped = %d/%d, want 2", p.stats.dropped.Load(), schedCount.dropped.Load())
	}
	if len(out.addr) != 0 {
		t.Fatal("saturated delayed requests must not leak into pass-through batch")
	}
	schedCount.close()
	if n, bytesPending := schedCount.pending(); n != 0 || bytesPending != 0 {
		t.Fatalf("close did not release queue: %d %d", n, bytesPending)
	}

	// Byte quota with large packets.
	schedBytes := newICMPScheduler(ctx, maxPendingICMP, 2048, func([]delayedICMP) error { return nil }, nil)
	big := make([]byte, 1000)
	if !schedBytes.enqueue(1, address{}, big, time.Second) {
		t.Fatal("first large packet rejected")
	}
	if !schedBytes.enqueue(1, address{}, big, time.Second) {
		t.Fatal("second large packet rejected")
	}
	if schedBytes.enqueue(1, address{}, make([]byte, 64), time.Second) {
		t.Fatal("third packet exceeded byte quota")
	}
	if n, bytesPending := schedBytes.pending(); n != 2 || bytesPending != 2000 {
		t.Fatalf("pending = (%d, %d), want (2, 2000)", n, bytesPending)
	}
	schedBytes.close()
}

func TestICMPFilterCompilationAndEval(t *testing.T) {
	dir, err := os.Getwd()
	if err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(filepath.Join(dir, "WinDivert.dll")); err != nil {
		t.Skip("WinDivert.dll not present in test directory")
	}
	if _, err := os.Stat(filepath.Join(dir, "WinDivert64.sys")); err != nil {
		t.Skip("WinDivert64.sys not present in test directory")
	}
	if err := verify(dir); err != nil {
		t.Fatal(err)
	}
	// User-mode filter compilation and evaluation only. Never open a driver handle.
	dll, err := windows.LoadDLL(filepath.Join(dir, "WinDivert.dll"))
	if err != nil {
		t.Fatal(err)
	}
	defer dll.Release()
	compile := dll.MustFindProc("WinDivertHelperCompileFilter")
	eval := dll.MustFindProc("WinDivertHelperEvalFilter")

	evalFilter := func(expr string, a address, pkt []byte) bool {
		src, err := windows.BytePtrFromString(expr)
		if err != nil {
			t.Fatal(err)
		}
		ok, _, _ := eval.Call(uintptr(unsafe.Pointer(src)), uintptr(unsafe.Pointer(&pkt[0])), uintptr(len(pkt)), uintptr(unsafe.Pointer(&a)))
		return ok != 0
	}

	for _, loopback := range []bool{false, true} {
		for _, intranet := range []bool{false, true} {
			expr := icmpFilter(loopback, intranet)
			exp, err := windows.BytePtrFromString(expr)
			if err != nil {
				t.Fatal(err)
			}
			var msg *byte
			var pos uint32
			ok, _, _ := compile.Call(uintptr(unsafe.Pointer(exp)), 0, 0, 0, uintptr(unsafe.Pointer(&msg)), uintptr(unsafe.Pointer(&pos)))
			if ok == 0 {
				t.Fatalf("compile failed (loopback=%v intranet=%v) at %d: %s\n%s", loopback, intranet, pos, windows.BytePtrToString(msg), expr)
			}

			out4 := address{Flags: addrFlagOutbound}
			out6 := address{Flags: addrFlagOutbound | addrFlagIPv6}
			loop4 := address{Flags: addrFlagOutbound | addrFlagLoopback}
			loop6 := address{Flags: addrFlagOutbound | addrFlagLoopback | addrFlagIPv6}

			samples := []struct {
				name string
				a    address
				pkt  []byte
				want bool
			}{
				{"v4 public echo", out4, makeIPv4ICMP("192.168.1.5", "1.1.1.1", icmpv4EchoRequest, 0, 1, 1, []byte("ok"), nil, 0x4000, 128), true},
				{"v6 public echo", out6, makeIPv6ICMP("2001:db8::1", "2606:4700:4700::1111", icmpv6Proto, icmpv6EchoRequest, 0, 1, 1, []byte("ok"), 128), true},
				{"v4 intranet echo", out4, makeIPv4ICMP("192.168.1.5", "192.168.1.1", icmpv4EchoRequest, 0, 1, 1, []byte("lan"), nil, 0, 64), intranet},
				{"v6 link-local echo", out6, makeIPv6ICMP("fe80::1", "fe80::2", icmpv6Proto, icmpv6EchoRequest, 0, 1, 1, []byte("ll"), 64), intranet},
				{"v6 ULA echo", out6, makeIPv6ICMP("fd00::1", "fd00::2", icmpv6Proto, icmpv6EchoRequest, 0, 1, 1, []byte("ula"), 64), intranet},
				{"v4 loopback echo", loop4, makeIPv4ICMP("127.0.0.1", "127.0.0.1", icmpv4EchoRequest, 0, 1, 1, []byte("lo"), nil, 0, 128), loopback},
				{"v6 loopback echo", loop6, makeIPv6ICMP("::1", "::1", icmpv6Proto, icmpv6EchoRequest, 0, 1, 1, []byte("lo"), 128), loopback},
				{"v4 echo reply never recaptured", loop4, makeIPv4ICMP("127.0.0.1", "127.0.0.1", icmpv4EchoReply, 0, 1, 1, []byte("lo"), nil, 0, 64), false},
				{"v6 echo reply never recaptured", loop6, makeIPv6ICMP("::1", "::1", icmpv6Proto, icmpv6EchoReply, 0, 1, 1, []byte("lo"), 64), false},
				{"v4 dest unreachable", out4, makeIPv4ICMP("192.168.1.5", "1.1.1.1", 3, 3, 1, 1, []byte("u"), nil, 0, 64), false},
				{"v4 fragmented MF", out4, makeIPv4ICMP("192.168.1.5", "1.1.1.1", icmpv4EchoRequest, 0, 1, 1, []byte("f"), nil, 0x2000, 64), false},
				{"v4 fragmented offset", out4, makeIPv4ICMP("192.168.1.5", "1.1.1.1", icmpv4EchoRequest, 0, 1, 1, []byte("f"), nil, 0x0004, 64), false},
				{"v6 neighbor solicitation", out6, makeIPv6ICMP("fe80::1", "fe80::2", icmpv6Proto, 135, 0, 1, 1, []byte("ns"), 255), false},
				{"v6 fragment ext header", out6, makeIPv6ICMP("2001:db8::1", "2606:4700:4700::1111", 44, icmpv6EchoRequest, 0, 1, 1, []byte("f"), 64), false},
				{"v4 multicast", out4, makeIPv4ICMP("192.168.1.5", "224.0.0.1", icmpv4EchoRequest, 0, 1, 1, []byte("m"), nil, 0, 64), false},
				{"v6 multicast", out6, makeIPv6ICMP("fe80::1", "ff02::1", icmpv6Proto, icmpv6EchoRequest, 0, 1, 1, []byte("m"), 64), false},
				{"inbound v4 echo", address{Flags: 0}, makeIPv4ICMP("1.1.1.1", "192.168.1.5", icmpv4EchoRequest, 0, 1, 1, []byte("in"), nil, 0, 64), false},
				{"impostor v4 echo", address{Flags: addrFlagOutbound | addrFlagImpostor}, makeIPv4ICMP("192.168.1.5", "1.1.1.1", icmpv4EchoRequest, 0, 1, 1, []byte("imp"), nil, 0, 64), false},
			}
			for _, s := range samples {
				if got := evalFilter(expr, s.a, s.pkt); got != s.want {
					t.Errorf("loopback=%v intranet=%v %s: eval=%v want=%v", loopback, intranet, s.name, got, s.want)
				}
			}
		}
	}
}
