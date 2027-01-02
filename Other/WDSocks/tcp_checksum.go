package main

import "math/bits"

// Internet checksum: add native words with end-around carry, then return
// to network order and fold to 32 bits before adding the short suffix.
func sumWords(b []byte) uint64 {
	var s, c uint64
	for len(b) >= 64 {
		s, c = bits.Add64(s, le.Uint64(b), c)
		s, c = bits.Add64(s, le.Uint64(b[8:]), c)
		s, c = bits.Add64(s, le.Uint64(b[16:]), c)
		s, c = bits.Add64(s, le.Uint64(b[24:]), c)
		s, c = bits.Add64(s, le.Uint64(b[32:]), c)
		s, c = bits.Add64(s, le.Uint64(b[40:]), c)
		s, c = bits.Add64(s, le.Uint64(b[48:]), c)
		s, c = bits.Add64(s, le.Uint64(b[56:]), c)
		b = b[64:]
	}
	s = bits.ReverseBytes64(s + c)
	s = (s >> 32) + uint64(uint32(s))
	for len(b) >= 16 {
		s += uint64(be.Uint32(b)) + uint64(be.Uint32(b[4:])) + uint64(be.Uint32(b[8:])) + uint64(be.Uint32(b[12:]))
		b = b[16:]
	}
	for len(b) >= 2 {
		s += uint64(be.Uint16(b))
		b = b[2:]
	}
	if len(b) > 0 {
		s += uint64(b[0]) << 8
	}
	return s
}
func finishSum(s uint64) uint16 {
	for s > 65535 {
		s = (s & 65535) + (s >> 16)
	}
	return ^uint16(s)
}

// UDP and TCP both use the IP endpoints in their pseudo-header. IPv4
// options participate in the IP checksum, never the transport checksum.
func ipEndpoints(p []byte, h int, a *address) []byte {
	if p[0]>>4 == 6 {
		return p[8:40]
	}
	be.PutUint16(p[10:], 0)
	be.PutUint16(p[10:], finishSum(sumWords(p[:h])))
	a.Flags |= 1 << 5
	return p[12:20]
}

func udpChecksums(p []byte, h int, a *address) {
	endpoints := ipEndpoints(p, h, a)
	segment := p[h:]
	be.PutUint16(segment[6:], 0)
	sum := finishSum(uint64(udp+len(segment)) + sumWords(endpoints) + sumWords(segment))
	if sum == 0 {
		sum = 0xffff
	}
	be.PutUint16(segment[6:], sum)
	a.Flags |= 1 << 7
}

// Recompute fully even when the captured packet only has an offload seed.
// Called only for TCP segments validated by parse.
func tcpChecksums(p []byte, h int, a *address) {
	endpoints := ipEndpoints(p, h, a)
	segment := p[h:]
	be.PutUint16(segment[16:], 0)
	sum := uint64(tcp+len(segment)) + sumWords(endpoints)
	be.PutUint16(segment[16:], finishSum(sum+sumWords(segment)))
	a.Flags |= 1 << 6
}
