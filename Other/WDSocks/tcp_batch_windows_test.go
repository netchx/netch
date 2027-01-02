package main

import (
	"bytes"
	"fmt"
	"net/netip"
	"testing"
)

// Test actual coalescing, not just the predicate. Reflection rewrites direction,
// loopback and the reply interface before the next segment is processed.
func TestLoopbackReflectionCoalescesOnlySameIngress(t *testing.T) {
	for _, v6 := range []bool{false, true} {
		h := 20
		src, dst := "192.0.2.10:40001", "192.0.2.72:443"
		if v6 {
			h = 40
			src, dst = "[2001:db8::1]:40001", "[2001:db8::2]:443"
		}
		r := &tcpRoute{original: tuple{netip.MustParseAddrPort(src), netip.MustParseAddrPort(dst), tcp}, peer: netip.AddrPortFrom(peerIP(v6), 42312)}
		r.ingress.Flags = 2
		r.ingress.Data[0] = 11
		for _, back := range []bool{false, true} {
			t.Run(fmt.Sprintf("v6=%t/back=%t", v6, back), func(t *testing.T) {
				a := r.ingress
				if back {
					a.Flags = 6
					a.Data[0] = 1
				}
				makeSegment := func(seq uint32, flags byte, body string) []byte {
					p := make([]byte, h+20+len(body))
					if v6 {
						p[0] = 0x60
						p[6] = tcp
						p[7] = 64
						be.PutUint16(p[4:], uint16(len(p)-40))
					} else {
						p[0] = 0x45
						p[8] = 64
						p[9] = tcp
						be.PutUint16(p[2:], uint16(len(p)))
					}
					p[h+12] = 0x50
					p[h+13] = flags
					be.PutUint32(p[h+4:], seq)
					copy(p[h+20:], body)
					return p
				}
				for _, change := range []string{"none", "interface", "flags", "gap", "retransmit"} {
					b := batch{listen: 39179}
					first, second := a, a
					second.Stamp++
					seq := uint32(103)
					switch change {
					case "interface":
						second.Data[0]++
					case "flags":
						second.Flags ^= 4
					case "gap":
						seq++
					case "retransmit":
						seq = 100
					}
					b.reflectTCP(first, makeSegment(100, 0x10, "abc"), h, r, back)
					b.reflectTCP(second, makeSegment(seq, 0x18, "defg"), h, r, back)
					b.finishTCP()
					if change != "none" {
						if b.merged != 0 || len(b.addr) != 2 {
							t.Fatalf("merged across %s", change)
						}
						continue
					}
					if b.merged != 1 || len(b.addr) != 1 || !bytes.Equal(b.data[h+20:], []byte("abcdefg")) || b.data[h+13] != 0x18 {
						t.Fatalf("contiguous segments not merged: %d", b.merged)
					}
					if back {
						if b.addr[0].Flags&6 != 0 || b.addr[0].Data[0] != 11 {
							t.Fatal("reply lost original interface")
						}
					} else if b.addr[0].Flags&6 != 6 {
						t.Fatal("missing loopback reflection")
					}
				}
			})
		}
	}
}
