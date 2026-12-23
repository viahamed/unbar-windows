package soar

import (
	"testing"
	"time"
)

// (1.0.7-beta7) The urgent set rotates as deadlines and feasibility change,
// and a stream keeps what it buffered while urgent after it leaves the set.
// So without a session-wide bound every upload connection that was ever
// urgent sits on a full 512 KiB: the beta5/beta6 field logs show the app
// handing ~5 MB to the tunnel in the first 20 s while ~0.14 MB went out,
// and those parts then missed Telegram's 25 s timer and went up again.
// Total unacked upstream must stay within urgentMax x SendBuffer plus the
// session budget however the set rotates.
func TestUrgentRotationBoundsTotalBuffer(t *testing.T) {
	cfg := streamConfig{StreamWindow: 1 << 20, SendBuffer: 512 << 10, MaxStreams: 32, UpBudgetMin: 128 << 10, UpBudgetMax: 512 << 10}
	s := newSession(true, cfg, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	var sts []*stream
	s.mu.Lock()
	for range 10 {
		st, _ := s.openStream()
		sts = append(sts, st)
	}
	s.mu.Unlock()
	for _, st := range sts {
		st.wdl.set(time.Now().Add(20 * time.Millisecond))
		(&Conn{st: st}).Write(make([]byte, 512<<10))
		s.mu.Lock()
		st.smax = 1 << 30
		ackFirstChunkForTest(st)
		s.mu.Unlock()
	}
	// Rotate: each stream in turn is the urgent one and its writer fills.
	for _, st := range sts {
		s.mu.Lock()
		for _, o := range sts {
			o.upUrgent, o.upFull = false, false
		}
		st.upUrgent, st.upFull = true, true
		s.mu.Unlock()
		st.wdl.set(time.Now().Add(20 * time.Millisecond))
		(&Conn{st: st}).Write(make([]byte, 512<<10))
	}
	s.mu.Lock()
	total := s.upBufferedLocked()
	s.mu.Unlock()
	bound := urgentMax*(512<<10) + 512<<10
	if total > bound {
		t.Fatalf("buffered %d bytes across rotated urgent streams, bound %d", total, bound)
	}
	t.Logf("buffered %d (bound %d)", total, bound)
}
