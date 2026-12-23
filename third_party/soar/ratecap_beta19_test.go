package soar

import (
	"testing"
	"time"
)

// (1.0.7-beta19) A UDP path's query rate is capped and adapts to its loss.
func TestPathRateCap(t *testing.T) {
	p := &path{}
	now := time.Now()
	n := 0
	for p.rateOKLocked(now) {
		p.rlTokens--
		n++
		if n > 1000 {
			t.Fatal("no cap")
		}
	}
	if n != int(pathRateStart) {
		t.Fatalf("burst %d, want %d", n, int(pathRateStart))
	}
	// Half a second later about rate/2 more fit, bounded by the burst.
	now = now.Add(500 * time.Millisecond)
	if !p.rateOKLocked(now) {
		t.Fatal("no refill")
	}
	if p.rlTokens > p.rlRate+0.001 {
		t.Fatalf("tokens %.1f over burst", p.rlTokens)
	}
	// Clean path: the rate grows each second.
	r0 := p.rlRate
	p.rateOKLocked(now.Add(2 * time.Second))
	if p.rlRate <= r0 {
		t.Fatalf("rate did not grow: %.0f", p.rlRate)
	}
}
