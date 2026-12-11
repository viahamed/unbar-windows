package soar

import (
	"cmp"
	"errors"
	"fmt"
	"slices"
	"strings"
	"sync"
	"time"
)

// streamConfig bounds per-stream memory.
type streamConfig struct {
	StreamWindow uint64 // receive window per stream
	SendBuffer   int    // bytes the app may buffer per stream
	MaxStreams   int
	// UpBudgetMin/UpBudgetMax (1.0.5-beta35) bound the session-wide budget
	// for unacked upstream bytes across ALL streams. 0 disables the budget
	// (server sessions, tests). See session.upBudgetLocked.
	UpBudgetMin int
	UpBudgetMax int
}

// ctrl is a retransmittable control frame.
type ctrl struct {
	typ byte
	id  uint64
	val uint64
}

func (c ctrl) appendTo(b []byte) []byte {
	b = append(b, c.typ)
	switch c.typ {
	case frClose:
		return appendVarint(b, c.val)
	default:
		b = appendVarint(b, c.id)
		return appendVarint(b, c.val)
	}
}

type sentRange struct {
	id     uint64
	lo, hi uint64
	fin    bool
}

type sentPkt struct {
	pn      uint64
	at      time.Time
	streams []sentRange
	ctrls   []ctrl
	ack     rangeSet // ack ranges this packet conveyed
	lost    []uint64 // lost pns this packet reported
	replyTo uint64   // server: the upstream pn this packet answered
	// lossFloor is the minimum age before this packet may be declared lost (client
	// only: its own path's RTO at send time). Zero means no floor, as on the server side.
	lossFloor time.Duration
}

// session is the transport-independent half of a tunnel endpoint: streams, packet numbers,
// acknowledgement and retransmission. The client and server drive it with their own carriers.
type session struct {
	mu     sync.Mutex
	cfg    streamConfig
	client bool
	seal   *packetCipher
	open   *packetCipher

	nextPN uint64
	sent   map[uint64]*sentPkt
	ackRTT time.Duration // server: smoothed time from sending a packet to its ack
	// lostSent: server: when each packet declared lost was sent, so a late ack of one still
	// yields an RTT sample. Kept for lateAckWindow.
	lostSent map[uint64]time.Time

	recvd       rangeSet // peer pns received, for dedup (trimmed below a window)
	largestRecv uint64
	haveRecv    bool
	toAck       rangeSet // client: downstream pns the server hasn't been told about
	lostQ       []uint64 // client: upstream pns to report lost
	replyOf     map[uint64]uint64
	rxData      bool // the last received packet carried stream or control frames

	streams      map[uint64]*stream
	progress     map[uint64]streamProgress // bytes transferred + last progress per stream, for the idle close
	peerNext     uint64                    // server: one past the highest stream id the client has used
	peerGaps     rangeSet                  // server: ids below peerNext not yet opened (reordered opens)
	nextStreamID uint64
	rr           []uint64  // stream ids in round-robin order
	upParts      []uint64  // client: recent bytes sent between replies on bulk streams (1.0.5-beta41)
	upRate       float64   // client: smoothed bulk uplink rate, bytes/s
	upWinStart   time.Time // client: start of the current upRate sample
	upWinBytes   int       // client: bulk bytes built in the current sample
	closeLog     []string  // client: recent stream close records (1.0.5-beta38), capped
	closeDropped int       // client: records dropped because closeLog was full
	ctrlQ        []ctrl

	closed   bool
	closeErr error
	done     chan struct{}

	wakeFn   func()
	acceptFn func(*stream) bool // server: a new stream arrived; false refuses it
	// streamGone: a stream the peer opened left the session.
	streamGone func()
	// onLostUnknown: the client reported an upstream pn lost that has no recorded reply.
	onLostUnknown func(up uint64)
	// onAckedBytes: client-only hook, called (with s.mu held) with the
	// number of stream bytes newly acknowledged contiguously. The
	// client sets it to count true upstream wire bytes — each byte
	// once, on ack, so retransmissions never inflate it (unlike the
	// countingConn totals in core, which count bytes handed to the
	// stream). Server sessions leave it nil. It must be lock-free:
	// an atomic add only, never a lock. (1.0.51)
	onAckedBytes func(n uint64)

	// (1.0.5-beta35) Session-wide upstream budget, guarded by mu. The
	// per-stream SendBuffer (64 KiB) alone let 30-40 upload streams queue
	// ~2 MB of unacked data behind a ~55 KB/s DNS drain (beta32 field log:
	// Go up - wireUp ~2 MB, ~37 s of queueing), past the pipe grace: the
	// app thought its bytes were sent, the watchdog killed the conn, and
	// Telegram re-sent the whole part. The budget caps total buffered
	// upstream at ~upBudgetSeconds of the measured ack rate, so the
	// backpressure reaches the app (via hev and lwIP) instead of piling up
	// here. ackRate is an EWMA in bytes/s of newly acked stream bytes.
	ackBucket     uint64
	ackT0         time.Time
	ackRate       float64
	budgetWaiters map[*stream]struct{}
}

// upBudgetSeconds is how many seconds of the measured ack rate the
// session may hold unacked upstream. 3 s keeps the drain fed (the DNS
// window, not the buffer, is the bottleneck) while bounding queueing
// delay far below the pipe grace (10-30 s). (1.0.5-beta35)
const upBudgetSeconds = 3.0

// upBudgetFreeFirst is what a stream with an empty send buffer may always
// write, budget or not: a new connection's request (TLS hello, HTTP GET)
// must never wait behind a bulk upload. (1.0.5-beta35)
const upBudgetFreeFirst = 16 << 10

// upBudgetLocked is the current session-wide budget for unacked upstream
// bytes, or 0 when the budget is disabled. Caller holds s.mu.
func (s *session) upBudgetLocked() int {
	if s.cfg.UpBudgetMax <= 0 {
		return 0
	}
	if s.ackRate <= 0 {
		return s.cfg.UpBudgetMax
	}
	b := int(s.ackRate * upBudgetSeconds)
	return max(s.cfg.UpBudgetMin, min(b, s.cfg.UpBudgetMax))
}

// upBufferedLocked is the unacked upstream bytes buffered across all
// streams. At most MaxStreams entries, so a sum per Write is cheap.
// Caller holds s.mu.
func (s *session) upBufferedLocked() int {
	n := 0
	for _, st := range s.streams {
		n += len(st.sbuf)
	}
	return n
}

// upBufferedNonUrgentLocked is upBufferedLocked without the urgent bulk
// streams, which write past the budget (1.0.5-beta42). Caller holds s.mu.
func (s *session) upBufferedNonUrgentLocked() int {
	n := 0
	for _, st := range s.streams {
		if !st.upUrgent {
			n += len(st.sbuf)
		}
	}
	return n
}

// noteAckedLocked folds newly acked upstream bytes into the ack-rate EWMA
// (one sample per >=1 s) and wakes every writer blocked on the budget.
// Caller holds s.mu.
func (s *session) noteAckedLocked(n uint64, now time.Time) {
	if s.cfg.UpBudgetMax > 0 {
		if s.ackT0.IsZero() {
			s.ackT0 = now
		}
		s.ackBucket += n
		if el := now.Sub(s.ackT0); el >= time.Second {
			rate := float64(s.ackBucket) / el.Seconds()
			if s.ackRate <= 0 {
				s.ackRate = rate
			} else {
				s.ackRate = 0.7*s.ackRate + 0.3*rate
			}
			s.ackBucket, s.ackT0 = 0, now
		}
	}
	s.wakeBudgetWaitersLocked()
}

// wakeBudgetWaitersLocked signals every stream whose writer is blocked on
// the session budget. Caller holds s.mu.
func (s *session) wakeBudgetWaitersLocked() {
	for st := range s.budgetWaiters {
		signal(st.writeCh)
	}
	clear(s.budgetWaiters)
}

// streamProgress tracks a stream's transfer for the idle close: bytes delivered
// in either direction, and when the last byte moved. The stream itself lives in
// stream.go, so the session keeps this alongside its stream table.
type streamProgress struct {
	bytes uint64
	last  time.Time
}

func newSession(client bool, cfg streamConfig, seal, open *packetCipher) *session {
	return &session{
		cfg: cfg, client: client, seal: seal, open: open,
		sent: make(map[uint64]*sentPkt), replyOf: make(map[uint64]uint64), lostSent: make(map[uint64]time.Time),
		streams: make(map[uint64]*stream), progress: make(map[uint64]streamProgress), done: make(chan struct{}),
	}
}

func (s *session) wake() {
	if s.wakeFn != nil {
		s.wakeFn()
	}
}

// queueCtrl queues a control frame. Caller holds s.mu.
func (s *session) queueCtrl(c ctrl) {
	if c.typ == frMaxStream {
		for i, q := range s.ctrlQ {
			if q.typ == frMaxStream && q.id == c.id {
				s.ctrlQ[i].val = max(q.val, c.val)
				return
			}
		}
	}
	// The same frame already waiting (a second RESET or OPENED for a stream) adds nothing.
	if slices.Contains(s.ctrlQ, c) {
		return
	}
	// Callers update their state as if the frame will go out (a read raises rmax before its
	// MAX_STREAM_DATA), so dropping one would stall a stream for good. Legitimate traffic stays
	// far below the cap: grants coalesce per stream, and each stream has one OPENED and one RESET
	// at most. Only a misbehaving peer fills it (say, opening stream after stream past the limit,
	// each refused with a RESET), so end the session.
	if len(s.ctrlQ) >= maxCtrlQueue {
		s.closeLocked(errors.New("soar: control frame queue overflow"))
		return
	}
	s.ctrlQ = append(s.ctrlQ, c)
}

const (
	maxCtrlQueue = 1024
	// maxStreamsCap caps MaxStreams, client and server alike. A stream queues at most three
	// control frames (a window grant, OPENED, RESET), so this many streams fit the control
	// queue with room to spare, and only a misbehaving peer can overflow it.
	maxStreamsCap = maxCtrlQueue / 4
	replayWindow  = 1 << 14
	// idleStreamTimeout bounds how long a stream may sit without transferring a byte
	// before the session aborts it: a dial the peer never answers holds its slot — and
	// its share of MaxStreams — forever, so stalled streams pile up until no new
	// stream can open. Streams that transferred any bytes are never closed for idleness.
	idleStreamTimeout = 120 * time.Second
)

// openStream creates a client stream. Caller holds s.mu.
func (s *session) openStream() (*stream, error) {
	if s.closed {
		return nil, s.closeErr
	}
	if len(s.streams) >= s.cfg.MaxStreams {
		return nil, errors.New("soar: too many streams")
	}
	st := newStream(s, s.nextStreamID)
	s.nextStreamID++
	st.advertise()
	// Advertising can overflow the control queue and end the session.
	if s.closed {
		return nil, s.closeErr
	}
	s.streams[st.id] = st
	s.progress[st.id] = streamProgress{last: time.Now()}
	st.upLastDown = time.Now() // the app's receive timer starts at connect
	s.rr = append(s.rr, st.id)
	return st, nil
}

// maybeRemove forgets a stream once both directions are finished. Caller holds s.mu.
func (s *session) maybeRemove(st *stream) {
	if _, ok := s.streams[st.id]; !ok || st.serving || !st.doneSending() || !st.doneReceiving() {
		return
	}
	if st.rclosed && !st.rfin && !st.reset {
		// We stopped reading before the peer finished: tell it to stop sending.
		s.queueCtrl(ctrl{typ: frReset, id: st.id})
		// That can overflow the control queue and end the session, which already removed
		// every stream and gave back its slot: don't give this one back twice.
		if _, ok := s.streams[st.id]; !ok {
			return
		}
	}
	delete(s.streams, st.id)
	s.logCloseLocked(st)
	delete(s.progress, st.id)
	delete(s.budgetWaiters, st)
	s.wakeBudgetWaitersLocked()
	if !s.client && s.streamGone != nil {
		s.streamGone()
	}
	if i := slices.Index(s.rr, st.id); i >= 0 {
		s.rr = slices.Delete(s.rr, i, i+1)
	}
}

// closeLogCap bounds the client's stream close records between drains.
const closeLogCap = 64

// logCloseLocked appends a close record for a client stream that moved a
// bulk upload (at least bulkStreamBytes written) or ended by an abort or
// reset, so the in-app log shows how each upload connection ended: its age,
// bytes written/acked/received, the first way it began to end and when, and
// how much was still unacked then. Caller holds s.mu.
func (s *session) logCloseLocked(st *stream) {
	if !s.client {
		return
	}
	up := max(st.endSent, st.send())
	aborted := strings.HasPrefix(st.endFirst, "abort")
	if up < bulkStreamBytes && !aborted {
		return
	}
	now := time.Now()
	first, firstAt := st.endFirst, 0.0
	if first == "" {
		first = "none"
	} else {
		firstAt = st.endAt.Sub(st.born).Seconds()
	}
	rec := fmt.Sprintf("id=%d age=%.1fs up=%d acked=%d down=%d first=%s@%.1fs unacked=%d",
		st.id, now.Sub(st.born).Seconds(), up, st.sbase, st.rread+uint64(len(st.rbuf)), first, firstAt, st.endUnacked)
	if len(s.closeLog) >= closeLogCap {
		s.closeLog = s.closeLog[1:]
		s.closeDropped++
	}
	s.closeLog = append(s.closeLog, rec)
}

// drainCloseLog returns and clears the close records, with how many were
// dropped since the last drain.
func (s *session) drainCloseLog() ([]string, int) {
	s.mu.Lock()
	defer s.mu.Unlock()
	out, dropped := s.closeLog, s.closeDropped
	s.closeLog, s.closeDropped = nil, 0
	return out, dropped
}

// noteProgress records n bytes transferred on a stream, at now. Streams already
// gone (an ack can finish one inside onAcked) record nothing, so no entry outlives
// its stream. Caller holds s.mu.
func (s *session) noteProgress(id uint64, n uint64, now time.Time) {
	if _, ok := s.streams[id]; !ok {
		return
	}
	p := s.progress[id]
	p.bytes += n
	p.last = now
	s.progress[id] = p
}

var errIdleStream = errors.New("soar: stream idle")

// closeIdleStreams aborts streams that have transferred no bytes and made no
// progress for idleStreamTimeout, freeing their slots: the same abort the peer's
// RESET or a session close uses, followed by the usual removal. Streams that
// transferred any bytes are never closed here, however slowly they move. A stream
// still being served on the server stays counted until its handler finishes (see
// maybeRemove), but it is aborted all the same. Caller holds s.mu.
func (s *session) closeIdleStreams(now time.Time) {
	for id, st := range s.streams {
		p := s.progress[id]
		if p.bytes > 0 || now.Sub(p.last) < idleStreamTimeout {
			continue
		}
		st.abort(errIdleStream)
		s.maybeRemove(st)
	}
}

func (s *session) close(err error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.closeLocked(err)
}

func (s *session) closeLocked(err error) {
	if s.closed {
		return
	}
	s.closed, s.closeErr = true, err
	for id, st := range s.streams {
		st.abort(err)
		delete(s.streams, id)
		if !s.client && s.streamGone != nil {
			s.streamGone()
		}
	}
	clear(s.progress)
	close(s.done)
}

// decodePN expands a truncated 16-bit packet number (RFC 9000 §A.3).
func decodePN(largest uint64, have bool, trunc uint16) uint64 {
	expected := uint64(0)
	if have {
		expected = largest + 1
	}
	const win, hwin, mask = 1 << 16, 1 << 15, 1<<16 - 1
	cand := expected&^mask | uint64(trunc)
	switch {
	case cand+hwin <= expected && cand < 1<<62-win:
		return cand + win
	case cand > expected+hwin && cand >= win:
		return cand - win
	}
	return cand
}

// receive processes an authenticated packet's frames. It reports whether the packet was new.
// Caller holds s.mu.
func (s *session) receive(pn uint64, frames []byte, now time.Time) (bool, error) {
	// recvd only remembers the last replayWindow pns, so anything older is refused outright.
	if s.recvd.contains(pn) || (s.haveRecv && pn+replayWindow < s.largestRecv) {
		// A duplicate (a resolver's retry) isn't reapplied, but its frames still say whether it
		// carried data, which decides whether the server may hold it (SPEC §7.2).
		parseFrames(frames, func(f *frame) error {
			if f.typ != frAck && f.typ != frLost && f.typ != frPing {
				s.rxData = true
			}
			return nil
		})
		return false, nil
	}
	s.recvd.add(pn, pn+1)
	if !s.haveRecv || pn > s.largestRecv {
		s.largestRecv, s.haveRecv = pn, true
	}
	if s.largestRecv > replayWindow {
		s.recvd.trimBelow(s.largestRecv - replayWindow)
	}
	eliciting := false
	err := parseFrames(frames, func(f *frame) error {
		if f.typ != frAck && f.typ != frLost {
			eliciting = true
		}
		if f.typ != frAck && f.typ != frLost && f.typ != frPing {
			s.rxData = true
		}
		switch {
		case f.typ == frPing:
		case f.typ == frAck:
			s.onAck(f.ranges, now)
		case f.typ == frLost:
			for _, up := range f.lost {
				if down, ok := s.replyOf[up]; ok {
					delete(s.replyOf, up)
					s.declareLost(down)
				} else if s.onLostUnknown != nil {
					s.onLostUnknown(up)
				}
			}
		case f.typ == frReset:
			if st := s.streams[f.id]; st != nil {
				// The peer stopped: abort our sending; keep data it already delivered readable.
				if st.rfin && st.rcontig() == st.rfinOff {
					st.sbuf, st.spending, st.sacked = nil, nil, nil
					st.sfin, st.saborted = true, true
					st.kill() // ends any pending dial (see serveStream); buffered data stays readable
				} else {
					st.abort(ErrStreamReset)
				}
				s.maybeRemove(st)
			}
		case f.typ == frMaxStream:
			if st := s.peerStream(f.id); st != nil && f.val > st.smax {
				st.smax = f.val
			}
		case f.typ == frOpened:
			if st := s.streams[f.id]; st != nil && s.client && !st.openedClosed {
				st.openedClosed = true
				close(st.opened)
			}
		case f.typ == frClose:
			s.closeLocked(fmt.Errorf("soar: session closed by peer (code %d)", f.val))
		case f.typ&0xF8 == frStream:
			st := s.peerStream(f.id)
			if st == nil {
				return nil
			}
			before := st.rcontig()
			if err := st.onData(f.off, f.data, f.fin); err != nil {
				return err
			}
			if st.rcontig() > before {
				s.noteDownLocked(st, now)
			}
			if len(f.data) > 0 {
				s.noteProgress(st.id, uint64(len(f.data)), now)
			}
			s.maybeRemove(st)
		}
		return nil
	})
	// Ack only packets that carry something (RFC 9000 §13.2.1): acking an empty answer to an idle
	// poll would need a query, whose empty answer would need an ack, and polling would never stop.
	if s.client && eliciting {
		s.toAck.add(pn, pn+1)
		if len(s.toAck) > maxAckRanges {
			s.toAck = s.toAck[len(s.toAck)-maxAckRanges:]
		}
	}
	return true, err
}

// peerStream returns stream id, accepting it if the peer is opening it. Caller holds s.mu.
func (s *session) peerStream(id uint64) *stream {
	if st := s.streams[id]; st != nil {
		return st
	}
	// A closed session already released its streams; accepting more would leak their accounting.
	if s.closed {
		return nil
	}
	// Clients open ids in order, so a window around the highest seen bounds what we track: an id
	// below it opens only if it was skipped (its first packet arrived late), else it's closed.
	if s.client || id >= s.peerNext+uint64(s.cfg.MaxStreams) {
		return nil
	}
	if id < s.peerNext {
		if !s.peerGaps.contains(id) {
			return nil
		}
		s.peerGaps.remove(id, id+1)
	} else {
		s.peerGaps.add(s.peerNext, id)
		s.peerNext = id + 1
		if floor := s.peerNext - min(s.peerNext, 2*uint64(s.cfg.MaxStreams)); floor > 0 {
			s.peerGaps.trimBelow(floor)
		}
	}
	if len(s.streams) >= s.cfg.MaxStreams {
		s.queueCtrl(ctrl{typ: frReset, id: id})
		return nil
	}
	if s.acceptFn != nil && !s.acceptFn(nil) {
		s.queueCtrl(ctrl{typ: frReset, id: id})
		return nil
	}
	st := newStream(s, id)
	st.advertise()
	// Advertising can overflow the control queue and end the session. The slot acceptFn
	// reserved above isn't owned by any stream yet: give it back.
	if s.closed {
		if s.streamGone != nil {
			s.streamGone()
		}
		return nil
	}
	s.streams[id] = st
	s.progress[id] = streamProgress{last: time.Now()}
	s.rr = append(s.rr, id)
	if s.acceptFn != nil {
		s.acceptFn(st)
	}
	return st
}

// onAck handles the client's acknowledgement of downstream packets, then declares lost any packet
// that three later-sent packets overtook by more than 9/8 of the ack RTT (RFC 9002 §6.1).
// Caller holds s.mu.
func (s *session) onAck(rs rangeSet, now time.Time) {
	var largest uint64
	newly := false
	for pn, p := range s.sent {
		if rs.contains(pn) {
			s.sampleAckRTT(now.Sub(p.at))
			largest = max(largest, pn)
			newly = true
			s.acked(p)
		}
	}
	// A packet declared lost may still be acked. Its data went out again under a new pn, so the
	// ack can only be for this send, and without the sample a path whose every ack takes longer
	// than the base timeout would never raise lossTimeout. Clamped at maxLateSample, which
	// already takes lossTimeout to its cap, so one very late ack can't hold up the 9/8 rule.
	// (Upstream Soar v0.2.6, #19; lostSent is only filled on the server.)
	for pn, at := range s.lostSent {
		if rs.contains(pn) {
			s.sampleAckRTT(min(now.Sub(at), maxLateSample))
			delete(s.lostSent, pn)
		}
	}
	if !newly {
		return
	}
	for pn, p := range s.sent {
		// RFC 9002's time threshold. Its packet threshold is left out on purpose: answers arrive
		// over several resolvers, where three later acks is ordinary reordering, not loss.
		// The threshold is also floored at the packet's own path RTO (set by the client when
		// it sent it): the global ACK RTT mixes fast and slow paths, and without the floor a
		// slow path's packets would be declared lost before that path could possibly have
		// answered.
		if pn < largest && now.Sub(p.at) > max(s.ackRTT*9/8, p.lossFloor) {
			s.declareLost(pn)
		}
	}
}

func (s *session) sampleAckRTT(sample time.Duration) {
	if s.ackRTT == 0 {
		s.ackRTT = sample
	} else {
		s.ackRTT = (7*s.ackRTT + sample) / 8
	}
}

// maxLossTimeout caps lossTimeout, so a path that stops answering is still noticed.
const maxLossTimeout = 10 * time.Second

// lateAckWindow is how long a lost packet's send time is kept for a late ack. An ack later than
// this would only push lossTimeout to its cap, which a slightly earlier one does already.
const lateAckWindow = 2 * maxLossTimeout

// maxLateSample caps an RTT sample from a lost packet's late ack.
const maxLateSample = maxLossTimeout / 2

// lossTimeout is how long a downstream packet may go unacknowledged before it's declared lost:
// base, or twice the smoothed acknowledgement RTT on a path slower than that. A fixed timeout
// below a slow path's round trip would declare every packet lost before its ack could arrive,
// and resend each one for nothing. Caller holds s.mu.
func (s *session) lossTimeout(base time.Duration) time.Duration {
	return max(base, min(2*s.ackRTT, maxLossTimeout))
}

// expireUnacked declares lost every downstream packet unacknowledged for lossTimeout(base). Caller
// holds s.mu.
func (s *session) expireUnacked(now time.Time, base time.Duration) {
	limit := s.lossTimeout(base)
	for pn, p := range s.sent {
		if now.Sub(p.at) > limit {
			dbg("srv TIMEOUT-LOSS down=%d up=%d streams=%d", pn, p.replyTo, len(p.streams))
			s.declareLost(pn)
		}
	}
	for pn, at := range s.lostSent {
		if now.Sub(at) > lateAckWindow {
			delete(s.lostSent, pn)
		}
	}
}

// acked applies a delivered packet. Caller holds s.mu.
func (s *session) acked(p *sentPkt) {
	delete(s.sent, p.pn)
	if s.replyOf[p.replyTo] == p.pn {
		delete(s.replyOf, p.replyTo)
	}
	// Acked bytes reached the peer: the send side's progress. (The clock comes from
	// here, not a parameter: the other caller lives outside this file, and only the
	// 120s idle comparison reads it.)
	now := time.Now()
	for _, r := range p.streams {
		if st := s.streams[r.id]; st != nil {
			st.onAcked(r.lo, r.hi, r.fin)
			if r.hi > r.lo {
				s.noteProgress(r.id, r.hi-r.lo, now)
			}
		}
	}
	for _, a := range p.ack {
		s.toAck.remove(a.lo, a.hi)
	}
}

// dataInFlight reports whether a sent packet still carries stream or control frames. Ack- and
// lost-only packets are tracked for re-conveying but don't justify a query on their own, or an
// unanswered one would keep an idle session polling. Caller holds s.mu.
func (s *session) dataInFlight() bool {
	for _, p := range s.sent {
		if len(p.streams) > 0 || len(p.ctrls) > 0 {
			return true
		}
	}
	return false
}

// declareLost requeues a lost packet's contents. Caller holds s.mu.
func (s *session) declareLost(pn uint64) {
	p := s.sent[pn]
	if p == nil {
		return
	}
	delete(s.sent, pn)
	if !s.client {
		s.lostSent[pn] = p.at // pruned by expireUnacked, which only the server runs
	}
	if s.replyOf[p.replyTo] == pn {
		delete(s.replyOf, p.replyTo)
	}
	for _, r := range p.streams {
		if st := s.streams[r.id]; st != nil {
			st.onLost(r.lo, r.hi, r.fin)
		}
	}
	for _, c := range p.ctrls {
		if c.typ == frMaxStream {
			if st := s.streams[c.id]; st == nil || st.rmax != c.val {
				continue // superseded
			}
		}
		s.queueCtrl(c)
	}
	// Ack ranges this packet carried still need conveying, if they're recent.
	for _, a := range p.ack {
		if s.recvd.contains(a.lo) {
			s.toAck.add(a.lo, a.hi)
		}
	}
	s.lostQ = append(s.lostQ, p.lost...)
}

// requeue makes a just-built packet's stream data pending again so the next packet carries a
// copy: the tail of a transfer is duplicated rather than waiting out a loss. Caller holds s.mu.
func (s *session) requeue(p *sentPkt) bool {
	any := false
	for _, r := range p.streams {
		st := s.streams[r.id]
		if st == nil || st.reset {
			continue
		}
		if r.lo < r.hi {
			st.spending.add(max(r.lo, st.sbase), r.hi)
			any = true
		}
		if r.fin && !st.sfinAcked {
			st.sfinSent = false
			any = true
		}
	}
	return any
}

// hasData reports whether anything other than acks is waiting to be sent. Caller holds s.mu.
func (s *session) hasData() bool {
	if len(s.ctrlQ) > 0 || len(s.lostQ) > 0 {
		return true
	}
	for _, id := range s.rr {
		if st := s.streams[id]; st != nil && st.wantsSend() {
			return true
		}
	}
	return false
}

// pendingBytes estimates the stream bytes waiting to be sent. Caller holds s.mu.
func (s *session) pendingBytes() int {
	n := 0
	for _, st := range s.streams {
		for _, r := range st.spending {
			if r.lo < st.smax {
				n += int(min(r.hi, st.smax) - r.lo)
			}
		}
	}
	return n
}

// build fills a packet's frames into b (up to budget bytes) and records it as sent. It always
// produces at least minPlain bytes. Caller holds s.mu.
// bulkStreamBytes: a client stream that has written at least this much is
// bulk for uplink scheduling (see build).
const bulkStreamBytes = 16 << 10

func (s *session) isLightLocked(id uint64) bool {
	st := s.streams[id]
	return st != nil && (st.send() < bulkStreamBytes || s.needsFirstChunkLocked(st))
}

// firstChunkBytes: (1.0.5-beta44) a bulk client stream is served with the light
// streams until its first firstChunkBytes are acked. A new Telegram upload
// connection writes a whole 512 KiB part at once, so it is bulk before any of
// it is sent, and the deadline order could defer it behind older parts. The
// server holds a stream to port 443 until its first byte arrives and closes it
// after firstRecordWait (60 s), so a deferred new stream died having sent only
// its address (beta43 field log: acked=19, peer FIN at 61 s).
const firstChunkBytes = 4 << 10

// needsFirstChunkLocked reports whether st is a bulk client stream whose first
// firstChunkBytes are not yet acked. Caller holds s.mu.
func (s *session) needsFirstChunkLocked(st *stream) bool {
	return s.client && st.send() >= bulkStreamBytes && st.sbase < firstChunkBytes
}

// (1.0.5-beta41) Deadline-aware bulk uplink scheduling.
//
// Telegram's tgnet closes an upload connection that has requests pending and
// has received nothing for 25 s (ConnectionSocket::checkTimeout, timeout set
// for ConnectionTypeUpload; 40 s on a network it flags slow), and then sends
// every request of that connection again on a new one. Its server answers a
// part only once it has the whole part, so each part must cross the tunnel
// within 25 s of the last bytes that connection received. A part that misses
// that is resent whole: in the beta39 field log 27.8 MB went up for an 8.5 MB
// file.
//
// So the client serves bulk streams earliest deadline first (deadline: last
// downlink bytes, or the stream's open, plus tgRecvTimeout minus a margin), and
// only those whose current part can still make it at the rate they can get;
// one that can no longer make it gets only the room the others leave. Each stream's rate is limited by the
// server's per-stream window over the ack RTT, so several streams run at once.
// The part size is learned from the bytes sent between replies. The urgent
// streams also write past the session upload budget, and other bulk streams
// get no free first write: in the beta41 field log the budget, shared by every
// writer, gave each of a dozen Telegram connections about 5 KB/s, below the
// 128 KB per 25 s each one needs, so every one timed out. Nothing is
// held back: whatever the chosen streams cannot use goes to the rest, so the
// link is never left idle.
const (
	tgRecvTimeout   = 25 * time.Second
	upDeadlineSlack = 3 * time.Second // the reply's trip down, and jitter
	partEstDefault  = 256 << 10
	partEstMin      = 32 << 10
	partEstMax      = 1 << 20
	partSamples     = 16
	// urgentUnmeasured is how many bulk streams are urgent before a link rate is measured.
	urgentUnmeasured = 2
	// urgentMax (1.0.5-beta46) caps how many bulk streams are urgent at once.
	// In the beta45 field log (server window 128 KiB) about 11 Telegram
	// upload connections shared ~100 KB/s, each got 10-15 KB/s, a 512 KB part
	// took 30-40 s and was sent again: 42 MB reached Telegram for a 7 MB file.
	// Two at a time get the whole link, so each part lands in a few seconds.
	urgentMax = 2
	// upRateSampleTime is the bulk uplink rate estimate's sample length.
	upRateSampleTime = 2 * time.Second
)

// noteUpBytesLocked feeds the bulk uplink rate estimate.
func (s *session) noteUpBytesLocked(n int, now time.Time) {
	if s.upWinStart.IsZero() {
		s.upWinStart = now
	}
	s.upWinBytes += n
	if el := now.Sub(s.upWinStart); el >= upRateSampleTime {
		inst := float64(s.upWinBytes) / el.Seconds()
		if s.upRate == 0 {
			s.upRate = inst
		} else {
			s.upRate = 0.7*s.upRate + 0.3*inst
		}
		s.upWinStart, s.upWinBytes = now, 0
	}
}

// partEstLocked is the learned upload part size: the median of recent sends
// between replies on bulk streams.
func (s *session) partEstLocked() uint64 {
	if len(s.upParts) < 3 {
		return partEstDefault
	}
	v := slices.Clone(s.upParts)
	slices.Sort(v)
	return min(max(v[len(v)/2], partEstMin), partEstMax)
}

// noteDownLocked records that a client stream's app got new bytes at now: the
// app's receive timer restarts, and the bytes sent since the previous reply
// are one sample of the part size. Replies closer together than a second are
// one reply (an ack and a result). Caller holds s.mu.
func (s *session) noteDownLocked(st *stream, now time.Time) {
	if !s.client {
		return
	}
	if now.Sub(st.upLastDown) >= time.Second {
		if n := st.upSentHi - st.upSentAtDown; n >= bulkStreamBytes && st.send() >= bulkStreamBytes {
			s.upParts = append(s.upParts, n)
			if len(s.upParts) > partSamples {
				s.upParts = s.upParts[1:]
			}
		}
		st.upSentAtDown = st.upSentHi
	}
	st.upLastDown = now
}

// uplinkOrderLocked returns the client's stream send order for one packet:
// light streams round-robin first, then bulk streams whose current part can
// still arrive in time, earliest deadline first, then the rest. It marks the
// rest upDeferred. Caller holds s.mu.
func (s *session) uplinkOrderLocked(now time.Time) []uint64 {
	order := make([]uint64, 0, len(s.rr))
	type cand struct {
		st       *stream
		deadline time.Time
		rem      uint64
	}
	var urgent, rest []cand
	part := s.partEstLocked()
	for _, id := range s.rr {
		if s.isLightLocked(id) {
			order = append(order, id)
			continue
		}
		st := s.streams[id]
		if st == nil {
			continue
		}
		st.upDeferred, st.upUrgent = false, false
		_, blocked := s.budgetWaiters[st]
		if !st.wantsSend() && !blocked {
			continue
		}
		c := cand{st: st, deadline: st.upLastDown.Add(tgRecvTimeout - upDeadlineSlack)}
		// Bytes left to the end of the part being sent. Past one part
		// with no reply yet, the part is bigger than estimated, or the next
		// one is going: either way the stream still needs its reply in time.
		c.rem = part - (st.upSentHi-st.upSentAtDown)%part
		urgent = append(urgent, c)
	}
	slices.SortStableFunc(urgent, func(a, b cand) int {
		if c := a.deadline.Compare(b.deadline); c != 0 {
			return c
		}
		return cmp.Compare(a.st.id, b.st.id)
	})
	// Serve the urgent streams in deadline order, one after another at the
	// measured link rate, each no faster than its window allows (window over
	// ack RTT); keep a stream only if its part then arrives in time, so the
	// ones that can't make it don't take time from the ones that can. Until a
	// rate is measured, the first few count as feasible.
	var feasible []cand
	ahead := 0.0
	for _, c := range urgent {
		if s.upRate == 0 {
			if len(feasible) < urgentUnmeasured {
				feasible = append(feasible, c)
			} else {
				rest = append(rest, c)
			}
			continue
		}
		t := (ahead + float64(c.rem)) / s.upRate
		if s.ackRTT > 0 {
			win := float64(max(st0(c.st.smax, c.st.sbase), 64<<10))
			t = max(t, float64(c.rem)/(win/s.ackRTT.Seconds()))
		}
		if len(feasible) < urgentMax && !now.Add(time.Duration(t*float64(time.Second))).After(c.deadline) {
			feasible = append(feasible, c)
			ahead += float64(c.rem)
		} else {
			rest = append(rest, c)
		}
	}
	for _, c := range feasible {
		c.st.upUrgent = true
		c.st.upFull = true
		if _, blocked := s.budgetWaiters[c.st]; blocked {
			// Urgent streams write past the session budget (see Write).
			delete(s.budgetWaiters, c.st)
			signal(c.st.writeCh)
		} else if len(c.st.sbuf) >= deferredSendCap && len(c.st.sbuf) < c.st.scap {
			// (1.0.5-beta49/50) It may be parked at the held cap; it now
			// has the full send buffer (see deferredSendCap).
			signal(c.st.writeCh)
		}
		order = append(order, c.st.id)
	}
	// The rest: freshest deadline first, as it is closest to making it.
	slices.SortStableFunc(rest, func(a, b cand) int {
		if c := b.deadline.Compare(a.deadline); c != 0 {
			return c
		}
		return cmp.Compare(a.st.id, b.st.id)
	})
	for _, c := range rest {
		c.st.upDeferred = true
		c.st.upFull = false
		order = append(order, c.st.id)
	}
	return order
}

// st0 is hi-lo, or 0 when lo is past hi.
func st0(hi, lo uint64) uint64 {
	if hi > lo {
		return hi - lo
	}
	return 0
}

func (s *session) build(b []byte, budget int, now time.Time, replyTo uint64) (pn uint64, out []byte, data bool, pkt *sentPkt) {
	start := len(b)
	room := func() int { return budget - (len(b) - start) }
	p := &sentPkt{pn: s.nextPN, at: now, replyTo: replyTo}
	s.nextPN++

	// Control frames first: they unblock the peer.
	for len(s.ctrlQ) > 0 {
		c := s.ctrlQ[0]
		enc := c.appendTo(nil)
		if len(enc) > room() {
			break
		}
		b = append(b, enc...)
		p.ctrls = append(p.ctrls, c)
		s.ctrlQ = s.ctrlQ[1:]
		data = true
	}
	if len(s.lostQ) > 0 && room() > 4 {
		slices.Sort(s.lostQ)
		s.lostQ = slices.Compact(s.lostQ)
		slices.Reverse(s.lostQ)
		n := min(len(s.lostQ), maxLostPerPkt)
		for n > 0 && len(appendLost(nil, s.lostQ[:n])) > room() {
			n--
		}
		if n > 0 {
			b = appendLost(b, s.lostQ[:n])
			p.lost = append(p.lost, s.lostQ[:n]...)
			s.lostQ = s.lostQ[n:]
		}
	}
	if s.client && len(s.toAck) > 0 {
		rs := s.toAck
		for len(rs) > 0 && ackLen(rs) > room() {
			rs = rs[1:]
		}
		if len(rs) > 0 {
			b = appendAck(b, rs)
			p.ack = slices.Clone(rs)
		}
	}
	// Stream data. Server (downlink): round-robin across streams so one bulk
	// transfer can't starve the rest. Client (uplink, 1.0.5-beta36): light
	// streams (under bulkStreamBytes written) still go round-robin and first, so
	// requests and handshakes never wait behind an upload; bulk streams are
	// then served oldest-first instead of sharing the ~50 KB/s uplink evenly.
	// An even share stretches every one of an app's parallel upload parts
	// (Telegram sends several 512 KB parts at once) past the app's per-part
	// timeout, so it cancels and re-sends them and the upload never finishes;
	// oldest-first completes them one after another. (1.0.5-beta39) Bulk
	// streams are admitted a few at a time and share round-robin; see
	// uplinkOrderLocked.
	order := s.rr
	if s.client {
		order = s.uplinkOrderLocked(now)
	}
	for i := 0; i < len(order) && room() > 3; i++ {
		id := order[i]
		if !s.client {
			id = s.rr[0]
			s.rr = append(s.rr[1:], id)
		} else if j := slices.Index(s.rr, id); j >= 0 && s.isLightLocked(id) {
			s.rr = append(slices.Delete(s.rr, j, j+1), id)
		}
		st := s.streams[id]
		if st == nil || !st.wantsSend() {
			continue
		}
		for st.wantsSend() && room() > 3 {
			if len(st.spending) == 0 {
				// A bare FIN.
				off := st.send()
				if streamHeaderLen(id, off, 0) > room() {
					break
				}
				b = appendStream(b, id, off, nil, true, false)
				st.sfinSent = true
				p.streams = append(p.streams, sentRange{id: id, lo: off, hi: off, fin: true})
				data = true
				break
			}
			r := st.spending[0]
			hi := min(r.hi, st.smax)
			if s.client && s.needsFirstChunkLocked(st) {
				// Only its first chunk goes with the light streams.
				if r.lo >= firstChunkBytes {
					break
				}
				hi = min(hi, firstChunkBytes)
			}
			hdr := streamHeaderLen(id, r.lo, int(hi-r.lo))
			if hdr >= room() {
				break
			}
			hi = min(hi, r.lo+uint64(room()-hdr))
			fin := st.sfin && !st.sfinAcked && hi == st.send()
			chunk := st.sbuf[r.lo-st.sbase : hi-st.sbase]
			b = appendStream(b, id, r.lo, chunk, fin, false)
			st.spending.remove(r.lo, hi)
			if fin {
				st.sfinSent = true
			}
			p.streams = append(p.streams, sentRange{id: id, lo: r.lo, hi: hi, fin: fin})
			data = true
			st.upSentHi = max(st.upSentHi, hi)
			if s.client && !s.isLightLocked(id) {
				s.noteUpBytesLocked(int(hi-r.lo), now)
			}
		}
	}
	for len(b)-start < minPlain {
		b = append(b, frPadding)
	}
	if data || len(p.ack) > 0 || len(p.lost) > 0 {
		s.sent[p.pn] = p
		if !s.client {
			s.replyOf[p.replyTo] = p.pn
		}
		pkt = p
	}
	return p.pn, b, data, pkt
}
