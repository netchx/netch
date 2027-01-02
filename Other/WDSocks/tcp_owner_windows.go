package main

import (
	"net/netip"
	"sync/atomic"
	"time"
)

// TCP_TABLE_OWNER_PID_CONNECTIONS uses network order for addresses and
// ports, native DWORDs for state and PID.
type tcpLayout struct{ size, local, remote, state, width, port int }

func tcpRows(data []byte, v6 bool) (tcpLayout, []byte) {
	l := tcpLayout{24, 4, 12, 0, 4, 4}
	if v6 {
		l = tcpLayout{56, 0, 24, 48, 16, 20}
	}
	if len(data) < 4 || int(le.Uint32(data)) > (len(data)-4)/l.size {
		return l, nil
	}
	return l, data[4 : 4+int(le.Uint32(data))*l.size]
}

func listenerPeers(data []byte, v6 bool, listen uint16) map[netip.AddrPort]bool {
	busy := make(map[netip.AddrPort]bool)
	l, rows := tcpRows(data, v6)
	for ; len(rows) > 0; rows = rows[l.size:] {
		if be.Uint16(rows[l.local+l.port:]) == listen {
			ip, _ := netip.AddrFromSlice(rows[l.remote : l.remote+l.width])
			busy[netip.AddrPortFrom(ip, be.Uint16(rows[l.remote+l.port:]))] = true
		}
	}
	return busy
}

func pendingTCPProcess(data []byte, t tuple) uint32 {
	if t.proto != tcp || !t.src.IsValid() || !t.dst.IsValid() || t.src.Addr().Is4() != t.dst.Addr().Is4() {
		return 0
	}
	l, rows := tcpRows(data, t.src.Addr().Is6())
	const synSent = 3
	var pid uint32
	for row := rows; len(row) > 0; row = row[l.size:] {
		if le.Uint32(row[l.state:]) != synSent || be.Uint16(row[l.local+l.port:]) != t.src.Port() || be.Uint16(row[l.remote+l.port:]) != t.dst.Port() {
			continue
		}
		src, _ := netip.AddrFromSlice(row[l.local : l.local+l.width])
		dst, _ := netip.AddrFromSlice(row[l.remote : l.remote+l.width])
		if src != t.src.Addr() || dst != t.dst.Addr() {
			continue
		}
		if pid != 0 {
			return 0
		}
		pid = le.Uint32(row[l.size-4:])
		if pid == 0 {
			return 0
		}
	}
	return pid
}

// Reinjecting a direct SYN can produce a second CONNECT and FLOW from
// System (PID 4). On retry require both a unique SYN_SENT table row and
// the original live, exact application CONNECT. Never infer from a bind.
func (idx *index) retryOwner(t tuple, stamp int64, pending uint32) owner {
	if pending == 0 || pending == 4 || t.proto != tcp {
		return owner{}
	}
	b := idx.bucket(t.src.Port())
	b.RLock()
	defer b.RUnlock()
	entries := b.view(t)
	var app owner
	var connect, system int64
	for i := range entries.len() {
		m := &entries.rows[entries.pos(i)]
		if !m.activeFor(t, stamp, entries) {
			continue
		}
		if m.pid == 4 && m.tuple == t && (m.kind == socketConnect || m.kind == flowEstablished) {
			system = max(system, m.stamp)
			continue
		}
		if m.pid != pending {
			return owner{}
		}
		if m.kind == socketConnect && m.tuple == t {
			if app.pid != 0 && app != m.owner {
				return owner{}
			}
			app, connect = m.owner, m.stamp
		}
	}
	if app.ep == 0 || system <= connect {
		return owner{}
	}
	return app
}

type synStats struct {
	checked, recovered, bindConflict, missed atomic.Uint64
}

func (p *proxy) synOwner(t tuple, stamp int64, who ownership, out *batch) owner {
	if who.pid != 0 && !who.ambiguous {
		return who.owner
	}
	if who.pid == 0 && !who.ambiguous {
		who = p.idx.waitOwner(t, stamp, who, out.remaining(2*time.Millisecond), p.ctx.Done())
	}
	if who.pid != 0 && !who.ambiguous {
		return who.owner
	}
	if p.ctx.Err() != nil {
		return owner{}
	}
	p.syn.checked.Add(1)
	if who.bindConflict {
		p.syn.bindConflict.Add(1)
	}
	data, err := ownerTable(t.src.Addr().Is6(), true)
	if err == nil {
		if pid := pendingTCPProcess(data, t); pid != 0 {
			// A late contradictory CONNECT wins over any table inference.
			current := p.idx.lookup(t, stamp)
			if who.ambiguous && !who.bindConflict || current.ambiguous && !current.bindConflict {
				if id := p.idx.retryOwner(t, stamp, pid); id.pid != 0 {
					p.syn.recovered.Add(1)
					return id
				}
			} else if (current.pid == 0 || current.pid == pid) && (who.pid == 0 || who.pid == pid) {
				p.syn.recovered.Add(1)
				return owner{pid: pid}
			}
		}
	}
	if !who.ambiguous {
		now := p.idx.waitOwner(t, stamp, who, out.remaining(25*time.Millisecond), p.ctx.Done())
		if !now.ambiguous && now.pid != 0 {
			return now.owner
		}
	}
	p.syn.missed.Add(1)
	return owner{}
}
