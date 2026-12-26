package soar

import (
	"testing"
	"time"
)

func TestUnverifiedBackoff(t *testing.T) {
	want := map[int]time.Duration{3: 5 * time.Second, 4: 10 * time.Second, 5: 20 * time.Second, 7: 80 * time.Second, 9: 300 * time.Second, 50: 300 * time.Second}
	for n, w := range want {
		if g := unverifiedBackoff(n); g != w {
			t.Errorf("unverifiedBackoff(%d)=%v want %v", n, g, w)
		}
	}
}
