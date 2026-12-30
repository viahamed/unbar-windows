package soar

import (
	"context"
	"errors"
	"io"
	"net"
	"os"
	"slices"
	"sync"
	"time"
)

var (
	ErrStreamReset = errors.New("soar: stream reset by peer")
	ErrClosed      = errors.New("soar: closed")
)

// stream is one tunneled connection. All mutable state is guarded by the session mutex.
type stream struct {
	id uint64
	s  *session

	// Send side. sbuf holds bytes [sbase, sbase+len(sbuf)); everything below sbase is acked.
	sbuf  []byte
	sbase uint64
	// Client bulk uplink scheduling (1.0.5-beta41, see uplinkOrderLocked).
	upLastDown      time.Time // when the app last got bytes on this stream (or it opened)
	upSentAtDown    uint64    // upSentHi at the last reply
	upSentHi        uint64    // highest offset put in a packet
	reqAt           time.Time // (1.0.7-beta18) client: first app write since the last reply
	ackedAtDown     uint64    // (beta25) sbase at the last reply
	upWrittenAtDown uint64    // (1.0.7-beta9) send() at the last reply: what the app wrote since is its current request
	upDeferred      bool      // left out of this packet's urgent set
	upHeld          bool      // (1.0.7-beta16) deferred past restPrefetch: gets no bulk bytes
	upPartAt        time.Time // (beta28) when a whole estimated part had been sent since the last reply
	dst             string    // (beta29) the address dialed, for diagnostics
	upFull          bool      // (1.0.5-beta50) granted the full send buffer: last placed in the urgent set; sticky until placed outside it (see deferredSendCap)
	upUrgent        bool      // in the urgent set: writes past the session budget
	upPriority      bool      // (1.1.0) the one stream carrying Psiphon's SSH connection: full send buffer, served first, exempt from the session budget and the Telegram part scheduler
	// (1.1.0 beta20) Pacing-gate direction sample: send()/rcontig()
	// at gateAt, and whether the last sample read as genuine upload
	// (see prioGateLocked).
	gateAt     time.Time
	gateUp     uint64
	gateDown   uint64
	gateUpload bool
	// (1.0.7-beta27) Start offsets of the frames first sent at or above
	// sbase, ascending: how many pieces the server may hold out of order for
	// this stream (hole repair resends up to the next one). Trimmed below sbase on ack.
	pieceStarts []uint64
	holeBase    uint64    // (beta27) sbase when holeAt was set
	holeAt      time.Time // (beta27) when the oldest unacked byte started waiting, or was last repaired
	spending    rangeSet  // ranges to send or retransmit
	sacked      rangeSet  // acked ranges above sbase
	smax        uint64    // the peer's flow-control limit
	sfin        bool      // the app closed its write side
	sfinSent    bool      // a FIN is in flight (pending acks or loss)
	sfinAcked   bool
	saborted    bool // the peer reset our sending; acks and losses for old ranges are moot
	scap        int  // bytes the app may buffer

	// Receive side. rbuf holds contiguous bytes from rread; rooo out-of-order segments by offset.
	rbuf    []byte
	rread   uint64
	rooo    map[uint64][]byte // disjoint out-of-order pieces, by offset
	rgot    rangeSet          // the ranges rooo holds
	rfin    bool
	rfinOff uint64
	rhigh   uint64 // highest offset received
	rwin    uint64 // window size
	rmax    uint64 // limit we last advertised
	rclosed bool   // the app closed its read side; arriving data is discarded

	reset    bool // aborted by either side
	resetErr error

	readCh, writeCh chan struct{}
	dead            chan struct{} // closed when the stream is closed locally or aborted
	deadClosed      bool
	aborted         chan struct{} // closed only on a true abort (reset in both directions)
	opened          chan struct{} // client: closed when the server reports its dial succeeded
	openedClosed    bool
	serving         bool // server: serveStream still owns it; it stays counted until done
	rdl, wdl        deadline

	// Close diagnostics (1.0.5-beta38, client only): when the stream was
	// opened, the first way it began to end (app close, app half-close,
	// peer FIN, peer reset, abort), when, and how many written bytes were
	// still unacked at that moment. closeNote is set by the core before it
	// closes a stream itself (a pipe watchdog), so the record says who did.
	born       time.Time
	endFirst   string
	endAt      time.Time
	endUnacked uint64
	endSent    uint64
	closeNote  string
}

// noteEnd records the first way the stream began to end. Caller holds s.mu.
func (st *stream) noteEnd(kind string) {
	if st.endFirst != "" || !st.s.client {
		return
	}
	if st.closeNote != "" {
		kind += ":" + st.closeNote
	}
	st.endFirst, st.endAt = kind, time.Now()
	st.endSent = st.send()
	st.endUnacked = st.endSent - st.sbase
}

func newStream(s *session, id uint64) *stream {
	return &stream{
		id: id, s: s,
		smax: initialWindow, scap: s.cfg.SendBuffer,
		rwin: s.cfg.StreamWindow, rmax: initialWindow,
		readCh: make(chan struct{}, 1), writeCh: make(chan struct{}, 1), dead: make(chan struct{}), aborted: make(chan struct{}), opened: make(chan struct{}),
		born: time.Now(),
	}
}

// initialWindow is every stream's flow-control limit until the receiver advertises its own.
const initialWindow = 32 << 10

// advertise sends the receive window if it's larger than the initial one. Caller holds s.mu.
func (st *stream) advertise() {
	if st.rwin > st.rmax {
		st.rmax = st.rwin
		st.s.queueCtrl(ctrl{typ: frMaxStream, id: st.id, val: st.rmax})
	}
}

// deferredSendCap (1.0.5-beta49, beta50) is the send buffer of a client
// stream the uplink scheduler has not placed in its urgent set. In the
// beta48 field log Telegram closed upload connections while each still had
// ~0.5 MB queued in a full 512 KiB buffer: parts accepted from the app that
// could not go out in time and were sent again on a new connection. beta49
// capped only streams already held back, but in its field log the first
// three upload connections each took 512 KiB in their first write, before
// the scheduler had seen them, and were reset at 30 s with all of it
// unsent. So since beta50 every client stream starts at 64 KiB (well above
// a light stream's bulkStreamBytes) and gets the full SendBuffer only once
// it is placed in the urgent set (at most urgentMax at a time), which wakes
// its writer (see uplinkOrderLocked). Never cap the served streams: beta46
// held every stream to 128 KiB and each crawled at ~43 KB/s.
const deferredSendCap = 64 << 10

// sendCapLocked is how many bytes the app may buffer on this stream now.
// Caller holds s.mu.
func (st *stream) sendCapLocked() int {
	if st.upPriority {
		return st.scap
	}
	if !st.upFull && !st.upUrgent && st.s != nil && st.s.client {
		return min(st.scap, deferredSendCap)
	}
	return st.scap
}

func signal(ch chan struct{}) {
	select {
	case ch <- struct{}{}:
	default:
	}
}

func (st *stream) rcontig() uint64 { return st.rread + uint64(len(st.rbuf)) }

func (st *stream) send() uint64 { return st.sbase + uint64(len(st.sbuf)) }

// onData handles a STREAM frame. Caller holds s.mu.
func (st *stream) onData(off uint64, data []byte, fin bool) error {
	end := off + uint64(len(data))
	if end > st.rmax {
		return errors.New("soar: peer exceeded stream flow control")
	}
	// A FIN fixes the final size: nothing may arrive beyond it, and it can't fall below data
	// already received (either way Read would never reach EOF).
	if st.rfin && end > st.rfinOff {
		return errors.New("soar: stream data beyond its final size")
	}
	if fin {
		if st.rfin && st.rfinOff != end || end < st.rhigh {
			return errors.New("soar: inconsistent stream FIN")
		}
		st.rfin, st.rfinOff = true, end
		st.noteEnd("peer-fin")
	}
	st.rhigh = max(st.rhigh, end)
	if st.rclosed || st.reset {
		signal(st.readCh)
		return nil
	}
	c := st.rcontig()
	if end <= c {
		if fin {
			signal(st.readCh)
		}
		return nil
	}
	if off > c {
		// Keep only what's new, so storage never exceeds the window however the peer slices it.
		novel := rangeSet{{off, end}}
		for _, g := range st.rgot {
			novel.remove(g.lo, g.hi)
		}
		if st.rooo == nil && len(novel) > 0 {
			st.rooo = make(map[uint64][]byte)
		}
		for _, n := range novel {
			st.rooo[n.lo] = append([]byte(nil), data[n.lo-off:n.hi-off]...)
			st.rgot.add(n.lo, n.hi)
		}
		// Payload is bounded by the window; these bound the bookkeeping, and with it the cost of
		// each insert. Real reordering leaves at most one gap and a few pieces per packet in
		// flight, far fewer than this.
		if len(st.rgot) > maxGaps || len(st.rooo) > maxPieces {
			return errors.New("soar: stream reassembly too fragmented")
		}
		return nil
	}
	st.rbuf = append(st.rbuf, data[c-off:]...)
	for len(st.rgot) > 0 && st.rgot[0].lo <= st.rcontig() {
		c = st.rcontig()
		g := st.rgot[0]
		for o := g.lo; o < g.hi; {
			d := st.rooo[o]
			if len(d) == 0 {
				break // pieces tile rgot; never spin if that invariant breaks
			}
			delete(st.rooo, o)
			if e := o + uint64(len(d)); e > c {
				st.rbuf = append(st.rbuf, d[max(c, o)-o:]...)
				c = e
			}
			o += uint64(len(d))
		}
		st.rgot = st.rgot[1:]
	}
	if len(st.rgot) > 0 {
		st.rgot.trimBelow(st.rcontig())
	}
	signal(st.readCh)
	return nil
}

const (
	maxGaps   = 1024
	maxPieces = 4096
)

// onAcked records that the peer received [lo, hi) and maybe the FIN, and
// returns how far that advanced the contiguously acked base (0 for a
// duplicate or out-of-order ack). Caller holds s.mu.
func (st *stream) onAcked(lo, hi uint64, fin bool) (newly uint64) {
	if st.reset || st.saborted {
		return 0
	}
	st.sacked.add(lo, hi)
	st.spending.remove(lo, hi)
	if base := st.sacked.coveredFrom(st.sbase); base > st.sbase {
		// Newly acknowledged bytes: each stream byte is counted
		// exactly once, when it becomes contiguously acked —
		// a retransmitted range re-acks the same bytes, but
		// sbase only advances over new ground. (1.0.51: the
		// client's true upstream wire counter; see Client.upBytes.)
		newly = base - st.sbase
		st.sbuf = st.sbuf[newly:]
		if len(st.sbuf) == 0 {
			st.sbuf = nil
		}
		st.sbase = base
		st.sacked.trimBelow(base)
		// (1.0.7-beta38) A requeued tail copy can put a range back in spending
		// after part of it was acked out of order; once the base passes it, it
		// must go, or build slices sbuf below sbase (beta37 crash).
		st.spending.trimBelow(base)
		if n := len(st.pieceStarts); n > 0 && st.pieceStarts[0] < base {
			k, _ := slices.BinarySearch(st.pieceStarts, base)
			st.pieceStarts = st.pieceStarts[k:]
		}
		signal(st.writeCh)
		if st.s != nil {
			// (1.0.5-beta35) feed the session upload budget.
			st.s.noteAckedLocked(newly, time.Now())
			if st.s.onAckedBytes != nil {
				st.s.onAckedBytes(newly)
			}
		}
	}
	if fin {
		st.sfinAcked = true
	}
	st.s.maybeRemove(st)
	return newly
}

// onLost requeues [lo, hi) minus whatever has been acked since. Caller holds s.mu.
func (st *stream) onLost(lo, hi uint64, fin bool) {
	if st.reset || st.saborted {
		return
	}
	lo = max(lo, st.sbase)
	if lo < hi {
		st.spending.add(lo, hi)
		for _, a := range st.sacked {
			st.spending.remove(a.lo, a.hi)
		}
	}
	if fin && !st.sfinAcked {
		st.sfinSent = false
	}
}

// preOpenedBytes (1.0.7-beta28) is how much of a client stream may go up
// before the server's OPENED says its dial to the destination succeeded. The
// server dials only when the stream arrives and gives up after up to 30 s;
// until then everything sent is thrown away. In the beta27 field log every
// Telegram connection to [2001:67c:4e8:f004::a]:5222 (unreachable from the
// server over IPv6) got 0.5 MB of upload before the server's reset at ~30 s,
// while it held a place in the urgent set that live connections needed. 16 KiB
// keeps a light request (a handshake, an API call) at full speed.
const preOpenedBytes = 16 << 10

// wantsSend reports whether the stream has something sendable now. Caller holds s.mu.
func (st *stream) wantsSend() bool {
	if st.reset || st.saborted {
		return false
	}
	if len(st.spending) > 0 && st.spending[0].lo < st.smax {
		// (1.0.7-beta28) Nothing past the first preOpenedBytes until the server
		// reports its dial succeeded.
		if st.s != nil && st.s.client && !st.openedClosed && st.spending[0].lo >= preOpenedBytes {
			return false
		}
		return true
	}
	return st.sfin && !st.sfinSent && !st.sfinAcked && len(st.spending) == 0
}

// doneSending: every byte and the FIN are acked (a FIN can be acked before earlier lost data),
// or sending was aborted.
func (st *stream) doneSending() bool {
	return st.reset || st.saborted || (st.sfin && st.sfinAcked && len(st.sbuf) == 0 && len(st.spending) == 0)
}

func (st *stream) doneReceiving() bool {
	return st.reset || st.rclosed || (st.rfin && st.rread == st.rfinOff)
}

func (st *stream) abort(err error) {
	if err != nil {
		st.noteEnd("abort:" + err.Error())
	} else {
		st.noteEnd("abort")
	}
	if !st.reset {
		close(st.aborted)
	}
	st.reset, st.resetErr = true, err
	st.sbuf, st.spending, st.sacked = nil, nil, nil
	st.rooo, st.rgot = nil, nil
	st.kill()
}

// kill wakes every blocked Read and Write for good. Caller holds s.mu.
func (st *stream) kill() {
	if !st.deadClosed {
		st.deadClosed = true
		close(st.dead)
	}
	signal(st.readCh)
	signal(st.writeCh)
}

// waitOpened blocks until the server reports the stream's destination dial succeeded, the
// stream is aborted (the dial failed), or ctx ends.
func (c *Conn) waitOpened(ctx context.Context) error {
	st := c.st
	select {
	case <-st.opened:
		return nil
	case <-st.aborted:
		st.s.mu.Lock()
		err := st.resetErr
		st.s.mu.Unlock()
		return err
	case <-st.s.done:
		return ErrClosed
	case <-ctx.Done():
		return ctx.Err()
	}
}

// Conn wraps a stream as a net.Conn.
type Conn struct {
	st     *stream
	local  net.Addr
	remote net.Addr
}

func (c *Conn) Read(p []byte) (int, error) {
	st, s := c.st, c.st.s
	for {
		if st.rdl.expired() {
			return 0, os.ErrDeadlineExceeded
		}
		s.mu.Lock()
		if len(st.rbuf) > 0 {
			n := copy(p, st.rbuf)
			st.rbuf = st.rbuf[n:]
			if len(st.rbuf) == 0 {
				st.rbuf = nil
			}
			st.rread += uint64(n)
			// Re-advertise once half the window has been consumed. Limits only ever grow: the
			// peer keeps whatever it was granted before. (1.1.0) The priority
			// (Psiphon carrier) stream re-advertises every 128 KiB instead:
			// with a multi-MiB window the half-window quantum is a
			// stop-and-wait credit edge — the server sends a burst, then
			// waits seconds for the grant to cross the DNS tunnel, so the
			// download sawtooths burst/zero (beta19 field log). Small
			// frequent grants ride the ctrl queue first and keep the
			// credit clock steady.
			grant := false
			threshold := st.rwin / 2
			if st.upPriority {
				threshold = min(threshold, 128<<10)
			}
			if limit := st.rread + st.rwin; limit > st.rmax && limit-st.rmax >= threshold && !st.rfin {
				st.rmax = limit
				s.queueCtrl(ctrl{typ: frMaxStream, id: st.id, val: limit})
				grant = true
			}
			// Wakeups coalesce: pass one on to any other blocked reader if more is readable.
			if len(st.rbuf) > 0 || st.rfin && st.rread == st.rfinOff {
				signal(st.readCh)
			}
			s.maybeRemove(st)
			s.mu.Unlock()
			if grant {
				s.wake()
			}
			return n, nil
		}
		if st.rfin && st.rread == st.rfinOff {
			signal(st.readCh)
			s.maybeRemove(st)
			s.mu.Unlock()
			return 0, io.EOF
		}
		if st.reset {
			err := st.resetErr
			s.mu.Unlock()
			return 0, err
		}
		if st.rclosed || st.deadClosed {
			// A dead stream with nothing left to read ends here rather than spinning on dead.
			s.mu.Unlock()
			return 0, net.ErrClosed
		}
		s.mu.Unlock()
		if err := st.rdl.wait(st.readCh, s.done, st.dead); err != nil {
			return 0, err
		}
	}
}

func (c *Conn) Write(p []byte) (int, error) {
	st, s := c.st, c.st.s
	written := 0
	for written < len(p) {
		if st.wdl.expired() {
			return written, os.ErrDeadlineExceeded
		}
		s.mu.Lock()
		if st.reset {
			err := st.resetErr
			s.mu.Unlock()
			return written, err
		}
		if st.sfin || st.deadClosed {
			s.mu.Unlock()
			return written, net.ErrClosed
		}
		room := st.sendCapLocked() - len(st.sbuf)
		// (1.0.5-beta35) session-wide upload budget: see upBudgetLocked.
		// A stream with nothing buffered may always write
		// upBudgetFreeFirst, so a new connection's first request never
		// waits behind a bulk upload.
		// (1.0.5-beta42) Only a light stream gets the free first write; an
		// urgent bulk stream (see uplinkOrderLocked) skips the budget.
		// (1.0.7-beta9) A long-lived stream asking something small since its
		// last reply (Telegram's main connection) keeps the free first write.
		bulk := s.client && st.send() >= bulkStreamBytes && st.send()-st.upWrittenAtDown >= bulkStreamBytes
		if budget := s.upBudgetLocked(); budget > 0 && room > 0 && !st.upPriority && !(bulk && st.upUrgent) {
			// Urgent streams' bytes don't count against the others, so
			// the rest keep a budget's worth moving (work-conserving).
			left := budget - s.upBufferedNonUrgentLocked()
			if len(st.sbuf) == 0 && !bulk {
				left = max(left, upBudgetFreeFirst)
			}
			if left <= 0 {
				if s.budgetWaiters == nil {
					s.budgetWaiters = make(map[*stream]struct{})
				}
				s.budgetWaiters[st] = struct{}{}
				room = 0
			} else {
				room = min(room, left)
			}
		}
		if budget := s.upBudgetLocked(); budget > 0 && room > 0 && !st.upPriority && bulk && st.upUrgent {
			// (1.0.7-beta7) An urgent stream skips the budget, but the urgent
			// set rotates and a stream keeps what it buffered while urgent, so
			// bound the whole session: at most urgentMax full send buffers plus
			// the budget, however often the set turns over (beta5/6 field logs:
			// ~5 MB taken from the app in 20 s while ~0.14 MB went out).
			// (1.0.7-beta8) and the urgent share is itself capped at
			// upUrgentSeconds of the measured ack rate: at ~70 KB/s the
			// beta7 bound (2 x 512 KiB + budget) was 20-35 s of queue, past
			// Telegram's 25 s timer, so every part went up about twice
			// (beta7 field test: 3.7 MB file, 9.2 MB to Telegram over v4).
			left := s.upUrgentCapLocked(st.scap) + budget - s.upBufferedLocked()
			if left <= 0 {
				if s.budgetWaiters == nil {
					s.budgetWaiters = make(map[*stream]struct{})
				}
				s.budgetWaiters[st] = struct{}{}
				room = 0
			} else {
				room = min(room, left)
			}
		}
		if room > 0 {
			n := min(room, len(p)-written)
			start := st.send()
			if s.client && st.reqAt.IsZero() {
				st.reqAt = time.Now() // (1.0.7-beta18) request->reply latency start
			}
			st.sbuf = append(st.sbuf, p[written:written+n]...)
			st.spending.add(start, start+uint64(n))
			written += n
			if written == len(p) && len(st.sbuf) < st.sendCapLocked() {
				signal(st.writeCh) // room left: pass the wakeup on to another writer
			}
			s.mu.Unlock()
			s.wake()
			continue
		}
		s.mu.Unlock()
		if err := st.wdl.wait(st.writeCh, s.done, st.dead); err != nil {
			return written, err
		}
	}
	return written, nil
}

// CloseWrite sends a FIN: the peer reads EOF after the data written so far.
func (c *Conn) CloseWrite() error {
	s := c.st.s
	s.mu.Lock()
	c.st.noteEnd("app-closew")
	c.st.sfin = true
	s.mu.Unlock()
	s.wake()
	return nil
}

// Close closes both directions. Data already written is still delivered.
func (c *Conn) Close() error {
	st, s := c.st, c.st.s
	s.mu.Lock()
	st.noteEnd("app-close")
	st.sfin = true
	if !st.doneReceiving() {
		st.rclosed = true
		st.rbuf, st.rooo, st.rgot = nil, nil, nil
		// Ask the peer to stop sending, but only once our FIN is acknowledged: a RESET before
		// the peer has the FIN aborts the stream there, and data already written would be lost.
		// An empty sbuf only means the data was acked, not the FIN. Until then the FIN goes
		// out, and maybeRemove sends the RESET when the stream is done.
		if st.doneSending() {
			s.queueCtrl(ctrl{typ: frReset, id: st.id})
			st.abort(net.ErrClosed)
		}
	}
	s.maybeRemove(st)
	st.kill()
	s.mu.Unlock()
	s.wake()
	return nil
}

// AckedBytes is how many bytes written to this connection the peer has
// acknowledged (contiguously, each byte once). (1.0.5-beta35) The SOCKS
// pipe watchdog reads it as upload progress: a Write blocked on a full
// send buffer is not idle while its earlier bytes are still being acked.
// AbortBacklog (1.0.5-beta47) ends the stream at once, dropping every byte
// not yet acknowledged, when at least min such bytes are still held. It is
// for an app that has closed a connection whose pending data no longer
// matters (Telegram resends an unanswered part on a new connection), so the
// tunnel stops spending the uplink on it. It reports whether it aborted;
// with less backlog the caller closes as usual.
func (c *Conn) AbortBacklog(min int) bool {
	st, s := c.st, c.st.s
	s.mu.Lock()
	if st.reset || len(st.sbuf) < min {
		s.mu.Unlock()
		return false
	}
	st.noteEnd("app-abort")
	s.queueCtrl(ctrl{typ: frReset, id: st.id})
	st.abort(net.ErrClosed)
	s.maybeRemove(st)
	s.mu.Unlock()
	s.wake()
	return true
}

// SetCloseNote (1.0.5-beta38) tags the stream's close record with who is
// about to close it (for example "wd-stall"), when the caller is not the app.
func (c *Conn) SetCloseNote(note string) {
	s := c.st.s
	s.mu.Lock()
	if c.st.closeNote == "" {
		c.st.closeNote = note
	}
	s.mu.Unlock()
}

// SetUplinkPriority (1.1.0) marks this stream as the single carrier
// of Psiphon's SSH connection. Every app connection through Psiphon
// is multiplexed inside it, so the Telegram-shaped uplink scheduler
// must not treat it as one bulk upload among many: it gets the full
// send buffer at once (not the 64 KiB deferred cap), is served
// first in uplinkOrderLocked, and writes past the session upload
// budget (its own SendBuffer still bounds the queue). Without this
// the permanent stream sat under the 64 KiB cap whenever the
// scheduler had not placed it in the urgent set, throttling all
// Psiphon upload to that cap over the DNS-tunnel RTT while a plain
// tunnel stream ran at full speed. Client only; a no-op on the
// server side, where no stream is ever marked.
// priorityRecvWindow is the priority stream's receive window.
const priorityRecvWindow = 2 << 20

func (c *Conn) SetUplinkPriority() {
	s := c.st.s
	s.mu.Lock()
	c.st.upPriority = true
	// Download: without Psiphon many parallel streams each carry
	// a StreamWindow of credit; through Psiphon this one stream
	// carries them all, so its receive window is raised to keep
	// the aggregate credit comparable. 2 MiB, not the 4 MiB first
	// shipped: at the observed ~150 KB/s and 1-3 s RTT the BDP is
	// ~150-450 KB, so 4 MiB only deepened the out-of-order backlog
	// behind a lost answer — a longer zero, then a bigger burst
	// when the hole filled (beta19). Memory is only buffered as
	// data actually arrives.
	if c.st.rwin < priorityRecvWindow {
		c.st.rwin = priorityRecvWindow
		c.st.advertise()
	}
	c.st.upFull = true
	c.st.upUrgent = true
	c.st.upDeferred, c.st.upHeld = false, false
	if _, blocked := s.budgetWaiters[c.st]; blocked {
		delete(s.budgetWaiters, c.st)
		signal(c.st.writeCh)
	} else {
		signal(c.st.writeCh)
	}
	s.mu.Unlock()
	s.wake()
}

// UplinkQueued (1.0.5-beta39, beta41) reports whether the stream has bytes
// ready to send that the uplink scheduler is holding behind more urgent ones
// (see uplinkOrderLocked). Its silence is the tunnel's queue, not the
// destination, so a reaper should not judge it. A stream held by the peer's
// flow control is not queued.
func (c *Conn) UplinkQueued() bool {
	s := c.st.s
	s.mu.Lock()
	defer s.mu.Unlock()
	st := c.st
	_, blocked := s.budgetWaiters[st]
	return s.client && st.upDeferred && st.send() >= bulkStreamBytes && (st.wantsSend() || blocked)
}

func (c *Conn) AckedBytes() uint64 {
	s := c.st.s
	s.mu.Lock()
	defer s.mu.Unlock()
	return c.st.sbase
}

func (c *Conn) LocalAddr() net.Addr  { return c.local }
func (c *Conn) RemoteAddr() net.Addr { return c.remote }

func (c *Conn) SetDeadline(t time.Time) error {
	c.st.rdl.set(t)
	c.st.wdl.set(t)
	return nil
}

func (c *Conn) SetReadDeadline(t time.Time) error {
	c.st.rdl.set(t)
	return nil
}

func (c *Conn) SetWriteDeadline(t time.Time) error {
	c.st.wdl.set(t)
	return nil
}

// deadline is a settable deadline for blocking waits. Changing it wakes every waiter (by closing
// changed), so each re-reads the new value.
type deadline struct {
	mu      sync.Mutex
	t       time.Time
	changed chan struct{}
}

func (d *deadline) set(t time.Time) {
	d.mu.Lock()
	d.t = t
	if d.changed != nil {
		close(d.changed)
	}
	d.changed = make(chan struct{})
	d.mu.Unlock()
}

func (d *deadline) expired() bool {
	d.mu.Lock()
	defer d.mu.Unlock()
	return !d.t.IsZero() && !time.Now().Before(d.t)
}

// wait blocks until ch is signaled, the deadline passes, or done closes. When dead closes it
// returns nil, so the caller rechecks the stream's state and reports why.
func (d *deadline) wait(ch, done, dead <-chan struct{}) error {
	d.mu.Lock()
	t := d.t
	if d.changed == nil {
		d.changed = make(chan struct{})
	}
	changed := d.changed
	d.mu.Unlock()
	var timeout <-chan time.Time
	if !t.IsZero() {
		dur := time.Until(t)
		if dur <= 0 {
			return os.ErrDeadlineExceeded
		}
		timer := time.NewTimer(dur)
		defer timer.Stop()
		timeout = timer.C
	}
	select {
	case <-ch:
		return nil
	case <-dead:
		return nil
	case <-changed:
		return nil
	case <-done:
		return ErrClosed
	case <-timeout:
		return os.ErrDeadlineExceeded
	}
}
