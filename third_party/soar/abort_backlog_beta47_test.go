package soar

import "testing"

// (1.0.5-beta47) AbortBacklog drops a stream holding at least min unacked
// bytes, and leaves a smaller one to close normally.
func TestAbortBacklog(t *testing.T) {
	_, sts := newBulkSession(t, 2, 100<<10)
	big := &Conn{st: sts[0]}
	if !big.AbortBacklog(16 << 10) {
		t.Fatal("big backlog not aborted")
	}
	if !sts[0].reset || len(sts[0].sbuf) != 0 || len(sts[0].spending) != 0 {
		t.Fatalf("stream not dropped: reset=%v sbuf=%d", sts[0].reset, len(sts[0].sbuf))
	}
	if big.AbortBacklog(16 << 10) {
		t.Fatal("second abort reported true")
	}
	small := &Conn{st: sts[1]}
	if small.AbortBacklog(1 << 30) {
		t.Fatal("small backlog aborted")
	}
	if sts[1].reset {
		t.Fatal("small stream reset")
	}
}
