package soar

import (
	"testing"
	"time"
)

// TestUrgentCapHeadroom (beta25): a second urgent 512 KB part needs about
// twice the rate that would just carry two in the window.
func TestUrgentCapHeadroom(t *testing.T) {
	s := &session{}
	part := uint64(512 << 10)
	slack := 3 * time.Second // window = 25 - 3 - 2 = 20 s
	for _, c := range []struct {
		rate float64
		want int
	}{{30 << 10, 1}, {60 << 10, 1}, {100 << 10, 1}, {110 << 10, 2}, {200 << 10, 2}} {
		s.upRateEff = c.rate
		if got := s.urgentCapLocked(part, slack); got != c.want {
			t.Errorf("rate %.0f KB/s: cap %d, want %d", c.rate/1024, got, c.want)
		}
	}
}
