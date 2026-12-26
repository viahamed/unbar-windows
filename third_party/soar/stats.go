package soar

import "time"

// PathStat is a snapshot of one resolver path, for diagnostics: which
// resolvers carry the tunnel on the user's network, and how well.
type PathStat struct {
	Resolver    string        `json:"resolver"`            // host:port of the recursive resolver
	Transport   string        `json:"transport"`           // "udp" or "tcp" (TCP/53, or what Config.DialTCP makes of it)
	Verified    bool          `json:"verified"`            // has carried at least one authenticated answer
	Suspended   bool          `json:"suspended"`           // backed off after a run of losses
	Healthy     bool          `json:"healthy"`             // Go's own verdict: verified, usable now, and not on a run of losses
	Candidate   bool          `json:"candidate,omitempty"` // added by discovery
	RTT         time.Duration `json:"rtt"`
	Loss        float64       `json:"loss"` // fraction lost over the recent outcome window
	Inflight    int           `json:"inflight"`
	Window      float64       `json:"window"`
	NameLen     int           `json:"name_len"`            // current query-name cap
	AnswerLimit int           `json:"answer_limit"`        // answer size cap sizing has proven for this path; 0 until verified at that size
	SizeFailed  bool          `json:"size_failed"`         // a bigger answer size failed on this path, so its ceiling is real (1.0.5-beta5)
	SizeTest    int           `json:"size_test,omitempty"` // (beta36) answer size on trial now, bytes (0: none)
	SizeCeil    int           `json:"size_ceil,omitempty"` // (beta36) the failed size this path settled below, bytes (0: none)
	SizeSettled bool          `json:"size_settled"`        // no size trial open and the size search is done: top class proven, or one class below a failed ceiling (Unbar 1.0.7)
	RecordType  string        `json:"record_type"`
	Successes   int           `json:"successes"`
	LastSuccess time.Time     `json:"last_success,omitzero"`
	Succ        int           `json:"succ"`       // on-time successes (successes minus late arrivals)
	Late        int           `json:"late"`       // answers that arrived after the query was counted lost
	Expired     int           `json:"expired"`    // queries that expired unanswered (polls + data)
	Never       int           `json:"never"`      // expired queries still unanswered after the late grace
	HeldMeanMs  int64         `json:"heldMeanMs"` // mean server hold, milliseconds
	HeldMaxMs   int64         `json:"heldMaxMs"`  // max server hold, milliseconds
	DataAns     int           `json:"dataAns"`    // data-carrying answers, session-wide (same on every path)
	EmptyAns    int           `json:"emptyAns"`   // empty (poll) answers, session-wide (same on every path)
	DownBytes   uint64        `json:"downBytes"`  // payload bytes of data-carrying answers, session-wide
	UpBytes     uint64        `json:"upBytes"`    // payload bytes the server acknowledged, session-wide (1.0.51)
	// (1.0.5-beta9) Session-wide poll telemetry, same on every path:
	// whether the download is pinned at the cap (live == want == max)
	// or starved for answers (live < want, the network isn't answering).
	LiveQueries int `json:"liveQueries"` // DNS queries outstanding now (non-expired)
	WantQueries int `json:"wantQueries"` // polls fillLocked wants outstanding (beta7 floor + credit + backlog)
	Backlog     int `json:"backlog"`     // data the server has queued for this session
	// (1.0.7-beta18) Upload scheduling diagnostics, session-wide.
	RateCap         int    `json:"rateCap"`         // (beta19) this path's query rate cap, q/s (0: TCP or unused)
	CollapseCap     int    `json:"collapseCap"`     // (beta20) in-flight cap after a mass suspension, 0 = off
	LightEWMAMs     int64  `json:"lightEwmaMs"`     // (beta20) smoothed light reply latency
	LightN          int    `json:"lightN"`          // light request->reply samples
	LightSlow       int    `json:"lightSlow"`       // of those, slower than 8 s
	LightLatMeanMs  int64  `json:"lightLatMeanMs"`  // mean light request->reply latency
	LightLatMaxMs   int64  `json:"lightLatMaxMs"`   // worst light request->reply latency
	SlowBulk        uint64 `json:"slowBulk"`        // most bulk bytes unacked at a slow light reply
	LeaderRots      int    `json:"leaderRots"`      // leaders passed on after 12 s without acks
	UpRate          int64  `json:"upRate"`          // acked bulk uplink rate, B/s (smoothed)
	AbandonedUp     int64  `json:"abandonedUp"`     // (beta25) session-wide acked upload with no reply after it, at stream close
	LightPathN      int    `json:"lightPathN"`      // (beta24) light replies this path carried
	LightPathMeanMs int64  `json:"lightPathMeanMs"` // (beta24) their mean request->reply latency
	LightPathSlow   int    `json:"lightPathSlow"`   // (beta24) of those, slower than 8 s
	AckedUp         int64  `json:"ackedUp"`         // (beta27) stream bytes the server acked, each once, across sessions
	SentUp          int64  `json:"sentUp"`          // (beta27) stream payload put on the wire, across sessions
	RetxUp          int64  `json:"retxUp"`          // (beta27) of sentUp, bytes re-sent or duplicated
	HoleRepairs     int    `json:"holeRepairs"`     // (beta27) oldest-hole resends this session
	MaxInflight     int    `json:"maxInflight"`     // effective (adapted) MaxInflight cap the want is bounded by (1.0.5-beta10: rises to 512 when pinned on a clean network, falls back at once on loss)
}

// PathStats returns a snapshot of every path, in the order paths were added: configured
// resolvers first, then paths added later (TCP siblings under TCP "auto", and discovered
// resolvers).
func (c *Client) PathStats() []PathStat {
	c.mu.Lock()
	defer c.mu.Unlock()
	// (1.0.5-beta9) Session-wide poll telemetry, computed once: the
	// same lock order as run() — c.mu, then the session's mu.
	live := c.liveQueriesLocked()
	want, backlog := 0, 0
	var d PathStat // (beta18) session-wide upload diagnostics
	if cs := c.sess; cs != nil && cs.session != nil {
		cs.mu.Lock()
		want, backlog = cs.wantQueries(), cs.backlog
		d.LightN, d.LightSlow, d.LeaderRots = cs.lightLatN, cs.lightSlowN, cs.leaderRots
		d.LightEWMAMs = cs.lightEWMA.Milliseconds()
		if cs.lightLatN > 0 {
			d.LightLatMeanMs = (cs.lightLatSum / time.Duration(cs.lightLatN)).Milliseconds()
		}
		d.LightLatMaxMs, d.SlowBulk, d.UpRate = cs.lightLatMax.Milliseconds(), cs.lightSlowBulk, int64(cs.upRate)
		d.HoleRepairs = cs.holeRepairs
		cs.mu.Unlock()
	}
	now := time.Now()
	out := make([]PathStat, 0, len(c.paths))
	for _, p := range c.paths {
		heldMean := time.Duration(0)
		if p.heldN > 0 {
			heldMean = p.heldSum / time.Duration(p.heldN)
		}
		s := PathStat{
			Resolver:    p.addr.String(),
			Transport:   "udp",
			Verified:    p.verified,
			Suspended:   p.suspended.After(now),
			Healthy:     p.healthy(now),
			Candidate:   p.candidate,
			Loss:        p.lossRate(),
			Inflight:    p.inflight,
			Window:      p.cwnd,
			NameLen:     p.nameLen,
			RecordType:  "TXT",
			Successes:   p.successes,
			LastSuccess: p.lastSuccess,
			Succ:        p.successes - p.lateArrivals,
			Late:        p.lateArrivals,
			Expired:     p.expPoll + p.expData,
			Never:       p.neverArrived,
			HeldMeanMs:  heldMean.Milliseconds(),
			HeldMaxMs:   p.heldMax.Milliseconds(),
			DataAns:     c.ansData,
			EmptyAns:    c.ansEmpty,
			DownBytes:   c.downBytes,
			UpBytes:     c.upBytes.Load(),
			LiveQueries: live,
			WantQueries: want,
			Backlog:     backlog,
			// (1.0.5-beta10) Report the EFFECTIVE cap, so a field test can
			// see 512 when the adaptive cap has engaged (and 256 when it
			// has fallen back) instead of the static configured base.
			MaxInflight: c.effectiveMaxInflightLocked(),
			RateCap:     int(p.rlRate),
			LightN:      d.LightN, LightSlow: d.LightSlow, LightLatMeanMs: d.LightLatMeanMs,
			LightLatMaxMs: d.LightLatMaxMs, SlowBulk: d.SlowBulk, LeaderRots: d.LeaderRots, UpRate: d.UpRate,
			AbandonedUp: int64(c.abandonedUp.Load()),
			AckedUp:     int64(c.upBytes.Load()), SentUp: int64(c.sentUp.Load()), RetxUp: int64(c.retxUp.Load()),
			HoleRepairs: d.HoleRepairs,
			CollapseCap: c.collapseCap, LightEWMAMs: d.LightEWMAMs,
		}
		s.LightPathN, s.LightPathSlow = p.lightN, p.lightSlowN
		if p.lightN > 0 {
			s.LightPathMeanMs = (p.lightSum / time.Duration(p.lightN)).Milliseconds()
		}
		if p.tcp != nil {
			s.Transport = "tcp"
		}
		// The exported RTT is the effective one (see effRTT): a path
		// whose answers mostly arrive late has an on-time srtt that only
		// reflects the fast tail, and a late-only path has no srtt at
		// all — both would be ranked as the fastest (0 sorts first).
		// 0 here means the path never answered at all.
		s.RTT, _ = p.effRTT()
		if p.verified && !p.sizeAssumed {
			s.AnswerLimit = 512 + 48*p.sizeOK
		}
		// sizeFailedEver records that some bigger size was tried
		// and failed on this path. It is a flag of its own, not
		// derived from sizeCeil, because a bounded ceiling retest
		// can later pass and reopen the ceiling. The network test
		// needs this to tell "512 is the proven ceiling" from
		// "the vet ended before any size trial ran" (1.0.5-beta5,
		// 512 bug).
		s.SizeFailed = p.sizeFailedEver
		if p.test > 0 {
			s.SizeTest = 512 + 48*p.test
		}
		if p.sizeCeil <= p.maxClass {
			s.SizeCeil = 512 + 48*p.sizeCeil
		}
		// (Unbar 1.0.7) The network test keeps its vet running until the
		// size search has finished on each path (with a padding server
		// the trials prove themselves within seconds), instead of
		// stopping mid binary search with a too-low ceiling.
		s.SizeSettled = p.verified && p.test == 0 &&
			((p.sizeOK >= p.maxClass && !p.sizeAssumed) || p.sizeOK+1 == p.sizeCeil)
		if p.qtype == typeAAAA {
			s.RecordType = "AAAA"
		}
		out = append(out, s)
	}
	return out
}

// WireBytes returns cumulative wire payload bytes: upstream bytes the
// server acknowledged (each byte once — retransmissions never count
// twice) and downstream payload bytes of data-carrying answers. Unlike
// the countingConn totals in core (bytes handed to the Soar streams),
// these track what actually crossed the DNS link, so the dashboard
// speeds derived from them are real. (1.0.51)
func (c *Client) WireBytes() (up, down uint64) {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.upBytes.Load(), c.downBytes
}

// RawBytes returns every DNS byte sent to and received from resolvers this
// client run, headers included (see Client.rawUp): the data the network
// actually carried.
func (c *Client) RawBytes() (up, down uint64) {
	return c.rawUp.Load(), c.rawDown.Load()
}

// Established reports whether a session with the server is up.
func (c *Client) Established() bool {
	c.mu.Lock()
	cs := c.sess
	c.mu.Unlock()
	if cs == nil {
		return false
	}
	select {
	case <-c.done:
		return false
	default:
	}
	select {
	case <-cs.ready:
		return cs.session != nil && !cs.isClosed()
	default:
		return false
	}
}

// Liveness is the client-wide server liveness snapshot (unbar 1.0.5, server failover).
// LastAuth is the last answer the server authenticated, on any session (zero: none yet);
// LastErrAnswer and ErrAnswers are unauthenticated error answers from resolvers (they prove a
// resolver is reachable, not that the server is); Started is when the client was created.
type Liveness struct {
	LastAuth      time.Time
	AskingSince   time.Time // first query sent since LastAuth; zero when nothing was asked since
	LastErrAnswer time.Time
	ErrAnswers    int
	Started       time.Time
}

// Liveness returns the client's server liveness snapshot.
func (c *Client) Liveness() Liveness {
	c.mu.Lock()
	defer c.mu.Unlock()
	return Liveness{LastAuth: c.lastServerAuth, AskingSince: c.askingSince, LastErrAnswer: c.lastErrAns, ErrAnswers: c.errAns, Started: c.started}
}

// DrainStreamCloses (1.0.5-beta38) returns and clears the current session's
// stream close records: one line per upload-sized stream (or aborted one)
// that ended since the last call, oldest first, plus how many were dropped
// because the bounded buffer overflowed. Diagnostics only.
func (c *Client) DrainStreamCloses() (records []string, dropped int) {
	c.mu.Lock()
	var s *session
	if cs := c.sess; cs != nil {
		s = cs.session
	}
	c.mu.Unlock()
	// The session is nil until the handshake completes (no resolver
	// answered yet, or the network is down): nothing to drain then.
	c.endLogMu.Lock()
	ended := c.endLog
	c.endLog = nil
	c.endLogMu.Unlock()
	if s == nil {
		return ended, 0
	}
	recs, dropped := s.drainCloseLog()
	return append(ended, recs...), dropped
}
