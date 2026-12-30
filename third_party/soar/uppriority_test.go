package soar

import (
	"testing"
	"time"
)

// (1.1.0) The priority stream (Psiphon's SSH carrier) gets the full
// send buffer at once, writes past the session budget, and is served
// first — while a plain bulk stream keeps the 64 KiB deferred cap.
func TestUplinkPriorityStream(t *testing.T) {
	cfg := streamConfig{StreamWindow: 1 << 20, SendBuffer: 512 << 10, MaxStreams: 8, UpBudgetMin: 32 << 10, UpBudgetMax: 32 << 10}
	s := newSession(true, cfg, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	s.mu.Lock()
	a, _ := s.openStream()
	b, _ := s.openStream()
	s.mu.Unlock()
	ca, cb := &Conn{st: a}, &Conn{st: b}
	ca.SetUplinkPriority()
	// Full buffer despite the 32 KiB session budget.
	a.wdl.set(time.Now().Add(50 * time.Millisecond))
	n, _ := ca.Write(make([]byte, 512<<10))
	if n != 512<<10 {
		t.Fatalf("priority wrote %d, want full SendBuffer %d", n, 512<<10)
	}
	// Plain stream still deferred-capped and budget-bound.
	b.wdl.set(time.Now().Add(50 * time.Millisecond))
	n, _ = cb.Write(make([]byte, 512<<10))
	if n > deferredSendCap {
		t.Fatalf("plain wrote %d, want <= deferred cap %d", n, deferredSendCap)
	}
	// Served first, not deferred/held, counts as light-waiting.
	s.mu.Lock()
	order := s.uplinkOrderLocked(time.Now())
	light := s.lightWaitingLocked()
	s.mu.Unlock()
	if len(order) == 0 || order[0] != a.id {
		t.Fatalf("order=%v, want priority %d first", order, a.id)
	}
	if a.upDeferred || a.upHeld {
		t.Fatal("priority stream deferred/held")
	}
	if a.rwin != priorityRecvWindow || a.rmax < priorityRecvWindow {
		t.Fatalf("priority recv window rwin=%d rmax=%d, want %d advertised", a.rwin, a.rmax, priorityRecvWindow)
	}
	if !light {
		t.Fatal("priority stream must count as light-waiting (no slot reserve against it)")
	}
}

// (1.1.0 beta19 smoothing) While a priority stream is active the
// poll floor is 96 (not 32), so want does not collapse mid-stall;
// a plain session keeps the 32 floor. An idle carrier (nothing
// received for carrierIdleFloorAge, no backlog/credit/pending/
// hole) decays back to 32; backlog restores 96 at once.
func TestPriorityWantFloor(t *testing.T) {
	cfg := streamConfig{StreamWindow: 1 << 20, SendBuffer: 512 << 10, MaxStreams: 8}
	s := newSession(true, cfg, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	cs := &clientSession{session: s}
	s.mu.Lock()
	a, _ := s.openStream()
	if got := cs.wantQueries(); got != 32 {
		s.mu.Unlock()
		t.Fatalf("plain want=%d, want 32 floor", got)
	}
	s.mu.Unlock()
	(&Conn{st: a}).SetUplinkPriority()
	s.mu.Lock()
	defer s.mu.Unlock()
	if got := cs.wantQueries(); got != 96 {
		t.Fatalf("priority want=%d, want 96 floor", got)
	}
	// Credit/backlog terms still win above the floor.
	cs.pollCredit = 128
	if got := cs.wantQueries(); got != 160 {
		t.Fatalf("priority+credit want=%d, want 160", got)
	}
	// Idle carrier: floor decays to 32.
	cs.pollCredit = 0
	a.upLastDown = time.Now().Add(-carrierIdleFloorAge - time.Second)
	if got := cs.wantQueries(); got != 32 {
		t.Fatalf("idle priority want=%d, want decayed 32 floor", got)
	}
	// Backlog restores the 96 floor at once.
	cs.backlog = 1
	if got := cs.wantQueries(); got != 96 {
		t.Fatalf("idle priority+backlog want=%d, want 96 floor", got)
	}
}

// (1.1.0 beta20) prioGateLocked: carrier pending of any size is
// gated (beta20: ACKs past 16 KiB flooded liveQ to 285); a light
// stream, queued control/loss or a non-carrier bulk stream does
// not exempt it, control/loss only mark the one urgent query.
func TestPrioGate(t *testing.T) {
	cfg := streamConfig{StreamWindow: 1 << 20, SendBuffer: 512 << 10, MaxStreams: 8}
	s := newSession(true, cfg, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	s.mu.Lock()
	a, _ := s.openStream()
	b, _ := s.openStream()
	s.mu.Unlock()
	ca, cb := &Conn{st: a}, &Conn{st: b}
	ca.SetUplinkPriority()
	s.mu.Lock()
	s.ctrlQ = nil // window grant from SetUplinkPriority
	s.mu.Unlock()
	a.wdl.set(time.Now().Add(50 * time.Millisecond))
	if _, err := ca.Write(make([]byte, 64<<10)); err != nil {
		t.Fatal(err)
	}
	s.mu.Lock()
	gate, urgent := s.prioGateLocked(time.Now())
	s.mu.Unlock()
	if !gate || urgent {
		t.Fatalf("bulk carrier pending gate=%v urgent=%v, want true/false", gate, urgent)
	}
	// A light stream wanting to send does not exempt the gate.
	b.wdl.set(time.Now().Add(50 * time.Millisecond))
	if _, err := cb.Write(make([]byte, 1024)); err != nil {
		t.Fatal(err)
	}
	s.mu.Lock()
	gate, _ = s.prioGateLocked(time.Now())
	// Queued control/loss mark urgent, still gated.
	s.lostQ = append(s.lostQ, 7)
	_, urgent = s.prioGateLocked(time.Now())
	s.mu.Unlock()
	if !gate {
		t.Fatal("light stream must not exempt the gate")
	}
	if !urgent {
		t.Fatal("queued loss report must mark urgent")
	}
	// A non-carrier bulk stream does not ungate the carrier
	// while carrier bytes wait (it ungated the ACK aggregate).
	b.wdl.set(time.Now().Add(50 * time.Millisecond))
	if n, _ := cb.Write(make([]byte, bulkStreamBytes)); n == 0 {
		t.Fatal("bulk write made no progress")
	}
	s.mu.Lock()
	gate, _ = s.prioGateLocked(time.Now())
	s.mu.Unlock()
	if !gate {
		t.Fatal("non-carrier bulk must not exempt the carrier gate")
	}
}

// (1.1.0 beta20) Direction sample: carrier writes dwarfing download
// progress are genuine upload and exempt the gate; writes that are
// a small fraction of download progress (ACKs) stay gated.
func TestPrioGateDirection(t *testing.T) {
	cfg := streamConfig{StreamWindow: 1 << 20, SendBuffer: 512 << 10, MaxStreams: 8}
	s := newSession(true, cfg, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	s.mu.Lock()
	a, _ := s.openStream()
	s.mu.Unlock()
	ca := &Conn{st: a}
	ca.SetUplinkPriority()
	s.mu.Lock()
	s.ctrlQ = nil
	a.smax = 1 << 20      // peer window wide open: pending is real
	a.openedClosed = true // carrier dial already reported open
	s.mu.Unlock()
	a.wdl.set(time.Now().Add(50 * time.Millisecond))
	if _, err := ca.Write(make([]byte, 64<<10)); err != nil {
		t.Fatal(err)
	}
	now := time.Now()
	s.mu.Lock()
	gate, _ := s.prioGateLocked(now) // first sample: gated
	s.mu.Unlock()
	if !gate {
		t.Fatal("first sample must gate")
	}
	// Stall: 64 KiB more written (ACK aggregate), ~no download
	// progress — not genuine upload, stays gated.
	if _, err := ca.Write(make([]byte, 64<<10)); err != nil {
		t.Fatal(err)
	}
	s.mu.Lock()
	gate, _ = s.prioGateLocked(now.Add(gateSample))
	s.mu.Unlock()
	if !gate {
		t.Fatal("stall ACK aggregate (down~0) must stay gated")
	}
	// Upload: 64 KiB more written with real download progress
	// (SSH responses) that the writes dwarf — genuine upload.
	s.mu.Lock()
	if err := a.onData(0, make([]byte, 16<<10), false); err != nil {
		s.mu.Unlock()
		t.Fatal(err)
	}
	s.mu.Unlock()
	if _, err := ca.Write(make([]byte, 64<<10)); err != nil {
		t.Fatal(err)
	}
	s.mu.Lock()
	gate, _ = s.prioGateLocked(now.Add(2 * gateSample))
	s.mu.Unlock()
	if gate {
		t.Fatal("genuine upload must exempt the gate")
	}
	// Draining below bulk invalidates the verdict at once: a
	// later burst must earn a fresh sample.
	s.mu.Lock()
	a.spending = nil
	gate, _ = s.prioGateLocked(now.Add(2 * gateSample))
	stale := a.gateUpload || !a.gateAt.IsZero()
	s.mu.Unlock()
	if gate || stale {
		t.Fatalf("drained carrier gate=%v staleVerdict=%v, want false/false", gate, stale)
	}
	// Download: 512 KiB arrives, only ACK-sized writes follow.
	// (Re-arm pending first: the drain check cleared it.)
	a.wdl.set(time.Now().Add(50 * time.Millisecond))
	if _, err := ca.Write(make([]byte, 64<<10)); err != nil {
		t.Fatal(err)
	}
	s.mu.Lock()
	s.prioGateLocked(now.Add(2 * gateSample)) // fresh baseline sample
	if err := a.onData(16<<10, make([]byte, 512<<10), false); err != nil {
		s.mu.Unlock()
		t.Fatal(err)
	}
	s.mu.Unlock()
	if _, err := ca.Write(make([]byte, 16<<10)); err != nil {
		t.Fatal(err)
	}
	s.mu.Lock()
	gate, _ = s.prioGateLocked(now.Add(3 * gateSample))
	s.mu.Unlock()
	if !gate {
		t.Fatal("download ACK pending must stay gated")
	}
}

// (1.1.0 beta20) carrierHoleLocked: out-of-order bytes buffered on
// the priority stream mean the ordered carrier is stalled at zero.
func TestCarrierHole(t *testing.T) {
	cfg := streamConfig{StreamWindow: 1 << 20, SendBuffer: 512 << 10, MaxStreams: 8}
	s := newSession(true, cfg, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	s.mu.Lock()
	a, _ := s.openStream()
	s.mu.Unlock()
	(&Conn{st: a}).SetUplinkPriority()
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.carrierHoleLocked() {
		t.Fatal("no hole before out-of-order data")
	}
	if err := a.onData(4096, make([]byte, 1024), false); err != nil {
		t.Fatal(err)
	}
	if !s.carrierHoleLocked() {
		t.Fatal("out-of-order carrier data must read as a hole")
	}
}
