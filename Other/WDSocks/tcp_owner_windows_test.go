package main

import (
	"net/netip"
	"testing"
)

func TestRetryAfterReinjectedSyn(t *testing.T) {
	for _, pair := range [][2]string{{"192.0.2.10:41000", "192.0.2.72:443"}, {"[2001:db8::1]:41000", "[2001:db8::2]:443"}} {
		key := tuple{netip.MustParseAddrPort(pair[0]), netip.MustParseAddrPort(pair[1]), tcp}
		app := owner{5176, 8848054}
		add := func(id owner, kind byte, at int64) event { return event{tuple: key, owner: id, kind: kind, stamp: at} }
		first := add(app, socketConnect, 10)
		system := add(owner{4, 9120279}, socketConnect, 20)
		// Match Windows MIB_TCPROW_OWNER_PID and MIB_TCP6ROW_OWNER_PID layouts.
		row := make([]byte, 24)
		le.PutUint32(row, 3)
		if key.src.Addr().Is6() {
			row = make([]byte, 56)
			le.PutUint32(row[48:], 3)
			copy(row, key.src.Addr().AsSlice())
			copy(row[24:], key.dst.Addr().AsSlice())
			be.PutUint16(row[20:], 41000)
			be.PutUint16(row[44:], 443)
		} else {
			copy(row[4:], key.src.Addr().AsSlice())
			copy(row[12:], key.dst.Addr().AsSlice())
			be.PutUint16(row[8:], 41000)
			be.PutUint16(row[16:], 443)
		}
		le.PutUint32(row[len(row)-4:], app.pid)
		table := append([]byte{1, 0, 0, 0}, row...)
		var idx index
		idx.record(add(owner{app.pid, 8848046}, socketBind, 5))
		idx.record(system)
		idx.record(first) // Arrival order differs from capture order.
		idx.record(add(system.owner, flowEstablished, 21))
		if !idx.lookup(key, 30).ambiguous {
			t.Fatal("expected competing owners")
		}
		if got := idx.retryOwner(key, 30, pendingTCPProcess(table, key)); got != app {
			t.Fatal(got)
		}
		if idx.retryOwner(key, 15, app.pid).pid != 0 {
			t.Fatal("future System event")
		}
		if pendingTCPProcess(append(append([]byte{2, 0, 0, 0}, row...), row...), key) != 0 {
			t.Fatal("duplicate SYN_SENT rows")
		}
		other := key
		other.dst = netip.AddrPortFrom(key.dst.Addr(), 444)
		if pendingTCPProcess(table, other) != 0 {
			t.Fatal("different remote port")
		}
		for _, pid := range []uint32{0, 4, 9999} {
			if idx.retryOwner(key, 30, pid).pid != 0 {
				t.Fatal(pid)
			}
		}
		for _, wrong := range []event{add(owner{9999, 42}, socketConnect, 24), add(owner{9999, 43}, socketBind, 24), add(owner{app.pid, 44}, socketConnect, 24), add(app, socketClose, 25)} {
			var conflicted index
			for _, e := range []event{first, system, wrong} {
				conflicted.record(e)
			}
			if conflicted.retryOwner(key, 30, app.pid).pid != 0 {
				t.Fatal(wrong)
			}
		}
		var bound index
		bound.record(add(app, socketBind, 5))
		bound.record(system)
		if bound.retryOwner(key, 30, app.pid).pid != 0 {
			t.Fatal("bind only")
		}
	}
}
