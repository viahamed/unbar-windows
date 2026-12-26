package soar

import (
	"testing"
	"time"
)

// (1.0.7-beta17) With nothing feasible, the stream furthest into its part
// leads and keeps the lead against fresher streams until it is answered.
func TestUplinkLateLeaderSticky(t *testing.T) {
	s, sts := newBulkSession(t, 3, 512<<10)
	s.upParts = []uint64{256 << 10, 256 << 10, 256 << 10} // (beta28) the 256 KiB part these tests were written for
	s.mu.Lock()
	defer s.mu.Unlock()
	now := time.Now()
	s.upRate = 10 << 10
	s.upWinStart = now
	for _, st := range sts {
		st.upLastDown = now.Add(-30 * time.Second) // all past their deadline
	}
	sts[1].upSentHi = sts[1].upSentAtDown + 200<<10 // furthest along
	sts[2].upSentHi = sts[2].upSentAtDown + 50<<10
	order := orderFixed(s, sts, now)
	if order[0] != sts[1].id || s.upLeader != sts[1] {
		t.Fatalf("order %v, want %d first", order, sts[1].id)
	}
	// Another stream gets further, and a fresh one appears: the leader stays.
	sts[2].upSentHi = sts[2].upSentAtDown + 300<<10
	sts[0].upLastDown = now.Add(-20 * time.Second)
	if order = orderFixed(s, sts, now); order[0] != sts[1].id {
		t.Fatalf("leader lost the lead: %v", order)
	}
	// Answered: the lead moves on.
	s.noteDownLocked(sts[1], now)
	if s.upLeader != nil {
		t.Fatalf("leader kept after its reply")
	}
}

// (1.0.7-beta17/18) Without acks the scheduling rate falls after upRateStale
// while bulk bytes are unacked, floored at upRate/8; idle it stays.
func TestEffUpRateFallsWithoutAcks(t *testing.T) {
	s, sts := newBulkSession(t, 1, 512<<10)
	s.mu.Lock()
	defer s.mu.Unlock()
	now := time.Now()
	s.upRate = 120 << 10
	s.upWinStart = now.Add(-10 * time.Second)
	s.upWinBytes = 200 << 10
	sts[0].upSentHi = sts[0].sbase + 100<<10 // unacked bulk
	if r := s.effUpRateLocked(now); r > 21<<10 || r < 19<<10 {
		t.Fatalf("eff rate %.0f, want ~20 KB/s", r)
	}
	s.upWinBytes = 10 << 10
	if r := s.effUpRateLocked(now); r != s.upRate/8 {
		t.Fatalf("eff rate %.0f, want floor %.0f", r, s.upRate/8)
	}
	s.upWinStart = now.Add(-time.Second)
	if r := s.effUpRateLocked(now); r != s.upRate {
		t.Fatalf("fresh sample: eff %.0f want %.0f", r, s.upRate)
	}
	// Idle (nothing unacked): 30 s of quiet is not a stall.
	sts[0].upSentHi = sts[0].sbase
	s.upWinStart = now.Add(-30 * time.Second)
	if r := s.effUpRateLocked(now); r != s.upRate {
		t.Fatalf("idle: eff %.0f want %.0f", r, s.upRate)
	}
}

// (1.0.7-beta18) The first ack after a pause restarts the sample window and
// leaves upRate alone.
func TestUpRateNoSampleAfterPause(t *testing.T) {
	s := newSession(true, streamConfig{}, &packetCipher{}, &packetCipher{})
	now := time.Now()
	s.upRate = 100 << 10
	s.upWinStart = now.Add(-30 * time.Second)
	s.upLastAck = now.Add(-30 * time.Second)
	s.noteUpBytesLocked(10<<10, now)
	if s.upRate != 100<<10 || !s.upWinStart.Equal(now) || s.upWinBytes != 0 {
		t.Fatalf("rate %.0f start %v bytes %d", s.upRate, s.upWinStart, s.upWinBytes)
	}
}

// (1.0.7-beta18) A leader with no ack progress for leaderStall passes the lead.
func TestUplinkLeaderRotatesWhenStalled(t *testing.T) {
	s, sts := newBulkSession(t, 2, 512<<10)
	s.upParts = []uint64{256 << 10, 256 << 10, 256 << 10} // (beta28) the 256 KiB part these tests were written for
	s.mu.Lock()
	defer s.mu.Unlock()
	now := time.Now()
	s.upRate = 10 << 10
	s.upWinStart = now
	for _, st := range sts {
		st.upLastDown = now.Add(-30 * time.Second)
	}
	sts[0].upSentHi = sts[0].upSentAtDown + 200<<10
	sts[1].upSentHi = sts[1].upSentAtDown + 50<<10
	if order := orderFixed(s, sts, now); order[0] != sts[0].id {
		t.Fatalf("order %v", order)
	}
	later := now.Add(leaderStall + time.Second)
	if order := s.uplinkOrderLocked(later); order[0] != sts[1].id || s.upLeader != sts[1] || s.leaderRots != 1 {
		t.Fatalf("not rotated: order %v rots %d", order, s.leaderRots)
	}
}

// orderFixed (beta30) starts each stream's pending bytes at upSentHi (the
// tests move upSentHi by hand; a range below it would read as lost bytes
// queued again), then orders the uplink.
func orderFixed(s *session, sts []*stream, now time.Time) []uint64 {
	for _, st := range sts {
		if len(st.spending) > 0 {
			st.spending = nil
			st.spending.add(st.upSentHi, 1<<61)
		}
	}
	return s.uplinkOrderLocked(now)
}
