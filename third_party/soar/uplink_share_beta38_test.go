package soar

import (
	"strings"
	"testing"
	"time"
)

// (1.0.5-beta38) A bulk client stream leaves one close record saying how it
// ended; a light one that ended normally leaves none.
func TestStreamCloseRecord(t *testing.T) {
	cfg := streamConfig{StreamWindow: 1 << 17, SendBuffer: 64 << 10, MaxStreams: 8}
	s := newSession(true, cfg, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	s.mu.Lock()
	bulk, _ := s.openStream()
	light, _ := s.openStream()
	s.mu.Unlock()
	bulk.wdl.set(time.Now().Add(50 * time.Millisecond))
	(&Conn{st: bulk}).Write(make([]byte, 20<<10))
	(&Conn{st: light}).Write(make([]byte, 100))

	bc := &Conn{st: bulk}
	bc.SetCloseNote("wd-stall")
	s.mu.Lock()
	bulk.abort(ErrStreamReset)
	s.maybeRemove(bulk)
	light.abort(nil)
	light.rfin, light.sfin = true, true
	s.maybeRemove(light)
	s.mu.Unlock()

	recs, dropped := s.drainCloseLog()
	if dropped != 0 {
		t.Fatalf("dropped %d", dropped)
	}
	var gotBulk bool
	for _, r := range recs {
		if strings.Contains(r, "up=20480") && strings.Contains(r, "first=abort:") && strings.Contains(r, ":wd-stall") && strings.Contains(r, "unacked=20480") {
			gotBulk = true
		}
	}
	if !gotBulk {
		t.Fatalf("no bulk close record in %q", recs)
	}
	if again, _ := s.drainCloseLog(); len(again) != 0 {
		t.Fatalf("drain did not clear: %q", again)
	}
}
