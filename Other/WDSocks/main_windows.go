package main

import (
	"context"
	"errors"
	"flag"
	"fmt"
	"net"
	"net/netip"
	"os"
	"os/signal"
	"path/filepath"
	"runtime"
	"strings"
	"syscall"
	"time"
)

var errorStage = "CONFIG"

type options struct {
	netch       netchSession
	up          upstream
	dns         netip.AddrPort
	name, path  string
	pid         uint
	listen      uint16
	prefixes    []netip.Prefix
	guard       bool
	parallelTCP bool
}

func (o options) destination(a netip.AddrPort) netip.AddrPort {
	if a.Port() == 53 && o.dns.IsValid() {
		return o.dns
	}
	return a
}
func (o options) nonLoopback() string {
	if o.netch.rules.Loopback {
		return ""
	}
	return "!loopback and "
}
func (o options) filter() string {
	return "outbound and " + o.nonLoopback() + scopeFilter(o.prefixes, false)
}

// Only new outbound traffic to the selected networks needs flow metadata.
// Keep socket bind/close for all peers so shared-port checks stay current.
func (o options) metadataFilter(layer uintptr) string {
	// SOCKET and FLOW metadata have no IP header. In particular "ip or
	// ipv6" compiles there, but excludes connection events on Win10.
	if o.netch.rules.AllDestinations {
		filter := "(protocol == 6 or protocol == 17)"
		nonLocal := ""
		if !o.netch.rules.Loopback {
			nonLocal = " and !loopback"
		}
		if layer == 3 {
			return filter + " and (event == BIND or event == CLOSE or (event == CONNECT" + nonLocal + "))"
		}
		return filter + " and outbound" + nonLocal
	}
	destinations := scopeFilter(o.prefixes, true)
	if o.netch.dns.IsValid() && !o.netch.rules.DNSInScope {
		destinations = "(" + destinations + " or (protocol == 17 and remotePort == 53))"
	}
	filter := "(protocol == 6 or protocol == 17) and "
	if layer == 3 {
		return filter + "(event == BIND or event == CLOSE or (event == CONNECT and " + o.nonLoopback() + destinations + "))"
	}
	return filter + "outbound and " + o.nonLoopback() + destinations
}

func live(parent context.Context, dir string, o options) (result error) {
	// Keep forwarding until the exit policy has actually committed.
	ctx, cancel := context.WithCancel(context.WithoutCancel(parent))
	defer cancel()
	errorStage = "LISTEN"
	var listeners []*net.TCPListener
	defer func() {
		for _, l := range listeners {
			l.Close()
		}
	}()
	var ipv4, ipv6 bool
	for _, n := range o.prefixes {
		if n.Addr().Is4() {
			ipv4 = true
		} else {
			ipv6 = true
		}
	}
	for _, netw := range []string{"tcp4", "tcp6"} {
		if netw == "tcp4" && !ipv4 || netw == "tcp6" && !ipv6 {
			continue
		}
		listen := &net.TCPAddr{Port: int(o.listen)}
		if o.netch.rules.AllDestinations {
			listen.IP = peerIP(netw == "tcp6").AsSlice()
		}
		l, err := net.ListenTCP(netw, listen)
		if err != nil {
			return err
		}
		listeners = append(listeners, l)
	}
	errorStage = "DRIVER"
	d, e := loadSDK(dir)
	if e != nil {
		return e
	}
	p := &proxy{slots: make(chan struct{}, maxHandshakes), tcpSlots: make(chan struct{}, maxHandshakes-udpReserve), cfg: o, d: d, ctx: ctx, links: map[tuple]*tcpRoute{}, peers: map[tuple]*tcpRoute{}, sessions: map[owner]map[tuple]*association{}}
	d.tcpActive = &p.limits.tcp.used
	filters := o.tcpFilters(d.compiles)
	// Each synchronous RecvEx can temporarily hold a Go scheduler slot.
	// Leave room for the relay when all TCP, UDP, FLOW and SOCKET readers
	// re-enter the driver together. Respect an explicit process limit.
	if n := len(filters); n > 2 && os.Getenv("GOMAXPROCS") == "" && runtime.GOMAXPROCS(0) < n+4 {
		runtime.GOMAXPROCS(n + 4)
		defer runtime.SetDefaultGOMAXPROCS()
	}
	fail := make(chan error, len(filters)+6)
	p.tracker.setUnmatched(o.netch.rules.Unmatched)
	p.ownerFailure = make(chan error, 1)
	defer func() {
		cancel()
		for _, l := range listeners {
			l.Close()
		}
		// The listener's FIN/RST packets still need the reverse mapping.
		// Keep NETWORK active until the TCP workers close their sockets.
		p.tcpWorkers.Wait()
		if d.tcpPackets[0].Load() > 0 {
			for range 10 {
				before := d.tcpPackets[1].Load()
				time.Sleep(20 * time.Millisecond)
				if before == d.tcpPackets[1].Load() {
					break
				}
			}
		}
		result = errors.Join(result, d.stop(p.wg.Wait))
		if len(d.handles) != 0 {
			result = errors.Join(result, stopOwned(dir))
		}
		p.rules.prune(true)
		if n := p.rules.current; n != nil {
			n.matcher.close()
		}
		fmt.Printf("SETUP peak=%d queued=%d cacheHits=%d processQueries=%d\n", p.peak.Load(), p.waits.Load(), p.rules.hits.Load(), p.rules.queries)
		fmt.Printf("BATCH recv=%d calls=%d multi=%d send=%d calls=%d multi=%d\n", d.rx.packets.Load(), d.rx.calls.Load(), d.rx.multi.Load(), d.tx.packets.Load(), d.tx.calls.Load(), d.tx.multi.Load())
		fmt.Printf("MERGED segments=%d reorderedRuns=%d\n", d.merged.Load(), d.reorderedRuns.Load())
		fmt.Printf("TCP app=%d listener=%d udpPassBatches=%d\n", d.tcpPackets[0].Load(), d.tcpPackets[1].Load(), d.pipelined.Load())
		fmt.Printf("MEM reclaims=%d active=%d\n", p.work.reclaims.Load(), p.work.active.Load())
		v := &p.limits
		fmt.Printf("LIMIT tcpActivePeak=%d tcpPendingPeak=%d udpPendingPeak=%d tcpRejected=%d udpRejected=%d sendPeak=%d replyPeak=%d sendFull=%d replyFull=%d heldBytes=%d pending=%d\n", v.tcp.peak.Load(), v.pendingTCP.peak.Load(), v.pendingUDP.peak.Load(), v.tcpRejected.Load(), v.udpRejected.Load(), v.send.peak.Load(), v.reply.peak.Load(), v.sendFull.Load(), v.replyFull.Load(), v.send.used.Load()+v.reply.used.Load(), v.pendingTCP.used.Load()+v.pendingUDP.used.Load())
		fmt.Printf("EVENTS count=%d calls=%d multi=%d\n", d.events.packets.Load(), d.events.calls.Load(), d.events.multi.Load())
		fmt.Printf("SCHEDULE waitTCP=%d waitUDP=%d\n", p.tcpWaits.Load(), p.udpWaits.Load())
		fmt.Printf("WAIT ownerTCP=%d ownerUDP=%d full=%d held=%d\n", p.waitTCP.enqueued.Load(), p.waitUDP.enqueued.Load(), p.waitTCP.full.Load()+p.waitUDP.full.Load(), p.waitTCP.bytes.used.Load()+p.waitUDP.bytes.used.Load())
		fmt.Printf("OWNERS checks=%d queries=%d\n", p.ownerReads[0].requests+p.ownerReads[1].requests, p.ownerReads[0].calls+p.ownerReads[1].calls)
		fmt.Printf("FIRST packets=%d calls=%d\n", p.ownerReads[0].grouped+p.ownerReads[1].grouped, p.ownerReads[0].flushes+p.ownerReads[1].flushes)
		fmt.Printf("RECOVERY checked=%d restored=%d\n", p.recoveryChecks, p.recovered)
		fmt.Printf("SYN table=%d recovered=%d bindConflict=%d missed=%d\n", p.syn.checked.Load(), p.syn.recovered.Load(), p.syn.bindConflict.Load(), p.syn.missed.Load())
		fmt.Printf("UDPEND retired=%d live=%d oversized=%d afterClose=%d\n", p.retiredUDP, p.activeUDP, p.stats.oversized.Load(), p.stats.afterClose.Load())
		fmt.Printf("LANES tcp=%d\n", len(filters))
		fmt.Printf("UDPSETUP joinedAfterClose=%d\n", p.tailJoined)
		p.stats.show()
	}()
	errorStage = "METADATA"
	for _, layer := range []uintptr{3, 2} {
		if err := d.start(o.metadataFilter(layer), layer, false, p.observe, fail); err != nil {
			return err
		}
	}
	for _, l := range listeners {
		p.tcpWorkers.Add(1)
		go p.serve(l)
	}
	// A partially opened set of handles can already own application traffic.
	if err := parent.Err(); err != nil {
		return err
	}
	if o.guard {
		defer func() { result = errors.Join(result, p.stopWatch()) }()
	}
	defer func() {
		if !o.guard {
			return
		}
		// A failed guard must not silently revert to direct networking.
		for attempt := 0; ; attempt++ {
			err := p.armGuard()
			if err == nil {
				return
			}
			if attempt == 0 {
				fmt.Println("GUARD failed, keeping driver until protected applications exit or guard succeeds:", err)
			}
			time.Sleep(time.Second)
		}
	}()
	errorStage = "CAPTURE"
	p.prepareRecovery()
	if o.netch.rules.ICMP {
		if err := p.startICMP(fail); err != nil {
			return err
		}
	}
	if err := d.start(o.udpFilter(), 0, false, p.handle, fail); err != nil {
		return err
	}
	// Install every listener path before accepting new client SYNs.
	for _, filter := range filters {
		if err := d.start(filter, 0, true, p.handle, fail); err != nil {
			return err
		}
	}
	if o.guard {
		errorStage = "WATCH"
		if err := p.startWatch(fail); err != nil {
			return err
		}
	}
	if err := parent.Err(); err != nil {
		return err
	}
	if o.netch.id == "" {
		if err := releaseGuard(o, false); err != nil {
			return err
		}
	}
	errorStage = "RELAY"
	fmt.Printf("SCHEDULER gomaxprocs=%d\n", runtime.GOMAXPROCS(0))
	fmt.Printf("READY socks=%v TCP=%d scope=%v tcpLanes=%d\n", o.up.server, listeners[0].Addr().(*net.TCPAddr).Port, o.prefixes, len(filters))
	var commands <-chan controlRequest
	if o.netch.id != "" {
		commands = readControl(os.Stdin, parent.Done())
	}
	traffic := time.NewTicker(time.Second)
	defer traffic.Stop()
	idle := time.NewTicker(idlePoll)
	defer idle.Stop()
	ticker := time.NewTicker(10 * time.Second)
	defer ticker.Stop()
	for {
		select {
		case request, ok := <-commands:
			if !ok {
				return nil
			}
			if err := p.respond(os.Stdout, request, dir); err != nil {
				return err
			}
		case <-parent.Done():
			return nil
		case err := <-fail:
			return err
		case err := <-p.ownerFailure:
			return err
		case <-traffic.C:
			if o.netch.id != "" {
				fmt.Printf("TRAFFIC %d %d\n", p.stats.upBytes.Load(), p.stats.downBytes.Load())
			}
		case <-idle.C:
			p.work.scavenge()
		case <-ticker.C:
			p.idx.prune()
			p.rules.prune(false)
			p.pruneTCP(time.Now())
		}
	}
}
func run() error {
	exe, e := os.Executable()
	if e != nil {
		return e
	}
	dir := filepath.Dir(exe)
	if len(os.Args) == 3 && os.Args[1] == "watch" {
		return watchProxy(os.Args[2])
	}
	if len(os.Args) == 3 && os.Args[1] == "hold" {
		return hold(os.Args[2])
	}
	if len(os.Args) == 2 && os.Args[1] == "verify" {
		return verify(dir)
	}
	if len(os.Args) < 2 || os.Args[1] != "run" && os.Args[1] != "release" && os.Args[1] != "protect" && os.Args[1] != "handoff" {
		fmt.Println("WDSocks x64: verify | protect -pid 1234 -cidr 192.0.2.0/24 | handoff/release -name app.exe -cidr 192.0.2.0/24 | run -socks 127.0.0.1:1080 -name app.exe -cidr 192.0.2.0/24 (admin)")
		return nil
	}
	fs := flag.NewFlagSet("run", flag.ContinueOnError)
	var o options
	fs.StringVar(&o.netch.id, "netch-session", "", "Netch process session")
	server := fs.String("socks", "", "SOCKS5 IP:port")
	scope := fs.String("cidr", "", "comma-separated destination networks (required)")
	dns := fs.String("dns", "", "optional replacement IP:port for raw DNS within scope")
	fs.BoolVar(&o.parallelTCP, "tcp-parallel", false, "spread concurrent TCP streams across more driver handles")
	fs.StringVar(&o.name, "name", "", "exact executable basename")
	fs.StringVar(&o.path, "path", "", "absolute executable path")
	fs.UintVar(&o.pid, "pid", 0, "process ID")
	fs.BoolVar(&o.guard, "guard", true, "protect live images on orderly exit (PID selection requires explicit -guard)")
	port := fs.Uint("listen", 39179, "local TCP redirect listener")
	duration := fs.Duration("duration", 0, "optional run duration")
	stopFile := fs.String("stop-file", "", "stop when this file appears")
	if err := fs.Parse(os.Args[2:]); err != nil {
		return err
	}
	if o.netch.id == "" && o.pid == 0 && o.name == "" && o.path == "" || o.pid > 0xffffffff {
		return errors.New("specify a process")
	}
	if o.path != "" && !filepath.IsAbs(o.path) {
		return errors.New("absolute process path required")
	}
	if *port == 0 || *port > 65535 || *duration < 0 || fs.NArg() != 0 {
		return errors.New("invalid arguments")
	}
	o.listen = uint16(*port)
	if o.pid != 0 {
		o.guard = false
		fs.Visit(func(f *flag.Flag) {
			if f.Name == "guard" {
				o.guard = f.Value.String() == "true"
			}
		})
	}
	if os.Args[1] == "run" {
		o.up.server, e = netip.ParseAddrPort(*server)
		if e != nil || o.up.server.Port() == 0 {
			return errors.New("invalid -socks")
		}
		o.up.user = os.Getenv("WDSOCKS_USER")
		o.up.pass = os.Getenv("WDSOCKS_PASS")
		if len(o.up.user) > 255 || len(o.up.pass) > 255 || (o.up.user == "") != (o.up.pass == "") {
			return errors.New("invalid SOCKS5 credentials")
		}
		if *dns != "" {
			o.dns, e = netip.ParseAddrPort(*dns)
			if e != nil || o.dns.Port() == 0 {
				return errors.New("invalid -dns")
			}
		}
	}
	for _, s := range strings.Split(*scope, ",") {
		n, e := netip.ParsePrefix(strings.TrimSpace(s))
		if e != nil || n.Addr().Is4In6() {
			return errors.New("explicit valid -cidr required")
		}
		o.prefixes = append(o.prefixes, n.Masked())
	}
	if os.Args[1] == "protect" {
		return protect(o)
	}
	if os.Args[1] == "release" || os.Args[1] == "handoff" {
		return releaseGuard(o, os.Args[1] == "handoff")
	}
	if err := verify(dir); err != nil {
		return err
	}
	ctx, cancel := signal.NotifyContext(context.Background(), os.Interrupt)
	defer cancel()
	if *duration > 0 {
		var done context.CancelFunc
		ctx, done = context.WithTimeout(ctx, *duration)
		defer done()
	}
	if *stopFile != "" {
		go func() {
			for {
				select {
				case <-ctx.Done():
					return
				case <-time.After(200 * time.Millisecond):
					if _, err := os.Stat(*stopFile); err == nil {
						cancel()
						return
					}
				}
			}
		}()
	}
	if o.netch.id != "" {
		if err := o.configureNetch(exe); err != nil {
			return err
		}
		if err := o.netch.compile(dir); err != nil {
			return err
		}
		defer o.netch.matcher.close()

	}
	return live(ctx, dir, o)
}
func main() {
	if err := run(); err != nil {
		var errno syscall.Errno
		errors.As(err, &errno)
		fmt.Fprintln(os.Stderr, "NETCH_ERROR", errorStage, uint32(errno))
		fmt.Fprintln(os.Stderr, "FAIL:", err)
		os.Exit(1)
	}
}
