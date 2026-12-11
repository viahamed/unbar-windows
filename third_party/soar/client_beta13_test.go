package soar

import (
	"testing"
	"time"
)

// (1.0.5-beta13) beta13Client builds a client with six verified resolvers
// and an established session carrying one stream. The first three paths are
// the carriers, the last three the lossy pool. Caller holds c.mu.
func beta13Client(t *testing.T) (*Client, *clientSession) {
	t.Helper()
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53", "192.0.2.2:53", "192.0.2.3:53", "192.0.2.4:53", "192.0.2.5:53", "192.0.2.6:53"}, TCP: "off", MaxInflight: 256})
	c.mu.Lock()
	for _, p := range c.paths {
		p.verified = true
	}
	cs := establish(c)
	cs.mu.Lock()
	if _, err := cs.openStream(); err != nil {
		t.Fatal(err)
	}
	cs.mu.Unlock()
	return c, cs
}

// markCarrier makes p a carrier with the given loss rate: verified, at
// least carrierMinSuccesses on-time successes, and total recent outcomes
// (all recorded now), of which lost are losses. Caller must hold c.mu.
func markCarrier(t *testing.T, p *path, lost, total int) {
	t.Helper()
	p.verified = true
	p.successes = carrierMinSuccesses
	setLossRate(t, p, lost, total)
}

// markPoolLoser makes p a lossy verified path that is NOT a carrier: it has
// plenty of lifetime successes (like a long-lived pool path) but only a
// probe trickle of recent outcomes, so it cannot be carrying the download.
// Caller must hold c.mu.
func markPoolLoser(t *testing.T, p *path, lost, total int) {
	t.Helper()
	p.verified = true
	p.successes = 50
	setLossRate(t, p, lost, total)
}

// setLive13 fabricates n outstanding (non-expired) queries, so
// liveQueriesLocked reads n. Caller must hold c.mu.
func setLive13(c *Client, n int) {
	c.pending = make(map[uint16]*pendingQuery)
	for i := 0; i < n; i++ {
		c.pending[uint16(i)] = liveQuery(c.paths[0])
	}
}

// The carrier gate (1.0.5-beta13): with a lossy pool (pool median 0.5) but
// three clean carriers, the adaptive cap still rises to 512 when pinned and
// the want bonus still arms to 385 — the old pool-median gate would have
// fallen in this scenario (beta12 field test: liveQ pinned at 256, maxQ and
// wantQ stuck at 256/257).
func TestCarrierGateRiseWithLossyPool(t *testing.T) {
	c, cs := beta13Client(t)
	defer c.mu.Unlock()
	for _, p := range c.paths[:3] {
		markCarrier(t, p, 0, 10)
	}
	for _, p := range c.paths[3:] {
		markPoolLoser(t, p, 2, 2)
	}
	// The pool median really is lossy here: rates 0,0,0,1,1,1.
	if median, n := c.medianLossRateLocked(); n != 6 || median <= adaptFallLoss {
		t.Fatalf("pool median = %v over %d paths, want > %v over 6", median, n, adaptFallLoss)
	}
	// The carrier median is clean over exactly the 3 carriers.
	if median, n := c.medianCarrierLossRateLocked(); n != 3 || median != 0 {
		t.Fatalf("carrier median = %v over %d carriers, want 0 over 3", median, n)
	}
	cs.backlog = 255
	setLive13(c, 240)
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 512 {
		t.Fatalf("pinned + clean carriers: effective cap = %d, want 512", got)
	}
	c.updateWantBonusLocked()
	if got := cs.wantQueries(); got != 385 {
		t.Fatalf("saturated want with clean carriers = %d, want 385", got)
	}
}

// The fall uses the carrier signal too: when the carriers themselves get
// lossy, the cap drops back to 256 and the bonus to 0 at once — even though
// the pool median is unchanged, so a pool-median fall would have fired
// long before any rise. The carriers keep 10 recent outcomes while losing,
// so they stay in the set with a rising loss rate.
func TestCarrierGateFastFall(t *testing.T) {
	c, cs := beta13Client(t)
	defer c.mu.Unlock()
	for _, p := range c.paths[:3] {
		markCarrier(t, p, 0, 10)
	}
	for _, p := range c.paths[3:] {
		markPoolLoser(t, p, 2, 2)
	}
	cs.backlog = 255
	setLive13(c, 240)
	c.updateAdaptedMaxInflightLocked()
	c.updateWantBonusLocked()
	if got := c.effectiveMaxInflightLocked(); got != 512 {
		t.Fatalf("before fall: effective cap = %d, want 512", got)
	}
	if got := cs.wantQueries(); got != 385 {
		t.Fatalf("before fall: saturated want = %d, want 385", got)
	}
	for _, p := range c.paths[:3] {
		markCarrier(t, p, 5, 10)
	}
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 256 {
		t.Fatalf("carrier loss 0.50: effective cap = %d, want 256 (fast fall)", got)
	}
	c.updateWantBonusLocked()
	if got := cs.wantQueries(); got != 257 {
		t.Fatalf("carrier loss 0.50: saturated want = %d, want 257 (bonus fallen)", got)
	}
}

// With fewer than 3 carriers the gate never rises, however clean the two
// carriers are: the third path here is clean but has only a probe trickle
// of recent outcomes, so it is not a carrier.
func TestCarrierGateNeedsThreeCarriers(t *testing.T) {
	c, cs := beta13Client(t)
	defer c.mu.Unlock()
	for _, p := range c.paths[:2] {
		markCarrier(t, p, 0, 10)
	}
	// Clean rate, enough lifetime successes — but only 2 recent outcomes.
	c.paths[2].verified = true
	c.paths[2].successes = carrierMinSuccesses
	setLossRate(t, c.paths[2], 0, 2)
	for _, p := range c.paths[3:] {
		markPoolLoser(t, p, 2, 2)
	}
	if _, n := c.medianCarrierLossRateLocked(); n != 2 {
		t.Fatalf("carrier count = %d, want 2", n)
	}
	cs.backlog = 255
	setLive13(c, 240)
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 256 {
		t.Fatalf("2 carriers + clean: effective cap = %d, want 256", got)
	}
	c.updateWantBonusLocked()
	if got := cs.wantQueries(); got != 257 {
		t.Fatalf("2 carriers + clean: saturated want = %d, want 257 (bonus not armed)", got)
	}
}

// Hysteresis on the carrier signal: a carrier median of 0.20 neither rises
// nor falls — the cap and the bonus stay where the clean network put them —
// and 0.50 falls at once.
func TestCarrierGateHysteresis(t *testing.T) {
	c, cs := beta13Client(t)
	defer c.mu.Unlock()
	for _, p := range c.paths[:3] {
		markCarrier(t, p, 0, 10)
	}
	for _, p := range c.paths[3:] {
		markPoolLoser(t, p, 2, 2)
	}
	cs.backlog = 255
	setLive13(c, 240)
	c.updateAdaptedMaxInflightLocked()
	c.updateWantBonusLocked()
	if got := c.effectiveMaxInflightLocked(); got != 512 {
		t.Fatalf("before hysteresis: effective cap = %d, want 512", got)
	}
	for _, p := range c.paths[:3] {
		markCarrier(t, p, 2, 10)
	}
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 512 {
		t.Fatalf("carrier loss 0.20: effective cap = %d, want 512 (hysteresis)", got)
	}
	c.updateWantBonusLocked()
	if got := cs.wantQueries(); got != 385 {
		t.Fatalf("carrier loss 0.20: saturated want = %d, want 385 (hysteresis)", got)
	}
	for _, p := range c.paths[:3] {
		markCarrier(t, p, 5, 10)
	}
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 256 {
		t.Fatalf("carrier loss 0.50: effective cap = %d, want 256", got)
	}
}

// No rise when not pinned, even with clean carriers (the beta9 field case
// carried over: liveQ 5-8 against maxQ 256 must never raise the cap).
func TestCarrierGateNoRiseWhenUnpinned(t *testing.T) {
	c, _ := beta13Client(t)
	defer c.mu.Unlock()
	for _, p := range c.paths[:3] {
		markCarrier(t, p, 0, 10)
	}
	for _, p := range c.paths[3:] {
		markPoolLoser(t, p, 2, 2)
	}
	setLive13(c, 10)
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 256 {
		t.Fatalf("unpinned + clean carriers: effective cap = %d, want 256", got)
	}
}

// A stale carrier must not count: a verified path with 50 lifetime
// successes and a clean decayed rate, but no outcomes at all, is not
// carrying traffic — its lossRate would read 0 from the empty window.
// With only 2 real carriers plus this stale one, the gate must not rise.
func TestStaleCarrierExcluded(t *testing.T) {
	c, cs := beta13Client(t)
	defer c.mu.Unlock()
	for _, p := range c.paths[:2] {
		markCarrier(t, p, 0, 10)
	}
	stale := c.paths[2]
	stale.verified = true
	stale.successes = 50
	stale.outN, stale.outIdx = 0, 0
	stale.lastRate, stale.lastAt = 0, time.Time{}
	if got := stale.lossRate(); got != 0 {
		t.Fatalf("stale path lossRate = %v, want 0 (decayed empty window)", got)
	}
	for _, p := range c.paths[3:] {
		markPoolLoser(t, p, 2, 2)
	}
	if _, n := c.medianCarrierLossRateLocked(); n != 2 {
		t.Fatalf("carrier count with stale path = %d, want 2", n)
	}
	cs.backlog = 255
	setLive13(c, 240)
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 256 {
		t.Fatalf("2 carriers + stale path: effective cap = %d, want 256", got)
	}
}

// A suspended carrier must not count even while its outcomes are still
// fresh: it carries no traffic, and its loss rate at suspension is high.
// Clearing the suspension restores it as a carrier and the rise follows.
func TestSuspendedCarrierExcluded(t *testing.T) {
	c, cs := beta13Client(t)
	defer c.mu.Unlock()
	for _, p := range c.paths[:2] {
		markCarrier(t, p, 0, 10)
	}
	parked := c.paths[2]
	markCarrier(t, parked, 0, 10)
	parked.suspended = time.Now().Add(time.Minute)
	for _, p := range c.paths[3:] {
		markPoolLoser(t, p, 2, 2)
	}
	if _, n := c.medianCarrierLossRateLocked(); n != 2 {
		t.Fatalf("carrier count with suspended path = %d, want 2", n)
	}
	cs.backlog = 255
	setLive13(c, 240)
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 256 {
		t.Fatalf("2 carriers + suspended path: effective cap = %d, want 256", got)
	}
	parked.suspended = time.Time{}
	if _, n := c.medianCarrierLossRateLocked(); n != 3 {
		t.Fatalf("carrier count after unsuspend = %d, want 3", n)
	}
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 512 {
		t.Fatalf("3 carriers after unsuspend: effective cap = %d, want 512", got)
	}
}

// HOLD on n < 3 (1.0.5-beta13 review fix S2): with the cap at 512 and
// the bonus armed, one carrier suspending must NOT drop them at once
// — the old fall fired here, and beta13 counts fast-churning carriers,
// so a transient suspension flapped the gate. The fall fires only
// once >= 3 carriers are back and their median is lossy.
func TestCarrierGateHoldsWhenCarriersDropBelowThree(t *testing.T) {
	c, cs := beta13Client(t)
	defer c.mu.Unlock()
	for _, p := range c.paths[:3] {
		markCarrier(t, p, 0, 10)
	}
	for _, p := range c.paths[3:] {
		markPoolLoser(t, p, 2, 2)
	}
	cs.backlog = 255
	setLive13(c, 240)
	c.updateAdaptedMaxInflightLocked()
	c.updateWantBonusLocked()
	if got := c.effectiveMaxInflightLocked(); got != 512 {
		t.Fatalf("before suspension: effective cap = %d, want 512", got)
	}
	if got := cs.wantQueries(); got != 385 {
		t.Fatalf("before suspension: saturated want = %d, want 385", got)
	}
	// One carrier suspends (n = 2): cap and bonus HOLD.
	c.paths[2].suspended = time.Now().Add(time.Minute)
	if _, n := c.medianCarrierLossRateLocked(); n != 2 {
		t.Fatalf("carrier count with suspended path = %d, want 2", n)
	}
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 512 {
		t.Fatalf("2 carriers: effective cap = %d, want 512 (hold)", got)
	}
	c.updateWantBonusLocked()
	if got := cs.wantQueries(); got != 385 {
		t.Fatalf("2 carriers: saturated want = %d, want 385 (hold)", got)
	}
	// The two remaining carriers turn lossy (median 0.50) — still
	// HOLD: with n < 3 there is no trustworthy median to fall on.
	for _, p := range c.paths[:2] {
		markCarrier(t, p, 5, 10)
	}
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 512 {
		t.Fatalf("2 lossy carriers: effective cap = %d, want 512 (hold)", got)
	}
	c.updateWantBonusLocked()
	if got := cs.wantQueries(); got != 385 {
		t.Fatalf("2 lossy carriers: saturated want = %d, want 385 (hold)", got)
	}
	// The third carrier comes back (clean): n = 3 again, median 0.50
	// — the fall fires at once.
	c.paths[2].suspended = time.Time{}
	if _, n := c.medianCarrierLossRateLocked(); n != 3 {
		t.Fatalf("carrier count after unsuspend = %d, want 3", n)
	}
	c.updateAdaptedMaxInflightLocked()
	if got := c.effectiveMaxInflightLocked(); got != 256 {
		t.Fatalf("3 carriers, median 0.50: effective cap = %d, want 256 (fall)", got)
	}
	c.updateWantBonusLocked()
	if got := cs.wantQueries(); got != 257 {
		t.Fatalf("3 carriers, median 0.50: saturated want = %d, want 257 (fall)", got)
	}
}

// The beta8 loss cap still uses the POOL median: with clean carriers but a
// lossy pool (median 0.5) the cap is 0.9, not the 0.5 a carrier median
// would give. pickPathLocked scoring is untouched by beta13.
func TestLossCapStillUsesPoolMedian(t *testing.T) {
	c, _ := beta13Client(t)
	defer c.mu.Unlock()
	for _, p := range c.paths[:3] {
		markCarrier(t, p, 0, 10)
	}
	for _, p := range c.paths[3:] {
		markPoolLoser(t, p, 2, 2)
	}
	if got := c.adaptiveLossCapLocked(); got != 0.9 {
		t.Fatalf("loss cap with lossy pool = %v, want 0.9 (pool median)", got)
	}
}
