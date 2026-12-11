package soar

import (
	"testing"
	"time"
)

// (1.0.5-beta37) With DataGrade on, a query meant for data goes only to a
// data-grade path, even when a short-name path scores far better; with every
// data-grade path at its window, no path is offered (the fill loop then sends
// a poll only while polls are short of want).
func TestPickDataPathSkipsShortName(t *testing.T) {
	now := time.Now()
	short := &path{verified: true, nameLen: 101, cwnd: 256, srtt: 100 * time.Millisecond}
	full := &path{verified: true, nameLen: 253, cwnd: 32, srtt: 900 * time.Millisecond}
	c := &Client{cfg: Config{DataGrade: true, MaxQName: 253}, paths: []*path{short, full}, pending: map[uint16]*pendingQuery{}}
	p, gated := c.pickDataPathLocked(now)
	if p != full || !gated {
		t.Fatalf("data pick full=%v gated=%v, want the full-name path", p == full, gated)
	}
	full.inflight = 32
	if p, gated := c.pickDataPathLocked(now); p != nil || !gated {
		t.Fatalf("full-name path at window: pick nil=%v gated=%v, want nil, gated", p == nil, gated)
	}
	// DataGrade off: the plain pick (the full-name path is at its window, so the short one).
	c.cfg.DataGrade = false
	if p, gated := c.pickDataPathLocked(now); p != short || gated {
		t.Fatalf("DataGrade off: pick short=%v gated=%v, want the short-name path", p == short, gated)
	}
}
