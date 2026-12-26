package soar

import (
	"math/rand"
	"testing"
	"time"
)

// (beta28) Field-like conditions from the beta27 logs: the uplink swings
// between ~20 and ~120 KB/s and the reply path (DNS answers) has spikes of
// 15-60 s every minute or two (lightEwma 148 s / 327 s at the worst).
func fieldEnv(seed int64) (func(time.Duration) float64, func(time.Duration) time.Duration) {
	rng := rand.New(rand.NewSource(seed))
	type spike struct{ at, dur time.Duration }
	var spikes []spike
	var rates []float64
	for t := time.Duration(0); t < 20*time.Minute; t += 10 * time.Second {
		rates = append(rates, float64(20+rng.Intn(100))*1024)
	}
	for t := 30 * time.Second; t < 20*time.Minute; t += time.Duration(60+rng.Intn(60)) * time.Second {
		spikes = append(spikes, spike{t, time.Duration(15+rng.Intn(45)) * time.Second})
	}
	rate := func(d time.Duration) float64 { return rates[min(int(d/(10*time.Second)), len(rates)-1)] }
	reply := func(d time.Duration) time.Duration {
		r := time.Duration(1500+rng.Intn(3000)) * time.Millisecond
		for _, s := range spikes {
			if d >= s.at && d < s.at+s.dur {
				r = max(r, s.at+s.dur-d)
			}
		}
		return r
	}
	return rate, reply
}

func TestTelegramUploadSimField(t *testing.T) {
	defer func() { simRateFn, simReplyFn = nil, nil }()
	for _, spikes := range []bool{false, true} {
		var tot, file float64
		for seed := int64(1); seed <= 8; seed++ {
			for _, tc := range []struct{ file, part int }{{2 << 20, 128 << 10}, {7500 << 10, 512 << 10}} {
				simRateFn, simReplyFn = fieldEnv(seed)
				if !spikes {
					base := simReplyFn
					simReplyFn = func(d time.Duration) time.Duration { return min(base(d), 4500*time.Millisecond) }
				}
				r := runTGSimDoomed(t, tc.file, tc.part, 4, 60<<10, simReply, true, 0, true)
				x := float64(r.sent) / float64(tc.file)
				tot += float64(r.sent)
				file += float64(tc.file)
				t.Logf("spikes=%-5v seed=%d %4.1fMB fin=%v t=%4.0fs x%.2f kills=%d dcReset=%d", spikes, seed, float64(tc.file)/(1<<20), r.finished, r.done.Seconds(), x, r.kills, r.dcResets)
			}
		}
		t.Logf("spikes=%v TOTAL x%.3f", spikes, tot/file)
	}
}
