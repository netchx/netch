package main

import (
	"math"
	"sort"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
	"unicode/utf8"
)

const (
	defaultMaxActiveFlows      = 2048
	defaultMaxClosedFlows      = 1000
	defaultMaxClosedUnmatched  = 500
	defaultMaxTrackedEvents    = 4000
	defaultMaxDrainEvents      = 500
	defaultMaxUnmatchedFlows   = 1024
	defaultMaxObserveDedup     = 4096
	defaultObserveDedupWindow  = 10 * time.Second
	defaultUnmatchedTCPTimeout = 90 * time.Second
	defaultUnmatchedUDPTimeout = 45 * time.Second
	maxTrackerDetailLen        = 512
)

type flowInfo struct {
	PID                           uint32
	Path, Parent, Pattern, Source string
	ModeID                        int
	Port                          uint16
}

type trackedConnectionSnapshot struct {
	ID          uint64 `json:"id"`
	Protocol    string `json:"protocol"`
	State       string `json:"state"`
	Action      string `json:"action"`
	PID         uint32 `json:"pid"`
	ProcessName string `json:"processName"`
	ProcessPath string `json:"processPath"`
	ParentName  string `json:"parentName"`
	RemoteIP    string `json:"remoteIp"`
	RemotePort  uint16 `json:"remotePort"`
	LocalPort   uint16 `json:"localPort"`
	UpBytes     uint64 `json:"upBytes"`
	DownBytes   uint64 `json:"downBytes"`
	StartUnixMs uint64 `json:"startUnixMs"`
	EndUnixMs   uint64 `json:"endUnixMs"`
	MatchedRule string `json:"matchedRule"`
	RuleSource  string `json:"ruleSource"`
	ModeID      uint32 `json:"modeId"`
	RoutePort   uint16 `json:"routePort"`
	CloseReason string `json:"closeReason"`
}

type trackedConnectionsDump struct {
	Active []trackedConnectionSnapshot `json:"active"`
	Closed []trackedConnectionSnapshot `json:"closed"`
}

type trackedConnectionEvent struct {
	Seq          uint64 `json:"seq"`
	TimestampMs  uint64 `json:"timestampMs"`
	ConnectionID uint64 `json:"connectionId"`
	Action       string `json:"action"`
	Protocol     string `json:"protocol"`
	PID          uint32 `json:"pid"`
	ProcessName  string `json:"processName"`
	ProcessPath  string `json:"processPath"`
	ParentName   string `json:"parentName"`
	RemoteIP     string `json:"remoteIp"`
	RemotePort   uint16 `json:"remotePort"`
	LocalPort    uint16 `json:"localPort"`
	MatchedRule  string `json:"matchedRule"`
	RuleSource   string `json:"ruleSource"`
	ModeID       uint32 `json:"modeId"`
	RoutePort    uint16 `json:"routePort"`
	UpBytes      uint64 `json:"upBytes"`
	DownBytes    uint64 `json:"downBytes"`
	DurationMs   uint64 `json:"durationMs"`
	Detail       string `json:"detail"`
}

type trackedEventBatch struct {
	NextSeq uint64                   `json:"nextSeq"`
	HasMore bool                     `json:"hasMore"`
	Events  []trackedConnectionEvent `json:"events"`
}

type ringBuf[T any] struct {
	items []T
	head  int
	count int
}

func (r *ringBuf[T]) len() int { return r.count }

func (r *ringBuf[T]) at(i int) T {
	return r.items[(r.head+i)%len(r.items)]
}

func (r *ringBuf[T]) push(v T, limit int) {
	if limit <= 0 {
		return
	}
	if len(r.items) > limit {
		keep := min(r.count, limit)
		offset := r.count - keep
		next := make([]T, keep, limit)
		for i := range keep {
			next[i] = r.at(offset + i)
		}
		r.items = next
		r.head = 0
		r.count = keep
	}
	if r.count < limit {
		if r.head == 0 && len(r.items) == r.count {
			r.items = append(r.items, v)
			r.count++
			return
		}
		if len(r.items) < limit {
			next := make([]T, r.count+1, min(limit, max(r.count*2, 16)))
			for i := range r.count {
				next[i] = r.at(i)
			}
			next[r.count] = v
			r.items = next
			r.head = 0
			r.count++
			return
		}
		r.items[(r.head+r.count)%len(r.items)] = v
		r.count++
		return
	}
	r.items[r.head] = v
	r.head = (r.head + 1) % len(r.items)
}

func (r *ringBuf[T]) clear() {
	clear(r.items)
	r.items = r.items[:0]
	r.head = 0
	r.count = 0
}

type trackedFlow struct {
	tracker      *flowTracker
	id           uint64
	proto        byte
	protocol     string
	action       string
	pid          uint32
	processName  string
	processPath  string
	parentName   string
	remoteIP     string
	remotePort   uint16
	localPort    uint16
	matchedRule  string
	ruleSource   string
	modeID       uint32
	routePort    uint16
	startUnixMs  uint64
	startTime    time.Time
	upBytes      atomic.Uint64
	downBytes    atomic.Uint64
	lastActiveNs atomic.Int64
	finished     atomic.Bool
	closeOnce    sync.Once
	closeFn      func()
}

func (f *trackedFlow) isDirect() bool {
	return (f.modeID == 0 && strings.EqualFold(f.action, "DIRECT")) ||
		(f.modeID != 0 && f.routePort == 0)
}

func (f *trackedFlow) invokeClose() {
	if f == nil || f.closeFn == nil {
		return
	}
	f.closeOnce.Do(f.closeFn)
}

func (f *trackedFlow) addUp(n int) {
	if f == nil || n <= 0 || f.finished.Load() {
		return
	}
	f.upBytes.Add(uint64(n))
	f.touch()
}

func (f *trackedFlow) addDown(n int) {
	if f == nil || n <= 0 || f.finished.Load() {
		return
	}
	f.downBytes.Add(uint64(n))
	f.touch()
}

func (f *trackedFlow) touch() {
	if f.tracker == nil {
		return
	}
	if d := f.tracker.nowTime().Sub(f.startTime); d > 0 {
		f.lastActiveNs.Store(d.Nanoseconds())
	}
}

func (f *trackedFlow) finish(reason string) {
	if f == nil || f.tracker == nil || f.finished.Load() {
		return
	}
	t := f.tracker
	now := t.nowTime()
	cleanReason := sanitizeTrackerDetail(reason)
	isErr := isTrackerErrorReason(cleanReason)

	t.mu.Lock()
	defer t.mu.Unlock()
	if !f.finished.CompareAndSwap(false, true) {
		return
	}
	delete(t.active, f.id)
	t.recordClosedFlowLocked(f, now, cleanReason, isErr)
}

func (f *trackedFlow) snapshot(closed bool, endUnixMs uint64, closeReason string, isErr bool) trackedConnectionSnapshot {
	state := "Active"
	if closed {
		if isErr {
			state = "Error"
		} else {
			state = "Closed"
		}
	}
	return trackedConnectionSnapshot{
		ID:          f.id,
		Protocol:    f.protocol,
		State:       state,
		Action:      f.action,
		PID:         f.pid,
		ProcessName: f.processName,
		ProcessPath: f.processPath,
		ParentName:  f.parentName,
		RemoteIP:    f.remoteIP,
		RemotePort:  f.remotePort,
		LocalPort:   f.localPort,
		UpBytes:     f.upBytes.Load(),
		DownBytes:   f.downBytes.Load(),
		StartUnixMs: f.startUnixMs,
		EndUnixMs:   endUnixMs,
		MatchedRule: f.matchedRule,
		RuleSource:  f.ruleSource,
		ModeID:      f.modeID,
		RoutePort:   f.routePort,
		CloseReason: closeReason,
	}
}

type unmatchedFlowKey struct {
	pid        uint32
	proto      byte
	remoteIP   string
	remotePort uint16
	localPort  uint16
	modeID     uint32
}

type unmatchedFlowRecord struct {
	id           uint64
	key          unmatchedFlowKey
	protocol     string
	processName  string
	processPath  string
	parentName   string
	localPort    uint16
	matchedRule  string
	ruleSource   string
	upBytes      uint64
	startUnixMs  uint64
	startTime    time.Time
	lastActivity time.Time
}

func (u *unmatchedFlowRecord) snapshot(closed bool, endUnixMs uint64, closeReason string) trackedConnectionSnapshot {
	state := "Active"
	if closed {
		state = "Closed"
	}
	return trackedConnectionSnapshot{
		ID:          u.id,
		Protocol:    u.protocol,
		State:       state,
		Action:      "DIRECT",
		PID:         u.key.pid,
		ProcessName: u.processName,
		ProcessPath: u.processPath,
		ParentName:  u.parentName,
		RemoteIP:    u.key.remoteIP,
		RemotePort:  u.key.remotePort,
		LocalPort:   u.localPort,
		UpBytes:     u.upBytes,
		DownBytes:   0,
		StartUnixMs: u.startUnixMs,
		EndUnixMs:   endUnixMs,
		MatchedRule: u.matchedRule,
		RuleSource:  u.ruleSource,
		ModeID:      u.key.modeID,
		RoutePort:   0,
		CloseReason: closeReason,
	}
}

type observeDedupKey struct {
	pid        uint32
	proto      byte
	action     string
	remoteIP   string
	remotePort uint16
	localPort  uint16
	modeID     uint32
	routePort  uint16
}

type flowTracker struct {
	unmatchedEnabled atomic.Bool

	mu              sync.Mutex
	nextID          uint64
	nextSeq         uint64
	active          map[uint64]*trackedFlow
	closed          ringBuf[trackedConnectionSnapshot]
	unmatched       map[unmatchedFlowKey]*unmatchedFlowRecord
	closedUnmatched ringBuf[trackedConnectionSnapshot]
	eventLog        ringBuf[trackedConnectionEvent]
	dedup           map[observeDedupKey]time.Time

	// Optional overrides for tests; zero values select defaults.
	now                 func() time.Time
	maxActive           int
	maxClosed           int
	maxClosedUnmatched  int
	maxEvents           int
	maxDrain            int
	maxUnmatched        int
	maxDedup            int
	dedupWindow         time.Duration
	unmatchedTCPTimeout time.Duration
	unmatchedUDPTimeout time.Duration
}

func (t *flowTracker) nowTime() time.Time {
	if t != nil && t.now != nil {
		return t.now()
	}
	return time.Now()
}

func (t *flowTracker) activeLimit() int {
	if t.maxActive > 0 {
		return t.maxActive
	}
	return defaultMaxActiveFlows
}

func (t *flowTracker) closedLimit() int {
	if t.maxClosed > 0 {
		return t.maxClosed
	}
	return defaultMaxClosedFlows
}

func (t *flowTracker) closedUnmatchedLimit() int {
	if t.maxClosedUnmatched > 0 {
		return t.maxClosedUnmatched
	}
	return defaultMaxClosedUnmatched
}

func (t *flowTracker) eventsLimit() int {
	if t.maxEvents > 0 {
		return t.maxEvents
	}
	return defaultMaxTrackedEvents
}

func (t *flowTracker) drainLimit() int {
	if t.maxDrain > 0 {
		return t.maxDrain
	}
	return defaultMaxDrainEvents
}

func (t *flowTracker) unmatchedLimit() int {
	if t.maxUnmatched > 0 {
		return t.maxUnmatched
	}
	return defaultMaxUnmatchedFlows
}

func (t *flowTracker) dedupLimit() int {
	if t.maxDedup > 0 {
		return t.maxDedup
	}
	return defaultMaxObserveDedup
}

func (t *flowTracker) dedupTTL() time.Duration {
	if t.dedupWindow > 0 {
		return t.dedupWindow
	}
	return defaultObserveDedupWindow
}

func (t *flowTracker) unmatchedIdleTimeout(proto byte) time.Duration {
	if proto == udp {
		if t.unmatchedUDPTimeout > 0 {
			return t.unmatchedUDPTimeout
		}
		return defaultUnmatchedUDPTimeout
	}
	if t.unmatchedTCPTimeout > 0 {
		return t.unmatchedTCPTimeout
	}
	return defaultUnmatchedTCPTimeout
}

func (t *flowTracker) open(k tuple, info flowInfo, closeFn func()) *trackedFlow {
	if t == nil {
		return nil
	}
	now := t.nowTime()
	nowMs := toUnixMs(now)
	remoteIP, remotePort, localPort := extractEndpoints(k)
	protoStr := protocolString(k.proto)
	modeID := clampModeID(info.ModeID)
	procName := flowBaseName(info.Path)
	parentName := flowBaseName(info.Parent)

	eventAction := "PROXY"
	if isDNSProxyOpen(k, info) {
		eventAction = "DNS_PROXY"
	}

	t.mu.Lock()
	defer t.mu.Unlock()

	if t.active == nil {
		t.active = make(map[uint64]*trackedFlow)
	}
	t.ensureActiveCapacityLocked(now)

	t.nextID++
	f := &trackedFlow{
		tracker:     t,
		id:          t.nextID,
		proto:       k.proto,
		protocol:    protoStr,
		action:      "PROXY",
		pid:         info.PID,
		processName: procName,
		processPath: info.Path,
		parentName:  parentName,
		remoteIP:    remoteIP,
		remotePort:  remotePort,
		localPort:   localPort,
		matchedRule: info.Pattern,
		ruleSource:  info.Source,
		modeID:      modeID,
		routePort:   info.Port,
		startUnixMs: nowMs,
		startTime:   now,
		closeFn:     closeFn,
	}
	t.active[f.id] = f

	t.pushEventLocked(trackedConnectionEvent{
		TimestampMs:  nowMs,
		ConnectionID: f.id,
		Action:       eventAction,
		Protocol:     protoStr,
		PID:          f.pid,
		ProcessName:  f.processName,
		ProcessPath:  f.processPath,
		ParentName:   f.parentName,
		RemoteIP:     f.remoteIP,
		RemotePort:   f.remotePort,
		LocalPort:    f.localPort,
		MatchedRule:  f.matchedRule,
		RuleSource:   f.ruleSource,
		ModeID:       f.modeID,
		RoutePort:    f.routePort,
	})
	return f
}

func (t *flowTracker) observe(k tuple, info flowInfo, action string, bytes int) {
	if t == nil {
		return
	}
	eventAction, unmatchedEvent, canSnapshot, directRoute := classifyObservation(action, info)
	if unmatchedEvent && !t.unmatchedEnabled.Load() {
		return
	}

	var delta uint64
	if bytes > 0 {
		delta = uint64(bytes)
	}

	now := t.nowTime()
	nowMs := toUnixMs(now)
	remoteIP, remotePort, localPort := extractEndpoints(k)
	protoStr := protocolString(k.proto)
	modeID := clampModeID(info.ModeID)
	routePort := info.Port
	if directRoute {
		routePort = 0
	}
	procName := flowBaseName(info.Path)
	parentName := flowBaseName(info.Parent)

	matchedRule := info.Pattern
	ruleSource := info.Source
	if eventAction == "DIRECT" && modeID == 0 {
		if matchedRule == "" {
			matchedRule = "DIRECT"
		}
		if ruleSource == "" {
			ruleSource = "WDSocks.Direct"
		}
	}

	t.mu.Lock()
	defer t.mu.Unlock()

	if unmatchedEvent && !t.unmatchedEnabled.Load() {
		return
	}

	var connID uint64
	if canSnapshot && t.unmatchedEnabled.Load() && k.dst.IsValid() && remotePort != 0 {
		snapRule := matchedRule
		if snapRule == "" && eventAction == "DIRECT" {
			snapRule = "DIRECT"
		}
		snapSource := ruleSource
		if snapSource == "" {
			snapSource = "WDSocks.Direct"
		}
		connID = t.upsertUnmatchedLocked(k, info, protoStr, procName, parentName, remoteIP, remotePort, localPort, modeID, snapRule, snapSource, delta, now, nowMs)
	}

	dedupKey := observeDedupKey{
		pid:        info.PID,
		proto:      k.proto,
		action:     eventAction,
		remoteIP:   remoteIP,
		remotePort: remotePort,
		localPort:  localPort,
		modeID:     modeID,
		routePort:  routePort,
	}
	if !t.allowObserveEventLocked(dedupKey, now) {
		return
	}

	t.pushEventLocked(trackedConnectionEvent{
		TimestampMs:  nowMs,
		ConnectionID: connID,
		Action:       eventAction,
		Protocol:     protoStr,
		PID:          info.PID,
		ProcessName:  procName,
		ProcessPath:  info.Path,
		ParentName:   parentName,
		RemoteIP:     remoteIP,
		RemotePort:   remotePort,
		LocalPort:    localPort,
		MatchedRule:  matchedRule,
		RuleSource:   ruleSource,
		ModeID:       modeID,
		RoutePort:    routePort,
		UpBytes:      delta,
		DownBytes:    0,
	})
}

func (t *flowTracker) connections() any {
	if t == nil {
		return trackedConnectionsDump{
			Active: make([]trackedConnectionSnapshot, 0),
			Closed: make([]trackedConnectionSnapshot, 0),
		}
	}
	now := t.nowTime()
	nowMs := toUnixMs(now)

	t.mu.Lock()
	t.sweepExpiredUnmatchedLocked(now, nowMs)

	active := make([]trackedConnectionSnapshot, 0, len(t.active)+len(t.unmatched))
	for _, f := range t.active {
		active = append(active, f.snapshot(false, 0, "", false))
	}
	for _, u := range t.unmatched {
		active = append(active, u.snapshot(false, 0, ""))
	}

	closed := make([]trackedConnectionSnapshot, 0, t.closed.len()+t.closedUnmatched.len())
	for i := range t.closed.len() {
		closed = append(closed, t.closed.at(i))
	}
	for i := range t.closedUnmatched.len() {
		closed = append(closed, t.closedUnmatched.at(i))
	}
	t.mu.Unlock()

	sort.Slice(active, func(i, j int) bool {
		return active[i].ID > active[j].ID
	})
	sort.Slice(closed, func(i, j int) bool {
		if closed[i].EndUnixMs != closed[j].EndUnixMs {
			return closed[i].EndUnixMs > closed[j].EndUnixMs
		}
		return closed[i].ID > closed[j].ID
	})

	return trackedConnectionsDump{
		Active: active,
		Closed: closed,
	}
}

func (t *flowTracker) events(after uint64) any {
	if t == nil {
		return trackedEventBatch{
			NextSeq: after,
			HasMore: false,
			Events:  make([]trackedConnectionEvent, 0),
		}
	}

	t.mu.Lock()
	n := t.eventLog.len()
	start := sort.Search(n, func(i int) bool {
		return t.eventLog.at(i).Seq > after
	})
	limit := t.drainLimit()
	count := n - start
	hasMore := false
	if count > limit {
		count = limit
		hasMore = true
	}
	batch := make([]trackedConnectionEvent, count)
	nextSeq := after
	for i := range count {
		ev := t.eventLog.at(start + i)
		batch[i] = ev
		nextSeq = ev.Seq
	}
	t.mu.Unlock()

	return trackedEventBatch{
		NextSeq: nextSeq,
		HasMore: hasMore,
		Events:  batch,
	}
}

func (t *flowTracker) closeOne(id uint64) bool {
	if t == nil || id == 0 {
		return false
	}
	now := t.nowTime()

	t.mu.Lock()
	f, ok := t.active[id]
	if !ok || f.closeFn == nil || f.isDirect() || !f.finished.CompareAndSwap(false, true) {
		t.mu.Unlock()
		return false
	}
	delete(t.active, id)
	t.recordClosedFlowLocked(f, now, "Closed by user", false)
	t.mu.Unlock()

	f.invokeClose()
	return true
}

func (t *flowTracker) closeAll() {
	if t == nil {
		return
	}
	now := t.nowTime()

	t.mu.Lock()
	var targets []*trackedFlow
	for _, f := range t.active {
		if f.closeFn == nil || f.isDirect() {
			continue
		}
		if f.finished.CompareAndSwap(false, true) {
			targets = append(targets, f)
		}
	}
	sort.Slice(targets, func(i, j int) bool {
		return targets[i].id < targets[j].id
	})
	for _, f := range targets {
		delete(t.active, f.id)
		t.recordClosedFlowLocked(f, now, "Closed all by user", false)
	}
	t.mu.Unlock()

	for _, f := range targets {
		f.invokeClose()
	}
}

func (t *flowTracker) clearClosed() {
	if t == nil {
		return
	}
	t.mu.Lock()
	t.closed.clear()
	t.closedUnmatched.clear()
	t.mu.Unlock()
}

func (t *flowTracker) setUnmatched(enabled bool) {
	if t == nil {
		return
	}
	t.mu.Lock()
	t.unmatchedEnabled.Store(enabled)
	if !enabled {
		clear(t.unmatched)
		t.unmatched = nil
		t.closedUnmatched.clear()
	}
	t.mu.Unlock()
}

func (t *flowTracker) ensureActiveCapacityLocked(now time.Time) {
	limit := t.activeLimit()
	if len(t.active) < limit {
		return
	}
	var victim *trackedFlow
	var victimActivity time.Time
	for _, f := range t.active {
		activity := f.startTime.Add(time.Duration(f.lastActiveNs.Load()))
		if victim == nil {
			victim = f
			victimActivity = activity
			continue
		}
		isUDP := f.proto == udp
		victimUDP := victim.proto == udp
		if isUDP && !victimUDP {
			victim = f
			victimActivity = activity
			continue
		}
		if isUDP == victimUDP && (activity.Before(victimActivity) || (activity.Equal(victimActivity) && f.id < victim.id)) {
			victim = f
			victimActivity = activity
		}
	}
	if victim != nil && victim.finished.CompareAndSwap(false, true) {
		delete(t.active, victim.id)
		t.recordClosedFlowLocked(victim, now, "Active tracker limit reached", false)
	}
}

func (t *flowTracker) recordClosedFlowLocked(f *trackedFlow, now time.Time, reason string, isErr bool) {
	endMs := toUnixMs(now)
	if endMs < f.startUnixMs {
		endMs = f.startUnixMs
	}
	snap := f.snapshot(true, endMs, reason, isErr)
	t.closed.push(snap, t.closedLimit())

	act := "CLOSE"
	if isErr {
		act = "ERROR"
	}
	t.pushEventLocked(trackedConnectionEvent{
		TimestampMs:  endMs,
		ConnectionID: f.id,
		Action:       act,
		Protocol:     f.protocol,
		PID:          f.pid,
		ProcessName:  f.processName,
		ProcessPath:  f.processPath,
		ParentName:   f.parentName,
		RemoteIP:     f.remoteIP,
		RemotePort:   f.remotePort,
		LocalPort:    f.localPort,
		MatchedRule:  f.matchedRule,
		RuleSource:   f.ruleSource,
		ModeID:       f.modeID,
		RoutePort:    f.routePort,
		UpBytes:      snap.UpBytes,
		DownBytes:    snap.DownBytes,
		DurationMs:   elapsedMs(f.startTime, now),
		Detail:       reason,
	})
}

func (t *flowTracker) upsertUnmatchedLocked(
	k tuple,
	info flowInfo,
	protoStr, procName, parentName, remoteIP string,
	remotePort, localPort uint16,
	modeID uint32,
	matchedRule, ruleSource string,
	delta uint64,
	now time.Time,
	nowMs uint64,
) uint64 {
	keyLocal := uint16(0)
	if k.proto == udp {
		keyLocal = localPort
	}
	key := unmatchedFlowKey{
		pid:        info.PID,
		proto:      k.proto,
		remoteIP:   remoteIP,
		remotePort: remotePort,
		localPort:  keyLocal,
		modeID:     modeID,
	}
	if t.unmatched == nil {
		t.unmatched = make(map[unmatchedFlowKey]*unmatchedFlowRecord)
	}
	if rec, ok := t.unmatched[key]; ok {
		rec.upBytes += delta
		rec.lastActivity = now
		if rec.localPort == 0 && localPort != 0 {
			rec.localPort = localPort
		}
		if rec.processPath == "" && info.Path != "" {
			rec.processPath = info.Path
			rec.processName = procName
		}
		if rec.parentName == "" && parentName != "" {
			rec.parentName = parentName
		}
		if matchedRule != "" {
			rec.matchedRule = matchedRule
		}
		if ruleSource != "" {
			rec.ruleSource = ruleSource
		}
		return rec.id
	}

	limit := t.unmatchedLimit()
	if len(t.unmatched) >= limit {
		t.sweepExpiredUnmatchedLocked(now, nowMs)
	}
	if len(t.unmatched) >= limit {
		t.evictOldestUnmatchedLocked(nowMs)
	}

	t.nextID++
	rec := &unmatchedFlowRecord{
		id:           t.nextID,
		key:          key,
		protocol:     protoStr,
		processName:  procName,
		processPath:  info.Path,
		parentName:   parentName,
		localPort:    localPort,
		matchedRule:  matchedRule,
		ruleSource:   ruleSource,
		upBytes:      delta,
		startUnixMs:  nowMs,
		startTime:    now,
		lastActivity: now,
	}
	t.unmatched[key] = rec
	return rec.id
}

func (t *flowTracker) sweepExpiredUnmatchedLocked(now time.Time, nowMs uint64) {
	if len(t.unmatched) == 0 {
		return
	}
	var expired []*unmatchedFlowRecord
	for _, rec := range t.unmatched {
		if now.Sub(rec.lastActivity) >= t.unmatchedIdleTimeout(rec.key.proto) {
			expired = append(expired, rec)
		}
	}
	if len(expired) == 0 {
		return
	}
	sort.Slice(expired, func(i, j int) bool {
		return expired[i].id < expired[j].id
	})
	for _, rec := range expired {
		delete(t.unmatched, rec.key)
		reason := "Idle timeout"
		switch rec.key.proto {
		case tcp:
			reason = "TCP idle timeout"
		case udp:
			reason = "UDP idle timeout"
		}
		endMs := nowMs
		if endMs < rec.startUnixMs {
			endMs = rec.startUnixMs
		}
		t.closedUnmatched.push(rec.snapshot(true, endMs, reason), t.closedUnmatchedLimit())
	}
}

func (t *flowTracker) evictOldestUnmatchedLocked(nowMs uint64) {
	var victim *unmatchedFlowRecord
	for _, rec := range t.unmatched {
		if victim == nil || rec.lastActivity.Before(victim.lastActivity) || (rec.lastActivity.Equal(victim.lastActivity) && rec.id < victim.id) {
			victim = rec
		}
	}
	if victim == nil {
		return
	}
	delete(t.unmatched, victim.key)
	endMs := nowMs
	if endMs < victim.startUnixMs {
		endMs = victim.startUnixMs
	}
	t.closedUnmatched.push(victim.snapshot(true, endMs, "Active tracker limit reached"), t.closedUnmatchedLimit())
}

func (t *flowTracker) allowObserveEventLocked(key observeDedupKey, now time.Time) bool {
	ttl := t.dedupTTL()
	if t.dedup == nil {
		t.dedup = make(map[observeDedupKey]time.Time)
	}
	if last, ok := t.dedup[key]; ok && now.Sub(last) < ttl {
		return false
	}
	limit := t.dedupLimit()
	if len(t.dedup) >= limit {
		for k, at := range t.dedup {
			if now.Sub(at) >= ttl {
				delete(t.dedup, k)
			}
		}
		if len(t.dedup) >= limit {
			clear(t.dedup)
		}
	}
	t.dedup[key] = now
	return true
}

func (t *flowTracker) pushEventLocked(ev trackedConnectionEvent) {
	t.nextSeq++
	ev.Seq = t.nextSeq
	t.eventLog.push(ev, t.eventsLimit())
}

func classifyObservation(action string, info flowInfo) (eventAction string, isUnmatched bool, canSnapshot bool, directRoute bool) {
	act := strings.ToUpper(strings.TrimSpace(action))
	modeID := clampModeID(info.ModeID)
	switch act {
	case "":
		return "DIRECT", modeID == 0, true, true
	case "UNMATCHED":
		return "DIRECT", true, true, true
	case "DIRECT":
		unmatched := modeID == 0 && info.Pattern == "" && !isExplicitRuleSource(info.Source)
		return "DIRECT", unmatched, true, true
	case "BYPASS_PROC", "BYPASS_IP", "DNS_DIRECT":
		return act, isUnmatchedSource(info.Source), true, true
	case "ERROR", "CLOSE", "PROXY", "DNS_PROXY":
		return act, false, false, false
	default:
		return act, isUnmatchedSource(info.Source), false, false
	}
}

func isUnmatchedSource(source string) bool {
	s := strings.TrimSpace(source)
	return strings.EqualFold(s, "Process.Unmatched") || strings.EqualFold(s, "Unmatched")
}

func isExplicitRuleSource(source string) bool {
	s := strings.TrimSpace(source)
	if s == "" || isUnmatchedSource(s) {
		return false
	}
	return !strings.EqualFold(s, "WDSocks.Direct") &&
		!strings.EqualFold(s, "ETW.Direct") &&
		!strings.EqualFold(s, "Direct")
}

func isDNSProxyOpen(k tuple, info flowInfo) bool {
	if strings.EqualFold(info.Source, "DNS.Proxy") || strings.EqualFold(info.Source, "DNS_PROXY") {
		return true
	}
	return k.proto == udp && k.dst.IsValid() && k.dst.Port() == 53 && strings.Contains(strings.ToUpper(info.Source), "DNS")
}

func extractEndpoints(k tuple) (remoteIP string, remotePort, localPort uint16) {
	if k.dst.IsValid() {
		addr := k.dst.Addr().Unmap().WithZone("")
		if addr.IsValid() {
			remoteIP = addr.String()
		}
		remotePort = k.dst.Port()
	}
	if k.src.IsValid() {
		localPort = k.src.Port()
	}
	return remoteIP, remotePort, localPort
}

func protocolString(proto byte) string {
	switch proto {
	case tcp:
		return "TCP"
	case udp:
		return "UDP"
	case 0:
		return ""
	default:
		return strconv.Itoa(int(proto))
	}
}

func clampModeID(modeID int) uint32 {
	if modeID <= 0 {
		return 0
	}
	if uint64(modeID) > math.MaxUint32 {
		return math.MaxUint32
	}
	return uint32(modeID)
}

func flowBaseName(path string) string {
	path = strings.TrimRight(path, `\/`)
	if path == "" {
		return ""
	}
	if i := strings.LastIndexAny(path, `\/`); i >= 0 {
		return path[i+1:]
	}
	return path
}

func toUnixMs(t time.Time) uint64 {
	ms := t.UnixMilli()
	if ms < 0 {
		return 0
	}
	return uint64(ms)
}

func elapsedMs(start, end time.Time) uint64 {
	d := end.Sub(start)
	if d <= 0 {
		return 0
	}
	return uint64(d / time.Millisecond)
}

func isTrackerErrorReason(reason string) bool {
	if reason == "" {
		return false
	}
	lower := strings.ToLower(reason)
	return lower == "error" ||
		strings.HasPrefix(lower, "error:") ||
		strings.HasPrefix(lower, "error ") ||
		strings.Contains(lower, "failed") ||
		strings.Contains(lower, "refused") ||
		strings.Contains(lower, "rejected") ||
		strings.Contains(lower, "i/o timeout")
}

func sanitizeTrackerDetail(s string) string {
	s = strings.TrimSpace(s)
	if s == "" {
		return ""
	}
	s = redactURLCredentials(s)
	if len(s) > maxTrackerDetailLen {
		n := maxTrackerDetailLen
		for n > 0 && !utf8.RuneStart(s[n]) {
			n--
		}
		s = s[:n]
	}
	return s
}

func redactURLCredentials(s string) string {
	var b strings.Builder
	rest := s
	for {
		idx := strings.Index(rest, "://")
		if idx < 0 {
			if b.Len() == 0 {
				return s
			}
			b.WriteString(rest)
			return b.String()
		}
		authStart := idx + 3
		authEnd := len(rest)
		for i := authStart; i < len(rest); i++ {
			switch rest[i] {
			case '/', '?', '#', ' ', '\t', '\r', '\n', '"', '\'', ')', ']', '>':
				authEnd = i
			}
			if authEnd != len(rest) {
				break
			}
		}
		authority := rest[authStart:authEnd]
		if at := strings.LastIndexByte(authority, '@'); at >= 0 {
			b.WriteString(rest[:authStart])
			b.WriteString("***@")
			b.WriteString(authority[at+1:])
		} else {
			b.WriteString(rest[:authEnd])
		}
		rest = rest[authEnd:]
	}
}
