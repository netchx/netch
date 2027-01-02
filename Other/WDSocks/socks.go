package main

import (
	"context"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"net"
	"net/netip"
	"time"
)

var be = binary.BigEndian
var le = binary.LittleEndian

type upstream struct {
	server     netip.AddrPort
	user, pass string
}

func appendAddr(b []byte, a netip.AddrPort) []byte {
	if a.Addr().Is4() {
		b = append(b, 1)
	} else {
		b = append(b, 4)
	}
	b = append(b, a.Addr().AsSlice()...)
	return be.AppendUint16(b, a.Port())
}
func addrLen(typ byte) int {
	switch typ {
	case 1:
		return 4
	case 4:
		return 16
	}
	return 0
}
func readAddr(b []byte) (netip.AddrPort, []byte, error) {
	if len(b) > 1 && b[0] == 3 {
		// Some relays encode an IP literal as a SOCKS domain. Do not
		// resolve upstream-supplied names to infer a datagram source.
		n := int(b[1])
		if len(b) < 4+n {
			return netip.AddrPort{}, nil, io.ErrUnexpectedEOF
		}
		ip, err := netip.ParseAddr(string(b[2 : 2+n]))
		if err != nil || ip.Zone() != "" {
			return netip.AddrPort{}, nil, errors.New("UDP address must be an IP literal")
		}
		return netip.AddrPortFrom(ip.Unmap(), be.Uint16(b[2+n:])), b[4+n:], nil
	}
	if len(b) < 1 || addrLen(b[0]) == 0 || len(b) < 3+addrLen(b[0]) {
		return netip.AddrPort{}, nil, errors.New("unsupported or short SOCKS address")
	}
	n := addrLen(b[0])
	ip, _ := netip.AddrFromSlice(b[1 : n+1])
	return netip.AddrPortFrom(ip.Unmap(), be.Uint16(b[n+1:])), b[n+3:], nil
}
func (u upstream) dial(ctx context.Context, cmd byte, target netip.AddrPort) (net.Conn, netip.AddrPort, error) {
	var zero netip.AddrPort
	d := net.Dialer{Timeout: 6 * time.Second}
	c, err := d.DialContext(ctx, "tcp", u.server.String())
	if err != nil {
		return nil, zero, err
	}
	stop := context.AfterFunc(ctx, func() { c.Close() })
	defer stop()
	ok := false
	defer func() {
		if !ok {
			c.Close()
		}
	}()
	c.SetDeadline(time.Now().Add(6 * time.Second))
	method := byte(0)
	if u.user != "" {
		method = 2
	}
	var rep [4]byte
	request := func(b []byte, n int) error {
		if _, e := c.Write(b); e != nil {
			return e
		}
		_, e := io.ReadFull(c, rep[:n])
		return e
	}
	if err = request([]byte{5, 1, method}, 2); err != nil {
		return nil, zero, err
	}
	if rep[0] != 5 || rep[1] != method {
		return nil, zero, errors.New("SOCKS5 method rejected")
	}
	if method == 2 {
		b := append([]byte{1, byte(len(u.user))}, u.user...)
		b = append(b, byte(len(u.pass)))
		b = append(b, u.pass...)
		if err = request(b, 2); err != nil {
			return nil, zero, err
		}
		if rep[0] != 1 || rep[1] != 0 {
			return nil, zero, errors.New("SOCKS5 auth rejected")
		}
	}
	if _, err = c.Write(appendAddr([]byte{5, cmd, 0}, target)); err != nil {
		return nil, zero, err
	}
	bound, err := commandReply(c, cmd)
	if err != nil {
		return nil, zero, err
	}
	if bound.Addr().IsUnspecified() {
		bound = netip.AddrPortFrom(u.server.Addr(), bound.Port())
	}
	if cmd == 3 && bound.Port() == 0 {
		return nil, zero, errors.New("zero UDP relay port")
	}
	if !stop() {
		return nil, zero, ctx.Err()
	}
	c.SetDeadline(time.Time{})
	ok = true
	return c, bound, nil
}

// UDP ASSOCIATE has no application stream following its reply. Read the
// address in the same receive when possible. CONNECT must leave data unread.
func commandReply(r io.Reader, cmd byte) (netip.AddrPort, error) {
	var zero netip.AddrPort
	var buf [22]byte
	limit := 4
	if cmd == 3 {
		limit = len(buf)
	}
	n, err := io.ReadAtLeast(r, buf[:limit], 4)
	if err != nil {
		return zero, err
	}
	if buf[0] != 5 || buf[1] != 0 || buf[2] != 0 {
		return zero, fmt.Errorf("SOCKS5 command %d reply %d", cmd, buf[1])
	}
	size := 6 + addrLen(buf[3])
	if buf[3] == 3 {
		if n == 4 {
			if _, err = io.ReadFull(r, buf[4:5]); err != nil {
				return zero, err
			}
			n++
		}
		size = 7 + int(buf[4])
	} else if size == 6 {
		return zero, errors.New("bad SOCKS address type")
	}
	if n > size {
		return zero, errors.New("unexpected SOCKS5 control data")
	}
	b := buf[:]
	if size > len(b) {
		b = make([]byte, size)
		copy(b, buf[:n])
	}
	if n < size {
		if _, err = io.ReadFull(r, b[n:size]); err != nil {
			return zero, err
		}
	}
	if cmd == 1 && buf[3] == 3 {
		return zero, nil
	}
	bound, _, err := readAddr(b[3:size])
	return bound, err
}

func decodeUDP(b []byte) (netip.AddrPort, []byte, error) {
	if len(b) < 4 || b[0] != 0 || b[1] != 0 || b[2] != 0 {
		return netip.AddrPort{}, nil, errors.New("invalid or fragmented SOCKS5 UDP datagram")
	}
	return readAddr(b[3:])
}
