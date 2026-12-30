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
	// peerCap (1.0.7-beta12, client) is the server's stream cap when a refusal taught it,
	// 0 while unknown; onPeerCap hands it to the Client for later sessions.
	peerCap   int
	onPeerCap func(int)
	seal      *packetCipher
	open      *packetCipher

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
	rxPad       int  // padding bytes in the last received packet
	rxPing      bool // the last received packet carried a PING (answer-size pad request)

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
	upRateEff    float64   // client: upRate for this scheduling pass, lowered while acks stall (beta17)
	upLeader     *stream   // client: the late stream being finished first (beta17)
	upLeaderAt   time.Time // (beta18) when upLeader last made ack progress (or was chosen)
	upLeaderBase uint64    // (beta18) upLeader's sbase at upLeaderAt
	upLastAck    time.Time // (beta18) last bulk ack, for the stale-window restart
	// (beta18) diagnostics: light request->reply latency and leader rotations.
	lightLatN, lightSlowN, leaderRots int
	lightLatSum, lightLatMax          time.Duration
	fleetNote                         func() (alive, susp int32)
	lightLat                          []time.Duration // (beta24) samples awaiting attribution to a path
	lightEWMA                         time.Duration   // (beta20) smoothed light reply latency (1/4 weight)
	lightSlowBulk                     uint64          // bulk unacked bytes at the worst slow reply
	// (1.0.7-beta27) hole repair and wire counters.
	repairs      []sentRange // client: oldest unacked ranges to resend first, on the fastest path
	repairTok    float64
	repairAt     time.Time
	holeRepairs  int
	onWireUp     func(sent, retx uint64)
	closeLog     []string // client: recent stream close records (1.0.5-beta38), capped
	closeDropped int      // client: records dropped because closeLog was full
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
	// (beta26) client-only hooks, called with s.mu held: acked upload a stream
	// ended without a reply for, and a record when the whole session ends.
	onAbandoned    func(n uint64)
	onSessionEnded func(rec string)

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

// upUrgentSeconds (1.0.7-beta8) is how much of the measured ack rate the
// urgent bulk streams may hold buffered between them, on top of the
// session budget (upBudgetSeconds): together about 13 s of queue, well
// inside Telegram's 25 s receive timer (tgRecvTimeout). upUrgentFloor
// keeps a very slow or just-starting link able to fill one part's worth.
const (
	upUrgentSeconds = 10.0
	upUrgentFloor   = 128 << 10
)

// upUrgentCapLocked is the most the urgent bulk streams may hold buffered
// together (beyond the budget): urgentMax full send buffers, cut to
// upUrgentSeconds of the ack rate once a rate is measured. Caller holds s.mu.
func (s *session) upUrgentCapLocked(scap int) int {
	c := urgentMax * scap
	if s.ackRate > 0 {
		c = min(c, max(int(s.ackRate*upUrgentSeconds), upUrgentFloor))
	}
	return c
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

// notePeerCapLocked (1.0.7-beta12) learns the server's stream cap. The client may run above a
// stock server's 128 (Unbar's servers run 256): a server at its cap resets a new stream with
// value 0 before OPENED, while a refused dial resets with value 1. Such a reset of a young stream
// that got nothing back, with more than minPeerCap streams open, puts the cap just below the
// count, so later dials wait for a slot (DialContext) instead of being refused. Caller holds s.mu.
func (s *session) notePeerCapLocked(st *stream, val uint64) {
	if !s.client || val != 0 || st.openedClosed || st.rcontig() > 0 || time.Since(st.born) > 20*time.Second {
		return
	}
	n := len(s.streams) - 1
	if n < minPeerCap || s.peerCap > 0 && s.peerCap <= n {
		return
	}
	s.peerCap = n
	if s.onPeerCap != nil {
		s.onPeerCap(n)
	}
}

// minPeerCap is the lowest server cap a refusal is read as: below it a reset means something
// else (the stock server's floor is 128, the library's client default 64).
const minPeerCap = 64

// errTooManyStreams is openStream's answer at the MaxStreams cap.
var errTooManyStreams = errors.New("soar: too many streams")

// openStream creates a client stream. Caller holds s.mu.
func (s *session) openStream() (*stream, error) {
	if s.closed {
		return nil, s.closeErr
	}
	if len(s.streams) >= s.cfg.MaxStreams || s.peerCap > 0 && len(s.streams) >= s.peerCap {
		return nil, errTooManyStreams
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
	// (beta25) Bytes the server acked after this stream's last reply: the
	// part it was carrying when it ended never got an answer, so they are
	// upload the app will send again (abandonedWireUp).
	var abandoned uint64
	if st.sbase > st.ackedAtDown {
		abandoned = st.sbase - st.ackedAtDown
	}
	if s.onAbandoned != nil {
		s.onAbandoned(abandoned)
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
	rec += fmt.Sprintf(" abandoned=%d", abandoned)
	if st.dst != "" {
		rec += " dst=" + st.dst // (beta29)
	}
	if s.fleetNote != nil {
		alive, susp := s.fleetNote()
		rec += fmt.Sprintf(" fleet=%d/%dsusp", alive, susp)
	}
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
	if s.client {
		// (beta26) Ending the session aborts every stream at once, and
		// before this none of them left a record: the beta25 log lost two
		// sessions to 15 s stalls without a trace. Count what they lose.
		var lost uint64
		n := 0
		for _, st := range s.streams {
			n++
			if st.sbase > st.ackedAtDown {
				lost += st.sbase - st.ackedAtDown
			}
		}
		if s.onAbandoned != nil {
			s.onAbandoned(lost)
		}
		if s.onSessionEnded != nil {
			s.onSessionEnded(fmt.Sprintf("session ended: %v streams=%d abandoned=%d", err, n, lost))
		}
	}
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
	s.rxPad, s.rxPing = 0, false
	// recvd only remembers the last replayWindow pns, so anything older is refused outright.
	if s.recvd.contains(pn) || (s.haveRecv && pn+replayWindow < s.largestRecv) {
		// A duplicate (a resolver's retry) isn't reapplied, but its frames still say whether it
		// carried data, which decides whether the server may hold it (SPEC §7.2).
		parseFrames(frames, func(f *frame) error {
			if f.typ == frPing {
				s.rxPing = true
			}
			if f.typ == frPadding {
				s.rxPad = f.pad
			}
			if f.typ != frAck && f.typ != frLost && f.typ != frPing && f.typ != frPadding {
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
		if f.typ != frAck && f.typ != frLost && f.typ != frPadding {
			eliciting = true
		}
		if f.typ == frPadding {
			s.rxPad = f.pad
		}
		if f.typ != frAck && f.typ != frLost && f.typ != frPing && f.typ != frPadding {
			s.rxData = true
		}
		switch {
		case f.typ == frPing:
			s.rxPing = true
		case f.typ == frPadding:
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
				s.notePeerCapLocked(st, f.val)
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
				// (1.0.7-beta15) The bulk uplink rate is goodput: bytes the
				// server acked, not bytes built, which also counted
				// retransmits and tail copies and so overstated what a part
				// can get before tgnet's timer. Only the advance of the
				// acked range counts as before (1.0.7: a base-advance-only count was
				// tried and slowed Telegram uploads in field sims, so it was reverted).
				if s.client && !s.isLightLocked(r.id) {
					s.noteUpBytesLocked(int(r.hi-r.lo), now) // (1.0.7) kept as before: counting only base advance slowed Telegram uploads in field sims; revisit with its own field test
				}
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
	s.queueLostLocked(p.lost...)
}

// lostQCap (1.0.7) bounds the client's queue of upstream pns to report lost:
// the newest are kept, and pns older than the replay window are dropped, the
// server having long since timed their replies out itself.
const lostQCap = 4 * maxLostPerPkt

// queueLostLocked adds upstream pns to report lost, trimming the queue when
// it has grown past twice its cap. Caller holds s.mu.
func (s *session) queueLostLocked(pns ...uint64) {
	s.lostQ = append(s.lostQ, pns...)
	if len(s.lostQ) > 2*lostQCap {
		s.trimLostLocked()
	}
}

// trimLostLocked sorts lostQ ascending, drops duplicates and pns older than
// the replay window, and keeps the newest lostQCap. Caller holds s.mu.
func (s *session) trimLostLocked() {
	slices.Sort(s.lostQ)
	s.lostQ = slices.Compact(s.lostQ)
	if s.nextPN > replayWindow {
		k, _ := slices.BinarySearch(s.lostQ, s.nextPN-replayWindow)
		s.lostQ = s.lostQ[k:]
	}
	if n := len(s.lostQ); n > lostQCap {
		s.lostQ = s.lostQ[n-lostQCap:]
	}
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
			for _, a := range st.sacked {
				st.spending.remove(a.lo, a.hi)
			}
			any = true
		}
		if r.fin && !st.sfinAcked {
			st.sfinSent = false
			any = true
		}
	}
	return any
}

// lightWaitingLocked (1.0.7-beta19) reports whether control frames or a light
// stream's bytes wait to be sent. Caller holds s.mu.
func (s *session) lightWaitingLocked() bool {
	if len(s.ctrlQ) > 0 {
		return true
	}
	for _, id := range s.rr {
		// (1.1.0) The priority (Psiphon carrier) stream counts as
		// light here: the lightReserveQ slot reserve exists so a
		// handshake is not stuck behind bulk upload, but with
		// Psiphon on the handshakes are inside this stream, and
		// reserving slots against it only throttles its upload.
		if st := s.streams[id]; st != nil && st.wantsSend() && (st.upPriority || s.isLightLocked(id)) {
			return true
		}
	}
	return false
}

// lightReserveQ (1.0.7-beta19) is how many in-flight query slots bulk upload
// leaves free for light traffic.
const lightReserveQ = 24

// hasData reports whether anything other than acks is waiting to be sent. Caller holds s.mu.
func (s *session) hasData() bool {
	if len(s.ctrlQ) > 0 {
		return true
	}
	// (1.0.7) Loss reports alone don't justify a query in an idle session:
	// a lost report re-queued its own pn and the lost ones it carried, so
	// on a dark path an idle session kept sending reports until it was
	// declared dead. They ride the next idle poll instead; a session with
	// streams or data in flight still sends them at once.
	if len(s.lostQ) > 0 && (len(s.streams) > 0 || s.dataInFlight()) {
		return true
	}
	held := false
	for _, id := range s.rr {
		if st := s.streams[id]; st != nil && st.wantsSend() {
			if !st.upHeld {
				return true
			}
			held = true
		}
	}
	// (1.0.7-beta19) Work-conserving: upHeld is only refreshed when a packet
	// is built, so if nothing else wants to send, a held stream's bytes are
	// data: building the packet re-runs uplinkOrderLocked, which releases the
	// hold when no urgent stream is sending.
	return held
}

// prioGateLocked reports whether fillLocked must pace queries at
// want+32 because the priority (Psiphon carrier) stream has bytes
// waiting, and whether one urgent query (control frames or loss
// reports queued) may jump the gate this pass.
// (1.1.0 beta19) Without Psiphon, download ACKs are session toAck
// frames and never count as hasData; inside the carrier they are
// stream bytes, so every download burst re-armed hasData and
// fillLocked bypassed want entirely, ratcheting liveQ to 277-494
// against want 32-160 and self-inflicting resolver loss — then the
// single ordered carrier stalled on a hole and traffic hit zero.
// (1.1.0 beta20) The first gate exempted carrier pending >=
// bulkStreamBytes as "genuine upload", but download ACKs accumulate
// past 16 KiB during a burst/stall (and lost ranges requeue into
// pending), and at ~100 B of uplink per query one fill pass then
// drained them with ~160 extra queries (liveQ 253-285 against
// want 96) — the flood, the loss and the zero all came back.
// Pending size cannot tell ACK aggregate from upload, so direction
// does: sampled every gateSample, carrier writes are genuine upload
// only when they dwarf download progress (ACK traffic is ~3% of
// down bytes; a stall's ACK aggregate with ~no down progress
// stays gated, so the zero phase cannot dump). Genuine upload
// keeps today's ungated
// flood; download ACKs of any size are paced at want+32, and want
// itself still grows with backlog and poll credit. Control frames,
// loss reports and light streams no longer exempt the gate either
// (a light stream starved behind the carrier in build order kept
// the exemption alive for the whole drain; loss reports replenish
// on every expiry); urgent marks the one query per pass that
// carries control/loss out at once. A non-carrier bulk stream
// (a direct upload sharing the session) no longer exempts the
// gate while carrier bytes wait: it ungated the carrier's ACK
// aggregate too, re-opening the flood; with no carrier bytes
// waiting the gate is off anyway, so a direct upload alone
// keeps its tuning. A sample with ~no download progress is
// never genuine upload either: during a download stall the
// carrier writes ACK/window aggregate while down stands still,
// and reading that as upload ungated exactly the zero phase.
// Genuine upload is paced at want+32 until download progress
// (SSH responses/window updates) confirms the path is moving.
// A drained/idle carrier invalidates the upload verdict, so a
// later burst earns a fresh sample. Caller holds s.mu.
const gateSample = 500 * time.Millisecond

func (s *session) prioGateLocked(now time.Time) (gate, urgent bool) {
	urgent = len(s.ctrlQ) > 0 || len(s.lostQ) > 0
	for _, id := range s.rr {
		st := s.streams[id]
		if st == nil || !st.upPriority {
			continue
		}
		if !st.wantsSend() || st.pendingLocked() < bulkStreamBytes {
			// Invalidate a stale upload verdict: the carrier
			// drained/idled since the sample, so a later burst
			// must earn a fresh sample instead of riding the
			// old exemption. The gate still applies to any
			// carrier bytes waiting now.
			st.gateUpload = false
			st.gateAt = time.Time{}
			if st.wantsSend() {
				gate = true
			}
			continue
		}
		if st.gateAt.IsZero() || now.Sub(st.gateAt) >= gateSample {
			up := st.send() - st.gateUp
			down := st.rcontig() - st.gateDown
			st.gateUpload = !st.gateAt.IsZero() && up > 8<<10 &&
				down > 8<<10 && up*2 > down
			st.gateAt, st.gateUp, st.gateDown = now, st.send(), st.rcontig()
		}
		if st.gateUpload {
			return false, urgent
		}
		gate = true
	}
	return gate, urgent
}

// carrierHoleLocked reports whether the priority (Psiphon carrier)
// stream holds out-of-order download bytes behind a missing piece:
// app traffic is stalled at zero until that piece is re-sent, however
// much data sits buffered behind it. Caller holds s.mu.
func (s *session) carrierHoleLocked() bool {
	for _, st := range s.streams {
		if st != nil && st.upPriority && len(st.rgot) > 0 {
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

// bulkStreamBytes: a client stream that has written at least this much is
// bulk for uplink scheduling (see build).
const bulkStreamBytes = 16 << 10

func (s *session) isLightLocked(id uint64) bool {
	st := s.streams[id]
	if st == nil {
		return false
	}
	if st.send() < bulkStreamBytes || s.needsFirstChunkLocked(st) {
		return true
	}
	// (1.0.7-beta9) A long-lived connection that only asks small things is
	// light again once it has been answered: Telegram's main connection
	// passes bulkStreamBytes within minutes, and as a bulk stream its pings
	// waited behind every upload part (its deadline is always the freshest).
	// tgnet gives that connection 12 s (8-16) to answer, and two timeouts
	// make it rotate the DC address, which drops every upload connection
	// and sends their parts again (beta8 field capture: all Telegram
	// connections closed together at 21:30:34, 21:30:50 and 21:31:25).
	// Light here means little written since the last reply and little
	// waiting to go, so an upload's buffered part never counts as light.
	return s.client && st.send()-st.upWrittenAtDown < bulkStreamBytes && st.pendingLocked() < bulkStreamBytes
}

// pendingLocked is how many of the stream's bytes wait to be sent (unsent or
// declared lost) within the peer's window. Caller holds s.mu.
func (st *stream) pendingLocked() int {
	n := 0
	for _, r := range st.spending {
		if r.lo < st.smax {
			n += int(min(r.hi, st.smax) - r.lo)
		}
	}
	return n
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
	return s.client && !st.upPriority && st.send() >= bulkStreamBytes && st.sbase < firstChunkBytes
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
	partEstDefault  = 128 << 10       // (beta28) tgnet's part for files up to ~375 MB (was 256 KiB)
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
	urgentMaxDefault = 2
	// upRateSampleTime is the bulk uplink rate estimate's sample length.
	upRateSampleTime = 2 * time.Second
)

// urgentMax is urgentMaxDefault; a var so tests can vary it.
var urgentMax = urgentMaxDefault

// upPartAhead (beta28): see uplinkOrderLocked. A var so tests can compare.
var upPartAhead = true

// partReplyWaitLocked (beta28) is how long a stream that has sent a whole
// (estimated) part waits for its reply behind the others before it takes its
// own deadline again. Caller holds s.mu.
func (s *session) partReplyWaitLocked() time.Duration {
	return min(6*time.Second+2*s.ackRTT, 15*time.Second)
}

// upDeadlineSlackLocked (1.0.7-beta10) is how long before tgnet's timer a
// part's last bytes must be sent: the reply still has to come back. A fixed
// 3 s assumed a fast path; at the 7-9 s round trips of the beta9 field test
// (latency 7.7-8.6 s) a part sent "in time" was answered after tgnet had
// closed the connection. It is the measured ack RTT plus a second, at least
// upDeadlineSlack, and leaves the deadline at least upDeadlineMinWindow.
func (s *session) upDeadlineSlackLocked() time.Duration {
	slack := max(upDeadlineSlack, s.ackRTT+time.Second)
	return min(slack, tgRecvTimeout-upDeadlineMinWindow)
}

const upDeadlineMinWindow = 8 * time.Second

// noteUpBytesLocked feeds the bulk uplink rate estimate.
func (s *session) noteUpBytesLocked(n int, now time.Time) {
	// (1.0.7-beta18) After a pause (no bulk ack for 2 samples) restart the
	// window here and make no sample: the old start would average the first
	// ack over the whole silence and drag upRate down.
	gap := !s.upLastAck.IsZero() && now.Sub(s.upLastAck) > 2*upRateSampleTime
	s.upLastAck = now
	if s.upWinStart.IsZero() || gap {
		s.upWinStart, s.upWinBytes = now, 0
		return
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
		// (1.1.0) The priority (Psiphon carrier) stream's replies
		// are download traffic, not upload-part answers: its
		// send-between-replies must not teach the part estimator.
		if n := st.upSentHi - st.upSentAtDown; !st.upPriority && n >= bulkStreamBytes && st.send() >= bulkStreamBytes {
			s.upParts = append(s.upParts, n)
			if len(s.upParts) > partSamples {
				s.upParts = s.upParts[1:]
			}
		}
		st.upSentAtDown = st.upSentHi
	}
	st.upWrittenAtDown = st.send()
	st.upLastDown = now
	st.upPartAt = time.Time{} // (beta28)
	st.ackedAtDown = st.sbase // (beta25)
	if !st.reqAt.IsZero() {
		if s.isLightLocked(st.id) {
			lat := now.Sub(st.reqAt)
			if len(s.lightLat) < 64 {
				s.lightLat = append(s.lightLat, lat) // (beta24) drained per answer by the client
			}
			s.lightLatN++
			s.lightLatSum += lat
			if s.lightEWMA == 0 {
				s.lightEWMA = lat
			} else {
				s.lightEWMA += (lat - s.lightEWMA) / 4
			}
			if lat > s.lightLatMax {
				s.lightLatMax = lat
			}
			if lat > lightSlow {
				s.lightSlowN++
				s.lightSlowBulk = max(s.lightSlowBulk, s.bulkUnackedLocked())
			}
		}
		st.reqAt = time.Time{}
	}
	if s.upLeader == st {
		s.upLeader = nil // answered: the next late stream may lead
	}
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
		late     bool // its part can't arrive in time (not just over the urgent cap)
	}
	var urgent, rest []cand
	var waiting []uint64 // (beta28) a whole part sent, its reply awaited
	s.upRateEff = s.effUpRateLocked(now)
	part := s.partEstLocked()
	slack := s.upDeadlineSlackLocked()
	for _, id := range s.rr {
		// (1.1.0) The priority stream (Psiphon's SSH carrier) is
		// served first and never deferred/held: all Psiphon app
		// traffic is inside it, so holding it behind the Telegram
		// part scheduler throttles every connection at once. It
		// does not consume an urgent slot.
		if st := s.streams[id]; st != nil && st.upPriority {
			st.upDeferred, st.upHeld = false, false
			st.upUrgent, st.upFull = true, true
			order = append(order, id)
			continue
		}
		if s.isLightLocked(id) {
			if st := s.streams[id]; st != nil {
				st.upHeld = false
			}
			order = append(order, id)
			continue
		}
		st := s.streams[id]
		if st == nil {
			continue
		}
		st.upDeferred, st.upUrgent, st.upHeld = false, false, false
		_, blocked := s.budgetWaiters[st]
		if !st.wantsSend() && !blocked {
			continue
		}
		c := cand{st: st, deadline: st.upLastDown.Add(tgRecvTimeout - slack)}
		// Bytes left to the end of the part being sent. Past one part
		// with no reply yet, the part is bigger than estimated, or the next
		// one is going: either way the stream still needs its reply in time.
		c.rem = part - (st.upSentHi-st.upSentAtDown)%part
		// (beta28) A stream that has put a whole part on the wire since its
		// last reply has done what its timer needs: the reply to that part
		// restarts it. Until the reply comes it goes after every other
		// stream (it takes only what they leave). tgnet writes every part of a
		// connection at once (30 parts over 8 connections in the
		// 2026-12-20 debug log), so ordering by the last reply alone kept
		// the first connection on top for all its parts while the others'
		// 25 s ran out, and each timeout made tgnet send every part in
		// flight again (416 sends for 62 parts).
		// If no reply comes within partReplyWait the part is bigger than
		// estimated: the stream gets its own deadline back.
		if upPartAhead && st.upSentHi-st.upSentAtDown >= part {
			if st.upPartAt.IsZero() {
				st.upPartAt = now
			}
			if now.Sub(st.upPartAt) < s.partReplyWaitLocked() {
				st.upDeferred = true
				waiting = append(waiting, st.id)
				continue
			}
		}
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
		if s.upRateEff == 0 {
			if len(feasible) < urgentUnmeasured {
				feasible = append(feasible, c)
			} else {
				rest = append(rest, c)
			}
			continue
		}
		t := (ahead + float64(c.rem)) / s.upRateEff
		if s.ackRTT > 0 {
			win := float64(max(st0(c.st.smax, c.st.sbase), 64<<10))
			t = max(t, float64(c.rem)/(win/s.ackRTT.Seconds()))
		}
		inTime := !now.Add(time.Duration(t * float64(time.Second))).After(c.deadline)
		if len(feasible) < s.urgentCapLocked(part, slack) && inTime {
			feasible = append(feasible, c)
			ahead += float64(c.rem)
		} else {
			c.late = !inTime
			rest = append(rest, c)
		}
	}
	feasibleSending := 0
	for _, c := range feasible {
		if c.st.wantsSend() {
			feasibleSending++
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
	if feasibleSending == 0 && len(rest) > 0 {
		// (1.0.7-beta17) No part can make its deadline: finish what was
		// started. The stream furthest into its current part goes first and
		// keeps the lead until it gets a reply or ends. Freshest-deadline
		// first let every new Telegram connection go ahead of the older ones,
		// so in the beta16 field test 1.2 MB went to ~25 connections and no
		// part completed (a livelock).
		lead := -1
		var skip *stream
		for i, c := range rest {
			if c.st == s.upLeader {
				lead = i
				break
			}
		}
		if lead >= 0 {
			// (1.0.7-beta18) A leader whose acks stop (its path died) would
			// starve the rest: past leaderStall with no ack progress, pass
			// the lead on.
			if st := rest[lead].st; st.sbase > s.upLeaderBase {
				s.upLeaderBase, s.upLeaderAt = st.sbase, now
			} else if now.Sub(s.upLeaderAt) >= leaderStall && len(rest) > 1 {
				skip, lead = st, -1
				s.leaderRots++
			}
		}
		if lead < 0 {
			for i, c := range rest {
				if c.st == skip {
					continue
				}
				if lead < 0 || st0(c.st.upSentHi, c.st.upSentAtDown) > st0(rest[lead].st.upSentHi, rest[lead].st.upSentAtDown) {
					lead = i
				}
			}
			s.upLeader = rest[lead].st
			s.upLeaderBase, s.upLeaderAt = s.upLeader.sbase, now
		}
		rest[0], rest[lead] = rest[lead], rest[0]
		slices.SortStableFunc(rest[1:], func(a, b cand) int {
			if c := cmp.Compare(st0(b.st.upSentHi, b.st.upSentAtDown), st0(a.st.upSentHi, a.st.upSentAtDown)); c != 0 {
				return c
			}
			return cmp.Compare(a.st.id, b.st.id)
		})
	} else {
		s.upLeader = nil
		// The rest: freshest deadline first, as it is closest to making it.
		slices.SortStableFunc(rest, func(a, b cand) int {
			if c := b.deadline.Compare(a.deadline); c != 0 {
				return c
			}
			return cmp.Compare(a.st.id, b.st.id)
		})
	}
	shared := 0
	for _, c := range rest {
		c.st.upDeferred = true
		c.st.upFull = false
		// (1.0.7-beta16) Only the first restPrefetch deferred streams take
		// what the urgent ones leave; the others get nothing until they are
		// urgent. tgnet closes an upload connection 25 s after its last
		// reply, so a part fed in scraps while it waits dies half sent: the
		// beta15 field capture (01:45-01:49) had 4-6 connections per batch
		// with 16-105 KB up and nothing back, all wasted, for a 2.6x volume.
		// A stream left out only by the urgent cap (a fast link) still
		// shares, as it can make its deadline.
		// (1.0.7-beta19) Hold only while an urgent stream really has bytes
		// to send. A feasible stream can be one that is only waiting on the
		// session budget (nothing to send yet); holding the rest behind it
		// left the link idle with data waiting (beta18 field log 03:29-03:30:
		// liveQ = wantQ, streams 37 -> 56, eagain up to 64 s, no leader).
		if c.late && shared >= restPrefetch && feasibleSending > 0 {
			c.st.upHeld = true
			continue
		}
		shared++
		order = append(order, c.st.id)
	}
	return append(order, waiting...)
}

// urgentCapLocked (1.0.7-beta15) is how many bulk streams are served as urgent
// at once: as many parts as the measured rate can carry before tgnet's timer
// (tgRecvTimeout less the reply slack and urgentMargin), at least 1 and at
// most urgentMax. At ~50 KB/s and a 6-10 s round trip a 512 KiB part takes
// most of that window, so a second urgent part only made both late.
func (s *session) urgentCapLocked(part uint64, slack time.Duration) int {
	if s.upRateEff <= 0 || part == 0 {
		return urgentMax
	}
	window := (tgRecvTimeout - slack - urgentMargin).Seconds()
	// (beta25) Headroom: a second part only when the rate could carry each
	// of them twice over in the window (~110 KB/s for 512 KB parts), so a dip
	// to half the rate still lands both. At ~55 KB/s both used to start and
	// both missed tgnet's timer when the rate swung (40-120 KB/s in the field).
	n := int(s.upRateEff * max(window, 0) / (float64(part) * urgentHeadroom))
	return min(max(n, 1), urgentMax)
}

const urgentMargin = 2 * time.Second

// urgentHeadroom (beta25) is the rate margin a part needs before another
// urgent part may start beside it.
const urgentHeadroom = 2.0

// effUpRateLocked (1.0.7-beta17) is the bulk rate to schedule with. upRate
// only changes when acks arrive, so through a resolver outage it kept the last
// good figure (~120 KB/s in the beta16 log while ~12 KB/s got through) and
// parts looked feasible that weren't. Past upRateStale without a finished
// sample, the rate is what the current sample has acked so far, if lower.
func (s *session) effUpRateLocked(now time.Time) float64 {
	// (1.0.7-beta18) Idle is not a stall: with no bulk bytes unacked the
	// window just ages (30 s of quiet read as 1 B/s, so every part looked
	// late and the leader mode took over). Floor at upRate/8.
	if s.upRate == 0 || s.upWinStart.IsZero() || s.bulkUnackedLocked() == 0 {
		return s.upRate
	}
	el := now.Sub(s.upWinStart)
	if el < upRateStale {
		return s.upRate
	}
	return max(min(s.upRate, float64(s.upWinBytes)/el.Seconds()), s.upRate/8)
}

// bulkUnackedLocked (1.0.7-beta18) is the bulk bytes sent and not yet acked.
func (s *session) bulkUnackedLocked() uint64 {
	var n uint64
	for id, st := range s.streams {
		if st.upSentHi > st.sbase && !s.isLightLocked(id) {
			n += st.upSentHi - st.sbase
		}
	}
	return n
}

const upRateStale = 4 * time.Second

const (
	leaderStall = 12 * time.Second // (beta18) leader rotation after this long without ack progress
	lightSlow   = 8 * time.Second  // (beta18) a light reply slower than this is counted slow
)

// restPrefetch (1.0.7-beta16) is how many deferred bulk streams may use the
// room the urgent ones leave: the next in line starts early, the rest wait.
const restPrefetch = 1

// st0 is hi-lo, or 0 when lo is past hi.
func st0(hi, lo uint64) uint64 {
	if hi > lo {
		return hi - lo
	}
	return 0
}

// build fills a packet's frames into b (up to budget bytes) and records it as sent. It always
// produces at least minPlain bytes. Caller holds s.mu.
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
		s.trimLostLocked()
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
	// (1.0.7-beta27) Hole repairs go first: the oldest unacked range of a
	// stream that waited past 1.5 x srtt (see scanHolesLocked).
	for s.client && len(s.repairs) > 0 && room() > 3 {
		rp := s.repairs[0]
		st := s.streams[rp.id]
		if st == nil || st.reset || st.saborted || rp.hi <= st.sbase {
			s.repairs = s.repairs[1:]
			continue
		}
		lo, hi := max(rp.lo, st.sbase), min(rp.hi, st.send(), st.upSentHi)
		if lo >= hi {
			s.repairs = s.repairs[1:]
			continue
		}
		hdr := streamHeaderLen(rp.id, lo, int(hi-lo))
		if hdr >= room() {
			break
		}
		hi = min(hi, lo+uint64(room()-hdr))
		b = appendStream(b, rp.id, lo, st.sbuf[lo-st.sbase:hi-st.sbase], false, false)
		p.streams = append(p.streams, sentRange{id: rp.id, lo: lo, hi: hi})
		data = true
		s.noteWireLocked(hi-lo, hi-lo)
		s.repairs = s.repairs[1:]
	}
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
			if r.lo < st.sbase {
				// (1.0.7-beta38) never slice below the acked base.
				st.spending.trimBelow(st.sbase)
				continue
			}
			hi := min(r.hi, st.smax)
			if s.client && !st.openedClosed && hi > preOpenedBytes {
				// (1.0.7-beta28) not opened yet: only the first preOpenedBytes.
				if r.lo >= preOpenedBytes {
					break
				}
				hi = preOpenedBytes
			}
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
			if s.client {
				retx := uint64(0)
				if r.lo < st.upSentHi {
					retx = min(hi, st.upSentHi) - r.lo
				}
				if hi > st.upSentHi {
					st.pieceStarts = append(st.pieceStarts, max(r.lo, st.upSentHi))
				}
				s.noteWireLocked(hi-r.lo, retx)
			}
			st.upSentHi = max(st.upSentHi, hi)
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

// noteWireLocked (1.0.7-beta27) counts stream payload put in a packet and the
// part of it that was sent before. Caller holds s.mu.
func (s *session) noteWireLocked(sent, retx uint64) {
	if s.onWireUp != nil {
		s.onWireUp(sent, retx)
	}
}

// (1.0.7-beta27) Hole repair: when a stream's oldest unacked byte has waited
// longer than holeWaitFactor x srtt, its first piece is sent again at once on
// the fastest clean path instead of waiting for the loss timeout. Rate-capped
// at repairRate per second (burst repairBurst) so a fleet stall cannot turn
// into a resend storm; duplicates are dropped by offset at the server.
const (
	repairRate     = 4.0
	repairBurst    = 4.0
	repairMinWait  = 500 * time.Millisecond
	repairMaxBytes = 1024
)

// scanHolesLocked queues hole repairs. Caller holds s.mu.
func (s *session) scanHolesLocked(now time.Time) {
	if !s.client {
		return
	}
	if s.repairAt.IsZero() {
		s.repairTok, s.repairAt = repairBurst, now
	} else if dt := now.Sub(s.repairAt).Seconds(); dt > 0 {
		s.repairTok = min(s.repairTok+repairRate*dt, repairBurst)
		s.repairAt = now
	}
	srtt := s.ackRTT
	if srtt <= 0 {
		srtt = 2 * time.Second
	}
	wait := max(srtt*3/2, repairMinWait)
	for _, id := range s.rr {
		st := s.streams[id]
		if st == nil || st.reset || st.saborted {
			continue
		}
		if st.upSentHi <= st.sbase {
			st.holeAt = time.Time{}
			continue
		}
		if st.holeAt.IsZero() || st.holeBase != st.sbase {
			st.holeBase, st.holeAt = st.sbase, now
			continue
		}
		if now.Sub(st.holeAt) < wait {
			continue
		}
		if len(st.spending) > 0 && st.spending[0].lo <= st.sbase {
			continue // already queued again by the loss path
		}
		if slices.ContainsFunc(s.repairs, func(r sentRange) bool { return r.id == id }) {
			continue
		}
		if s.repairTok < 1 {
			return
		}
		hi := min(st.upSentHi, st.sbase+repairMaxBytes)
		if k, _ := slices.BinarySearch(st.pieceStarts, st.sbase+1); k < len(st.pieceStarts) {
			hi = min(hi, st.pieceStarts[k])
		}
		if c := st.sacked; len(c) > 0 && c[0].lo > st.sbase {
			hi = min(hi, c[0].lo)
		}
		s.repairs = append(s.repairs, sentRange{id: id, lo: st.sbase, hi: hi})
		s.repairTok--
		s.holeRepairs++
		st.holeAt = now
	}
}
