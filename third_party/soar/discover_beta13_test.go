package soar

import (
	"fmt"
	"testing"
	"time"
)

// AddDiscoveryCandidates (1.0.5-beta13, scan #1 live candidate feed):
// fresh scan results reach the RUNNING client instead of waiting for
// the next connect. These tests drive it with the gapClient harness
// (TEST-NET resolvers that never answer).

// Inserts new resolvers at the HEAD of the unconsumed queue (review
// fix S1), dedups against existing paths, unconsumed candidates and
// the input itself, and skips unparseable addresses.
func TestAddDiscoveryCandidatesAppendsAndDedups(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	// One verified healthy path, Want 1: the run loop can never
	// consume a candidate (healthy >= Want), so the queue is stable
	// while the test reads it.
	c.mu.Lock()
	c.paths[0].verified = true
	enableDiscovery(c, 1, "192.0.2.2:53")
	c.mu.Unlock()

	added := c.AddDiscoveryCandidates([]string{
		"192.0.2.1:53", // already a path
		"192.0.2.2:53", // still queued, unconsumed
		"192.0.2.3:53", // new
		"192.0.2.3:53", // duplicate inside the input
		"not-an-addr",  // unparseable
		"192.0.2.4:53", // new
	})
	if added != 2 {
		t.Fatalf("AddDiscoveryCandidates = %d, want 2", added)
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	// Fed candidates jump ahead of the unconsumed backlog.
	want := []string{"192.0.2.3:53", "192.0.2.4:53", "192.0.2.2:53"}
	if len(c.cands) != len(want) {
		t.Fatalf("cands = %v, want %v", c.cands, want)
	}
	for i, w := range want {
		if c.cands[i] != w {
			t.Fatalf("cands[%d] = %q, want %q", i, c.cands[i], w)
		}
	}
}

// A resolver consumed earlier (candIdx past it) and pruned as failed
// IS re-admitted: the scan just re-verified it, so the fresh evidence
// overrides the old failure. Only unconsumed candidates dedup.
func TestAddDiscoveryCandidatesReAdmitsConsumed(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock()
	c.paths[0].verified = true
	enableDiscovery(c, 1, "192.0.2.2:53")
	c.candIdx = 1 // pretend the candidate was consumed (and pruned)
	c.mu.Unlock()

	if added := c.AddDiscoveryCandidates([]string{"192.0.2.2:53"}); added != 1 {
		t.Fatalf("AddDiscoveryCandidates = %d, want 1 (re-admission)", added)
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	if len(c.cands) != 2 || c.cands[1] != "192.0.2.2:53" {
		t.Fatalf("cands = %v, want the re-admitted resolver appended", c.cands)
	}
}

// Discovery disabled: no-op, the queue is untouched.
func TestAddDiscoveryCandidatesDisabled(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	if added := c.AddDiscoveryCandidates([]string{"192.0.2.5:53"}); added != 0 {
		t.Fatalf("AddDiscoveryCandidates = %d, want 0 (discovery off)", added)
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	if len(c.cands) != 0 {
		t.Fatalf("cands = %v, want empty", c.cands)
	}
}

// A fed candidate is vetted by discoverLocked like any other: with
// one healthy path and Want 2, the new candidate becomes a probing path.
func TestAddDiscoveryCandidatesFedToDiscovery(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock()
	c.paths[0].verified = true
	enableDiscovery(c, 2)
	c.mu.Unlock()

	if added := c.AddDiscoveryCandidates([]string{"192.0.2.9:53"}); added != 1 {
		t.Fatalf("AddDiscoveryCandidates = %d, want 1", added)
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	c.discoverLocked(time.Now())
	var found *path
	for _, p := range c.paths {
		if p.addr.String() == "192.0.2.9:53" {
			found = p
		}
	}
	if found == nil {
		t.Fatalf("fed candidate never became a path (paths=%d)", len(c.paths))
	}
	if !found.candidate {
		t.Fatalf("fed path candidate=%v, want true", found.candidate)
	}
}

// A fed candidate jumps to the HEAD of a long unconsumed queue
// (1.0.5-beta13 review fix S1): with 50 unvetted entries ahead of
// it, the fed resolver is tried next, not after the backlog.
func TestAddDiscoveryCandidatesJumpsLongQueue(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock()
	c.paths[0].verified = true
	// 50 unconsumed candidates; Want 1 with one healthy path, so the
	// run loop can never consume one and the queue is stable.
	var backlog []string
	for i := 2; i <= 51; i++ {
		backlog = append(backlog, fmt.Sprintf("192.0.2.%d:53", i))
	}
	enableDiscovery(c, 1, backlog...)
	c.mu.Unlock()

	if added := c.AddDiscoveryCandidates([]string{"192.0.2.99:53"}); added != 1 {
		t.Fatalf("AddDiscoveryCandidates = %d, want 1", added)
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.cands[c.candIdx] != "192.0.2.99:53" {
		t.Fatalf("head of unconsumed queue = %q, want the fed 192.0.2.99:53 (queue=%d)", c.cands[c.candIdx], len(c.cands))
	}
	// And discoverLocked vets the fed candidate first: raise Want so
	// it consumes one, and the fed resolver — not the old backlog
	// head — becomes a path.
	c.cfg.Discovery.Want = 2
	c.discoverLocked(time.Now())
	var foundFed, foundOld bool
	for _, p := range c.paths {
		switch p.addr.String() {
		case "192.0.2.99:53":
			foundFed = true
		case "192.0.2.2:53":
			foundOld = true
		}
	}
	if !foundFed {
		t.Fatalf("fed candidate never became a path (paths=%d)", len(c.paths))
	}
	if foundOld {
		t.Fatalf("backlog head 192.0.2.2:53 was vetted before the fed candidate")
	}
}
