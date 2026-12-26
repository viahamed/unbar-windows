package soar

import (
	"testing"
	"time"
)

// (1.0.7) lostQ is bounded: duplicates and pns older than the replay window
// are dropped, and only the newest lostQCap are kept.
func TestLostQBounded(t *testing.T) {
	s := newSession(true, streamConfig{StreamWindow: 1 << 16, SendBuffer: 1 << 16, MaxStreams: 4}, &packetCipher{}, &packetCipher{})
	s.mu.Lock()
	defer s.mu.Unlock()
	s.nextPN = 100000
	floor := s.nextPN - replayWindow
	for pn := uint64(0); pn < 1000; pn++ {
		s.queueLostLocked(pn) // all stale
	}
	for pn := floor; pn < floor+1000; pn++ {
		s.queueLostLocked(pn, pn) // duplicated
	}
	if len(s.lostQ) > 2*lostQCap {
		t.Fatalf("lostQ grew to %d, cap %d", len(s.lostQ), lostQCap)
	}
	s.trimLostLocked()
	if len(s.lostQ) != lostQCap {
		t.Fatalf("lostQ %d after trim, want %d", len(s.lostQ), lostQCap)
	}
	for i, pn := range s.lostQ {
		if pn < floor {
			t.Fatalf("stale pn %d kept (floor %d)", pn, floor)
		}
		if i > 0 && pn <= s.lostQ[i-1] {
			t.Fatalf("not sorted/deduped at %d: %v", i, s.lostQ[i-1:i+1])
		}
	}
	if last := s.lostQ[len(s.lostQ)-1]; last != floor+999 {
		t.Fatalf("newest pn %d dropped, last kept %d", floor+999, last)
	}
}

// (1.0.7) Loss reports alone don't make an idle session want a query; with a
// stream open they still do.
func TestLostQAloneIsNotData(t *testing.T) {
	s := newSession(true, streamConfig{StreamWindow: 1 << 16, SendBuffer: 1 << 16, MaxStreams: 4}, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	s.mu.Lock()
	defer s.mu.Unlock()
	s.queueLostLocked(7)
	if s.hasData() {
		t.Fatal("lostQ alone counts as data in an idle session")
	}
	if _, err := s.openStream(); err != nil {
		t.Fatal(err)
	}
	if !s.hasData() {
		t.Fatal("lostQ with a stream open should still be sent at once")
	}
}

// (1.0.7) onLate's window reset starts a new epoch, so a stale loss slot
// can't be flipped by a later late answer.
func TestOnLateResetBumpsEpoch(t *testing.T) {
	p := &path{}
	p.outN, p.outIdx = 3, 3
	e := p.outEpoch
	p.onLate(time.Now().Add(-time.Second), 800*time.Millisecond)
	if !p.hasRTT {
		t.Skip("no first estimate taken")
	}
	if p.outN != 0 || p.outEpoch != e+1 {
		t.Fatalf("outN %d epoch %d, want 0 and %d", p.outN, p.outEpoch, e+1)
	}
}

// (1.0.7) With no session and nothing pending, run() sleeps long; with a
// query pending it keeps the one-second floor.
func TestIdleClientSleepsLong(t *testing.T) {
	c := gapClient(t, Config{Resolvers: []string{"192.0.2.1:53"}, TCP: "off"})
	c.mu.Lock()
	defer c.mu.Unlock()
	now := time.Now()
	clear(c.pending)
	c.sess = nil
	if d := c.nextDeadlineLocked(now); d < idleWake-time.Second {
		t.Fatalf("idle client wakes after %v, want ~%v", d, idleWake)
	}
	cs := establish(c)
	if d := c.nextDeadlineLocked(now); d > time.Second {
		t.Fatalf("session with no idle poll scheduled sleeps %v", d)
	}
	cs.idleAt = now.Add(5 * time.Second)
	if d := c.nextDeadlineLocked(now); d != 5*time.Second {
		t.Fatalf("idle session wakes after %v, want its idle poll (5s)", d)
	}
	cs.mu.Lock()
	_, err := cs.openStream()
	cs.mu.Unlock()
	if err != nil {
		t.Fatal(err)
	}
	if d := c.nextDeadlineLocked(now); d > time.Second {
		t.Fatalf("busy session sleeps %v", d)
	}
}
