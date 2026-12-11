package soar

import (
	"testing"
	"time"
)

// (1.0.5-beta50) A new client stream may buffer only deferredSendCap until
// the uplink scheduler places it in the urgent set; then it gets the full
// SendBuffer. A stream placed outside the set goes back to the small cap.
func TestSendCapGrantedByScheduler(t *testing.T) {
	cfg := streamConfig{StreamWindow: 1 << 20, SendBuffer: 512 << 10, MaxStreams: 8}
	s := newSession(true, cfg, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	s.mu.Lock()
	st, _ := s.openStream()
	s.mu.Unlock()
	st.wdl.set(time.Now().Add(30 * time.Millisecond))
	if n, _ := (&Conn{st: st}).Write(make([]byte, 512<<10)); n != deferredSendCap {
		t.Fatalf("ungranted stream wrote %d, want %d", n, deferredSendCap)
	}
	s.mu.Lock()
	st.smax = 1 << 30
	ackFirstChunkForTest(st) // past the first-chunk light phase
	s.uplinkOrderLocked(time.Now())
	granted := st.upFull
	s.mu.Unlock()
	if !granted {
		t.Fatalf("lone bulk stream not granted the full buffer")
	}
	st.wdl.set(time.Now().Add(30 * time.Millisecond))
	want := 512<<10 - (deferredSendCap - firstChunkBytes)
	if n, _ := (&Conn{st: st}).Write(make([]byte, want)); n != want {
		t.Fatalf("granted stream wrote %d more, want %d", n, want)
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if got := st.sendCapLocked(); got != 512<<10 {
		t.Fatalf("granted cap %d", got)
	}
	st.upFull, st.upUrgent = false, false
	if got := st.sendCapLocked(); got != deferredSendCap {
		t.Fatalf("held cap %d, want %d", got, deferredSendCap)
	}
}
