package soar

import (
	"slices"
	"testing"
	"time"
)

// (1.0.7-beta16) With an urgent stream, only restPrefetch deferred bulk
// streams share the leftover room; the rest are held and don't count as data.
func TestUplinkDeferredHeldPastPrefetch(t *testing.T) {
	s, sts := newBulkSession(t, 5, 256<<10)
	s.upParts = []uint64{256 << 10, 256 << 10, 256 << 10} // (beta28) the 256 KiB part these tests were written for
	s.mu.Lock()
	defer s.mu.Unlock()
	now := time.Now()
	s.upRate = 20 << 10 // slow: one part at a time makes it
	for i, st := range sts {
		st.upLastDown = now.Add(-time.Duration(i) * time.Second)
	}
	order := s.uplinkOrderLocked(now)
	urgent, held, shared := 0, 0, 0
	for _, st := range sts {
		switch {
		case st.upUrgent:
			urgent++
		case st.upHeld:
			held++
			if slices.Contains(order, st.id) {
				t.Fatalf("held stream %d in the send order", st.id)
			}
		case st.upDeferred:
			shared++
		}
	}
	if urgent < 1 || shared != restPrefetch || urgent+shared+held != len(sts) || held == 0 {
		t.Fatalf("urgent=%d shared=%d held=%d", urgent, shared, held)
	}
	_, _, _, p := s.build(nil, 4000, now, 0)
	for _, r := range p.streams {
		for _, st := range sts {
			if st.id == r.id && st.upHeld {
				t.Fatalf("held stream %d sent", st.id)
			}
		}
	}

	// Nothing urgent: every deferred stream may send (nothing is idle).
	for _, st := range sts {
		st.upLastDown = now.Add(-time.Minute)
	}
	order = s.uplinkOrderLocked(now)
	for _, st := range sts {
		if st.upHeld || !slices.Contains(order, st.id) {
			t.Fatalf("with nothing urgent stream %d held=%v", st.id, st.upHeld)
		}
	}
}
