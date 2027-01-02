package main

import (
	"bytes"
	"net/netip"
	"os"
	"testing"
)

func TestOrderedExitAndGuardDecisionsAgree(t *testing.T) {
	s := netchSession{rules: netchRules{
		TCP: true, UDP: true, DNS: "127.0.0.1:5353", DNSOnly: true, DNSProxy: true, DNSPort: 11004, Parent: false,
		Routes: []netchRoute{
			{Programs: []string{"App"}, ModeID: 1, Include: []string{"192.0.2.0/25"}, Exclude: []string{"192.0.2.129/32"}, TCPPort: 11001, UDPDirect: true},
			{Programs: []string{`\\App\.exe$`}, ModeID: 2, Include: []string{"192.0.2.0/24", "2001:db8::/32"}, TCPDirect: true, UDPPort: 11002},
		},
	}}
	compileRules(t, &s)
	r, e := s.classify(0, `C:\apps\App.exe`)
	if e != nil || len(r.candidates) != 2 {
		t.Fatal(e, r.candidates)
	}
	if r.candidates[1].pattern != `\\App\.exe$` {
		t.Fatal("wrong rule")
	}
	for _, v := range []struct {
		dst           string
		tcp, udp, dns int
	}{
		{"192.0.2.42", 11001, 0, 11004}, {"192.0.2.129", 0, 0, 11004},
		{"192.0.2.130", 0, 11002, 11004}, {"2001:db8::1", 0, 11002, 11004},
		{"203.0.113.8", 0, 0, 11004}, {"192.168.0.1", 0, 0, 0},
	} {
		ip := netip.MustParseAddr(v.dst)
		for i, want := range []int{v.tcp, v.udp, v.dns} {
			k := tuple{dst: netip.AddrPortFrom(ip, []uint16{443, 443, 53}[i]), proto: []byte{tcp, udp, udp}[i]}
			d := r.decide(99, k, s.rules)
			held := false
			for _, p := range [][]netip.Prefix{r.scope.TCP, r.scope.UDP, r.scope.DNS}[i] {
				held = held || p.Contains(ip)
			}
			if held != (want > 0) || int(d.info.Port) != want || (d.action == proxyIt) != (want > 0) {
				t.Errorf("target=%v proto=%d want=%d got=%+v held=%t", k.dst, k.proto, want, d, held)
			}
		}
	}
}
func TestControlCommitsWholeRulesOnlyAndDoesNotPassUnknownTargets(t *testing.T) {
	dir, err := os.Getwd()
	if err != nil {
		t.Fatal(err)
	}
	o := options{listen: 39179}
	o.netch.id = "test"
	o.netch.bin = `C:\Netch\bin\`
	o.netch.rules = netchRules{TCP: true, Intranet: true, AllDestinations: true, Routes: []netchRoute{{Programs: []string{"game"}, Include: []string{"192.0.2.0/24"}}}}
	compileRules(t, &o.netch)
	p := &proxy{cfg: o}
	defer func() {
		if p.rules.current != nil {
			p.rules.current.matcher.close()
		}
	}()
	flow := tuple{dst: netip.MustParseAddrPort("192.0.2.72:443"), proto: tcp}
	if p.decide(owner{}, flow).action != reject {
		t.Fatal("unknown target was not blocked")
	}
	flow.proto = udp
	if p.decide(owner{}, flow).action != direct {
		t.Fatal("disabled UDP should not need a PID")
	}
	flow.proto = tcp
	cmd := func(s netchRules, expected string) {
		t.Helper()
		var out bytes.Buffer
		if err := p.respond(&out, controlRequest{ID: 89, Method: "rules", Rules: &s}, dir); err != nil || out.String() != "REPLY 89 "+expected+"\n" {
			t.Fatal(err, out.String())
		}
	}
	change := o.netch.rules
	change.Routes = []netchRoute{{Programs: []string{"game"}, Exclude: []string{"192.0.2.72/32"}}}
	cmd(change, "true")
	if p.decide(owner{}, flow).action != direct {
		t.Fatal("excluded IP blocked")
	}
	active := p.rules.current
	for _, bad := range []netchRoute{{Programs: []string{"["}}, {Programs: []string{"game"}, Include: []string{"bad"}}, {Programs: []string{"game"}, TCPPort: 39179}} {
		change.Routes = []netchRoute{bad}
		cmd(change, "false")
		if p.rules.current != active || p.decide(owner{}, flow).action != direct {
			t.Fatal("failed candidate changed live policy")
		}
	}
	change.UDP = true
	cmd(change, "false")
	if p.rules.current != active {
		t.Fatal("session option changed")
	}
}
