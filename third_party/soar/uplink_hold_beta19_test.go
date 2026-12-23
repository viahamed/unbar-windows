package soar

import (
	"testing"
	"time"
)

// (1.0.7-beta19) A held stream's bytes still count as data once no urgent
// stream has anything to send, and the next order pass releases the hold:
// the link never idles with data waiting.
func TestUplinkHoldReleasedWhenUrgentIdle(t *testing.T) {
	s, sts := newBulkSession(t, 5, 256<<10)
	s.upParts = []uint64{256 << 10, 256 << 10, 256 << 10} // (beta28) the 256 KiB part these tests were written for
	s.mu.Lock()
	defer s.mu.Unlock()
	now := time.Now()
	s.upRate = 20 << 10
	for i, st := range sts {
		st.upLastDown = now.Add(-time.Duration(i) * time.Second)
	}
	s.uplinkOrderLocked(now)
	held := 0
	for _, st := range sts {
		if st.upHeld {
			held++
		}
	}
	if held == 0 {
		t.Fatalf("setup: nothing held")
	}
	// Every non-held stream has sent everything it has (waiting on replies).
	for _, st := range sts {
		if !st.upHeld {
			st.spending = nil
		}
	}
	if !s.hasData() {
		t.Fatalf("held bytes not counted as data while nothing else sends")
	}
	order := s.uplinkOrderLocked(now)
	sending := 0
	for _, id := range order {
		if st := s.streams[id]; st != nil && st.wantsSend() {
			sending++
		}
	}
	if sending == 0 {
		t.Fatalf("no stream with data in the order: link would idle")
	}
	for _, st := range sts {
		if st.upHeld && !st.wantsSend() {
			t.Fatalf("stream %d held without data", st.id)
		}
	}
}

// (1.0.7-beta19) An urgent stream that only waits on the session budget
// (nothing to send) must not hold the late streams behind it.
func TestUplinkBudgetWaiterDoesNotHold(t *testing.T) {
	s, sts := newBulkSession(t, 5, 256<<10)
	s.mu.Lock()
	defer s.mu.Unlock()
	now := time.Now()
	s.upRate = 20 << 10
	for i, st := range sts {
		st.upLastDown = now.Add(-time.Duration(i) * time.Second)
	}
	// sts[0] has the freshest deadline: make it a budget waiter with nothing
	// to send; the rest are long past their deadline (late).
	sts[0].spending = nil
	s.budgetWaiters = map[*stream]struct{}{sts[0]: {}}
	for _, st := range sts[1:] {
		st.upLastDown = now.Add(-time.Minute)
	}
	s.uplinkOrderLocked(now)
	for _, st := range sts[1:] {
		if st.upHeld {
			t.Fatalf("stream %d held behind a budget waiter with nothing to send", st.id)
		}
	}
}
