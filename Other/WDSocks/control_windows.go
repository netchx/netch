package main

import (
	"bufio"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"path/filepath"
	"strings"

	"golang.org/x/sys/windows"
)

// The inherited pipes belong only to the parent and this forwarder. The
// watcher inherits neither the command pipe nor the upstream credentials.
type controlRequest struct {
	ID     uint64
	Method string
	Arg    uint64
	Rules  *netchRules
}

func readControl(in io.Reader, done <-chan struct{}) <-chan controlRequest {
	out := make(chan controlRequest)
	go func() {
		defer close(out)
		lines := bufio.NewScanner(in)
		lines.Buffer(make([]byte, 4096), 8<<20)
		for lines.Scan() {
			var request controlRequest
			if err := json.Unmarshal(lines.Bytes(), &request); err != nil || request.ID == 0 {
				return
			}
			select {
			case out <- request:
			case <-done:
				return
			}
		}
	}()
	return out
}

func (p *proxy) respond(out io.Writer, r controlRequest, dir string) error {
	var result any = true
	switch r.Method {
	case "connections":
		result = p.tracker.connections()
	case "events":
		result = p.tracker.events(r.Arg)
	case "close":
		result = p.tracker.closeOne(r.Arg)
	case "closeAll":
		p.tracker.closeAll()
	case "clear":
		p.tracker.clearClosed()
	case "unmatched":
		p.tracker.setUnmatched(r.Arg != 0)
	case "traffic":
		result = [2]uint64{p.stats.downBytes.Load(), p.stats.upBytes.Load()}
	case "rules":
		if r.Rules == nil || p.reload(*r.Rules, dir) != nil {
			result = false
		}
	default:
		result = false
	}
	jsonBytes, err := json.Marshal(result)
	if err != nil {
		return err
	}
	_, err = fmt.Fprintf(out, "REPLY %d %s\n", r.ID, jsonBytes)
	return err
}

func (d flowDecision) event() string {
	switch {
	case d.action == reject:
		return "ERROR"
	case d.directDNS:
		return "DNS_DIRECT"
	case d.info.Source == "DNS.Proxy":
		return "DNS_PROXY"
	case d.info.Source == "Process.Unmatched" || strings.HasSuffix(d.info.Source, ".Bypass") && d.info.Source != "IP.Bypass":
		return "BYPASS_PROC"
	default:
		return "BYPASS_IP"
	}
}

// Only ordered groups, process patterns and address rules can change live.
// Packet handles, DNS policy and ports owned by the core stay session-local.
func (p *proxy) reload(payload netchRules, dir string) error {
	base := p.cfg.netch
	if payload.Routes == nil || !base.rules.sameFilters(payload) {
		return errors.New("changed session options")
	}
	next := base
	next.matcher = nil
	next.rules = payload
	for _, r := range payload.Routes {
		if r.TCPPort == p.cfg.listen || r.UDPPort == p.cfg.listen {
			return errors.New("invalid listener")
		}
	}
	if err := next.compile(filepath.Clean(dir)); err != nil {
		return err
	}
	committed := false
	defer func() {
		if !committed {
			next.matcher.close()
		}
	}()
	p.policyMu.Lock()
	defer p.policyMu.Unlock()
	c := &p.rules
	c.Lock()
	defer c.Unlock()
	updated := make(map[uint32]processRule, len(c.byPID))
	for pid, prior := range c.byPID {
		if !prior.alive() {
			continue
		}
		r, err := next.classify(prior.handle, prior.path)
		if err != nil {
			return err
		}
		updated[pid] = r
	}
	if c.watch != nil {
		if err := c.watch.replace(updated); err != nil {
			return err
		}
	}
	for pid, old := range c.byPID {
		if _, ok := updated[pid]; !ok {
			windows.CloseHandle(old.handle)
		}
	}
	old := c.current
	c.byPID = updated
	c.current = &next
	committed = true
	if old != nil {
		old.matcher.close()
	}

	// Keep established TCP streams on their original exit. Retire changed
	// datagram associations before accepting sends under the new snapshot.
	p.udpMu.Lock()
	defer p.udpMu.Unlock()
	for id, flows := range p.sessions {
		for k, s := range flows {
			r, ok := updated[id.pid]
			d := r.decide(id.pid, k, payload)
			if !ok || d.action != proxyIt || d.info != s.info || d.directDNS != s.directDNS {
				s.cancel()
				p.detachUDP(id, k, s)
			}
		}
	}
	return nil
}

func (r netchRules) sameFilters(other netchRules) bool {
	return r.TCP == other.TCP && r.UDP == other.UDP && r.ICMP == other.ICMP &&
		r.ICMPDelay == other.ICMPDelay && r.Loopback == other.Loopback &&
		r.Intranet == other.Intranet && r.DNS == other.DNS && r.DNSPort == other.DNSPort &&
		r.DNSOnly == other.DNSOnly && r.DNSProxy == other.DNSProxy &&
		r.AllDestinations == other.AllDestinations && r.Parent == other.Parent
}
