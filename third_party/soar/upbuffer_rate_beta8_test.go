package soar

import (
	"testing"
	"time"
)

// (1.0.7-beta8) On a slow link the urgent streams' share follows the ack
// rate: at 70 KB/s the session holds about 10 s of it plus the budget,
// not 2 x 512 KiB plus the budget (20-35 s of queue, past Telegram's 25 s
// timer in the beta7 field test).
func TestUrgentCapFollowsAckRate(t *testing.T) {
	cfg := streamConfig{StreamWindow: 1 << 20, SendBuffer: 512 << 10, MaxStreams: 32, UpBudgetMin: 128 << 10, UpBudgetMax: 512 << 10}
	s := newSession(true, cfg, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	s.mu.Lock()
	s.ackRate = 70 << 10
	var sts []*stream
	for range 6 {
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
	bound := s.upUrgentCapLocked(512<<10) + s.upBudgetLocked()
	s.mu.Unlock()
	if bound > 1<<20 {
		t.Fatalf("bound %d at 70 KB/s, want about 13 s of the rate", bound)
	}
	if total > bound {
		t.Fatalf("buffered %d bytes, bound %d", total, bound)
	}
	t.Logf("buffered %d (bound %d, %.1f s at 70 KB/s)", total, bound, float64(total)/(70<<10))
}

// Unmeasured or fast links keep the beta7 bound.
func TestUrgentCapUnmeasured(t *testing.T) {
	s := newSession(true, streamConfig{SendBuffer: 512 << 10, UpBudgetMax: 512 << 10}, &packetCipher{}, &packetCipher{})
	if got := s.upUrgentCapLocked(512 << 10); got != urgentMax*(512<<10) {
		t.Fatalf("unmeasured cap %d", got)
	}
	s.ackRate = 1 << 20
	if got := s.upUrgentCapLocked(512 << 10); got != urgentMax*(512<<10) {
		t.Fatalf("fast-link cap %d", got)
	}
	s.ackRate = 1 << 10
	if got := s.upUrgentCapLocked(512 << 10); got != upUrgentFloor {
		t.Fatalf("slow-link cap %d, want floor", got)
	}
}
