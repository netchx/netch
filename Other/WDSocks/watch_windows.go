package main

import (
	"bufio"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"sync"
	"syscall"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

const (
	watchOpStop    uint32 = 0
	watchOpUpsert  uint32 = 1
	watchOpRemove  uint32 = 2
	watchOpReplace uint32 = 3

	watchStatusOK  uint32 = 0
	watchStatusErr uint32 = 1

	maxWatchFrameBytes  = 32 << 20
	defaultWatchTimeout = 2 * time.Second
)

var (
	errWatchRejected = errors.New("watch rejected update")
	errWatchTimeout  = errors.New("watch sync timed out")
	errWatchClosed   = errors.New("watch unavailable")
)

// The watcher stays idle while the proxy owns packet handling. It retains
// the NETWORK handles across process death until the WFP policy commits.
// Only the small guard key and inherited NETWORK handles travel on argv; all
// target scopes flow over stdin so large rule sets never hit command-line limits.
type watchConfig struct {
	Preserve bool             `json:"preserve,omitempty"`
	Key      string           `json:"key"`
	Network  []windows.Handle `json:"network"`
}

type watchUpsertMsg struct {
	Handle windows.Handle `json:"handle"`
	Scope  guardScope     `json:"scope"`
}

type watchRemoveMsg struct {
	Handle windows.Handle `json:"handle"`
}

type watchReplaceMsg struct {
	Scopes  []guardScope  `json:"scopes,omitempty"`
	Targets []guardTarget `json:"targets,omitempty"`
}

type processIdentity struct {
	pid     uint32
	created int64
}

type watchEntry struct {
	childHandle windows.Handle
	scopeKey    string
	scope       guardScope
}

type watchRequest struct {
	op      uint32
	seq     uint64
	payload []byte
	reply   chan error
	started chan struct{}
}

type watch struct {
	mu       sync.Mutex
	netch    bool
	defScope guardScope
	child    windows.Handle
	in       io.WriteCloser
	out      io.Reader
	outClose io.Closer
	done     chan error
	exited   chan struct{}
	stopCh   chan struct{}
	reqs     chan *watchRequest
	closed   bool
	stalled  bool
	nextSeq  uint64
	entries  map[processIdentity]watchEntry
	timeout  time.Duration

	// Injectable hooks for offline tests (nil => real Windows APIs).
	identFn      func(windows.Handle) (processIdentity, bool)
	dupFn        func(windows.Handle) (windows.Handle, error)
	closeChildFn func(windows.Handle) error
	aliveFn      func(processRule) bool
}

func validWatchNetworkHandles(n int) bool {
	return n == 3 || n == 4 || n == networkHandles || n == networkHandles+1
}

func processIdentityOf(h windows.Handle) (processIdentity, bool) {
	if h == 0 {
		return processIdentity{}, false
	}
	pid, err := windows.GetProcessId(h)
	if err != nil || pid == 0 {
		return processIdentity{}, false
	}
	var creation, exit, kernel, user windows.Filetime
	if err := windows.GetProcessTimes(h, &creation, &exit, &kernel, &user); err != nil {
		return processIdentity{}, false
	}
	return processIdentity{pid: pid, created: creation.Nanoseconds()}, true
}

func writeWatchFrame(w io.Writer, op uint32, seq uint64, payload []byte) error {
	if len(payload) > maxWatchFrameBytes {
		return fmt.Errorf("watch frame too large (%d bytes)", len(payload))
	}
	var hdr [16]byte
	le.PutUint32(hdr[0:4], op)
	le.PutUint32(hdr[4:8], uint32(len(payload)))
	le.PutUint64(hdr[8:16], seq)
	if _, err := w.Write(hdr[:]); err != nil {
		return err
	}
	if len(payload) > 0 {
		if _, err := w.Write(payload); err != nil {
			return err
		}
	}
	return nil
}

func readWatchFrame(r io.Reader) (op uint32, seq uint64, payload []byte, err error) {
	var hdr [16]byte
	if _, err = io.ReadFull(r, hdr[:]); err != nil {
		return 0, 0, nil, err
	}
	op = le.Uint32(hdr[0:4])
	size := le.Uint32(hdr[4:8])
	seq = le.Uint64(hdr[8:16])
	if size > maxWatchFrameBytes {
		return 0, 0, nil, fmt.Errorf("watch frame exceeds limit (%d)", size)
	}
	if size > 0 {
		payload = make([]byte, size)
		if _, err = io.ReadFull(r, payload); err != nil {
			return 0, 0, nil, err
		}
	}
	return op, seq, payload, nil
}

func writeWatchAck(w io.Writer, seq uint64, status uint32) error {
	var ack [12]byte
	le.PutUint64(ack[0:8], seq)
	le.PutUint32(ack[8:12], status)
	_, err := w.Write(ack[:])
	return err
}

func readWatchAck(r io.Reader) (seq uint64, status uint32, err error) {
	var ack [12]byte
	if _, err = io.ReadFull(r, ack[:]); err != nil {
		return 0, 0, err
	}
	return le.Uint64(ack[0:8]), le.Uint32(ack[8:12]), nil
}

func newWatch(netch bool, defScope guardScope, child windows.Handle, in io.WriteCloser, out io.Reader, outClose io.Closer, done chan error, exited chan struct{}) *watch {
	if exited == nil {
		exited = make(chan struct{})
	}
	w := &watch{
		netch:    netch,
		defScope: defScope.normalize(),
		child:    child,
		in:       in,
		out:      out,
		outClose: outClose,
		done:     done,
		exited:   exited,
		stopCh:   make(chan struct{}),
		reqs:     make(chan *watchRequest),
		entries:  make(map[processIdentity]watchEntry),
		timeout:  defaultWatchTimeout,
	}
	w.startIO()
	return w
}

func (w *watch) startIO() {
	go func() {
		for {
			select {
			case <-w.stopCh:
				return
			case req := <-w.reqs:
				if req.op == watchOpStop {
					err := writeWatchFrame(w.in, watchOpStop, 0, nil)
					cerr := w.in.Close()
					if err == nil {
						err = cerr
					}
					req.reply <- err
					return
				}
				close(req.started)
				err := writeWatchFrame(w.in, req.op, req.seq, req.payload)
				if err == nil {
					ackSeq, status, rerr := readWatchAck(w.out)
					if rerr != nil {
						err = rerr
					} else if ackSeq != req.seq {
						err = fmt.Errorf("watch protocol desync: got seq %d want %d", ackSeq, req.seq)
					} else if status != watchStatusOK {
						err = errWatchRejected
					}
				}
				req.reply <- err
			}
		}
	}()
}

func (w *watch) getTimeout() time.Duration {
	if w.timeout > 0 {
		return w.timeout
	}
	return defaultWatchTimeout
}

func (w *watch) resolveScope(scope guardScope) guardScope {
	norm := scope.normalize()
	if !norm.empty() {
		return norm
	}
	if w.netch {
		return guardScope{}
	}
	return w.defScope
}

func (w *watch) identity(h windows.Handle) (processIdentity, bool) {
	if w.identFn != nil {
		return w.identFn(h)
	}
	return processIdentityOf(h)
}

func (w *watch) isAlive(r processRule) bool {
	if w.aliveFn != nil {
		return w.aliveFn(r)
	}
	return r.alive()
}

func (w *watch) dupHandle(src windows.Handle) (windows.Handle, error) {
	if w.dupFn != nil {
		return w.dupFn(src)
	}
	var target windows.Handle
	if err := windows.DuplicateHandle(windows.CurrentProcess(), src, w.child, &target, 0, false, windows.DUPLICATE_SAME_ACCESS); err != nil {
		return 0, err
	}
	return target, nil
}

func (w *watch) closeChildHandle(h windows.Handle) error {
	if h == 0 {
		return nil
	}
	if w.closeChildFn != nil {
		return w.closeChildFn(h)
	}
	return windows.DuplicateHandle(w.child, h, 0, nil, 0, false, windows.DUPLICATE_CLOSE_SOURCE)
}

func (w *watch) purgeRecycledHandleLocked(ch windows.Handle, keep processIdentity, hasKeep bool) {
	for id, entry := range w.entries {
		if entry.childHandle == ch && (!hasKeep || id != keep) {
			delete(w.entries, id)
		}
	}
}

func (w *watch) checkReadyLocked() error {
	if w.closed || w.stalled {
		return errWatchClosed
	}
	select {
	case <-w.exited:
		return errWatchClosed
	default:
		return nil
	}
}

func (w *watch) sendLocked(op uint32, payload []byte) (inFlight bool, err error) {
	if err := w.checkReadyLocked(); err != nil {
		return false, err
	}
	w.nextSeq++
	req := &watchRequest{
		op:      op,
		seq:     w.nextSeq,
		payload: payload,
		reply:   make(chan error, 1),
		started: make(chan struct{}),
	}
	timer := time.NewTimer(w.getTimeout())
	defer timer.Stop()

	select {
	case w.reqs <- req:
	case <-w.exited:
		return false, errWatchClosed
	case <-timer.C:
		w.stalled = true
		return false, errWatchTimeout
	}

	select {
	case err := <-req.reply:
		if err != nil && !errors.Is(err, errWatchRejected) {
			w.stalled = true
		}
		return true, err
	case <-w.exited:
		return true, errWatchClosed
	case <-timer.C:
		w.stalled = true
		return true, errWatchTimeout
	}
}

func (p *proxy) startWatch(fail chan<- error) error {
	exe, err := os.Executable()
	if err != nil {
		return err
	}
	cfg := watchConfig{Key: p.cfg.guardKey(), Preserve: preserveService}
	attr := &syscall.SysProcAttr{CreationFlags: windows.CREATE_NO_WINDOW}
	for _, src := range p.d.networkHandles {
		var dup windows.Handle
		if err := windows.DuplicateHandle(windows.CurrentProcess(), src, windows.CurrentProcess(), &dup, 0, true, windows.DUPLICATE_SAME_ACCESS); err != nil {
			return err
		}
		defer windows.CloseHandle(dup)
		cfg.Network = append(cfg.Network, dup)
		attr.AdditionalInheritedHandles = append(attr.AdditionalInheritedHandles, syscall.Handle(dup))
	}
	data, err := json.Marshal(cfg)
	if err != nil {
		return err
	}
	cmd := exec.Command(exe, "watch", string(data))
	cmd.Env = []string{"SystemRoot=" + os.Getenv("SystemRoot")}
	cmd.SysProcAttr = attr
	in, err := cmd.StdinPipe()
	if err != nil {
		return err
	}
	out, err := cmd.StdoutPipe()
	if err != nil {
		_ = in.Close()
		return err
	}
	if err = cmd.Start(); err != nil {
		_ = in.Close()
		_ = out.Close()
		return err
	}
	reader := bufio.NewReader(out)
	line, err := reader.ReadString('\n')
	if err != nil || line != "WATCHING\n" {
		_ = in.Close()
		_ = out.Close()
		_ = cmd.Process.Kill()
		_ = cmd.Wait()
		return fmt.Errorf("watch startup: %s (%v)", line, err)
	}
	child, err := windows.OpenProcess(windows.PROCESS_DUP_HANDLE, false, uint32(cmd.Process.Pid))
	if err != nil {
		_ = writeWatchFrame(in, watchOpStop, 0, nil)
		_ = in.Close()
		_ = out.Close()
		_ = cmd.Wait()
		return err
	}
	done := make(chan error, 1)
	exited := make(chan struct{})
	go func() {
		err := cmd.Wait()
		close(exited)
		if err != nil && fail != nil {
			select {
			case fail <- fmt.Errorf("watch exited: %w", err):
			default:
			}
		}
		done <- err
	}()

	var defScope guardScope
	if p.cfg.netch.id == "" {
		defScope = nonNetchGuardScope(p.cfg.prefixes)
	}
	w := newWatch(p.cfg.netch.id != "", defScope, child, in, reader, out, done, exited)

	p.rules.Lock()
	err = w.replace(p.rules.byPID)
	if err == nil {
		p.rules.watch = w
	}
	p.rules.Unlock()
	if err != nil {
		_ = w.stop()
		return err
	}
	fmt.Printf("WATCH pid=%d\n", cmd.Process.Pid)
	return nil
}

// Called under the process cache lock when a selected process is first seen
// or its effective guardScope changes. Passing a handle instead of a PID
// avoids a race with PID reuse.
func (w *watch) track(h windows.Handle, scope guardScope) error {
	if w == nil {
		return nil
	}
	w.mu.Lock()
	defer w.mu.Unlock()
	if err := w.checkReadyLocked(); err != nil {
		return err
	}
	if h == 0 || !w.isAlive(processRule{handle: h}) {
		if id, ok := w.identity(h); ok {
			delete(w.entries, id)
		}
		return nil
	}

	eff := w.resolveScope(scope)
	id, hasID := w.identity(h)
	if hasID {
		if old, exists := w.entries[id]; exists {
			if eff.empty() {
				payload, err := json.Marshal(watchRemoveMsg{Handle: old.childHandle})
				if err != nil {
					return err
				}
				if _, err := w.sendLocked(watchOpRemove, payload); err != nil {
					return err
				}
				delete(w.entries, id)
				return nil
			}
			key := eff.canonicalKey()
			if old.scopeKey == key {
				return nil
			}
			payload, err := json.Marshal(watchUpsertMsg{Handle: old.childHandle, Scope: eff})
			if err != nil {
				return err
			}
			if _, err := w.sendLocked(watchOpUpsert, payload); err != nil {
				return err
			}
			w.entries[id] = watchEntry{childHandle: old.childHandle, scopeKey: key, scope: eff}
			return nil
		}
	}

	if eff.empty() {
		return nil
	}

	target, err := w.dupHandle(h)
	if err != nil {
		return err
	}
	payload, err := json.Marshal(watchUpsertMsg{Handle: target, Scope: eff})
	if err != nil {
		_ = w.closeChildHandle(target)
		return err
	}
	inFlight, err := w.sendLocked(watchOpUpsert, payload)
	if err != nil {
		if !inFlight || errors.Is(err, errWatchRejected) {
			_ = w.closeChildHandle(target)
		}
		return err
	}
	w.purgeRecycledHandleLocked(target, id, hasID)
	if hasID {
		if w.entries == nil {
			w.entries = make(map[processIdentity]watchEntry)
		}
		w.entries[id] = watchEntry{childHandle: target, scopeKey: eff.canonicalKey(), scope: eff}
	}
	return nil
}

// Atomically replaces the watcher's observed snapshot under p.rules' write
// lock. Identical snapshots reuse existing state without IPC; failures retain
// the prior snapshot and never block the caller indefinitely.
func (w *watch) replace(rules map[uint32]processRule) error {
	if w == nil {
		return nil
	}
	w.mu.Lock()
	defer w.mu.Unlock()
	if err := w.checkReadyLocked(); err != nil {
		return err
	}

	type desiredItem struct {
		id         processIdentity
		hasID      bool
		srcHandle  windows.Handle
		reuseChild windows.Handle
		scope      guardScope
		scopeKey   string
		scopeIdx   int
	}

	var table guardScopeTable
	desired := make([]desiredItem, 0, len(rules))
	seenID := make(map[processIdentity]struct{}, len(rules))

	for _, r := range rules {
		if !r.selected || r.handle == 0 || !w.isAlive(r) {
			continue
		}
		eff := w.resolveScope(r.scope)
		scopeIdx, ok := table.add(eff)
		if !ok {
			continue
		}
		scopeKey := eff.canonicalKey()
		id, hasID := w.identity(r.handle)
		if hasID {
			if _, dup := seenID[id]; dup {
				continue
			}
			seenID[id] = struct{}{}
		}
		var reuse windows.Handle
		if hasID {
			if old, exists := w.entries[id]; exists {
				reuse = old.childHandle
			}
		}
		desired = append(desired, desiredItem{
			id:         id,
			hasID:      hasID,
			srcHandle:  r.handle,
			reuseChild: reuse,
			scope:      eff,
			scopeKey:   scopeKey,
			scopeIdx:   scopeIdx,
		})
	}

	if len(desired) == len(w.entries) {
		same := true
		for _, item := range desired {
			if !item.hasID {
				same = false
				break
			}
			old, exists := w.entries[item.id]
			if !exists || old.scopeKey != item.scopeKey {
				same = false
				break
			}
		}
		if same {
			return nil
		}
	}

	newHandles := make([]windows.Handle, 0)
	cleanupNew := func() {
		for _, h := range newHandles {
			_ = w.closeChildHandle(h)
		}
	}

	msg := watchReplaceMsg{
		Scopes:  table.scopes,
		Targets: make([]guardTarget, 0, len(desired)),
	}
	nextEntries := make(map[processIdentity]watchEntry, len(desired))

	for _, item := range desired {
		ch := item.reuseChild
		if ch == 0 {
			dup, err := w.dupHandle(item.srcHandle)
			if err != nil {
				cleanupNew()
				return err
			}
			ch = dup
			newHandles = append(newHandles, dup)
		}
		msg.Targets = append(msg.Targets, guardTarget{Handle: ch, Scope: item.scopeIdx})
		if item.hasID {
			nextEntries[item.id] = watchEntry{
				childHandle: ch,
				scopeKey:    item.scopeKey,
				scope:       item.scope,
			}
		}
	}

	payload, err := json.Marshal(msg)
	if err != nil {
		cleanupNew()
		return err
	}
	if len(payload) > maxWatchFrameBytes {
		cleanupNew()
		return fmt.Errorf("watch snapshot too large (%d bytes)", len(payload))
	}

	inFlight, err := w.sendLocked(watchOpReplace, payload)
	if err != nil {
		if !inFlight || errors.Is(err, errWatchRejected) {
			cleanupNew()
		}
		return err
	}

	w.entries = nextEntries
	return nil
}

func (w *watch) stop() error {
	if w == nil {
		return nil
	}
	w.mu.Lock()
	if w.closed {
		w.mu.Unlock()
		return nil
	}
	w.closed = true
	stalled := w.stalled
	w.mu.Unlock()

	closeOut := func() {
		if w.outClose != nil {
			_ = w.outClose.Close()
			w.outClose = nil
		}
	}
	defer func() {
		closeOut()
		if w.child != 0 {
			_ = windows.CloseHandle(w.child)
			w.child = 0
		}
	}()

	var sendErr error
	if !stalled {
		req := &watchRequest{op: watchOpStop, reply: make(chan error, 1)}
		timer := time.NewTimer(w.getTimeout())
		select {
		case w.reqs <- req:
			select {
			case sendErr = <-req.reply:
			case <-w.exited:
			case <-timer.C:
				_ = w.in.Close()
				closeOut()
			}
		case <-w.exited:
		case <-timer.C:
			_ = w.in.Close()
			closeOut()
		}
		timer.Stop()
	} else {
		_ = w.in.Close()
		closeOut()
	}
	close(w.stopCh)
	if w.done != nil {
		if err := <-w.done; err != nil {
			return err
		}
	}
	return sendErr
}

func (p *proxy) stopWatch() error {
	p.rules.Lock()
	w := p.rules.watch
	p.rules.watch = nil
	p.rules.Unlock()
	if w == nil {
		return nil
	}
	return w.stop()
}

// WinDivert cleanup may reinject captured, unexpired packets on last close.
// Stop capture only after WFP commit, then consume the backlog without sending.
func discardPending(dll *windows.DLL, handles []windows.Handle) (int, error) {
	shutdown := dll.MustFindProc("WinDivertShutdown")
	recv := dll.MustFindProc("WinDivertRecv")
	var count int
	var result error
	packet := new([65535]byte)
	for _, h := range handles {
		if ok, _, e := shutdown.Call(uintptr(h), 1); ok == 0 {
			result = errors.Join(result, e)
			continue
		}
		for {
			var meta address
			var n uint32
			ok, _, e := recv.Call(uintptr(h), uintptr(unsafe.Pointer(&packet[0])), uintptr(len(packet)), uintptr(unsafe.Pointer(&n)), uintptr(unsafe.Pointer(&meta)))
			if ok == 0 {
				if e != windows.ERROR_NO_DATA {
					result = errors.Join(result, e)
				}
				break
			}
			count++
		}
	}
	return count, result
}

type watchState struct {
	targets map[windows.Handle]guardScope
	aliveFn func(windows.Handle) bool
	closeFn func(windows.Handle)
}

func newWatchState() *watchState {
	return &watchState{
		targets: make(map[windows.Handle]guardScope),
		aliveFn: func(h windows.Handle) bool {
			return (processRule{handle: h}).alive()
		},
		closeFn: func(h windows.Handle) {
			_ = windows.CloseHandle(h)
		},
	}
}

func (st *watchState) isAlive(h windows.Handle) bool {
	if st.aliveFn != nil {
		return st.aliveFn(h)
	}
	return (processRule{handle: h}).alive()
}

func (st *watchState) closeHandle(h windows.Handle) {
	if h == 0 {
		return
	}
	if st.closeFn != nil {
		st.closeFn(h)
		return
	}
	_ = windows.CloseHandle(h)
}

func (st *watchState) applyUpsert(msg watchUpsertMsg) error {
	if msg.Handle == 0 {
		return errors.New("invalid handle in upsert")
	}
	norm := msg.Scope.normalize()
	if norm.empty() {
		return errors.New("empty scope in upsert")
	}
	if st.targets == nil {
		st.targets = make(map[windows.Handle]guardScope)
	}
	st.targets[msg.Handle] = norm
	return nil
}

func (st *watchState) applyRemove(msg watchRemoveMsg) error {
	if msg.Handle == 0 {
		return errors.New("invalid handle in remove")
	}
	if _, ok := st.targets[msg.Handle]; ok {
		delete(st.targets, msg.Handle)
		st.closeHandle(msg.Handle)
	}
	return nil
}

func (st *watchState) applyReplace(msg watchReplaceMsg) error {
	normScopes := make([]guardScope, len(msg.Scopes))
	for i, s := range msg.Scopes {
		normScopes[i] = s.normalize()
	}
	next := make(map[windows.Handle]guardScope, len(msg.Targets))
	for _, t := range msg.Targets {
		if t.Handle == 0 || t.Scope < 0 || t.Scope >= len(normScopes) {
			return errors.New("invalid target in replace")
		}
		if normScopes[t.Scope].empty() {
			return errors.New("empty scope in replace")
		}
		if _, dup := next[t.Handle]; dup {
			return errors.New("duplicate handle in replace")
		}
		next[t.Handle] = normScopes[t.Scope]
	}
	old := st.targets
	st.targets = next
	for h := range old {
		if _, kept := next[h]; !kept {
			st.closeHandle(h)
		}
	}
	return nil
}

func (st *watchState) prune() {
	for h, scope := range st.targets {
		if !st.isAlive(h) || scope.empty() {
			delete(st.targets, h)
			st.closeHandle(h)
		}
	}
}

func (st *watchState) closeAll() {
	for h := range st.targets {
		st.closeHandle(h)
		delete(st.targets, h)
	}
}

func (st *watchState) takeGuardConfig(key string) guardConfig {
	st.prune()
	cfg := guardConfig{Key: key}
	var table guardScopeTable
	for h, scope := range st.targets {
		idx, ok := table.add(scope)
		if !ok {
			st.closeHandle(h)
			delete(st.targets, h)
			continue
		}
		cfg.Targets = append(cfg.Targets, guardTarget{Handle: h, Scope: idx})
		delete(st.targets, h)
	}
	cfg.Scopes = table.scopes
	return cfg
}

func runWatchLoop(in io.Reader, out io.Writer, st *watchState) (orderlyStop bool) {
	lastPrune := time.Now()
	for {
		op, seq, payload, err := readWatchFrame(in)
		if err != nil {
			return false
		}
		if op == watchOpStop {
			st.closeAll()
			return true
		}
		var applyErr error
		switch op {
		case watchOpUpsert:
			var msg watchUpsertMsg
			if err := json.Unmarshal(payload, &msg); err != nil {
				applyErr = err
			} else {
				applyErr = st.applyUpsert(msg)
			}
		case watchOpRemove:
			var msg watchRemoveMsg
			if err := json.Unmarshal(payload, &msg); err != nil {
				applyErr = err
			} else {
				applyErr = st.applyRemove(msg)
			}
		case watchOpReplace:
			var msg watchReplaceMsg
			if err := json.Unmarshal(payload, &msg); err != nil {
				applyErr = err
			} else {
				applyErr = st.applyReplace(msg)
			}
		default:
			applyErr = fmt.Errorf("unknown watch op %d", op)
		}
		status := watchStatusOK
		if applyErr != nil {
			status = watchStatusErr
		}
		if err := writeWatchAck(out, seq, status); err != nil {
			return false
		}
		if time.Since(lastPrune) > time.Second {
			st.prune()
			lastPrune = time.Now()
		}
	}
}

func watchProxy(spec string) error {
	var cfg watchConfig
	if err := json.Unmarshal([]byte(spec), &cfg); err != nil {
		return err
	}
	preserveService = cfg.Preserve
	if !validWatchNetworkHandles(len(cfg.Network)) {
		return fmt.Errorf("missing NETWORK handles")
	}
	exe, err := os.Executable()
	if err != nil {
		return err
	}
	dir := filepath.Dir(exe)
	if err = verify(dir); err != nil {
		return err
	}
	dll, err := windows.LoadDLL(filepath.Join(dir, "WinDivert.dll"))
	if err != nil {
		return err
	}
	st := newWatchState()
	fmt.Println("WATCHING")
	if runWatchLoop(os.Stdin, os.Stdout, st) {
		return nil
	}
	guardCfg := st.takeGuardConfig(cfg.Key)
	var policyErr error
	detach := func() {
		count, err := discardPending(dll, cfg.Network)
		for _, h := range cfg.Network {
			err = errors.Join(err, windows.CloseHandle(h))
		}
		cfg.Network = nil
		err = errors.Join(err, dll.Release(), stopOwned(dir))
		if f, e := os.OpenFile(filepath.Join(dir, "WDSocks-watch.log"), os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0600); e == nil {
			fmt.Fprintf(f, "%s targets=%d discarded=%d policy=%v cleanup=%v\n", time.Now().UTC().Format(time.RFC3339Nano), len(guardCfg.Targets), count, policyErr, err)
			f.Close()
		}
	}
	if len(guardCfg.Targets) == 0 {
		detach()
		return nil
	}
	policyErr = holdTargets(guardCfg, detach)
	if len(cfg.Network) > 0 {
		// Even if the WFP session could not start, do not reinject the backlog.
		detach()
	}
	return policyErr
}
