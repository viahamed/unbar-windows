package soar

import (
	"testing"
	"time"
)

// (1.0.5-beta26) stage 2: the adaptive per-path window cap (winCap).
// setWinCapState sets p up as a verified path carrying traffic: cwnd and
// winCap at w, inflight in, srtt and baseEffRTT at srtt/base, and lost of
// total recent outcomes (all recorded now). The raise cadence starts open
// (lastWinRaise zero). Caller must hold c.mu.
func setWinCapState(t *testing.T, p *path, w float64, in int, srtt, base time.Duration, lost, total int) {
	t.Helper()
	p.verified = true
	p.successes = carrierMinSuccesses
	p.cwnd = w
	p.winCap = w
	p.capWin = w
	p.ssthresh = w
	p.inflight = in
	p.srtt, p.rttvar, p.hasRTT = srtt, srtt/2, true
	p.baseEffRTT, p.baseEffRTTAt = base, time.Now()
	p.lastWinRaise = time.Time{}
	setLossRate(t, p, lost, total)
}

// winCapSubject builds a client with one carrier (paths[0]) and five pool
// losers, and sets the subject path up clean and full at window 32.
// Caller holds c.mu.
func winCapSubject(t *testing.T) *Client {
	t.Helper()
	c, _ := beta13Client(t)
	for _, p := range c.paths[1:] {
		markPoolLoser(t, p, 2, 2)
	}
	p := c.paths[0]
	setWinCapState(t, p, 32, 32, 500*time.Millisecond, 500*time.Millisecond, 0, 100)
	if _, n := c.medianCarrierLossRateLocked(); n != 1 {
		t.Fatalf("carrier count = %d, want 1 (adaptive regime)", n)
	}
	return c
}

// The raise: on a clean, full path winCap climbs 32 -> 48 -> 64 -> 80 ->
// 96 -> 112 -> 128 -> 144 -> 160 -> 176 -> 192 -> 208 -> 224 -> 240 ->
// 256, one step per winCapRaiseEvery, and stops at pathWindowHigh —
// above MaxPathWindow (32 in the test client), so the cap really does
// rise past the stage-1 window. The cadence is enforced: a second pass
// at the same time, and one 1 s later, raise nothing.
func TestWinCapRisesOnCleanFullPath(t *testing.T) {
	c := winCapSubject(t)
	defer c.mu.Unlock()
	now := time.Now()
	p := c.paths[0]
	c.updateWinCapLocked(now)
	if p.winCap != 48 || p.capWin != 48 || p.ssthresh != 48 {
		t.Fatalf("after 1st raise: winCap/capWin/ssthresh = %v/%v/%v, want 48/48/48", p.winCap, p.capWin, p.ssthresh)
	}
	if !c.winCapActive {
		t.Fatal("winCapActive = false with 1 carrier, want true")
	}
	c.updateWinCapLocked(now)
	c.updateWinCapLocked(now.Add(time.Second))
	if p.winCap != 48 {
		t.Fatalf("cadence: winCap = %v after 0s/1s passes, want 48", p.winCap)
	}
	for _, want := range []float64{64, 80, 96, 112, 128, 144, 160, 176, 192, 208, 224, 240, 256, 256} {
		now = now.Add(winCapRaiseEvery)
		c.updateWinCapLocked(now)
		if p.winCap != want || p.capWin != want {
			t.Fatalf("winCap/capWin = %v/%v, want %v/%v", p.winCap, p.capWin, want, want)
		}
	}
}

// The raise needs a really full path: inflight below cwnd-1 raises
// nothing, inflight at cwnd-1 raises.
func TestWinCapNoRaiseWhenNotFull(t *testing.T) {
	c := winCapSubject(t)
	defer c.mu.Unlock()
	now := time.Now()
	p := c.paths[0]
	p.inflight = 10
	c.updateWinCapLocked(now)
	if p.winCap != 32 {
		t.Fatalf("inflight 10 of cwnd 32: winCap = %v, want 32 (no raise)", p.winCap)
	}
	p.inflight = 31 // cwnd-1: really full
	c.updateWinCapLocked(now.Add(winCapRaiseEvery))
	if p.winCap != 48 {
		t.Fatalf("inflight 31 of cwnd 32: winCap = %v, want 48 (raise)", p.winCap)
	}
}

// The raise needs at least winCapMinOutcomes in the last 10 s: 99 clean
// outcomes raise nothing, 100 raise. (The 10 s window is lossWindow;
// recentOutcomes counts only outcomes recorded within it, over the
// timestamped outcome ring.)
func TestWinCapRaiseNeedsHundredOutcomes(t *testing.T) {
	c := winCapSubject(t)
	defer c.mu.Unlock()
	now := time.Now()
	p := c.paths[0]
	setLossRate(t, p, 0, 99)
	c.updateWinCapLocked(now)
	if p.winCap != 32 {
		t.Fatalf("99 outcomes: winCap = %v, want 32 (no raise)", p.winCap)
	}
	setLossRate(t, p, 0, 100)
	c.updateWinCapLocked(now.Add(winCapRaiseEvery))
	if p.winCap != 48 {
		t.Fatalf("100 outcomes: winCap = %v, want 48 (raise)", p.winCap)
	}
}

// The raise needs loss below 0.15 (1.0.5-beta27: retuned from 0.05 on the
// beta26 field test — the good path's loss ~0.10 sat above the old gate):
// exactly 0.15 raises nothing, 0.14 raises.
func TestWinCapNoRaiseOnLossyPath(t *testing.T) {
	c := winCapSubject(t)
	defer c.mu.Unlock()
	now := time.Now()
	p := c.paths[0]
	setLossRate(t, p, 15, 100)
	c.updateWinCapLocked(now)
	if p.winCap != 32 {
		t.Fatalf("loss 0.15: winCap = %v, want 32 (no raise)", p.winCap)
	}
	setLossRate(t, p, 14, 100)
	c.updateWinCapLocked(now.Add(winCapRaiseEvery))
	if p.winCap != 48 {
		t.Fatalf("loss 0.14: winCap = %v, want 48 (raise)", p.winCap)
	}
}

// (1.0.5-beta27) the beta26 field-test regression: the good path's loss
// (~0.10) sat above the old 0.05 raise gate, so the window never rose
// from 32 and the session ran at beta23 speed. With the gate at 0.15 a
// path at that loss ramps.
func TestWinCapRampsAtFieldLoss(t *testing.T) {
	c := winCapSubject(t)
	defer c.mu.Unlock()
	now := time.Now()
	p := c.paths[0]
	setLossRate(t, p, 10, 100) // loss 0.10: the beta26 field-test path
	c.updateWinCapLocked(now)
	if p.winCap != 48 {
		t.Fatalf("loss 0.10: winCap = %v, want 48 (raise: 0.10 < 0.15)", p.winCap)
	}
}

// (1.0.5-beta27) new paths start at pathWindowStart (64), the proven
// stage-1 value — so a session never performs below beta25 even if the
// raise gate stays closed.
func TestWinCapStartsAt64(t *testing.T) {
	c, _ := beta13Client(t)
	defer c.mu.Unlock()
	for i, p := range c.paths {
		if p.winCap != pathWindowStart {
			t.Fatalf("path %d: winCap = %v, want %v (pathWindowStart)", i, p.winCap, float64(pathWindowStart))
		}
	}
}

// (1.0.5-beta27) a path at 64 with loss in the new gap — above the 0.15
// raise gate, below the 0.25 drop gate — holds 64: neither raises nor
// drops, so the session keeps beta25 speed while the gate is closed.
func TestWinCapHolds64InGap(t *testing.T) {
	c := winCapSubject(t)
	defer c.mu.Unlock()
	now := time.Now()
	p := c.paths[0]
	setWinCapState(t, p, 64, 64, 500*time.Millisecond, 500*time.Millisecond, 0, 100)
	setLossRate(t, p, 20, 100) // loss 0.20: in the gap
	c.updateWinCapLocked(now)
	if p.winCap != 64 || p.capWin != 64 || p.ssthresh != 64 {
		t.Fatalf("loss 0.20: winCap/capWin/ssthresh = %v/%v/%v, want 64/64/64 (gap: no raise, no drop)", p.winCap, p.capWin, p.ssthresh)
	}
}

// The drop on loss: a path at 96 with loss 0.25 stays (needs above 0.25),
// with loss 0.26 drops to the 32 floor at once, cwnd clamped with it —
// and re-ramps once clean again (2 s later, cadence armed by the drop).
// (1.0.5-beta27: drop gate retuned from 0.15 to 0.25, keeping the gap
// above the 0.15 raise gate.)
func TestWinCapDropsOnLoss(t *testing.T) {
	c := winCapSubject(t)
	defer c.mu.Unlock()
	now := time.Now()
	p := c.paths[0]
	setWinCapState(t, p, 96, 96, 500*time.Millisecond, 500*time.Millisecond, 0, 100)
	setLossRate(t, p, 25, 100)
	c.updateWinCapLocked(now)
	if p.winCap != 96 || p.cwnd != 96 {
		t.Fatalf("loss 0.25: winCap/cwnd = %v/%v, want 96/96 (no drop)", p.winCap, p.cwnd)
	}
	setLossRate(t, p, 26, 100)
	c.updateWinCapLocked(now)
	if p.winCap != 32 || p.cwnd != 32 || p.capWin != 32 || p.ssthresh != 32 {
		t.Fatalf("loss 0.26: winCap/cwnd/capWin/ssthresh = %v/%v/%v/%v, want 32/32/32/32", p.winCap, p.cwnd, p.capWin, p.ssthresh)
	}
	setLossRate(t, p, 0, 100)
	c.updateWinCapLocked(now.Add(winCapRaiseEvery))
	if p.winCap != 48 {
		t.Fatalf("clean again: winCap = %v, want 48 (re-ramp allowed)", p.winCap)
	}
}

// The drop on RTT inflation, and the hysteresis gap: effRTT 800 ms
// against a 500 ms base is neither below the 1.5x raise gate (750 ms)
// nor above the 2x drop gate (1000 ms), so the cap stays; effRTT
// 1200 ms drops it to the floor at once.
func TestWinCapDropsOnRTTInflation(t *testing.T) {
	c := winCapSubject(t)
	defer c.mu.Unlock()
	now := time.Now()
	p := c.paths[0]
	setWinCapState(t, p, 96, 96, 500*time.Millisecond, 500*time.Millisecond, 0, 100)
	p.srtt = 800 * time.Millisecond // effRTT 800, baseEffRTT 500: in the gap
	c.updateWinCapLocked(now)
	if p.winCap != 96 {
		t.Fatalf("effRTT 800 vs base 500: winCap = %v, want 96 (gap: no raise, no drop)", p.winCap)
	}
	p.srtt = 1200 * time.Millisecond // effRTT 1200 > 2x base: drop
	c.updateWinCapLocked(now)
	if p.winCap != 32 || p.cwnd != 32 {
		t.Fatalf("effRTT 1200 vs base 500: winCap/cwnd = %v/%v, want 32/32 (drop)", p.winCap, p.cwnd)
	}
}

// The drop on suspension: a suspended path drops to the floor at once,
// even with clean loss and RTT — so it restarts at 32 when it recovers,
// not at a stale raised window.
func TestWinCapDropsOnSuspension(t *testing.T) {
	c := winCapSubject(t)
	defer c.mu.Unlock()
	now := time.Now()
	p := c.paths[0]
	setWinCapState(t, p, 96, 96, 500*time.Millisecond, 500*time.Millisecond, 0, 100)
	p.suspended = now.Add(time.Minute)
	c.updateWinCapLocked(now)
	if p.winCap != 32 || p.cwnd != 32 {
		t.Fatalf("suspended: winCap/cwnd = %v/%v, want 32/32 (drop)", p.winCap, p.cwnd)
	}
}

// The adaptation governs in every regime (1.0.5-beta30): with 3 carriers
// the clean path still raises toward the 256 ceiling and the lossy path
// still drops to the floor at once — the ≥3-carrier freeze is removed.
// The beta28 field test on the full resolver pool showed the clean paths
// saturated at MaxPathWindow 64 while the backlog was full, so the frozen
// ceiling was the binding constraint on liveQ in multi-path mode. A
// suspended carrier drops too, and the adaptation stays active when the
// carrier count falls.
func TestWinCapActiveWithThreeCarriers(t *testing.T) {
	c, _ := beta13Client(t)
	defer c.mu.Unlock()
	now := time.Now()
	for _, p := range c.paths[3:] {
		markPoolLoser(t, p, 2, 2)
	}
	a := c.paths[0]
	setWinCapState(t, a, 96, 96, 500*time.Millisecond, 500*time.Millisecond, 0, 100)
	b := c.paths[1]
	markCarrier(t, b, 5, 10) // loss 0.50, a carrier
	b.winCap, b.cwnd, b.capWin, b.ssthresh = 48, 48, 48, 48
	markCarrier(t, c.paths[2], 0, 10)
	if _, n := c.medianCarrierLossRateLocked(); n != 3 {
		t.Fatalf("carrier count = %d, want 3 (multi-path regime)", n)
	}
	c.updateWinCapLocked(now)
	if !c.winCapActive {
		t.Fatal("winCapActive = false with 3 carriers, want true (no freeze)")
	}
	if a.winCap != 112 || a.capWin != 112 || a.ssthresh != 112 {
		t.Fatalf("clean: winCap/capWin/ssthresh = %v/%v/%v, want 112/112/112 (one raise step)", a.winCap, a.capWin, a.ssthresh)
	}
	if a.cwnd != 96 {
		t.Fatalf("clean: cwnd = %v, want 96 (the hook never raises cwnd)", a.cwnd)
	}
	if b.winCap != 32 || b.cwnd != 32 || b.capWin != 32 || b.ssthresh != 32 {
		t.Fatalf("lossy: winCap/cwnd/capWin/ssthresh = %v/%v/%v/%v, want 32/32/32/32 (drop fires)", b.winCap, b.cwnd, b.capWin, b.ssthresh)
	}
	// cwnd regrows toward the raised cap on success.
	a.onSuccess(now, 100*time.Millisecond)
	if a.cwnd != 97 {
		t.Fatalf("after success: cwnd = %v, want 97 (regrowing toward 112)", a.cwnd)
	}
	// One carrier suspends: the count falls to 2 and the adaptation stays
	// active; the clean path raises again, to 128 (one more step), and
	// the suspended carrier drops to the floor.
	c.paths[2].suspended = now.Add(time.Minute)
	if _, n := c.medianCarrierLossRateLocked(); n != 2 {
		t.Fatalf("carrier count after suspension = %d, want 2", n)
	}
	c.updateWinCapLocked(now.Add(winCapRaiseEvery))
	if !c.winCapActive {
		t.Fatal("winCapActive = false with 2 carriers, want true")
	}
	if a.winCap != 128 || a.capWin != 128 {
		t.Fatalf("after suspension: clean winCap/capWin = %v/%v, want 128/128 (next step)", a.winCap, a.capWin)
	}
	if b.winCap != 32 || b.cwnd != 32 {
		t.Fatalf("after suspension: lossy winCap/cwnd = %v/%v, want 32/32 (stays floored)", b.winCap, b.cwnd)
	}
	if c.paths[2].winCap != 32 {
		t.Fatalf("suspended carrier winCap = %v, want 32 (drop on suspension)", c.paths[2].winCap)
	}
	// ... and keeps raising to the 256 ceiling in the multi-carrier
	// regime (1.0.5-beta32): the ceiling applies in every regime, not
	// just the single-carrier one.
	now = now.Add(2 * winCapRaiseEvery)
	for _, want := range []float64{144, 160, 176, 192, 208, 224, 240, 256, 256} {
		c.updateWinCapLocked(now)
		if a.winCap != want || a.capWin != want {
			t.Fatalf("multi-carrier ramp: winCap/capWin = %v/%v, want %v/%v", a.winCap, a.capWin, want, want)
		}
		now = now.Add(winCapRaiseEvery)
	}
}

// baseEffRTT is the minimum effRTT observed in the last 60 s: it follows
// the EWMA down, never up, and a baseline older than the window is
// re-seeded from the current effRTT. With no late answers effRTT is srtt,
// so it tracks the minimum srtt; with late answers it tracks the minimum
// of the slow tail instead, so the gates judge a path against its own
// effRTT (1.0.5-beta28).
func TestBaseEffRTTTracksMinEffRTT(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock()
	defer c.mu.Unlock()
	p := c.paths[0]
	p.sampleRTT(800 * time.Millisecond)
	if p.baseEffRTT != 800*time.Millisecond {
		t.Fatalf("baseEffRTT after 800ms sample = %v, want 800ms", p.baseEffRTT)
	}
	p.sampleRTT(500 * time.Millisecond) // srtt (7*800+500)/8 = 762.5ms
	if p.baseEffRTT != 762500*time.Microsecond {
		t.Fatalf("baseEffRTT after 500ms sample = %v, want 762.5ms", p.baseEffRTT)
	}
	p.sampleRTT(900 * time.Millisecond) // srtt rises to ~779.7ms
	if p.baseEffRTT != 762500*time.Microsecond {
		t.Fatalf("baseEffRTT after 900ms sample = %v, want 762.5ms (min, never up)", p.baseEffRTT)
	}
	p.baseEffRTT, p.baseEffRTTAt = 100*time.Millisecond, time.Now().Add(-61*time.Second)
	p.srtt = 900 * time.Millisecond
	p.sampleRTT(900 * time.Millisecond)
	if p.baseEffRTT != 900*time.Millisecond {
		t.Fatalf("stale baseEffRTT after sample = %v, want 900ms (re-seeded)", p.baseEffRTT)
	}
	// The late leg: with late answers effRTT is lateSrtt, and the
	// baseline follows that quantity, not srtt.
	p.baseEffRTT, p.baseEffRTTAt = 0, time.Time{}
	p.srtt = 300 * time.Millisecond
	p.lateSrtt, p.lateRttvar, p.hasLateRTT = 1500*time.Millisecond, 750*time.Millisecond, true
	p.noteEffRTT()
	if p.baseEffRTT != 1500*time.Millisecond {
		t.Fatalf("baseEffRTT with lateSrtt 1500 = %v, want 1500ms (effRTT, not srtt)", p.baseEffRTT)
	}
	p.lateSrtt = 400 * time.Millisecond
	p.noteEffRTT()
	if p.baseEffRTT != 400*time.Millisecond {
		t.Fatalf("baseEffRTT after lateSrtt fell to 400 = %v, want 400ms (min effRTT)", p.baseEffRTT)
	}
}

// onSuccess caps cwnd at capWin — including above MaxPathWindow (32 in
// the test client) — and clamps a window left above a dropped cap back
// down to it.
func TestOnSuccessCapsAtWinCap(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock()
	defer c.mu.Unlock()
	now := time.Now()
	p := c.paths[0]
	p.capWin, p.ssthresh, p.cwnd = 48, 48, 47
	p.onSuccess(now, 100*time.Millisecond)
	if p.cwnd != 48 {
		t.Fatalf("cwnd after success = %v, want 48 (capWin, above MaxPathWindow 32)", p.cwnd)
	}
	p.capWin, p.ssthresh, p.cwnd = 32, 32, 96
	p.onSuccess(now, 100*time.Millisecond)
	if p.cwnd != 32 {
		t.Fatalf("cwnd after success above a dropped cap = %v, want 32", p.cwnd)
	}
}

// A late answer lifting a suspension restores the window only up to the
// adaptive ceiling: a path whose raised headroom was dropped restarts at
// the 32 floor, not at the raised window the suspension cut it from
// (1.0.44: the floor is the proven default, never 2.0).
func TestLateSuccessRestoreCappedAtWinCap(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock()
	defer c.mu.Unlock()
	now := time.Now()
	p := c.paths[0]
	p.verified = true
	p.cwnd, p.cwndAtSuspend, p.capWin = 96, 96, 32
	p.suspended = now.Add(time.Minute)
	p.onLateSuccess(now, nil, 0)
	if !p.suspended.IsZero() {
		t.Fatal("late answer did not lift the suspension")
	}
	if p.cwnd != 32 {
		t.Fatalf("cwnd after late answer = %v, want 32 (capped at winCap)", p.cwnd)
	}
	p.cwnd, p.cwndAtSuspend, p.capWin = 96, 96, 64
	p.suspended = now.Add(time.Minute)
	p.onLateSuccess(now, nil, 0)
	if p.cwnd != 64 {
		t.Fatalf("cwnd after late answer with cap 64 = %v, want 64", p.cwnd)
	}
}
