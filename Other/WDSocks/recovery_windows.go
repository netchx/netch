package main

import (
	"fmt"
	"net/netip"
	"slices"
	"strings"
	"sync/atomic"
	"time"
	"unsafe"

	"github.com/tailscale/wf"
	"golang.org/x/sys/windows"
)

var aleAPI = windows.NewLazySystemDLL("fwpuclnt.dll")
var (
	aleOpen    = aleAPI.NewProc("FwpmEngineOpen0")
	aleClose   = aleAPI.NewProc("FwpmEngineClose0")
	aleFree    = aleAPI.NewProc("FwpmFreeMemory0")
	aleCreate  = aleAPI.NewProc("FwpsAleEndpointCreateEnumHandle0")
	aleEnum    = aleAPI.NewProc("FwpsAleEndpointEnum0")
	aleDestroy = aleAPI.NewProc("FwpsAleEndpointDestroyEnumHandle0")
	aleGet     = aleAPI.NewProc("FwpsAleEndpointGetById0")
)

// Windows SDK FWPS_ALE_ENDPOINT_PROPERTIES0, amd64. Ports and IPv4
// addresses use host order; IPv6 addresses are byte arrays.
type aleEndpoint struct {
	id                     uint64
	version                uint32
	local, remote          [16]byte
	protocol               uint8
	localPort, remotePort  uint16
	token, mainSA, quickSA uint64
	status, flags          uint32
	appSize                uint32
	app                    *uint16
}

func (ep *aleEndpoint) flow() tuple {
	addr := func(raw [16]byte, port uint16) netip.AddrPort {
		ip := netip.AddrFrom16(raw).Unmap()
		if ep.version == 0 {
			ip = netip.AddrFrom4([4]byte{raw[3], raw[2], raw[1], raw[0]})
		}
		return netip.AddrPortFrom(ip, port)
	}
	return tuple{addr(ep.local, ep.localPort), addr(ep.remote, ep.remotePort), ep.protocol}
}

func (ep *aleEndpoint) appPath() string {
	if ep.app == nil || ep.appSize == 0 || ep.appSize%2 != 0 {
		return ""
	}
	return windows.UTF16ToString(unsafe.Slice(ep.app, ep.appSize/2))
}

func withALEEngine(fn func(uintptr) error) error {
	const rpcAuthWinNT = 10
	var h windows.Handle
	if rc, _, _ := aleOpen.Call(0, rpcAuthWinNT, 0, 0, uintptr(unsafe.Pointer(&h))); rc != 0 {
		return windows.Errno(rc)
	}
	defer aleClose.Call(uintptr(h))
	return fn(uintptr(h))
}

// Windows SDK MIB_UDPROW_OWNER_MODULE / MIB_UDP6ROW_OWNER_MODULE, amd64.
// Each table begins with DWORD dwNumEntries followed by 4 bytes of padding
// to 8-byte align table[0].liCreateTimestamp.
type udpModuleRow4 struct {
	localAddr        [4]byte
	localPort        uint32
	owningPid        uint32
	_                uint32
	createTimestamp  int64
	flags            int32
	_                uint32
	owningModuleInfo [16]uint64
}

type udpModuleRow6 struct {
	localAddr        [16]byte
	localScopeID     uint32
	localPort        uint32
	owningPid        uint32
	_                uint32
	createTimestamp  int64
	flags            int32
	_                uint32
	owningModuleInfo [16]uint64
}

type udpBindingRow struct {
	addr      netip.Addr
	port      uint16
	pid       uint32
	createdAt int64
}

func readUDPModuleTable(ipv6 bool, buf []byte) ([]byte, error) {
	family := uintptr(windows.AF_INET)
	if ipv6 {
		family = windows.AF_INET6
	}
	const udpTableOwnerModule = 2
	if len(buf) == 0 {
		buf = make([]byte, 16384)
	}
	for {
		size := uint32(len(buf))
		code, _, _ := udpTable.Call(uintptr(unsafe.Pointer(&buf[0])), uintptr(unsafe.Pointer(&size)), 0, family, udpTableOwnerModule, 0)
		if code == uintptr(windows.ERROR_INSUFFICIENT_BUFFER) && size > uint32(len(buf)) {
			buf = make([]byte, int(size)+4096)
			continue
		}
		if code != 0 {
			return nil, fmt.Errorf("UDP module table: %w", windows.Errno(code))
		}
		return buf[:size], nil
	}
}

func parseUDPModuleTable(data []byte, ipv6 bool) ([]udpBindingRow, error) {
	if len(data) < 4 {
		return nil, fmt.Errorf("short UDP module table")
	}
	count := uint64(le.Uint32(data[:4]))
	if count == 0 {
		return nil, nil
	}
	const headerSize = 8
	rowSize := uint64(unsafe.Sizeof(udpModuleRow4{}))
	if ipv6 {
		rowSize = uint64(unsafe.Sizeof(udpModuleRow6{}))
	}
	if len(data) < headerSize || count > uint64(len(data)-headerSize)/rowSize {
		return nil, fmt.Errorf("short UDP module table")
	}
	rows := make([]udpBindingRow, 0, count)
	for i := uint64(0); i < count; i++ {
		raw := data[headerSize+i*rowSize:]
		if ipv6 {
			ip, _ := netip.AddrFromSlice(raw[:16])
			rows = append(rows, udpBindingRow{
				addr:      ip,
				port:      be.Uint16(raw[20:22]),
				pid:       le.Uint32(raw[24:28]),
				createdAt: int64(le.Uint64(raw[32:40])),
			})
		} else {
			ip, _ := netip.AddrFromSlice(raw[:4])
			rows = append(rows, udpBindingRow{
				addr:      ip,
				port:      be.Uint16(raw[4:6]),
				pid:       le.Uint32(raw[8:12]),
				createdAt: int64(le.Uint64(raw[16:24])),
			})
		}
	}
	return rows, nil
}

type aleEntry struct {
	id   uint64
	v6   bool
	flow tuple
	app  string
}

func (e aleEntry) isBoundOnly() bool {
	return e.flow.dst.Port() == 0 && e.flow.dst.Addr().IsUnspecified()
}

func (e aleEntry) hasRemote() bool {
	return e.flow.dst.Port() != 0 && !e.flow.dst.Addr().IsUnspecified()
}

func (e aleEntry) matchesLocal(local netip.AddrPort) bool {
	if e.v6 != local.Addr().Is6() || e.flow.src.Port() != local.Port() {
		return false
	}
	return e.flow.src.Addr() == local.Addr() || e.flow.src.Addr().IsUnspecified()
}

func (e aleEntry) matchesSocket(t tuple, id uint64) bool {
	if e.id != id || e.flow.proto != udp || e.v6 != t.src.Addr().Is6() || e.flow.src.Port() != t.src.Port() {
		return false
	}
	if e.flow.src != t.src && !e.flow.src.Addr().IsUnspecified() {
		return false
	}
	return e.flow.dst == t.dst || e.isBoundOnly()
}

type procSnapshot struct {
	pid       uint32
	image     string
	app       string
	createdAt int64
	handle    windows.Handle
	aliveFn   func() bool
}

func (s procSnapshot) alive() bool {
	if s.aliveFn != nil {
		return s.aliveFn()
	}
	if s.handle == 0 {
		return false
	}
	return (processRule{handle: s.handle}).alive()
}

func (s procSnapshot) close() {
	if s.handle != 0 {
		windows.CloseHandle(s.handle)
	}
}

type recoveryEnv struct {
	hasGuard    func(key string) (bool, error)
	enumALE     func() ([]aleEntry, error)
	getALE      func(id uint64) (aleEntry, bool, error)
	moduleTable func(ipv6 bool) ([]udpBindingRow, error)
	pidTable    func(ipv6 bool) ([]byte, error)
	inspectProc func(pid uint32) (procSnapshot, error)
}

func defaultRecoveryEnv() recoveryEnv {
	return recoveryEnv{
		hasGuard:    hasGuardEvent,
		enumALE:     enumALEEndpoints,
		getALE:      getALEEndpointByID,
		moduleTable: queryUDPModuleRows,
		pidTable: func(ipv6 bool) ([]byte, error) {
			return ownerTable(ipv6, false)
		},
		inspectProc: inspectLiveProcess,
	}
}

func hasGuardEvent(key string) (bool, error) {
	evt, err := windows.OpenEvent(windows.SYNCHRONIZE, false, windows.StringToUTF16Ptr(key))
	if err == windows.ERROR_FILE_NOT_FOUND {
		return false, nil
	}
	if err != nil {
		return false, err
	}
	windows.CloseHandle(evt)
	return true, nil
}

func enumALEEndpoints() ([]aleEntry, error) {
	var entries []aleEntry
	err := withALEEngine(func(h uintptr) error {
		var enum windows.Handle
		if rc, _, _ := aleCreate.Call(h, 0, uintptr(unsafe.Pointer(&enum))); rc != 0 {
			return windows.Errno(rc)
		}
		defer aleDestroy.Call(h, uintptr(enum))
		for {
			const page = 128
			var rows **aleEndpoint
			var count uint32
			if rc, _, _ := aleEnum.Call(h, uintptr(enum), page, uintptr(unsafe.Pointer(&rows)), uintptr(unsafe.Pointer(&count))); rc != 0 {
				return windows.Errno(rc)
			}
			for _, ep := range unsafe.Slice(rows, count) {
				if ep.version > 1 || ep.protocol != udp || ep.localPort == 0 || ep.id == 0 {
					continue
				}
				entries = append(entries, aleEntry{
					id:   ep.id,
					v6:   ep.version == 1,
					flow: ep.flow(),
					app:  ep.appPath(),
				})
			}
			if rows != nil {
				aleFree.Call(uintptr(unsafe.Pointer(&rows)))
			}
			if count < page {
				return nil
			}
		}
	})
	if err != nil {
		return nil, err
	}
	return entries, nil
}

func getALEEndpointByID(id uint64) (aleEntry, bool, error) {
	var out aleEntry
	var found bool
	err := withALEEngine(func(h uintptr) error {
		var ep *aleEndpoint
		if rc, _, _ := aleGet.Call(h, uintptr(id), uintptr(unsafe.Pointer(&ep))); rc != 0 {
			return windows.Errno(rc)
		}
		if ep == nil {
			return nil
		}
		defer aleFree.Call(uintptr(unsafe.Pointer(&ep)))
		if ep.version > 1 {
			return nil
		}
		out = aleEntry{
			id:   ep.id,
			v6:   ep.version == 1,
			flow: ep.flow(),
			app:  ep.appPath(),
		}
		found = true
		return nil
	})
	return out, found, err
}

func queryUDPModuleRows(ipv6 bool) ([]udpBindingRow, error) {
	raw, err := readUDPModuleTable(ipv6, nil)
	if err != nil {
		return nil, err
	}
	return parseUDPModuleTable(raw, ipv6)
}

func inspectLiveProcess(pid uint32) (procSnapshot, error) {
	h, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION|windows.SYNCHRONIZE, false, pid)
	if err != nil {
		return procSnapshot{}, err
	}
	image, err := processPath(h)
	if err != nil {
		windows.CloseHandle(h)
		return procSnapshot{}, err
	}
	app, err := wf.AppID(image)
	if err != nil || app == "" {
		windows.CloseHandle(h)
		if err == nil {
			err = fmt.Errorf("empty app ID")
		}
		return procSnapshot{}, err
	}
	var created, exited, kernel, user windows.Filetime
	if err := windows.GetProcessTimes(h, &created, &exited, &kernel, &user); err != nil {
		windows.CloseHandle(h)
		return procSnapshot{}, err
	}
	return procSnapshot{
		pid:       pid,
		image:     image,
		app:       app,
		createdAt: int64(created.HighDateTime)<<32 | int64(created.LowDateTime),
		handle:    h,
	}, nil
}

func (o options) inUDPScope(dst netip.AddrPort) bool {
	if !dst.IsValid() || dst.Port() == 0 || dst.Addr().IsUnspecified() {
		return false
	}
	if !o.netch.rules.Loopback && dst.Addr().IsLoopback() {
		return false
	}
	if o.netch.dns.IsValid() {
		if !o.netch.rules.UDP {
			return dst.Port() == 53
		}
		if !o.netch.rules.DNSInScope && dst.Port() == 53 {
			return true
		}
	} else if o.netch.id != "" && dst.Port() == 53 {
		return false
	}
	for _, scope := range o.prefixes {
		if scope.Contains(dst.Addr()) {
			return true
		}
	}
	return false
}

type portFamilyKey struct {
	v6   bool
	port uint16
}

type wildFlowKey struct {
	v6   bool
	port uint16
	dst  netip.AddrPort
}

type aleCandidate struct {
	id       uint64
	app      string
	conflict bool
}

type portTouch struct {
	all   bool
	addrs map[netip.Addr]bool
}

type recoveredMeta struct {
	app           string
	localAddr     netip.Addr
	port          uint16
	v6            bool
	createdAt     int64
	procCreatedAt int64
}

type recoveryState struct {
	env              recoveryEnv
	exactFlows       map[tuple]aleCandidate
	wildFlows        map[wildFlowKey]aleCandidate
	startupALEByPort map[portFamilyKey][]aleEntry
	startupBindings  map[portFamilyKey][]udpBindingRow
	startupProcTimes map[uint32]int64
	touchedPorts     map[portFamilyKey]portTouch
	closedEPs        map[uint64]bool
	failed           map[tuple]bool
	active           map[owner]recoveredMeta
	exactRemaining   atomic.Int32
}

func (r *recoveryState) markTouched(v6 bool, addr netip.Addr, port uint16, all bool) {
	if r.touchedPorts == nil {
		r.touchedPorts = make(map[portFamilyKey]portTouch)
	}
	k := portFamilyKey{v6, port}
	t := r.touchedPorts[k]
	if all || !addr.IsValid() || addr.IsUnspecified() {
		t.all = true
		t.addrs = nil
	} else if !t.all {
		if t.addrs == nil {
			t.addrs = make(map[netip.Addr]bool)
		}
		t.addrs[addr] = true
	}
	r.touchedPorts[k] = t
}

func (r *recoveryState) isTouched(local netip.AddrPort) bool {
	t, ok := r.touchedPorts[portFamilyKey{local.Addr().Is6(), local.Port()}]
	if !ok {
		return false
	}
	return t.all || t.addrs[local.Addr()]
}

func (r *recoveryState) hasStartupBinding(local netip.AddrPort) bool {
	for _, row := range r.startupBindings[portFamilyKey{local.Addr().Is6(), local.Port()}] {
		if row.addr == local.Addr() || row.addr.IsUnspecified() {
			return true
		}
	}
	return false
}

func (r *recoveryState) startupBindingMatches(local netip.AddrPort, live udpBindingRow) bool {
	if live.pid == 0 || live.createdAt == 0 {
		return false
	}
	for _, row := range r.startupBindings[portFamilyKey{local.Addr().Is6(), local.Port()}] {
		if row.pid == live.pid && row.addr == live.addr && row.port == live.port && row.createdAt == live.createdAt {
			return true
		}
	}
	return false
}

func (r *recoveryState) soleStartupBinding(local netip.AddrPort) (udpBindingRow, bool) {
	var found udpBindingRow
	var count int
	for _, row := range r.startupBindings[portFamilyKey{local.Addr().Is6(), local.Port()}] {
		if row.addr != local.Addr() && !row.addr.IsUnspecified() {
			continue
		}
		count++
		found = row
	}
	if count != 1 || found.pid == 0 || found.createdAt == 0 {
		return udpBindingRow{}, false
	}
	return found, true
}

func (r *recoveryState) soleStartupBoundALE(local netip.AddrPort) (aleEntry, bool) {
	entries := r.startupALEByPort[portFamilyKey{local.Addr().Is6(), local.Port()}]
	var bound aleEntry
	var haveBound bool
	var uniqueID uint64
	for _, ep := range entries {
		if !ep.matchesLocal(local) {
			continue
		}
		if uniqueID != 0 && uniqueID != ep.id {
			return aleEntry{}, false
		}
		uniqueID = ep.id
		if ep.isBoundOnly() {
			bound = ep
			haveBound = true
		}
	}
	if !haveBound || bound.id == 0 || bound.app == "" {
		return aleEntry{}, false
	}
	return bound, true
}

// Collect candidates only during a matching handoff in non-Netch mode, or
// for all Netch sessions (both process-only and CIDR-scoped). Duplicate
// tuples stay ineligible.
func (o options) recoveryCandidates() (map[tuple]uint64, error) {
	state, candidates, err := o.buildRecoveryState(defaultRecoveryEnv())
	if err != nil || state == nil {
		return nil, err
	}
	return candidates, nil
}

func (o options) buildRecoveryState(env recoveryEnv) (*recoveryState, map[tuple]uint64, error) {
	if o.netch.id == "" {
		ok, err := env.hasGuard(o.guardKey())
		if err != nil || !ok {
			return nil, nil, err
		}
	}
	aleRows, err := env.enumALE()
	if err != nil {
		return nil, nil, err
	}
	state := &recoveryState{
		env:              env,
		exactFlows:       make(map[tuple]aleCandidate),
		wildFlows:        make(map[wildFlowKey]aleCandidate),
		startupALEByPort: make(map[portFamilyKey][]aleEntry),
		startupBindings:  make(map[portFamilyKey][]udpBindingRow),
		startupProcTimes: make(map[uint32]int64),
		touchedPorts:     make(map[portFamilyKey]portTouch),
		closedEPs:        make(map[uint64]bool),
		failed:           make(map[tuple]bool),
		active:           make(map[owner]recoveredMeta),
	}
	candidates := make(map[tuple]uint64)
	for _, ep := range aleRows {
		if ep.flow.proto != udp || ep.flow.src.Port() == 0 || ep.id == 0 {
			continue
		}
		pk := portFamilyKey{ep.v6, ep.flow.src.Port()}
		state.startupALEByPort[pk] = append(state.startupALEByPort[pk], ep)
		if !ep.hasRemote() || !o.inUDPScope(ep.flow.dst) {
			continue
		}
		if ep.flow.src.Addr().IsUnspecified() {
			wk := wildFlowKey{ep.v6, ep.flow.src.Port(), ep.flow.dst}
			if old, ok := state.wildFlows[wk]; ok && (old.conflict || old.id != ep.id) {
				state.wildFlows[wk] = aleCandidate{conflict: true}
			} else {
				state.wildFlows[wk] = aleCandidate{id: ep.id, app: ep.app}
			}
			continue
		}
		if old, ok := state.exactFlows[ep.flow]; ok && (old.conflict || old.id != ep.id) {
			state.exactFlows[ep.flow] = aleCandidate{conflict: true}
			candidates[ep.flow] = 0
		} else {
			state.exactFlows[ep.flow] = aleCandidate{id: ep.id, app: ep.app}
			candidates[ep.flow] = ep.id
		}
	}
	// A wildcard-local flow to the same destination conflicts with any exact
	// flow on the same (family, localPort, dst).
	for t, c := range state.exactFlows {
		if wk, ok := state.wildFlows[wildFlowKey{t.src.Addr().Is6(), t.src.Port(), t.dst}]; ok {
			if wk.conflict || c.conflict || wk.id != c.id {
				state.exactFlows[t] = aleCandidate{conflict: true}
				state.wildFlows[wildFlowKey{t.src.Addr().Is6(), t.src.Port(), t.dst}] = aleCandidate{conflict: true}
				candidates[t] = 0
			}
		}
	}
	seenPIDs := make(map[uint32]bool)
	for _, v6 := range []bool{false, true} {
		rows, err := env.moduleTable(v6)
		if err != nil {
			return nil, nil, err
		}
		for _, row := range rows {
			if row.port == 0 {
				continue
			}
			pk := portFamilyKey{v6, row.port}
			state.startupBindings[pk] = append(state.startupBindings[pk], row)
			if row.pid != 0 && !seenPIDs[row.pid] {
				seenPIDs[row.pid] = true
				if ps, err := env.inspectProc(row.pid); err == nil {
					if ps.createdAt != 0 {
						state.startupProcTimes[row.pid] = ps.createdAt
					}
					ps.close()
				}
			}
		}
	}
	state.exactRemaining.Store(int32(len(state.exactFlows)))
	return state, candidates, nil
}

func soleUDPBinding(data []byte, local netip.AddrPort) uint32 {
	addrSize, offset := 4, 4
	if local.Addr().Is6() {
		addrSize, offset = 16, 20
	}
	size := offset + 8
	if len(data) < 4 || int(le.Uint32(data)) > (len(data)-4)/size {
		return 0
	}
	var pid uint32
	for i := 0; i < int(le.Uint32(data)); i++ {
		row := data[4+i*size:]
		if be.Uint16(row[offset:]) != local.Port() {
			continue
		}
		addr, _ := netip.AddrFromSlice(row[:addrSize])
		if addr != local.Addr() && !addr.IsUnspecified() {
			continue
		}
		if pid != 0 {
			return 0
		}
		pid = le.Uint32(row[offset+4:])
		if pid == 0 {
			return 0
		}
	}
	return pid
}

// Enumeration reports the flow. GetById also returns the underlying
// socket, for which a wildcard bind and an empty peer are legitimate.
// Accept that representation only for a previously exact flow, with the
// original endpoint ID, application and local port.
func (ep *aleEndpoint) matchesSocket(t tuple, id uint64) bool {
	if ep.version > 1 || ep.id != id || ep.protocol != udp || ep.localPort != t.src.Port() {
		return false
	}
	f := ep.flow()
	if f.src.Addr().Is4() != t.src.Addr().Is4() {
		return false
	}
	if f.src != t.src && !f.src.Addr().IsUnspecified() {
		return false
	}
	return f.dst == t.dst || (f.dst.Port() == 0 && f.dst.Addr().IsUnspecified())
}

func stillConnected(t tuple, id uint64, app string) bool {
	ep, ok, err := getALEEndpointByID(id)
	return err == nil && ok && ep.matchesSocket(t, id) && ep.app != "" && strings.EqualFold(ep.app, app)
}

func matchingUDPModuleRows(rows []udpBindingRow, local netip.AddrPort) []udpBindingRow {
	var matched []udpBindingRow
	for _, r := range rows {
		if r.port != local.Port() || r.addr.Is6() != local.Addr().Is6() {
			continue
		}
		if r.addr == local.Addr() || r.addr.IsUnspecified() {
			matched = append(matched, r)
		}
	}
	return matched
}

// Determine the unique receiver row matching Windows unicast UDP delivery
// semantics (exact local address overrides wildcard; multiple sockets for
// the same PID or multiple sockets at the winning specificity are ambiguous).
func uniqueUDPModuleReceiver(rows []udpBindingRow, local netip.AddrPort, pid uint32) (udpBindingRow, bool) {
	var exact, wild, samePID int
	var exactRow, wildRow udpBindingRow
	for _, r := range rows {
		if r.port != local.Port() || r.addr.Is6() != local.Addr().Is6() {
			continue
		}
		if r.addr == local.Addr() {
			exact++
			exactRow = r
		} else if r.addr.IsUnspecified() {
			wild++
			wildRow = r
		} else {
			continue
		}
		if r.pid == pid {
			samePID++
		}
	}
	if samePID != 1 {
		return udpBindingRow{}, false
	}
	if exact != 0 {
		if exact == 1 && exactRow.pid == pid {
			return exactRow, true
		}
		return udpBindingRow{}, false
	}
	if wild == 1 && wildRow.pid == pid {
		return wildRow, true
	}
	return udpBindingRow{}, false
}

func (idx *index) hasActiveBind(t tuple, stamp int64) (owner, bool) {
	b := idx.bucket(t.src.Port())
	b.RLock()
	entries := b.view(t)
	var found owner
	var has bool
	for i := range entries.len() {
		m := &entries.rows[entries.pos(i)]
		if m.kind != socketBind || m.stamp > stamp || !m.activeFor(t, stamp, entries) {
			continue
		}
		found = m.owner
		has = true
		break
	}
	b.RUnlock()
	return found, has
}

func hasEndpointClose(b *portBucket, port uint16, id owner) bool {
	for _, m := range b.ports[port] {
		if m.kind == socketClose && m.proto == udp && m.owner == id {
			return true
		}
	}
	return false
}

func (p *proxy) onRecoveryUDPEvent(c event) {
	rec := p.ownerReads[0].rec.Load()
	if rec == nil {
		return
	}
	p.recoveryMu.Lock()
	if c.kind == socketBind {
		rec.markTouched(c.src.Addr().Is6(), c.src.Addr(), c.src.Port(), c.src.Addr().IsUnspecified())
		p.recoveryMu.Unlock()
		return
	}
	if c.kind == socketClose {
		if c.src.Addr().IsUnspecified() {
			rec.markTouched(false, netip.Addr{}, c.src.Port(), true)
			rec.markTouched(true, netip.Addr{}, c.src.Port(), true)
		} else {
			rec.markTouched(c.src.Addr().Is6(), c.src.Addr(), c.src.Port(), false)
		}
		if c.ep != 0 {
			rec.closedEPs[c.ep] = true
			for t, cand := range rec.exactFlows {
				if cand.id == c.ep {
					delete(rec.exactFlows, t)
					delete(p.recovery, t)
				}
			}
			rec.exactRemaining.Store(int32(len(rec.exactFlows)))
			for wk, cand := range rec.wildFlows {
				if cand.id == c.ep {
					delete(rec.wildFlows, wk)
				}
			}
		}
		delete(rec.active, c.owner)
	}
	p.recoveryMu.Unlock()
}

type verifiedSender struct {
	id            owner
	app           string
	localAddr     netip.Addr
	createdAt     int64
	procCreatedAt int64
}

func (p *proxy) verifyALEFiveTuple(rec *recoveryState, t tuple, cand aleEntry, liveALE []aleEntry) (verifiedSender, bool) {
	if cand.id == 0 || cand.app == "" {
		return verifiedSender{}, false
	}
	liveEP, ok, err := rec.env.getALE(cand.id)
	if err != nil || !ok || !liveEP.matchesSocket(t, cand.id) || liveEP.app == "" || !strings.EqualFold(liveEP.app, cand.app) {
		return verifiedSender{}, false
	}
	rows, err := rec.env.moduleTable(t.src.Addr().Is6())
	if err != nil {
		return verifiedSender{}, false
	}
	matched := matchingUDPModuleRows(rows, t.src)
	if len(matched) == 0 {
		return verifiedSender{}, false
	}
	// If multiple bindings share the local address/port (or wildcard), require
	// full live ALE inspection to rule out any competing unconnected or
	// same-destination endpoint, and require every competing row to be readable
	// with exactly one row matching cand.app.
	if len(matched) > 1 {
		if liveALE == nil {
			liveALE, err = rec.env.enumALE()
			if err != nil {
				return verifiedSender{}, false
			}
		}
		for _, ep := range liveALE {
			if ep.id == cand.id || !ep.matchesLocal(t.src) {
				continue
			}
			if ep.isBoundOnly() || ep.flow.dst == t.dst {
				return verifiedSender{}, false
			}
		}
	}
	var winnerRow udpBindingRow
	var winnerProc procSnapshot
	var found bool
	defer func() {
		if found {
			winnerProc.close()
		}
	}()
	for _, r := range matched {
		if r.pid == 0 {
			return verifiedSender{}, false
		}
		ps, err := rec.env.inspectProc(r.pid)
		if err != nil {
			return verifiedSender{}, false
		}
		if strings.EqualFold(ps.app, liveEP.app) {
			if found {
				ps.close()
				return verifiedSender{}, false
			}
			winnerRow = r
			winnerProc = ps
			found = true
			continue
		}
		ps.close()
	}
	if !found || !winnerProc.alive() {
		return verifiedSender{}, false
	}
	if p.cfg.netch.id == "" && !p.cfg.selects(winnerRow.pid, winnerProc.image) {
		return verifiedSender{}, false
	}
	// Confirm this socket and process existed at startup (prevents post-startup
	// socket/PID reuse from being misattributed as a pre-existing endpoint),
	// and verify no competing unconnected or same-destination ALE endpoint
	// existed on the same local address/port at startup either.
	p.recoveryMu.Lock()
	bindingPreexisted := rec.startupBindingMatches(t.src, winnerRow)
	startupProcTime := rec.startupProcTimes[winnerRow.pid]
	epClosed := rec.closedEPs[cand.id]
	var startupConflict bool
	for _, ep := range rec.startupALEByPort[portFamilyKey{t.src.Addr().Is6(), t.src.Port()}] {
		if ep.id == cand.id || !ep.matchesLocal(t.src) {
			continue
		}
		if ep.isBoundOnly() || ep.flow.dst == t.dst {
			startupConflict = true
			break
		}
	}
	p.recoveryMu.Unlock()
	if epClosed || startupConflict || !bindingPreexisted || startupProcTime == 0 || winnerProc.createdAt != startupProcTime {
		return verifiedSender{}, false
	}
	// Re-verify GetById and process liveness after table/process checks.
	liveEP2, ok2, err2 := rec.env.getALE(cand.id)
	if err2 != nil || !ok2 || !liveEP2.matchesSocket(t, cand.id) || !strings.EqualFold(liveEP2.app, liveEP.app) || !winnerProc.alive() {
		return verifiedSender{}, false
	}
	return verifiedSender{
		id:            owner{winnerRow.pid, cand.id},
		app:           liveEP.app,
		localAddr:     winnerRow.addr,
		createdAt:     winnerRow.createdAt,
		procCreatedAt: winnerProc.createdAt,
	}, true
}

func (p *proxy) verifyPreexistingBound(rec *recoveryState, t tuple, stamp int64, liveALE []aleEntry) (verifiedSender, bool) {
	if _, activeBind := p.idx.hasActiveBind(t, stamp); activeBind {
		return verifiedSender{}, false
	}
	p.recoveryMu.Lock()
	touched := rec.isTouched(t.src)
	startupRow, soleRow := rec.soleStartupBinding(t.src)
	startupEP, soleALE := rec.soleStartupBoundALE(t.src)
	startupProcTime := rec.startupProcTimes[startupRow.pid]
	epClosed := rec.closedEPs[startupEP.id]
	p.recoveryMu.Unlock()
	if touched || !soleRow || !soleALE || epClosed || startupProcTime == 0 {
		return verifiedSender{}, false
	}
	// Verify live ALE still has ONLY this single endpoint ID on (v6, local)
	// and matching app.
	var sawLive bool
	for _, ep := range liveALE {
		if !ep.matchesLocal(t.src) {
			continue
		}
		if ep.id != startupEP.id || !strings.EqualFold(ep.app, startupEP.app) {
			return verifiedSender{}, false
		}
		if ep.isBoundOnly() || ep.flow.dst == t.dst {
			sawLive = true
		}
	}
	if !sawLive {
		return verifiedSender{}, false
	}
	liveEP, ok, err := rec.env.getALE(startupEP.id)
	if err != nil || !ok || !liveEP.matchesSocket(t, startupEP.id) || !strings.EqualFold(liveEP.app, startupEP.app) {
		return verifiedSender{}, false
	}
	rows, err := rec.env.moduleTable(t.src.Addr().Is6())
	if err != nil {
		return verifiedSender{}, false
	}
	matched := matchingUDPModuleRows(rows, t.src)
	if len(matched) != 1 {
		return verifiedSender{}, false
	}
	liveRow := matched[0]
	if liveRow.pid != startupRow.pid || liveRow.addr != startupRow.addr || liveRow.createdAt != startupRow.createdAt {
		return verifiedSender{}, false
	}
	ps, err := rec.env.inspectProc(liveRow.pid)
	if err != nil {
		return verifiedSender{}, false
	}
	defer ps.close()
	if !ps.alive() || ps.createdAt != startupProcTime || !strings.EqualFold(ps.app, startupEP.app) {
		return verifiedSender{}, false
	}
	if p.cfg.netch.id == "" && !p.cfg.selects(liveRow.pid, ps.image) {
		return verifiedSender{}, false
	}
	return verifiedSender{
		id:            owner{liveRow.pid, startupEP.id},
		app:           startupEP.app,
		localAddr:     liveRow.addr,
		createdAt:     liveRow.createdAt,
		procCreatedAt: ps.createdAt,
	}, true
}

// Legacy fallback when a unit test populates p.recovery directly without
// calling prepareRecovery().
func (p *proxy) recoverSenderLegacy(t tuple, stamp int64, missing ownership) ownership {
	p.recoveryMu.Lock()
	endpoint := p.recovery[t]
	delete(p.recovery, t)
	if endpoint == 0 || missing.pid != 0 || missing.shared || missing.ambiguous {
		p.recoveryMu.Unlock()
		return missing
	}
	p.recoveryChecks++
	p.recoveryMu.Unlock()
	if !p.cfg.netch.rules.AllDestinations && t.dst == p.cfg.up.server {
		return missing
	}
	rows, err := ownerTable(t.src.Addr().Is6(), false)
	if err != nil {
		return missing
	}
	pid := soleUDPBinding(rows, t.src)
	if pid == 0 {
		return missing
	}
	h, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION|windows.SYNCHRONIZE, false, pid)
	if err != nil {
		return missing
	}
	defer windows.CloseHandle(h)
	image, err := processPath(h)
	if err != nil || (p.cfg.netch.id == "" && !p.cfg.selects(pid, image)) {
		return missing
	}
	app, err := wf.AppID(image)
	if err != nil || app == "" || !stillConnected(t, endpoint, app) || !(processRule{handle: h}).alive() {
		return missing
	}
	id := owner{pid, endpoint}
	b := p.idx.bucket(t.src.Port())
	b.Lock()
	if b.binding[t.src.Port()] == missing.revision && !hasEndpointClose(b, t.src.Port(), id) {
		b.appendEvent(event{t, id, restoredUDP, stamp, time.Now()})
	}
	b.Unlock()
	got := p.idx.lookup(t, stamp)
	if got.owner == id && !got.ambiguous {
		p.recoveryMu.Lock()
		p.recovered++
		p.recoveryMu.Unlock()
	}
	return got
}

// Recover ownership for a pre-existing UDP socket when WinDivert missed its
// initial BIND/CONNECT/FLOW events. Never guesses by port alone.
func (p *proxy) recoverSender(t tuple, stamp int64, missing ownership) ownership {
	rec := p.ownerReads[0].rec.Load()
	if rec == nil {
		return p.recoverSenderLegacy(t, stamp, missing)
	}
	if missing.pid != 0 || missing.ambiguous {
		if rec.exactRemaining.Load() > 0 {
			p.recoveryMu.Lock()
			if _, ok := rec.exactFlows[t]; ok {
				delete(rec.exactFlows, t)
				delete(p.recovery, t)
				rec.exactRemaining.Store(int32(len(rec.exactFlows)))
			}
			p.recoveryMu.Unlock()
		}
		return missing
	}
	if !p.cfg.netch.rules.AllDestinations && t.dst == p.cfg.up.server {
		return missing
	}
	if missing.shared {
		p.recoveryMu.Lock()
		if _, ok := rec.exactFlows[t]; ok {
			delete(rec.exactFlows, t)
			delete(p.recovery, t)
			rec.exactRemaining.Store(int32(len(rec.exactFlows)))
		}
		p.recoveryMu.Unlock()
		return missing
	}

	wk := wildFlowKey{t.src.Addr().Is6(), t.src.Port(), t.dst}
	p.recoveryMu.Lock()
	exactCand, hasExact := rec.exactFlows[t]
	if hasExact {
		delete(rec.exactFlows, t)
		delete(p.recovery, t)
		rec.exactRemaining.Store(int32(len(rec.exactFlows)))
	}
	wildCand, hasWild := rec.wildFlows[wk]
	if hasWild {
		delete(rec.wildFlows, wk)
	}
	alreadyFailed := rec.failed[t]
	hasStartup := rec.hasStartupBinding(t.src)
	if (!hasExact && !hasWild && !hasStartup) || alreadyFailed {
		p.recoveryMu.Unlock()
		return missing
	}
	if (hasExact && exactCand.conflict) || (hasWild && wildCand.conflict) ||
		(hasExact && hasWild && exactCand.id != wildCand.id) {
		if len(rec.failed) < 4096 {
			rec.failed[t] = true
		}
		p.recoveryMu.Unlock()
		return missing
	}
	if len(rec.failed) < 4096 {
		rec.failed[t] = true
	}
	p.recoveryChecks++
	p.recoveryMu.Unlock()

	var verified verifiedSender
	var ok bool
	var usedBoundPath bool

	// Path A1: Startup exact or wildcard-local 5-tuple candidate.
	if hasExact || hasWild {
		c := exactCand
		if !hasExact {
			c = wildCand
		}
		cand := aleEntry{id: c.id, v6: t.src.Addr().Is6(), flow: t, app: c.app}
		verified, ok = p.verifyALEFiveTuple(rec, t, cand, nil)
	} else {
		// Path A2 & Path B: Pre-existing socket on (v6, t.src) without a
		// startup 5-tuple candidate. Query live ALE once.
		liveALE, err := rec.env.enumALE()
		if err != nil {
			return missing
		}
		var liveCand aleEntry
		var fiveTupleCount int
		var fiveTupleConflict bool
		for _, ep := range liveALE {
			if !ep.matchesLocal(t.src) || ep.flow.dst != t.dst {
				continue
			}
			if fiveTupleCount > 0 && liveCand.id != ep.id {
				fiveTupleConflict = true
				break
			}
			liveCand = ep
			fiveTupleCount = 1
		}
		if fiveTupleConflict {
			return missing
		}
		if fiveTupleCount == 1 {
			verified, ok = p.verifyALEFiveTuple(rec, t, liveCand, liveALE)
		} else {
			verified, ok = p.verifyPreexistingBound(rec, t, stamp, liveALE)
			usedBoundPath = true
		}
	}
	if !ok {
		return missing
	}

	if usedBoundPath {
		p.recoveryMu.Lock()
		stale := rec.isTouched(t.src) || rec.closedEPs[verified.id.ep]
		p.recoveryMu.Unlock()
		if stale {
			return missing
		}
	}
	b := p.idx.bucket(t.src.Port())
	b.Lock()
	canCommit := b.binding[t.src.Port()] == missing.revision && !hasEndpointClose(b, t.src.Port(), verified.id)
	if canCommit {
		b.appendEvent(event{t, verified.id, restoredUDP, stamp, time.Now()})
	}
	b.Unlock()
	if !canCommit {
		return missing
	}

	got := p.idx.lookup(t, stamp)
	if got.owner == verified.id && !got.ambiguous {
		p.recoveryMu.Lock()
		if !rec.closedEPs[verified.id.ep] {
			p.recovered++
			delete(rec.failed, t)
			rec.active[verified.id] = recoveredMeta{
				app:           verified.app,
				localAddr:     verified.localAddr,
				port:          t.src.Port(),
				v6:            t.src.Addr().Is6(),
				createdAt:     verified.createdAt,
				procCreatedAt: verified.procCreatedAt,
			}
		}
		p.recoveryMu.Unlock()
	}
	return got
}

func (p *proxy) recoveredReceiver(id owner) (recoveredMeta, bool) {
	rec := p.ownerReads[0].rec.Load()
	if rec == nil {
		return recoveredMeta{}, false
	}
	p.recoveryMu.Lock()
	meta, ok := rec.active[id]
	p.recoveryMu.Unlock()
	return meta, ok
}

func (p *proxy) invalidateRecovered(id owner) {
	rec := p.ownerReads[0].rec.Load()
	if rec == nil {
		return
	}
	p.recoveryMu.Lock()
	delete(rec.active, id)
	p.recoveryMu.Unlock()
}

// Re-verify that a recovered UDP socket is still the exact same kernel socket,
// ALE endpoint, and live process before delivering a proxied reply.
// Returns (live, uniqueReceiver, err).
func (p *proxy) verifyRecoveredReceiver(flow tuple, id owner, meta recoveredMeta) (bool, bool, error) {
	rec := p.ownerReads[0].rec.Load()
	if rec == nil {
		return false, false, nil
	}
	p.recoveryMu.Lock()
	closed := rec.closedEPs[id.ep]
	p.recoveryMu.Unlock()
	if closed {
		return false, false, nil
	}
	ep, found, err := rec.env.getALE(id.ep)
	if err != nil {
		return false, false, err
	}
	if !found || !ep.matchesSocket(flow, id.ep) || !strings.EqualFold(ep.app, meta.app) {
		return false, false, nil
	}
	ps, err := rec.env.inspectProc(id.pid)
	if err != nil {
		return false, false, nil
	}
	defer ps.close()
	if !ps.alive() || !strings.EqualFold(ps.app, meta.app) || (meta.procCreatedAt != 0 && ps.createdAt != meta.procCreatedAt) {
		return false, false, nil
	}
	rows, err := rec.env.moduleTable(flow.src.Addr().Is6())
	if err != nil {
		return false, false, err
	}
	// Check whether the original socket itself is still present in ownerTable.
	origAlive := slices.ContainsFunc(rows, func(r udpBindingRow) bool {
		return r.port == flow.src.Port() && r.pid == id.pid && r.addr == meta.localAddr &&
			(meta.createdAt == 0 || r.createdAt == meta.createdAt)
	})
	if !origAlive {
		return false, false, nil
	}
	winner, unique := uniqueUDPModuleReceiver(rows, flow.src, id.pid)
	if !unique {
		return true, false, nil
	}
	if winner.addr != meta.localAddr || (meta.createdAt != 0 && winner.createdAt != meta.createdAt) {
		return false, false, nil
	}
	return true, true, nil
}

func (p *proxy) prepareRecoveryWith(env recoveryEnv) error {
	state, entries, err := p.cfg.buildRecoveryState(env)
	if err != nil {
		return err
	}
	if state == nil {
		return nil
	}
	p.recoveryMu.Lock()
	p.ownerReads[0].rec.Store(state)
	p.recovery = entries
	p.recoveryMu.Unlock()
	return nil
}

func (p *proxy) prepareRecovery() {
	if err := p.prepareRecoveryWith(defaultRecoveryEnv()); err != nil {
		fmt.Println("UDP recovery unavailable:", err)
	}
}
