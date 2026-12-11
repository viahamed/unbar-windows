package soar

import (
	"testing"
	"time"
)

// (1.0.5-beta10) liveQuery fabricates one outstanding query: it carries a
// real path and a deadline in the future, so the client's run loop leaves
// it live (non-expired) if it ticks while a test holds no lock.
func liveQuery(p *path) *pendingQuery {
	now := time.Now()
	return &pendingQuery{p: p, sent: now, deadline: now.Add(time.Minute)}
}

// The adaptive MaxInflight cap (1.0.5-beta10) starts at cfg.MaxInflight (256)
// and rises to 512 only when the download is actually pinned at the cap
// (live >= 90% of it) on a clean network (median loss over >= 3 verified
// paths below 0.15); it falls back to the base cap at once when the median
// loss exceeds 0.30, and stays in the hysteresis gap (0.15-0.30) where it
// is. The effective cap is never below the base and never above 512, and
// when cfg.MaxInflight is already >= 512 the effective cap is cfg itself.
func TestAdaptiveMaxInflight(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53", "192.0.2.2:53", "192.0.2.3:53"}, TCP: "off", MaxInflight: 256})
	// setLive fabricates n outstanding (non-expired) queries, so
	// liveQueriesLocked reads n. Caller must hold c.mu.
	setLive := func(n int) {
		c.pending = make(map[uint16]*pendingQuery)
		for i := 0; i < n; i++ {
			c.pending[uint16(i)] = liveQuery(c.paths[0])
		}
	}
	// setMedianLoss sets the same loss rate on all three paths, so the
	// median over verified paths is exactly lost/total. Caller must hold
	// c.mu, and must have marked the paths verified first.
	setMedianLoss := func(lost, total int) {
		for _, p := range c.paths {
			setLossRate(t, p, lost, total)
		}
	}

	c.mu.Lock()
	for _, p := range c.paths {
		p.verified = true
		// (1.0.5-beta13) The adaptive gate reads the carrier median, so
		// a fabricated verified path must also be a carrier: enough
		// on-time successes plus the fresh outcomes setLossRate writes.
		p.successes = carrierMinSuccesses
	}
	if got := c.effectiveMaxInflightLocked(); got != 256 {
		c.mu.Unlock()
		t.Fatalf("fresh effective cap = %d, want 256", got)
	}
	// Rise: pinned (240 live >= 90% of 256) on a clean network.
	setMedianLoss(0, 10)
	setLive(240)
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 512 {
		c.mu.Unlock()
		t.Fatalf("pinned + clean: effective cap = %d, want 512", got)
	}
	c.mu.Unlock()
	// The summary line must report the effective cap, so a field test can
	// see 512 when it has engaged (PathStats takes c.mu itself).
	if st := c.PathStats(); len(st) != 3 || st[0].MaxInflight != 512 {
		t.Fatalf("PathStats after rise: %+v, want maxInflight 512", st)
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	// Hysteresis: median loss 0.20 is neither clean enough to rise nor
	// lossy enough to fall — the cap stays where it is.
	setMedianLoss(2, 10)
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 512 {
		t.Fatalf("median loss 0.20: effective cap = %d, want 512 (hysteresis)", got)
	}
	// Fast fall: a loss spike drops the cap back to the base at once.
	setMedianLoss(5, 10)
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 256 {
		t.Fatalf("median loss 0.50: effective cap = %d, want 256 (fast fall)", got)
	}
	// No rise when not pinned, even on a clean network (the beta9 field
	// case: liveQ 5-8 against maxQ 256 must never raise the cap).
	setMedianLoss(0, 10)
	setLive(10)
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 256 {
		t.Fatalf("unpinned + clean: effective cap = %d, want 256", got)
	}
	// No rise when pinned but lossy.
	setLive(240)
	setMedianLoss(5, 10)
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 256 {
		t.Fatalf("pinned + lossy: effective cap = %d, want 256", got)
	}
	// No rise with too few verified paths to trust the median.
	c.paths[2].verified = false
	setMedianLoss(0, 10)
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 256 {
		t.Fatalf("2 verified paths: effective cap = %d, want 256", got)
	}
	// The clamp holds whatever the adapted value is forced to: never
	// below the base, never above 512.
	c.adaptedMaxInflight = 100
	if got := c.effectiveMaxInflightLocked(); got != 256 {
		t.Fatalf("adapted forced to 100: effective cap = %d, want 256", got)
	}
	c.adaptedMaxInflight = 999
	if got := c.effectiveMaxInflightLocked(); got != 512 {
		t.Fatalf("adapted forced to 999: effective cap = %d, want 512", got)
	}
}

// When cfg.MaxInflight is already >= 512 the effective cap is cfg itself,
// and the adaptation never lowers it.
func TestAdaptiveMaxInflightHighBase(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53", "192.0.2.2:53", "192.0.2.3:53"}, TCP: "off", MaxInflight: 1024})
	c.mu.Lock()
	defer c.mu.Unlock()
	for _, p := range c.paths {
		p.verified = true
		setLossRate(t, p, 0, 10)
	}
	c.pending = make(map[uint16]*pendingQuery)
	for i := 0; i < 240; i++ {
		c.pending[uint16(i)] = liveQuery(c.paths[0])
	}
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 1024 {
		t.Fatalf("cfg 1024: effective cap = %d, want 1024", got)
	}
	// Even a loss spike must not lower a high configured cap.
	for _, p := range c.paths {
		setLossRate(t, p, 9, 10)
	}
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 1024 {
		t.Fatalf("cfg 1024 + loss spike: effective cap = %d, want 1024", got)
	}
}
