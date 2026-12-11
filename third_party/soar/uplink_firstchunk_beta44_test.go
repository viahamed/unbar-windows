package soar

import (
	"testing"
	"time"
)

// ackFirstChunkForTest marks st's first firstChunkBytes acked, as for a bulk
// stream that has been running a while. Caller holds s.mu.
func ackFirstChunkForTest(st *stream) {
	n := uint64(firstChunkBytes)
	st.spending.remove(0, n)
	st.sbuf = st.sbuf[n-st.sbase:]
	st.sbase = n
	st.upSentHi = max(st.upSentHi, n)
}

// (1.0.5-beta44) A new bulk stream sends its first chunk with the light
// streams, ahead of older bulk streams, and only that chunk, so the server
// sees its first bytes even while the deadline order defers it.
func TestUplinkNewBulkFirstChunk(t *testing.T) {
	s, sts := newBulkSession(t, 2, 100<<10)
	s.mu.Lock()
	st, _ := s.openStream()
	st.upFull = true // (1.0.5-beta50) as if granted the full send buffer
	s.mu.Unlock()
	st.wdl.set(time.Now().Add(50 * time.Millisecond))
	if w, _ := (&Conn{st: st}).Write(make([]byte, 100<<10)); w != 100<<10 {
		t.Fatalf("bulk write %d", w)
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	st.smax = 1 << 30
	now := time.Now()
	s.upRate = 1 << 10 // nothing is feasible: every bulk stream is deferred
	s.ackRTT = time.Second
	for _, o := range sts {
		o.upLastDown = now
	}
	if !s.isLightLocked(st.id) {
		t.Fatal("new bulk stream not served with the light streams")
	}
	order := s.uplinkOrderLocked(now)
	if len(order) == 0 || order[0] != st.id {
		t.Fatalf("order %v, want new stream %d first", order, st.id)
	}
	var sentNew uint64
	firstID := uint64(1 << 62)
	for i := 0; i < 20; i++ {
		_, _, _, p := s.build(nil, 1200, now, 0)
		if p == nil {
			break
		}
		for _, r := range p.streams {
			if firstID == 1<<62 {
				firstID = r.id
			}
			if r.id == st.id {
				sentNew = max(sentNew, r.hi)
			}
		}
	}
	if firstID != st.id {
		t.Fatalf("first frame for stream %d, want %d", firstID, st.id)
	}
	if sentNew != firstChunkBytes {
		t.Fatalf("new stream sent up to %d before its first chunk was acked, want %d", sentNew, firstChunkBytes)
	}
	ackFirstChunkForTest(st)
	if s.isLightLocked(st.id) {
		t.Fatal("stream still light after its first chunk was acked")
	}
}
