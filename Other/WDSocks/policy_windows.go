package main

import (
	"os"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"

	"golang.org/x/sys/windows"
)

// Rules are immutable between committed edits. A handle identifies the process
// object even after its PID has been recycled. Never cache a failed query.
type processRule struct {
	handle               windows.Handle
	selected             bool
	candidates           []routeCandidate
	path, parent, bypass string
	scope                guardScope
}

func (c processRule) alive() bool {
	state, e := windows.WaitForSingleObject(c.handle, 0)
	return e == nil && state == uint32(windows.WAIT_TIMEOUT)
}

type processCache struct {
	sync.RWMutex
	byPID   map[uint32]processRule
	hits    atomic.Uint64
	queries uint64
	watch   *watch
	current *netchSession
}

func processPath(h windows.Handle) (string, error) {
	b := make([]uint16, 32768)
	n := uint32(len(b))
	if err := windows.QueryFullProcessImageName(h, 0, &b[0], &n); err != nil {
		return "", err
	}
	return windows.UTF16ToString(b[:n]), nil
}

func (o options) selects(pid uint32, path string) bool {
	return uint(pid) == o.pid || strings.EqualFold(filepath.Base(path), o.name) || strings.EqualFold(path, o.path)
}
func (c *processCache) match(pid uint32, o options) (processRule, error) {
	c.RLock()
	old, ok := c.byPID[pid]
	if ok && old.alive() {
		c.RUnlock()
		c.hits.Add(1)
		return old, nil
	}
	c.RUnlock()
	c.Lock()
	defer c.Unlock()
	if old, ok := c.byPID[pid]; ok {
		if old.alive() {
			c.hits.Add(1)
			return old, nil
		}
		windows.CloseHandle(old.handle)
		delete(c.byPID, pid)
	}
	c.queries++
	h, e := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION|windows.SYNCHRONIZE, false, pid)
	cache := e == nil
	if !cache {
		h, e = windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION, false, pid)
	}
	if e != nil {
		return processRule{}, e
	}
	path, e := processPath(h)
	if e != nil {
		windows.CloseHandle(h)
		return processRule{}, e
	}
	rule := processRule{handle: h}
	if o.netch.id != "" {
		n := c.current
		if n == nil {
			n = &o.netch
		}
		rule, e = n.classify(h, path)
		if e != nil {
			windows.CloseHandle(h)
			return processRule{}, e
		}
	} else {
		rule.selected = o.selects(pid, path)
	}
	if rule.selected && o.guard && !cache {
		windows.CloseHandle(h)
		return processRule{}, windows.ERROR_ACCESS_DENIED
	}
	if rule.selected && c.watch != nil {
		if err := c.watch.track(h, rule.scope); err != nil {
			windows.CloseHandle(h)
			return processRule{}, err
		}
	}
	if cache {
		if c.byPID == nil {
			c.byPID = make(map[uint32]processRule)
		}
		c.byPID[pid] = rule
	} else {
		windows.CloseHandle(h)
	}
	return rule, nil
}
func (c *processCache) prune(all bool) {
	c.Lock()
	defer c.Unlock()
	for pid, rule := range c.byPID {
		if all || !rule.alive() {
			windows.CloseHandle(rule.handle)
			delete(c.byPID, pid)
		}
	}
}

const (
	direct = iota
	proxyIt
	reject
)

func (p *proxy) action(id owner, t tuple) (int, uint16) {
	d := p.decide(id, t)
	return d.action, d.info.Port
}

func (p *proxy) decide(id owner, t tuple) flowDecision {
	// Never proxy our own sockets or an unambiguous kernel flow.
	if id.pid == uint32(os.Getpid()) || (p.cfg.netch.id != "" && id.pid == 4) ||
		(!p.cfg.netch.rules.AllDestinations && t.dst == p.cfg.up.server) {
		p.stats.pass.Add(1)
		return flowDecision{action: direct}
	}
	if id.pid == 0 {
		if !p.mayRedirect(t) {
			p.stats.pass.Add(1)
			return flowDecision{action: direct}
		}
		p.stats.unknown.Add(1)
		return flowDecision{action: reject}
	}
	if !p.cfg.guard && p.cfg.pid != 0 && uint(id.pid) == p.cfg.pid {
		return flowDecision{action: proxyIt}
	}
	if p.cfg.netch.id != "" || p.cfg.name != "" || p.cfg.path != "" || uint(id.pid) == p.cfg.pid {
		r, err := p.rules.match(id.pid, p.cfg)
		if err != nil {
			if !p.mayRedirect(t) {
				p.stats.pass.Add(1)
				return flowDecision{action: direct}
			}
			p.stats.unknown.Add(1)
			return flowDecision{action: reject, info: flowInfo{PID: id.pid, Source: "Process.Unknown"}}
		}
		if p.cfg.netch.id != "" {
			d := r.decide(id.pid, t, p.cfg.netch.rules)
			if d.action == direct {
				p.stats.pass.Add(1)
			}
			return d
		}
		if r.selected {
			return flowDecision{action: proxyIt}
		}
	}
	p.stats.pass.Add(1)
	return flowDecision{action: direct}
}
