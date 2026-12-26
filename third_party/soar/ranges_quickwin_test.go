package soar

import (
	"math/rand"
	"testing"
)

// (1.0.7) contains (binary search) and trimBelow (in place) agree with a
// plain bitmap model under random adds, removes and trims.
func TestRangeSetModel(t *testing.T) {
	const n = 300
	r := rand.New(rand.NewSource(7))
	for iter := 0; iter < 200; iter++ {
		var s rangeSet
		var m [n]bool
		for op := 0; op < 60; op++ {
			lo := uint64(r.Intn(n))
			hi := lo + uint64(r.Intn(20))
			if hi > n {
				hi = n
			}
			switch r.Intn(4) {
			case 0, 1:
				s.add(lo, hi)
				for v := lo; v < hi; v++ {
					m[v] = true
				}
			case 2:
				s.remove(lo, hi)
				for v := lo; v < hi; v++ {
					m[v] = false
				}
			case 3:
				s.trimBelow(lo)
				for v := uint64(0); v < lo; v++ {
					m[v] = false
				}
			}
			for i := 1; i < len(s); i++ {
				if s[i-1].hi >= s[i].lo || s[i].lo >= s[i].hi {
					t.Fatalf("not sorted/disjoint: %v", s)
				}
			}
			for v := uint64(0); v < n; v++ {
				if s.contains(v) != m[v] {
					t.Fatalf("contains(%d) = %v, want %v: %v", v, s.contains(v), m[v], s)
				}
			}
		}
	}
}
