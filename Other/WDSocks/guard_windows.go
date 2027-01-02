package main

import (
	"bufio"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"io"
	"os"
	"os/exec"
	"slices"
	"strings"
	"syscall"
	"time"

	"github.com/tailscale/wf"
	"golang.org/x/sys/windows"
)

const maxGuardSpecBytes = 32 << 20

// Only a replacement covering the same process selection and networks may
// release this guard. Bound the Windows object name even for long CIDR lists.
func (o options) guardKey() string {
	if o.netch.id != "" {
		return netchGuardPrefix + o.netch.id
	}
	var scopes []string
	for _, p := range o.prefixes {
		scopes = append(scopes, p.Masked().String())
	}
	slices.Sort(scopes)
	scope := fmt.Sprintf("%d\n%s\n%s\n%s", o.pid, strings.ToLower(o.name), strings.ToLower(o.path), strings.Join(slices.Compact(scopes), ","))
	return fmt.Sprintf("Local\\WDSocks-Hold-%x", sha256.Sum256([]byte(scope)))
}

type guardTarget struct {
	Handle windows.Handle `json:"handle"`
	Scope  int            `json:"scope"`
}

type guardConfig struct {
	Key     string        `json:"key"`
	Scopes  []guardScope  `json:"scopes,omitempty"`
	Targets []guardTarget `json:"targets,omitempty"`
}

type guardSession interface {
	Close() error
}

type guardHooks struct {
	install func(cfg guardConfig, existing bool) (guardSession, error)
	notify  func(status string)
	alive   func(windows.Handle) bool
}

func defaultGuardHooks() guardHooks {
	opts := &wf.Options{Name: "WDSocks handoff", Dynamic: true, TransactionStartTimeout: 2 * time.Second}
	return guardHooks{
		install: func(cfg guardConfig, existing bool) (guardSession, error) {
			s, err := wf.New(opts)
			if err != nil {
				return nil, err
			}
			if err = guardFilters(s, cfg, existing); err != nil {
				_ = s.Close()
				return nil, err
			}
			return s, nil
		},
		notify: func(status string) {
			fmt.Println(status)
		},
		alive: func(h windows.Handle) bool {
			return (processRule{handle: h}).alive()
		},
	}
}

func (p *proxy) armGuard() error {
	cfg := guardConfig{Key: p.cfg.guardKey()}
	var table guardScopeTable
	// Pass only duplicate process handles. The child can observe exits even
	// after the original PID has been reused.
	p.rules.Lock()
	for _, r := range p.rules.byPID {
		if !r.selected || r.handle == 0 || !r.alive() {
			continue
		}
		scope := p.cfg.effectiveGuardScope(r.scope)
		idx, ok := table.add(scope)
		if !ok {
			continue
		}
		var h windows.Handle
		err := windows.DuplicateHandle(windows.CurrentProcess(), r.handle, windows.CurrentProcess(), &h, 0, true, windows.DUPLICATE_SAME_ACCESS)
		if err != nil {
			p.rules.Unlock()
			return err
		}
		cfg.Targets = append(cfg.Targets, guardTarget{Handle: h, Scope: idx})
		defer windows.CloseHandle(h)
	}
	p.rules.Unlock()
	if len(cfg.Targets) == 0 {
		return nil
	}
	cfg.Scopes = table.scopes
	exe, err := os.Executable()
	if err != nil {
		return err
	}
	spec, err := json.Marshal(cfg)
	if err != nil {
		return err
	}
	if len(spec) > maxGuardSpecBytes {
		return fmt.Errorf("guard spec too large (%d bytes)", len(spec))
	}
	// Pass spec over stdin ("-") so large rule sets never hit Windows' 32 KiB
	// command-line limit, and keep child environment free of credentials.
	cmd := exec.Command(exe, "hold", "-")
	cmd.Env = []string{"SystemRoot=" + os.Getenv("SystemRoot")}
	cmd.SysProcAttr = &syscall.SysProcAttr{CreationFlags: windows.CREATE_NO_WINDOW}
	for _, t := range cfg.Targets {
		cmd.SysProcAttr.AdditionalInheritedHandles = append(cmd.SysProcAttr.AdditionalInheritedHandles, syscall.Handle(t.Handle))
	}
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
	writeErr := make(chan error, 1)
	go func() {
		_, werr := in.Write(spec)
		cerr := in.Close()
		if werr == nil {
			werr = cerr
		}
		writeErr <- werr
	}()

	cleanupChild := true
	defer func() {
		_ = out.Close()
		if cleanupChild {
			_ = cmd.Process.Kill()
			_ = cmd.Wait()
			<-writeErr
		}
	}()

	line, err := bufio.NewReader(out).ReadString('\n')
	msg := strings.TrimSpace(line)
	if err == nil && msg == "NONE" {
		werr := <-writeErr
		_ = cmd.Wait()
		cleanupChild = false
		return werr
	}
	if err != nil || msg != "ARMED" {
		return fmt.Errorf("guard did not start (%v): %s", err, msg)
	}
	if werr := <-writeErr; werr != nil {
		return fmt.Errorf("guard spec transfer failed: %w", werr)
	}
	cleanupChild = false
	_ = cmd.Process.Release()
	fmt.Printf("GUARD armed pid=%d targets=%d\n", cmd.Process.Pid, len(cfg.Targets))
	return nil
}

type pidPort struct {
	pid   uint32
	proto wf.IPProto
	port  uint16
}

// A different driver may handle only new sockets. Keep a block on local
// ports still owned during the switch, even after that driver reports ready.
func existingPorts(pids map[uint32]bool) ([]pidPort, error) {
	seen := make(map[pidPort]bool)
	var ports []pidPort
	for _, v6 := range []bool{false, true} {
		for _, proto := range []wf.IPProto{wf.IPProtoUDP, wf.IPProtoTCP} {
			data, err := ownerTable(v6, proto == wf.IPProtoTCP)
			if err != nil {
				return nil, err
			}
			// Windows MIB_{UDP,TCP}[6]ROW_OWNER_PID. PID is the last DWORD.
			width, offset := 12, 4
			switch {
			case proto == wf.IPProtoTCP && v6:
				width, offset = 56, 20
			case proto == wf.IPProtoTCP:
				width, offset = 24, 8
			case v6:
				width, offset = 28, 20
			}
			if len(data) < 4 || int(le.Uint32(data)) > (len(data)-4)/width {
				return nil, fmt.Errorf("truncated endpoint table")
			}
			for i := 0; i < int(le.Uint32(data)); i++ {
				row := data[4+i*width:]
				pid := le.Uint32(row[width-4:])
				if pids[pid] {
					ep := pidPort{pid: pid, proto: proto, port: be.Uint16(row[offset:])}
					if !seen[ep] {
						seen[ep] = true
						ports = append(ports, ep)
					}
				}
			}
		}
	}
	return ports, nil
}

func guardFilters(s *wf.Session, cfg guardConfig, existing bool) error {
	resolved := make([]resolvedGuardTarget, 0, len(cfg.Targets))
	pids := make(map[uint32]bool, len(cfg.Targets))
	for _, t := range cfg.Targets {
		if t.Scope < 0 || t.Scope >= len(cfg.Scopes) {
			return fmt.Errorf("invalid guard scope index %d", t.Scope)
		}
		scope := cfg.Scopes[t.Scope].normalize()
		if scope.empty() {
			continue
		}
		path, err := processPath(t.Handle)
		if err != nil {
			return err
		}
		app, err := wf.AppID(path)
		if err != nil {
			return err
		}
		pid, err := windows.GetProcessId(t.Handle)
		if err != nil {
			return err
		}
		pids[pid] = true
		resolved = append(resolved, resolvedGuardTarget{pid: pid, app: app, scope: scope})
	}
	var ports []pidPort
	if existing {
		var err error
		ports, err = existingPorts(pids)
		if err != nil {
			return err
		}
	}
	tx, err := s.BeginTransaction()
	if err != nil {
		return err
	}
	defer tx.Abort()
	guid, err := windows.GenerateGUID()
	if err != nil {
		return err
	}
	layer := wf.SublayerID(guid)
	if err = s.AddSublayer(&wf.Sublayer{ID: layer, Name: "WDSocks handoff", Weight: 0xffff}); err != nil {
		return err
	}
	for _, rule := range buildGuardRules(layer, resolved, ports, existing) {
		id, err := windows.GenerateGUID()
		if err != nil {
			return err
		}
		rule.ID = wf.RuleID(id)
		if err = s.AddRule(rule); err != nil {
			return err
		}
	}
	return tx.Commit()
}

func decodeGuardSpec(spec string, r io.Reader) (guardConfig, error) {
	var raw []byte
	if spec == "-" {
		var err error
		raw, err = io.ReadAll(io.LimitReader(r, maxGuardSpecBytes+1))
		if err != nil {
			return guardConfig{}, err
		}
		if len(raw) > maxGuardSpecBytes {
			return guardConfig{}, fmt.Errorf("guard spec exceeds limit")
		}
	} else {
		raw = []byte(spec)
	}
	var cfg guardConfig
	if err := json.Unmarshal(raw, &cfg); err != nil {
		return guardConfig{}, err
	}
	return cfg, nil
}

// A dynamic WFP session survives the proxy's orderly exit, but never its
// own worker. No service, persistent firewall rules or credential files.
func hold(spec string) error {
	cfg, err := decodeGuardSpec(spec, os.Stdin)
	if err != nil {
		return err
	}
	return holdTargets(cfg, nil)
}

// Cover the other direction of a switch when the outgoing proxy does not
// implement our shutdown protocol. The caller waits for ARMED before stopping it.
func protect(o options) error {
	if o.pid == 0 || o.path != "" || o.name != "" {
		return fmt.Errorf("protect requires exactly one running -pid; the guard covers its executable path")
	}
	scope := nonNetchGuardScope(o.prefixes)
	if scope.empty() {
		return fmt.Errorf("empty guard")
	}
	h, err := windows.OpenProcess(windows.SYNCHRONIZE|windows.PROCESS_QUERY_LIMITED_INFORMATION, false, uint32(o.pid))
	if err != nil {
		return err
	}
	if !(processRule{handle: h}).alive() {
		_ = windows.CloseHandle(h)
		return fmt.Errorf("target process %d already exited", o.pid)
	}
	cfg := guardConfig{
		Key:     o.guardKey(),
		Scopes:  []guardScope{scope},
		Targets: []guardTarget{{Handle: h, Scope: 0}},
	}
	return holdTargets(cfg, nil)
}

func createGuardEvent(name string, manualReset, initialState uint32) (windows.Handle, error) {
	p, err := windows.UTF16PtrFromString(name)
	if err != nil {
		return 0, err
	}
	h, err := windows.CreateEvent(nil, manualReset, initialState, p)
	if err != nil {
		if h != 0 {
			_ = windows.CloseHandle(h)
		}
		return 0, err
	}
	return h, nil
}

// A client reopened from the same installation can identify its live guard
// without persisting a session file. Never advertise an uncommitted policy.
func recoveryEventName() string {
	var start, exit, kernel, user windows.Filetime
	if windows.GetProcessTimes(windows.CurrentProcess(), &start, &exit, &kernel, &user) != nil {
		return ""
	}
	return fmt.Sprintf("%srecover-%d-%d", netchGuardPrefix, os.Getpid(), uint64(start.HighDateTime)<<32|uint64(start.LowDateTime))
}

func waitNetchReleaseOrExit(release windows.Handle, targets []windows.Handle) error {
	events := []windows.Handle{0, release}
	if name := recoveryEventName(); name != "" {
		// Failure to publish must never weaken the existing guard.
		if recovery, err := createGuardEvent(name, 1, 0); err == nil {
			defer windows.CloseHandle(recovery)
			events = append(events, recovery)
		}
	}
	for _, h := range targets {
		events[0] = h
		state, err := windows.WaitForMultipleObjects(events, false, windows.INFINITE)
		if err != nil {
			return err
		}
		if state != windows.WAIT_OBJECT_0 {
			return nil
		}
	}
	return nil
}

func holdTargets(cfg guardConfig, onArmed func()) error {
	return holdTargetsWith(cfg, onArmed, defaultGuardHooks())
}

func holdTargetsWith(cfg guardConfig, onArmed func(), hooks guardHooks) error {
	// Always own and close every passed target handle, including on validation error.
	for _, t := range cfg.Targets {
		if t.Handle != 0 {
			h := t.Handle
			defer windows.CloseHandle(h)
		}
	}
	if !strings.HasPrefix(cfg.Key, "Local\\WDSocks-Hold-") || len(cfg.Targets) == 0 || len(cfg.Scopes) == 0 {
		return fmt.Errorf("empty guard")
	}

	// Normalize scopes and drop invalid/empty targets.
	normScopes := make([]guardScope, len(cfg.Scopes))
	for i, s := range cfg.Scopes {
		normScopes[i] = s.normalize()
	}
	var activeTargets []guardTarget
	var liveHandles []windows.Handle
	hasScopedTarget := false
	for _, t := range cfg.Targets {
		if t.Handle == 0 || t.Scope < 0 || t.Scope >= len(normScopes) || normScopes[t.Scope].empty() {
			continue
		}
		hasScopedTarget = true
		if hooks.alive(t.Handle) {
			activeTargets = append(activeTargets, t)
			liveHandles = append(liveHandles, t.Handle)
		}
	}
	if !hasScopedTarget {
		return fmt.Errorf("empty guard")
	}
	if len(activeTargets) == 0 {
		if onArmed != nil {
			onArmed()
		} else if hooks.notify != nil {
			hooks.notify("NONE")
		}
		return nil
	}

	activeCfg := guardConfig{
		Key:     cfg.Key,
		Scopes:  normScopes,
		Targets: activeTargets,
	}

	// On a crash the watcher still owns the network handles. Do not detach
	// them while live targets lack a committed replacement policy.
	netch := strings.HasPrefix(cfg.Key, netchGuardPrefix)
	if netch && onArmed != nil {
		defer func() {
			if onArmed != nil {
				waitForTargets(liveHandles)
			}
		}()
	}

	release, err := createGuardEvent(cfg.Key, 1, 0)
	if err != nil {
		return err
	}
	defer windows.CloseHandle(release)
	done, err := createGuardEvent(cfg.Key+"-done", 1, 0)
	if err != nil {
		return err
	}
	defer windows.CloseHandle(done)

	var switchTo, switched windows.Handle
	if !netch {
		switchTo, err = createGuardEvent(cfg.Key+"-handoff", 0, 0)
		if err != nil {
			return err
		}
		defer windows.CloseHandle(switchTo)
		switched, err = createGuardEvent(cfg.Key+"-handoff-done", 1, 0)
		if err != nil {
			return err
		}
		defer windows.CloseHandle(switched)
	}

	s, err := hooks.install(activeCfg, false)
	if err != nil {
		return err
	}
	closedSession := false
	defer func() {
		if !closedSession && s != nil {
			_ = s.Close()
		}
	}()

	var armed windows.Handle
	if netch {
		armed, err = createGuardEvent(cfg.Key+"-armed", 1, 1)
		if err != nil {
			return err
		}
		defer func() {
			if armed != 0 {
				_ = windows.ResetEvent(armed)
				_ = windows.CloseHandle(armed)
			}
		}()
	}

	if onArmed != nil {
		onArmed()
		onArmed = nil
	} else if hooks.notify != nil {
		hooks.notify("ARMED")
	}

	if netch {
		if err = waitNetchReleaseOrExit(release, liveHandles); err != nil {
			return err
		}
		if err = s.Close(); err != nil {
			return err
		}
		closedSession = true
		if armed != 0 {
			_ = windows.ResetEvent(armed)
			_ = windows.CloseHandle(armed)
			armed = 0
		}
		return windows.SetEvent(done)
	}

	reduced := false
	for {
		state, err := windows.WaitForMultipleObjects([]windows.Handle{release, switchTo}, false, 150)
		if err != nil {
			return err
		}
		if state == windows.WAIT_OBJECT_0+1 && !reduced {
			// Commit the narrower policy first. On failure retain the broad
			// block; the caller will time out without receiving an ACK.
			next, err := hooks.install(activeCfg, true)
			if err != nil {
				continue
			}
			if err = s.Close(); err != nil {
				_ = next.Close()
				return err
			}
			s = next
			reduced = true
			if err = windows.SetEvent(switched); err != nil {
				return err
			}
		}
		if state == windows.WAIT_OBJECT_0 || !slices.ContainsFunc(liveHandles, hooks.alive) {
			break
		}
	}
	if err = s.Close(); err != nil {
		return err
	}
	closedSession = true
	return windows.SetEvent(done)
}

func releaseGuard(o options, handoff bool) error {
	key := o.guardKey()
	if handoff {
		key += "-handoff"
	}
	release, err := windows.OpenEvent(windows.EVENT_MODIFY_STATE, false, windows.StringToUTF16Ptr(key))
	if !handoff && err == windows.ERROR_FILE_NOT_FOUND {
		return nil
	}
	if err != nil {
		return err
	}
	defer windows.CloseHandle(release)
	done, err := windows.OpenEvent(windows.SYNCHRONIZE, false, windows.StringToUTF16Ptr(key+"-done"))
	if !handoff && err == windows.ERROR_FILE_NOT_FOUND {
		return nil
	}
	if err != nil {
		return err
	}
	defer windows.CloseHandle(done)
	if err = windows.SetEvent(release); err != nil {
		return err
	}
	state, err := windows.WaitForSingleObject(done, 5000)
	if err != nil {
		return err
	}
	if state != windows.WAIT_OBJECT_0 {
		return fmt.Errorf("previous guard did not release")
	}
	if handoff {
		fmt.Println("GUARD retained existing ports")
	} else {
		fmt.Println("GUARD released")
	}
	return nil
}
