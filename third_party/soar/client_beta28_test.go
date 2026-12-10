package soar

import (
	"testing"
	"time"
)

// (1.0.5-beta28) the beta27 field-test regression: the window stayed at 32
// in all three field runs even though the loss gate was satisfied — the
// gates compared effRTT (lateSrtt, once late answers exist) against the
// old min-srtt baseline, so the raise gate (effRTT < 1.5x min-srtt) could
// almost never open while the drop gate fired easily. With the matched
// baseline (minimum effRTT) a path whose effRTT is stable near its own
// minimum ramps, even when its late tail sits far above its srtt.
func TestWinCapRampsWithLateAnswers(t *testing.T) {
	c := winCapSubject(t)
	defer c.mu.Unlock()
	now := time.Now()
	p := c.paths[0]
	// srtt 500ms, late tail 1200ms: effRTT 1200, judged against its own
	// 1200ms minimum — 1200 < 1.5x1200, so the raise opens. Against the
	// old 500ms min-srtt baseline 1200 >= 750 and the raise stayed shut.
	setWinCapState(t, p, 32, 32, 500*time.Millisecond, 1200*time.Millisecond, 0, 100)
	p.lateSrtt, p.lateRttvar, p.hasLateRTT = 1200*time.Millisecond, 600*time.Millisecond, true
	c.updateWinCapLocked(now)
	if p.winCap != 48 {
		t.Fatalf("lateSrtt 1200 vs baseEffRTT 1200: winCap = %v, want 48 (raise: effRTT < 1.5x its own minimum)", p.winCap)
	}
}

// (1.0.5-beta28) the drop on RTT inflation uses the matched baseline
// too: effRTT 1800 against a 1000ms baseEffRTT is in the gap (neither
// below the 1.5x raise gate nor above the 2x drop gate), so the cap
// holds; effRTT 2500 drops it to the floor at once.
func TestWinCapDropsOnEffRTTInflation(t *testing.T) {
	c := winCapSubject(t)
	defer c.mu.Unlock()
	now := time.Now()
	p := c.paths[0]
	setWinCapState(t, p, 96, 96, 500*time.Millisecond, 1000*time.Millisecond, 0, 100)
	p.lateSrtt, p.lateRttvar, p.hasLateRTT = 1800*time.Millisecond, 900*time.Millisecond, true
	c.updateWinCapLocked(now)
	if p.winCap != 96 {
		t.Fatalf("effRTT 1800 vs baseEffRTT 1000: winCap = %v, want 96 (gap: no raise, no drop)", p.winCap)
	}
	p.lateSrtt = 2500 * time.Millisecond // effRTT 2500 > 2x base: drop
	c.updateWinCapLocked(now)
	if p.winCap != 32 || p.cwnd != 32 {
		t.Fatalf("effRTT 2500 vs baseEffRTT 1000: winCap/cwnd = %v/%v, want 32/32 (drop)", p.winCap, p.cwnd)
	}
}

// (1.0.5-beta28) the late-answer path feeds the matched baseline: a late
// answer that moves lateSrtt moves baseEffRTT with it, so the baseline
// tracks the slow tail as it changes.
func TestLateSuccessUpdatesBaseEffRTT(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock()
	defer c.mu.Unlock()
	now := time.Now()
	p := c.paths[0]
	p.verified = true
	p.srtt, p.rttvar, p.hasRTT = 300*time.Millisecond, 150*time.Millisecond, true
	p.lateSrtt, p.lateRttvar, p.hasLateRTT = 1500*time.Millisecond, 750*time.Millisecond, true
	p.noteEffRTT()
	if p.baseEffRTT != 1500*time.Millisecond {
		t.Fatalf("baseEffRTT with lateSrtt 1500 = %v, want 1500ms", p.baseEffRTT)
	}
	// A late answer aged 400ms pulls the late EWMA down toward it.
	q := &pendingQuery{sent: now.Add(-400 * time.Millisecond)}
	p.onLateSuccess(now, q, 0)
	// lateSrtt (7*1500+400)/8 = 1362.5ms; effRTT 1362.5 < base 1500.
	if p.lateSrtt != 1362500*time.Microsecond {
		t.Fatalf("lateSrtt after 400ms late answer = %v, want 1362.5ms", p.lateSrtt)
	}
	if p.baseEffRTT != 1362500*time.Microsecond {
		t.Fatalf("baseEffRTT after late answer = %v, want 1362.5ms (baseline follows the late tail)", p.baseEffRTT)
	}
}
