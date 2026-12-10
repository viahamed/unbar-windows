package soar

import (
	"testing"
	"time"
)

// (1.0.5-beta46) At most urgentMax bulk streams are urgent at once, even when
// the link rate says more could make their deadlines; the rest are deferred.
func TestUplinkUrgentCapped(t *testing.T) {
	s, sts := newBulkSession(t, 5, 100<<10)
	s.mu.Lock()
	defer s.mu.Unlock()
	now := time.Now()
	s.upRate = 10 << 20 // fast: every stream would be feasible
	s.ackRTT = 100 * time.Millisecond
	for i, st := range sts {
		st.upLastDown = now.Add(-time.Duration(i) * time.Second)
	}
	order := s.uplinkOrderLocked(now)
	if len(order) != 5 {
		t.Fatalf("order %v", order)
	}
	urgent := 0
	for _, st := range sts {
		if st.upUrgent {
			urgent++
		}
	}
	if urgent != urgentMax {
		t.Fatalf("urgent=%d, want %d", urgent, urgentMax)
	}
	// Earliest deadline (oldest reply) first.
	if order[0] != sts[4].id || order[1] != sts[3].id {
		t.Fatalf("order %v, want %d,%d first", order, sts[4].id, sts[3].id)
	}
}
