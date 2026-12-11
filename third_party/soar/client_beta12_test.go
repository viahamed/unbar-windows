package soar

import (
	"testing"
	"time"
)

// (1.0.5-beta12) beta12Session builds a client with five resolvers — the
// first verifiedCount verified, the rest dead stragglers that never verify —
// and an established session carrying one stream, with firstHello set an
// hour ago so the session is past the warm-up window. Caller holds c.mu
// for the rest of the test.
func beta12Session(t *testing.T, verifiedCount int) (*Client, *clientSession, time.Time) {
	t.Helper()
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53", "192.0.2.2:53", "192.0.2.3:53", "192.0.2.4:53", "192.0.2.5:53"}, TCP: "off", MaxInflight: 256})
	c.mu.Lock()
	for _, p := range c.paths {
		p.cwnd = 128
	}
	for i := 0; i < verifiedCount; i++ {
		c.paths[i].verified = true
		// (1.0.5-beta13) The bonus gate reads the carrier median, so a
		// fabricated verified path must also be a carrier: enough on-time
		// successes plus the fresh outcomes setBeta11Loss writes.
		c.paths[i].successes = carrierMinSuccesses
	}
	cs := establish(c)
	now := time.Now()
	cs.firstHello = now.Add(-time.Hour)
	cs.mu.Lock()
	if _, err := cs.openStream(); err != nil {
		t.Fatal(err)
	}
	cs.mu.Unlock()
	return c, cs, now
}

// The beta11 Irancell field case: three verified paths plus two dead
// resolvers that never verify, an hour-old session, server queue saturated.
// Warm-up must be over — dead stragglers no longer hold it open — so the
// fill reaches the effective MaxInflight cap (256) with want 385, instead
// of stopping at the warm-up poll cap of 4 (liveQ stuck at 7-13 in the
// field, ~27 answers/s).
func TestWarmupEndsWithVerifiedPath(t *testing.T) {
	c, cs, now := beta12Session(t, 3)
	defer c.mu.Unlock()
	setBeta11Loss(t, c, 0, 10)
	cs.backlog = 255
	c.fillLocked(now)
	if c.lastWarmup {
		t.Fatal("fill with verified paths and dead stragglers reported warmup")
	}
	if got := cs.wantQueries(); got != 385 {
		t.Fatalf("want = %d, want 385 (saturated backlog + armed bonus)", got)
	}
	// 2 verification probes on the dead paths plus main-loop sends up to
	// the effective cap; a duplicate tail copy on the boundary send can
	// add one, so the lower bound is what proves the cap is gone (the old
	// behaviour stopped at ~7 pending: 2 probes + 4 polls + 1 data query).
	if len(c.pending) < 250 {
		t.Fatalf("%d queries pending, want >= 250 (effective cap 256)", len(c.pending))
	}
	if c.lastLivePolls < 200 {
		t.Fatalf("lastLivePolls = %d, want >= 200 (polls not warm-up capped)", c.lastLivePolls)
	}
}

// Warm-up still applies inside the first 3 s after the first hello, even
// with verified paths: the session-start protection is unchanged.
func TestWarmupTrueWithinWindow(t *testing.T) {
	c, cs, now := beta12Session(t, 3)
	defer c.mu.Unlock()
	cs.firstHello = now.Add(-time.Second)
	c.fillLocked(now)
	if !c.lastWarmup {
		t.Fatal("fill within 3 s of firstHello did not report warmup")
	}
	if c.lastLivePolls != 4 {
		t.Fatalf("lastLivePolls = %d, want 4 (warm-up poll cap)", c.lastLivePolls)
	}
}

// Warm-up still applies when no path has verified yet, even in an old
// session: the session has nothing proven to lean on.
func TestWarmupTrueWithNoVerifiedPath(t *testing.T) {
	c, _, now := beta12Session(t, 0)
	defer c.mu.Unlock()
	c.fillLocked(now)
	if !c.lastWarmup {
		t.Fatal("fill with no verified path did not report warmup")
	}
	// Unverified paths get one verification probe each and no polls.
	if c.lastLivePolls != 0 {
		t.Fatalf("lastLivePolls = %d, want 0 (probes only, no polls)", c.lastLivePolls)
	}
	if len(c.pending) != 5 {
		t.Fatalf("%d queries pending, want 5 (one probe per path)", len(c.pending))
	}
}

// Edge case: firstHello still zero (establish does not set it) and no
// verified path — the "no verified path" branch keeps warm-up true, so
// session-start protection does not depend on the hello timestamp.
func TestWarmupTrueWithZeroFirstHello(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock()
	defer c.mu.Unlock()
	cs := establish(c)
	cs.mu.Lock()
	if _, err := cs.openStream(); err != nil {
		t.Fatal(err)
	}
	cs.mu.Unlock()
	c.fillLocked(time.Now())
	if !c.lastWarmup {
		t.Fatal("fill with zero firstHello and no verified path did not report warmup")
	}
}

// The transition the field case needed: warm-up is true while nothing is
// verified, and ends the moment the first path verifies — the dead
// stragglers staying unverified must not hold it open.
func TestWarmupEndsWhenFirstPathVerifies(t *testing.T) {
	c, _, now := beta12Session(t, 0)
	defer c.mu.Unlock()
	c.fillLocked(now)
	if !c.lastWarmup {
		t.Fatal("fill with no verified path did not report warmup")
	}
	c.paths[0].verified = true
	c.fillLocked(now)
	if c.lastWarmup {
		t.Fatal("fill after the first path verified still reported warmup")
	}
	// want is the 32 floor (backlog 0, empty credit bucket): 32 non-scout
	// sends on the verified path — 31 polls plus the stream-open control
	// frame — on top of the 5 probes already out. (The stop counts all
	// non-scout sends, so the poll count is one below want.)
	if c.lastLivePolls != 31 {
		t.Fatalf("lastLivePolls = %d, want 31 (32 sends, one a data query)", c.lastLivePolls)
	}
	if len(c.pending) != 37 {
		t.Fatalf("%d queries pending, want 37 (5 probes + 32 sends)", len(c.pending))
	}
}
