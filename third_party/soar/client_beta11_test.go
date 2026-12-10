package soar

import (
	"testing"
)

// (1.0.5-beta11) beta11Session builds a client with three verified
// resolvers and an established session carrying one stream. Caller holds
// c.mu for the rest of the test.
func beta11Session(t *testing.T) (*Client, *clientSession) {
	t.Helper()
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53", "192.0.2.2:53", "192.0.2.3:53"}, TCP: "off", MaxInflight: 256})
	c.mu.Lock()
	for _, p := range c.paths {
		p.verified = true
		// (1.0.5-beta13) The bonus gate reads the carrier median, so a
		// fabricated verified path must also be a carrier: enough on-time
		// successes plus the fresh outcomes setBeta11Loss writes.
		p.successes = carrierMinSuccesses
	}
	cs := establish(c)
	cs.mu.Lock()
	if _, err := cs.openStream(); err != nil {
		t.Fatal(err)
	}
	cs.mu.Unlock()
	return c, cs
}

// setBeta11Loss sets the same loss rate on all paths, so the median over
// verified paths is exactly lost/total. Caller must hold c.mu.
func setBeta11Loss(t *testing.T, c *Client, lost, total int) {
	t.Helper()
	for _, p := range c.paths {
		setLossRate(t, p, lost, total)
	}
}

// The saturated-backlog want boost (1.0.5-beta11): with the server queue
// saturated (backlog == 255, the one-byte cap) and a clean network (median
// loss over >= 3 verified paths below 0.15), the backlog term gains the
// loss-gated bonus of 128, so want reaches 2+255+128 = 385. The bonus is
// armed by updateWantBonusLocked, and it only takes effect while the queue
// is saturated — with backlog 254 the want is the plain 2+254 = 256.
func TestSaturatedBacklogWantBoost(t *testing.T) {
	c, cs := beta11Session(t)
	defer c.mu.Unlock()
	setBeta11Loss(t, c, 0, 10)
	cs.backlog = 255
	if got := cs.wantQueries(); got != 257 {
		t.Fatalf("saturated want before arming = %d, want 257", got)
	}
	c.updateWantBonusLocked()
	if got := cs.wantQueries(); got != 385 {
		t.Fatalf("saturated want after arming = %d, want 385", got)
	}
	// Armed but not saturated: the bonus does not apply.
	cs.backlog = 254
	if got := cs.wantQueries(); got != 256 {
		t.Fatalf("unsaturated want with bonus armed = %d, want 256", got)
	}
	// Saturated again, with a full credit bucket: the boosted backlog term
	// (385) still beats the credit term (160).
	cs.backlog = 255
	cs.pollCredit = 128
	if got := cs.wantQueries(); got != 385 {
		t.Fatalf("saturated want with full bucket = %d, want 385", got)
	}
}

// The bonus falls to 0 at once when the median loss spikes above 0.30 —
// the fast fallback, same threshold as the adaptive MaxInflight cap.
func TestWantBonusFastFall(t *testing.T) {
	c, cs := beta11Session(t)
	defer c.mu.Unlock()
	setBeta11Loss(t, c, 0, 10)
	cs.backlog = 255
	c.updateWantBonusLocked()
	if got := cs.wantQueries(); got != 385 {
		t.Fatalf("saturated want after arming = %d, want 385", got)
	}
	setBeta11Loss(t, c, 5, 10)
	c.updateWantBonusLocked()
	if got := cs.wantQueries(); got != 257 {
		t.Fatalf("saturated want after loss spike = %d, want 257 (fast fall)", got)
	}
}

// Hysteresis: a median loss of 0.20 is neither clean enough to raise the
// bonus nor lossy enough to drop it — the bonus stays where it is, whether
// armed or not.
func TestWantBonusHysteresis(t *testing.T) {
	c, cs := beta11Session(t)
	defer c.mu.Unlock()
	cs.backlog = 255
	// Armed, then into the gap: stays armed.
	setBeta11Loss(t, c, 0, 10)
	c.updateWantBonusLocked()
	setBeta11Loss(t, c, 2, 10)
	c.updateWantBonusLocked()
	if got := cs.wantQueries(); got != 385 {
		t.Fatalf("saturated want at median loss 0.20 (armed) = %d, want 385 (hysteresis)", got)
	}
	// Unarmed, then into the gap: stays unarmed.
	cs.wantBonus = 0
	c.updateWantBonusLocked()
	if got := cs.wantQueries(); got != 257 {
		t.Fatalf("saturated want at median loss 0.20 (unarmed) = %d, want 257 (hysteresis)", got)
	}
}

// With fewer than 3 verified paths the median is untrustworthy, so the
// bonus never arms however clean the network looks.
func TestWantBonusFewPaths(t *testing.T) {
	c, cs := beta11Session(t)
	defer c.mu.Unlock()
	c.paths[2].verified = false
	setBeta11Loss(t, c, 0, 10)
	cs.backlog = 255
	c.updateWantBonusLocked()
	if got := cs.wantQueries(); got != 257 {
		t.Fatalf("saturated want with 2 verified paths = %d, want 257", got)
	}
}

// The credit term (1.0.5-beta11): an empty bucket wants 32, a half-full
// bucket 96, a full bucket 160 — and the term is clamped at 160, so an
// over-full bucket cannot push it higher.
func TestPollCreditTerm160(t *testing.T) {
	c, cs := beta11Session(t)
	defer c.mu.Unlock()
	cs.backlog = 0
	cs.pollCredit = 0
	if got := cs.wantQueries(); got != 32 {
		t.Fatalf("want with empty bucket = %d, want 32", got)
	}
	cs.pollCredit = 64
	if got := cs.wantQueries(); got != 96 {
		t.Fatalf("want with bucket 64 = %d, want 96", got)
	}
	cs.pollCredit = 128
	if got := cs.wantQueries(); got != 160 {
		t.Fatalf("want with full bucket = %d, want 160", got)
	}
	cs.pollCredit = 200
	if got := cs.wantQueries(); got != 160 {
		t.Fatalf("want with over-full bucket = %d, want 160 (clamped)", got)
	}
}

// Want never exceeds the effective MaxInflight ceiling: the largest
// possible want (saturated backlog + armed bonus + full bucket) is 385,
// and once the adaptive cap itself rises to 512 (pinned on a clean
// network) the effective cap covers it.
func TestWantNeverExceedsEffectiveCap(t *testing.T) {
	c, cs := beta11Session(t)
	defer c.mu.Unlock()
	setBeta11Loss(t, c, 0, 10)
	cs.backlog = 255
	cs.pollCredit = 128
	c.updateWantBonusLocked()
	if got := cs.wantQueries(); got != 385 {
		t.Fatalf("max want = %d, want 385", got)
	}
	if got := cs.wantQueries(); got > adaptedMaxInflightHigh {
		t.Fatalf("max want = %d, exceeds the 512 ceiling", got)
	}
	// Pin the client at the base cap on the clean network, so the adaptive
	// cap rises to 512 — the effective cap then covers the boosted want.
	c.pending = make(map[uint16]*pendingQuery)
	for i := 0; i < 240; i++ {
		c.pending[uint16(i)] = liveQuery(c.paths[0])
	}
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 512 {
		t.Fatalf("pinned + clean: effective cap = %d, want 512", got)
	}
	if got := cs.wantQueries(); got > c.effectiveMaxInflightLocked() {
		t.Fatalf("max want = %d, exceeds the effective cap 512", got)
	}
}

// The bonus never applies with no streams: a session with a saturated
// backlog, a full credit bucket and an armed bonus still wants 0, and
// exactly 1 while it has an unacked downstream pn.
func TestWantBonusNoStreams(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53", "192.0.2.2:53", "192.0.2.3:53"}, TCP: "off", MaxInflight: 256})
	c.mu.Lock()
	defer c.mu.Unlock()
	for _, p := range c.paths {
		p.verified = true
		// (1.0.5-beta13) The bonus gate reads the carrier median: see
		// beta11Session above.
		p.successes = carrierMinSuccesses
	}
	cs := establish(c)
	setBeta11Loss(t, c, 0, 10)
	cs.backlog = 255
	cs.pollCredit = 128
	c.updateWantBonusLocked()
	if cs.wantBonus != wantBonusMax {
		t.Fatalf("bonus did not arm on a clean network: %d, want %d", cs.wantBonus, wantBonusMax)
	}
	if got := cs.wantQueries(); got != 0 {
		t.Fatalf("no-stream want = %d, want 0", got)
	}
	cs.toAck.add(1, 2)
	if got := cs.wantQueries(); got != 1 {
		t.Fatalf("no-stream want with an unacked pn = %d, want 1", got)
	}
}
