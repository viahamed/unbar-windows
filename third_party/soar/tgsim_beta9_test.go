package soar

import (
	"testing"
	"time"
)

// (1.0.7-beta9) A Telegram upload, simulated against the real uplink
// scheduler (uplinkOrderLocked): tgnet keeps the whole file in flight over a
// few upload connections (FileUploadOperation: up to 8 MB, the connection with
// the fewest parts), the server answers a part once it has all of it, and
// tgnet closes a connection that has received nothing for 25 s and sends all
// of its unanswered parts again on a new one. The link carries rate bytes/s.

type simConn struct {
	st       *stream
	parts    []int // unanswered part sizes, in send order
	sentCur  int   // bytes of parts[0] sent
	sentDone int   // parts fully sent, awaiting a reply
	replies  []time.Time
	lastRecv time.Time
	sentAll  int       // bytes this connection put on the link
	doomed   time.Time // (beta28) the server's dial to it fails: reset at doomed+30 s
}

type simResult struct {
	sent     int
	wasted   int
	done     time.Duration
	kills    int
	finished bool
	genTOs   int // main-connection timeouts (12 s without a reply to a pending ping)
	dcResets int // tgnet's address rotation: every connection to the DC dropped
	pingWait time.Duration
}

func runTGSim(t *testing.T, fileSize, part, conns int, rate float64, reply time.Duration, generic bool) simResult {
	return runTGSimDoomed(t, fileSize, part, conns, rate, reply, generic, 0, true)
}

// runTGSimDoomed (1.0.7-beta28): every doomEvery-th connection tgnet opens
// goes to an address the server cannot dial (IPv6 :5222 in the beta27 field
// log): no OPENED, and the server resets it after 30 s. gate is whether the
// client holds bulk until OPENED (beta28); false models beta27 and before.
func runTGSimDoomed(t *testing.T, fileSize, part, conns int, rate float64, reply time.Duration, generic bool, doomEvery int, gate bool) simResult {
	t.Helper()
	opened := 0
	cfg := streamConfig{StreamWindow: 1 << 20, SendBuffer: 512 << 10, MaxStreams: 128, UpBudgetMin: 128 << 10, UpBudgetMax: 512 << 10}
	s := newSession(true, cfg, &packetCipher{}, &packetCipher{})
	s.wakeFn = func() {}
	start := time.Unix(1_800_000_000, 0)
	now := start
	const base = 1 << 30
	open := func() *simConn {
		st, err := s.openStream()
		if err != nil {
			t.Fatal(err)
		}
		st.upLastDown = now
		st.sbase = base
		st.upSentHi, st.upSentAtDown = base, base
		st.smax = 1 << 62
		st.spending.add(base, 1<<61)
		st.upFull = true
		st.openedClosed = true // (beta28)
		opened++
		sc := &simConn{st: st, lastRecv: now}
		if doomEvery > 0 && opened%doomEvery == 0 {
			sc.doomed = now
			st.openedClosed = !gate
		}
		return sc
	}
	var cs []*simConn
	for range conns {
		cs = append(cs, open())
	}
	nparts := (fileSize + part - 1) / part
	for i := 0; i < nparts; i++ {
		sz := min(part, fileSize-i*part)
		best := cs[0]
		for _, c := range cs[1:] {
			if len(c.parts) < len(best.parts) {
				best = c
			}
		}
		best.parts = append(best.parts, sz)
	}
	for _, c := range cs {
		for _, p := range c.parts {
			c.st.sbase += uint64(p) // tgnet writes every part at once
		}
	}
	byID := func(id uint64) *simConn {
		for _, c := range cs {
			if c.st.id == id {
				return c
			}
		}
		return nil
	}
	var res simResult
	answered := 0
	s.ackRTT = reply // the measured round trip
	// The main (generic) connection: long-lived, so bulk by its lifetime
	// bytes, with a small ping every 5 s that must be answered within 12 s
	// (tgnet's generic timeout); two such timeouts (>= 20 s) make tgnet
	// rotate the DC address, which suspends every connection to the DC.
	var gen *stream
	var genQ []time.Time // ping send-request times, unsent
	var genWait []time.Time
	genSent := 0
	nextPing := now
	disc := 0
	if generic {
		var err error
		gen, err = s.openStream()
		if err != nil {
			t.Fatal(err)
		}
		gen.upLastDown = now
		gen.sbase = base + 64<<10 // long-lived: past bulkStreamBytes
		gen.upSentHi, gen.upSentAtDown = base, base
		gen.smax = 1 << 62
		gen.openedClosed = true
	}
	const chunk = 1024
	dt := time.Duration(float64(chunk) / rate * float64(time.Second))
	for now.Sub(start) < 15*time.Minute {
		if simRateFn != nil {
			dt = time.Duration(float64(chunk) / simRateFn(now.Sub(start)) * float64(time.Second))
		}
		now = now.Add(dt)
		// Replies due.
		for _, c := range cs {
			for len(c.replies) > 0 && !c.replies[0].After(now) {
				c.replies = c.replies[1:]
				c.parts = c.parts[1:]
				c.sentDone--
				answered++
				c.lastRecv = now
				s.noteDownLocked(c.st, now)
			}
		}
		if gen != nil {
			if !now.Before(nextPing) {
				genQ = append(genQ, now)
				nextPing = now.Add(5 * time.Second)
				gen.sbase += 128 // written
				gen.spending = nil
				gen.spending.add(gen.upSentHi, gen.upSentHi+uint64(128*len(genQ)))
			}
			for len(genWait) > 0 && !genWait[0].After(now) {
				genWait = genWait[1:]
				gen.upLastDown = now
				s.noteDownLocked(gen, now)
			}
			if len(genQ) > 0 && now.Sub(genQ[0]) > 12*time.Second {
				res.genTOs++
				genQ = genQ[:0]
				gen.spending = nil
				gen.upWrittenAtDown = gen.send() // reconnected: a fresh connection
				disc += 12
				if disc >= 20 {
					disc = 0
					res.dcResets++
					// suspendConnections: every upload connection is dropped
					for _, c := range cs {
						if len(c.parts) > 0 {
							c.lastRecv = now.Add(-time.Hour)
						}
					}
				}
			}
		}
		if answered == nparts {
			res.done, res.finished = now.Sub(start), true
			break
		}
		// tgnet's 25 s receive timeout: resend everything unanswered elsewhere.
		var keep []*simConn
		var requeue []int
		for _, c := range cs {
			dead := !c.doomed.IsZero() && now.Sub(c.doomed) > 30*time.Second
			if dead && len(c.parts) == 0 {
				dead = false
			}
			if dead || len(c.parts) > 0 && now.Sub(c.lastRecv) > tgRecvTimeout {
				res.kills++
				sentBytes := c.sentCur
				for i := 0; i < c.sentDone; i++ {
					sentBytes += c.parts[i]
				}
				res.wasted += sentBytes
				requeue = append(requeue, c.parts...)
				c.st.reset = true
				delete(s.streams, c.st.id)
				for i, id := range s.rr {
					if id == c.st.id {
						s.rr = append(s.rr[:i], s.rr[i+1:]...)
						break
					}
				}
				continue
			}
			keep = append(keep, c)
		}
		cs = keep
		if len(requeue) > 0 {
			nc := open()
			nc.parts = requeue
			for _, p := range requeue {
				nc.st.sbase += uint64(p)
			}
			cs = append(cs, nc)
		}
		// One chunk on the link, to the first stream in send order with data.
		for _, c := range cs {
			// (beta30) pending always starts at upSentHi: nothing here is lost,
			// and a range below it would read as a retransmission.
			c.st.spending = nil
			if c.sentDone < len(c.parts) {
				c.st.spending.add(c.st.upSentHi, 1<<61)
			}
		}
		for _, id := range s.uplinkOrderLocked(now) {
			if gen != nil && id == gen.id {
				if len(genQ) == 0 {
					continue
				}
				genSent += 128
				gen.upSentHi += 128
				res.pingWait = max(res.pingWait, now.Sub(genQ[0]))
				genWait = append(genWait, genQ[0].Add(now.Sub(genQ[0])+reply))
				genQ = genQ[1:]
				gen.spending = nil
				if len(genQ) > 0 {
					gen.spending.add(gen.upSentHi, gen.upSentHi+uint64(128*len(genQ)))
				}
				break
			}
			c := byID(id)
			if c == nil || c.sentDone >= len(c.parts) {
				continue
			}
			n := min(chunk, c.parts[c.sentDone]-c.sentCur)
			c.sentCur += n
			c.sentAll += n
			res.sent += n
			c.st.upSentHi += uint64(n)
			s.noteUpBytesLocked(n, now)
			if c.sentCur == c.parts[c.sentDone] {
				c.sentCur = 0
				c.sentDone++
				if c.doomed.IsZero() {
					r := reply
					if simReplyFn != nil {
						r = simReplyFn(now.Sub(start))
					}
					at := now.Add(r)
					if k := len(c.replies); k > 0 && at.Before(c.replies[k-1]) {
						at = c.replies[k-1] // in order on one connection
					}
					c.replies = append(c.replies, at)
				}
			}
			break
		}
	}
	return res
}

var simReply = 2 * time.Second

// Field conditions (beta28 sim): when set, the link rate and the reply delay
// vary with the time since the upload started.
var (
	simRateFn  func(time.Duration) float64
	simReplyFn func(time.Duration) time.Duration
)

func TestTelegramUploadSim(t *testing.T) {
	for _, tc := range []struct {
		name              string
		file, part, conns int
		rate              float64
	}{
		{"3.5MB 128K x4 @60KB/s", 3500 << 10, 128 << 10, 4, 60 << 10},
		{"3.5MB 128K x8 @60KB/s", 3500 << 10, 128 << 10, 8, 60 << 10},
		{"3.5MB 128K x4 @30KB/s", 3500 << 10, 128 << 10, 4, 30 << 10},
		{"20MB 512K x4 @60KB/s", 20 << 20, 512 << 10, 4, 60 << 10},
		{"20MB 512K x4 @120KB/s", 20 << 20, 512 << 10, 4, 120 << 10},
	} {
		for _, g := range []bool{false, true} {
			r := runTGSim(t, tc.file, tc.part, tc.conns, tc.rate, simReply, g)
			t.Logf("%-24s main=%-5v finished=%v time=%5.0fs sent=%5.1f MB (x%.2f) kills=%d mainTO=%d dcReset=%d pingWait=%.1fs",
				tc.name, g, r.finished, r.done.Seconds(), float64(r.sent)/(1<<20), float64(r.sent)/float64(tc.file), r.kills, r.genTOs, r.dcResets, r.pingWait.Seconds())
			if !r.finished || r.dcResets > 0 || float64(r.sent) > 1.06*float64(tc.file) {
				t.Errorf("%s main=%v: finished=%v dcResets=%d sent x%.2f", tc.name, g, r.finished, r.dcResets, float64(r.sent)/float64(tc.file))
			}
		}
	}
}

// (1.0.7-beta9) A long-lived stream that has been answered and asks something
// small is light (served first), while an upload's buffered part stays bulk.
func TestAnsweredSmallRequestIsLight(t *testing.T) {
	s, sts := newBulkSession(t, 2, 100<<10)
	s.mu.Lock()
	defer s.mu.Unlock()
	main, up := sts[0], sts[1]
	// main: everything acked, answered, then a 200-byte ping written.
	main.spending = nil
	main.sbuf = nil
	main.sbase = 100 << 10
	main.upSentHi = main.sbase
	s.noteDownLocked(main, time.Now())
	main.sbuf = make([]byte, 200)
	main.spending.add(main.sbase, main.sbase+200)
	if !s.isLightLocked(main.id) {
		t.Fatal("answered stream with a small request is not light")
	}
	s.noteDownLocked(up, time.Now()) // answered too, but 96 KiB still to send
	if s.isLightLocked(up.id) {
		t.Fatal("upload with a buffered part is light")
	}
	if order := s.uplinkOrderLocked(time.Now()); len(order) == 0 || order[0] != main.id {
		t.Fatalf("order %v, want the ping (%d) first", order, main.id)
	}
}

// (1.0.7-beta28) Connections the server cannot dial: without the OPENED gate
// their bytes are thrown away and live parts wait; with it they cost nothing.
func TestTelegramUploadSimDoomedDials(t *testing.T) {
	for _, gate := range []bool{false, true} {
		for _, every := range []int{3, 5} {
			const file = 7500 << 10
			r := runTGSimDoomed(t, file, 512<<10, 4, 60<<10, simReply, true, every, gate)
			x := float64(r.sent) / float64(file)
			t.Logf("gate=%-5v doom 1/%d finished=%v time=%5.0fs sent=%5.1f MB (x%.2f) wasted=%.1f MB kills=%d dcReset=%d",
				gate, every, r.finished, r.done.Seconds(), float64(r.sent)/(1<<20), x, float64(r.wasted)/(1<<20), r.kills, r.dcResets)
			if gate && (!r.finished || x > 1.10) {
				t.Errorf("gated, doom 1/%d: finished=%v x%.2f", every, r.finished, x)
			}
		}
	}
}
