package soar

import (
	"testing"
	"time"
)

// setLossRate fabricates a path's outcome window: lost of total outcomes,
// all recorded now, so lossRate reads exactly lost/total.
func setLossRate(t *testing.T, p *path, lost, total int) {
	t.Helper()
	now := time.Now()
	p.outN = total
	p.outIdx = 0
	for i := 0; i < total; i++ {
		p.outcomes[i] = lossOutcome{lost: i < lost, at: now}
	}
	p.lastRate, p.lastAt = 0, time.Time{}
}

func addrOf(p *path) string {
	if p == nil {
		return "<nil>"
	}
	return p.addr.String()
}

func almostEq(got, want float64) bool {
	d := got - want
	return d > -1e-9 && d < 1e-9
}

// The loss penalty cap adapts to the median loss over verified paths: 0.5 when
// healthy, 0.9 when lossy, ~0.8 in the middle (the beta7 value), and the beta7
// fallback of 0.8 with fewer than 3 verified paths.
func TestAdaptiveLossCap(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53", "192.0.2.2:53", "192.0.2.3:53"}, TCP: "off"})
	c.mu.Lock()
	defer c.mu.Unlock()
	for _, p := range c.paths {
		p.verified = true
	}
	for _, p := range c.paths {
		setLossRate(t, p, 0, 10)
	}
	if got := c.adaptiveLossCapLocked(); got != 0.5 {
		t.Fatalf("healthy cap = %v, want 0.5", got)
	}
	setLossRate(t, c.paths[0], 5, 10)
	setLossRate(t, c.paths[1], 6, 10)
	setLossRate(t, c.paths[2], 9, 10)
	if got := c.adaptiveLossCapLocked(); got != 0.9 {
		t.Fatalf("lossy cap (median 0.6) = %v, want 0.9", got)
	}
	setLossRate(t, c.paths[0], 2, 10)
	setLossRate(t, c.paths[1], 3, 10)
	setLossRate(t, c.paths[2], 4, 10)
	if got := c.adaptiveLossCapLocked(); !almostEq(got, 0.8) {
		t.Fatalf("mid cap (median 0.3) = %v, want ~0.8", got)
	}
	c.paths[2].verified = false
	setLossRate(t, c.paths[0], 0, 10)
	setLossRate(t, c.paths[1], 0, 10)
	if got := c.adaptiveLossCapLocked(); got != 0.8 {
		t.Fatalf("fallback cap with 2 verified paths = %v, want 0.8", got)
	}
}

// The probe reserve keeps at most probeBudget queries in flight on probe-class
// paths, so their loss rates stay measured while traffic concentrates on the
// best path: with the budget unfilled the pick diverts to the best probe-class
// path, and once it is full the best path overall wins.
func TestProbeBudgetKeepsNonBestPathsMeasured(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53", "192.0.2.2:53"}, TCP: "off"})
	c.mu.Lock()
	defer c.mu.Unlock()
	now := time.Now()
	p1, p2 := c.paths[0], c.paths[1]
	for _, p := range c.paths {
		p.verified = true
		p.cwnd = 32
		p.srtt, p.rttvar, p.hasRTT = 100*time.Millisecond, 25*time.Millisecond, true
	}
	setLossRate(t, p1, 0, 10)
	setLossRate(t, p2, 1, 10) // probe-class only because it is not the best
	if got := c.pickPathLocked(now, nil); got != p2 {
		t.Fatalf("pick with empty probe budget = %s, want %s", addrOf(got), p2.addr.String())
	}
	c.pending[1] = &pendingQuery{p: p2}
	if got := c.pickPathLocked(now, nil); got != p2 {
		t.Fatalf("pick with one probe out = %s, want %s", addrOf(got), p2.addr.String())
	}
	c.pending[2] = &pendingQuery{p: p2}
	if got := c.pickPathLocked(now, nil); got != p1 {
		t.Fatalf("pick with a full probe budget = %s, want %s", addrOf(got), p1.addr.String())
	}
}

// A high-loss path is probe-class even when it is the fastest by RTT: it gets
// its probe budget, then the best-scoring path takes over.
func TestProbeBudgetCountsHighLossPath(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53", "192.0.2.2:53"}, TCP: "off"})
	c.mu.Lock()
	defer c.mu.Unlock()
	now := time.Now()
	p1, p2 := c.paths[0], c.paths[1]
	for _, p := range c.paths {
		p.verified = true
		p.cwnd = 32
	}
	p1.srtt, p1.rttvar, p1.hasRTT = 100*time.Millisecond, 25*time.Millisecond, true
	p2.srtt, p2.rttvar, p2.hasRTT = 300*time.Millisecond, 25*time.Millisecond, true
	setLossRate(t, p1, 9, 10)
	setLossRate(t, p2, 0, 10)
	if got := c.pickPathLocked(now, nil); got != p1 {
		t.Fatalf("pick with empty probe budget = %s, want %s (high-loss path)", addrOf(got), p1.addr.String())
	}
	c.pending[1] = &pendingQuery{p: p1}
	c.pending[2] = &pendingQuery{p: p1}
	if got := c.pickPathLocked(now, nil); got != p2 {
		t.Fatalf("pick with a full probe budget = %s, want %s", addrOf(got), p2.addr.String())
	}
}

// With no proven (verified) path the probe reserve does not apply: verification
// traffic goes to the best path unimpeded.
func TestProbeReserveNeedsAProvenPath(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53", "192.0.2.2:53"}, TCP: "off"})
	c.mu.Lock()
	defer c.mu.Unlock()
	now := time.Now()
	p1, p2 := c.paths[0], c.paths[1]
	for _, p := range c.paths {
		p.cwnd = 32
	}
	p1.srtt, p1.rttvar, p1.hasRTT = 100*time.Millisecond, 25*time.Millisecond, true
	p2.srtt, p2.rttvar, p2.hasRTT = 300*time.Millisecond, 25*time.Millisecond, true
	if got := c.pickPathLocked(now, nil); got != p1 {
		t.Fatalf("pick with no verified path = %s, want %s", addrOf(got), p1.addr.String())
	}
}

// Once the 10 s outcome window has emptied, lossRate returns the last measured
// rate decayed (halved per 30 s) instead of 0 — so a path that went quiet after
// a loss burst doesn't read as healthy at once.
func TestLossRateDecaysAfterWindowEmpties(t *testing.T) {
	now := time.Now()
	p := &path{}
	for i := 0; i < 10; i++ {
		p.outcomes[i] = lossOutcome{lost: i < 8, at: now.Add(-20 * time.Second)}
	}
	p.outN = 10
	p.lastRate = 0.8
	p.lastAt = now.Add(-30 * time.Second) // one half-life ago: 0.8 -> 0.4
	if got := p.lossRate(); got < 0.39 || got > 0.41 {
		t.Fatalf("decayed lossRate = %.3f, want ~0.40", got)
	}
	// Three half-lives: 0.8 -> 0.1.
	p.lastAt = now.Add(-90 * time.Second)
	if got := p.lossRate(); got < 0.09 || got > 0.11 {
		t.Fatalf("decayed lossRate = %.3f, want ~0.10", got)
	}
	// No history at all: 0, not a decayed ghost.
	if got := (&path{}).lossRate(); got != 0 {
		t.Fatalf("fresh path lossRate = %v, want 0", got)
	}
	// A fresh window still reports its own rate and refreshes the memory.
	p2 := &path{}
	setLossRate(t, p2, 2, 10)
	if got := p2.lossRate(); got != 0.2 {
		t.Fatalf("fresh lossRate = %v, want 0.2", got)
	}
	if p2.lastRate != 0.2 || p2.lastAt.IsZero() {
		t.Fatalf("fresh window did not refresh the remembered rate: %v %v", p2.lastRate, p2.lastAt)
	}
}

// The poll floor is a credit bucket: a busy session wants 32 with an empty
// bucket and up to 160 with a full one, the backlog term is never clamped by
// the bucket, and an idle session wants 0 whatever the bucket holds.
// (1.0.5-beta11 raised the counted share 32 -> 128, so the credit term
// reaches 32+128 = 160.)
func TestPollCreditBucketWant(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock()
	defer c.mu.Unlock()
	cs := establish(c)
	cs.pollCredit = 32
	if got := cs.wantQueries(); got != 0 {
		t.Fatalf("idle want = %d, want 0", got)
	}
	cs.mu.Lock()
	if _, err := cs.openStream(); err != nil {
		t.Fatal(err)
	}
	cs.mu.Unlock()
	cs.pollCredit = 0
	if got := cs.wantQueries(); got != 32 {
		t.Fatalf("busy want with empty bucket = %d, want 32", got)
	}
	cs.pollCredit = 100
	if got := cs.wantQueries(); got != 132 {
		t.Fatalf("busy want with bucket 100 = %d, want 132", got)
	}
	cs.pollCredit = 200
	if got := cs.wantQueries(); got != 160 {
		t.Fatalf("busy want with full bucket = %d, want 160", got)
	}
	cs.pollCredit = 0
	cs.backlog = 100
	if got := cs.wantQueries(); got != 102 {
		t.Fatalf("busy want with backlog 100 = %d, want 102 (backlog term intact)", got)
	}
	cs.backlog = 0
	cs.pollCredit = 0
	if got := cs.wantQueries(); got != 32 {
		t.Fatalf("busy want after draining the bucket = %d, want 32", got)
	}
}

// Earn/spend/decay of the bucket: a data answer earns 1/(1-lossBest), capped at
// 5 per answer and 128 in the bucket; one poll out spends 1; the bucket halves
// per 5 s with no data answers. (1.0.5-beta11 raised the bucket cap 64 -> 128.)
func TestPollCreditEarnSpendDecay(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock()
	defer c.mu.Unlock()
	now := time.Now()
	cs := establish(c)
	p := c.paths[0]
	p.verified = true
	p.cwnd = 32
	setLossRate(t, p, 0, 10) // best path healthy: earn 1 per answer
	c.earnPollCreditLocked(cs, now)
	if cs.pollCredit != 1 {
		t.Fatalf("credit after healthy earn = %v, want 1", cs.pollCredit)
	}
	setLossRate(t, p, 8, 10) // best loss 0.8: earn 1/(1-0.8) = 5, capped at 5
	c.earnPollCreditLocked(cs, now)
	if cs.pollCredit != 6 {
		t.Fatalf("credit after lossy earn = %v, want 6", cs.pollCredit)
	}
	cs.pollCredit = 123
	c.earnPollCreditLocked(cs, now)
	if cs.pollCredit != 128 {
		t.Fatalf("credit after capped earn = %v, want 128", cs.pollCredit)
	}
	// Spend: one poll out costs 1.
	p.srtt, p.rttvar, p.hasRTT = 300*time.Millisecond, 25*time.Millisecond, true
	cs.pollCredit = 10
	c.sendDataLocked(cs, p, now, false)
	if cs.pollCredit != 9 {
		t.Fatalf("credit after one poll = %v, want 9", cs.pollCredit)
	}
	if len(c.pending) != 1 {
		t.Fatalf("%d queries pending, want 1", len(c.pending))
	}
	// Decay: 10 s with no data answers quarters the bucket.
	cs.pollCredit = 32
	cs.lastDataAt = now.Add(-10 * time.Second)
	cs.decayPollCredit(now)
	if cs.pollCredit < 7.9 || cs.pollCredit > 8.1 {
		t.Fatalf("credit after 10s decay = %v, want 8", cs.pollCredit)
	}
	// No decay within the first 5 s, or with no data answer ever.
	cs.pollCredit = 32
	cs.lastDataAt = now
	cs.decayPollCredit(now)
	if cs.pollCredit != 32 {
		t.Fatalf("credit decayed within 5s: %v, want 32", cs.pollCredit)
	}
	cs.lastDataAt = time.Time{}
	cs.decayPollCredit(now)
	if cs.pollCredit != 32 {
		t.Fatalf("credit decayed with no data answer ever: %v, want 32", cs.pollCredit)
	}
}

// Early expiry needs four later answers (upstream v0.2.6), not eight — and a
// poll's margin includes its own hold, so a held poll is not expired early.
func TestEarlyExpiryNeedsFourLaterAnswers(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock()
	defer c.mu.Unlock()
	now := time.Now()
	p := c.paths[0]
	p.verified = true
	p.srtt, p.rttvar, p.hasRTT = 100*time.Millisecond, 25*time.Millisecond, true
	q := &pendingQuery{p: p, sent: now.Add(-time.Second), deadline: now.Add(10 * time.Second), seq: 10}
	c.pending[7] = q
	p.maxAnswered = 13 // three later answers (seq+3): not early yet
	c.expireLocked(now)
	if q.expired {
		t.Fatal("query expired with only three later answers")
	}
	p.maxAnswered = 14 // four later answers (seq+4): early expiry fires
	c.expireLocked(now)
	if !q.expired {
		t.Fatal("query did not expire with four later answers")
	}
	// A poll sent 300 ms ago with a 600 ms hold: the margin (150+600 ms) saves it.
	q2 := &pendingQuery{p: p, poll: true, sent: now.Add(-300 * time.Millisecond), deadline: now.Add(10 * time.Second), seq: 20, hold: 600 * time.Millisecond}
	c.pending[8] = q2
	p.maxPollAnswered = 24
	c.expireLocked(now)
	if q2.expired {
		t.Fatal("held poll expired before its hold ran out")
	}
}

// The adaptive hold is twice the path's effective RTT, clamped to [200ms, 1s],
// with the configured Hold as the fallback before any RTT estimate — and the
// hold-class byte is that hold in 100 ms units, capped at 15.
func TestAdaptiveHold(t *testing.T) {
	p := &path{}
	if got := p.adaptiveHold(500 * time.Millisecond); got != 500*time.Millisecond {
		t.Fatalf("no-RTT hold = %v, want 500ms (fallback)", got)
	}
	p.srtt, p.rttvar, p.hasRTT = 100*time.Millisecond, 25*time.Millisecond, true
	if got := p.adaptiveHold(500 * time.Millisecond); got != 200*time.Millisecond {
		t.Fatalf("100ms RTT hold = %v, want 200ms (floor)", got)
	}
	p.srtt = 300 * time.Millisecond
	if got := p.adaptiveHold(500 * time.Millisecond); got != 600*time.Millisecond {
		t.Fatalf("300ms RTT hold = %v, want 600ms", got)
	}
	p.srtt = 800 * time.Millisecond
	if got := p.adaptiveHold(500 * time.Millisecond); got != time.Second {
		t.Fatalf("800ms RTT hold = %v, want 1s (ceiling)", got)
	}
	p2 := &path{}
	p2.lateSrtt, p2.lateRttvar, p2.hasLateRTT = 400*time.Millisecond, 100*time.Millisecond, true
	if got := p2.adaptiveHold(500 * time.Millisecond); got != 800*time.Millisecond {
		t.Fatalf("late-only hold = %v, want 800ms", got)
	}
	if got := holdClassOf(600 * time.Millisecond); got != 6 {
		t.Fatalf("holdClassOf(600ms) = %d, want 6", got)
	}
	if got := holdClassOf(1500 * time.Millisecond); got != 15 {
		t.Fatalf("holdClassOf(1500ms) = %d, want 15", got)
	}
	if got := holdClassOf(200 * time.Millisecond); got != 2 {
		t.Fatalf("holdClassOf(200ms) = %d, want 2", got)
	}
}

// A sent query stores its adaptive hold, so the deadline, the early-expiry
// margin and the holdClass byte all read the same value.
func TestAdaptiveHoldStoredOnQuery(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock()
	defer c.mu.Unlock()
	p := c.paths[0]
	p.verified = true
	p.cwnd = 32
	p.srtt, p.rttvar, p.hasRTT = 300*time.Millisecond, 25*time.Millisecond, true
	cs := establish(c)
	c.sendDataLocked(cs, p, time.Now(), false)
	if len(c.pending) != 1 {
		t.Fatalf("%d queries pending, want 1", len(c.pending))
	}
	for _, q := range c.pending {
		if q.hold != 600*time.Millisecond {
			t.Fatalf("query hold = %v, want 600ms (2x300ms RTT)", q.hold)
		}
		if !q.poll {
			t.Fatal("query without streams should be a poll")
		}
		if got := holdClassOf(q.hold); got != 6 {
			t.Fatalf("query holdClass = %d, want 6", got)
		}
	}
}

// The suspension backoff cap scales with the loss rate at trigger: 5 s at 0.5
// rising to 15 s at 1.0. The first suspension (consec 5) is 1 s either way.
func TestSuspensionBackoffScalesWithLoss(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock()
	defer c.mu.Unlock()
	now := time.Now()
	// All losses, repeat suspension (consec 9): the 16 s step hits the 15 s cap.
	p := c.paths[0]
	p.verified = true
	p.cwnd = 16
	p.lastSuccess = now.Add(-10 * time.Second)
	setLossRate(t, p, 10, 10)
	p.consec = 8
	p.onLoss(now)
	if got := p.suspended.Sub(now); got < 14*time.Second || got > 16*time.Second {
		t.Fatalf("backoff at loss 1.0 = %v, want ~15s", got)
	}
	// Barely failing (rate 0.55): the cap is ~6 s.
	p2 := &path{cwnd: 16, lastSuccess: now.Add(-10 * time.Second)}
	setLossRate(t, p2, 11, 20)
	p2.consec = 8
	p2.onLoss(now)
	if got := p2.suspended.Sub(now); got < 5500*time.Millisecond || got > 7*time.Second {
		t.Fatalf("backoff at loss 0.55 = %v, want ~6s", got)
	}
	// First suspension is 1 s whatever the rate.
	p3 := &path{cwnd: 16, lastSuccess: now.Add(-10 * time.Second)}
	setLossRate(t, p3, 10, 10)
	p3.consec = 4
	p3.onLoss(now)
	if got := p3.suspended.Sub(now); got < 900*time.Millisecond || got > 1100*time.Millisecond {
		t.Fatalf("first backoff = %v, want 1s", got)
	}
}

// fillLocked records the last pass's warm-up flag and live poll count on the
// client, so the SOAR_DEBUG dump can show them.
func TestFillStoresWarmupAndLivePolls(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock()
	defer c.mu.Unlock()
	now := time.Now()
	cs := establish(c)
	cs.mu.Lock()
	if _, err := cs.openStream(); err != nil {
		t.Fatal(err)
	}
	cs.mu.Unlock()
	p := c.paths[0]
	p.verified = true
	p.cwnd = 64
	c.fillLocked(now)
	if c.lastWarmup {
		t.Fatal("fill with a verified path reported warmup")
	}
	// 32 queries out; 31 of them are live polls — the first carried the
	// stream-open control frame, so it counts as a data query, not a poll.
	if c.lastLivePolls != 31 {
		t.Fatalf("lastLivePolls = %d, want 31 (32 sends, one a data query)", c.lastLivePolls)
	}
	if len(c.pending) != 32 {
		t.Fatalf("%d queries pending, want 32", len(c.pending))
	}
	c2 := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c2.mu.Lock()
	defer c2.mu.Unlock()
	establish(c2)
	c2.fillLocked(now)
	if !c2.lastWarmup {
		t.Fatal("fill with an unverified path did not report warmup")
	}
	if c2.lastLivePolls != 0 {
		t.Fatalf("lastLivePolls = %d, want 0 (no polls sent while idle)", c2.lastLivePolls)
	}
}
