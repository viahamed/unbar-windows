package soar

import (
	"bytes"
	"context"
	"crypto/ecdh"
	"crypto/ed25519"
	"crypto/rand"
	"encoding/binary"
	"errors"
	"fmt"
	"log/slog"
	"math"
	"net"
	"slices"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

// Config configures a tunnel client.
type Config struct {
	// DiagDst (beta29), when set, picks the streams (by dialed address) whose
	// uplink state is logged every streamDiagEvery with the stream closes.
	DiagDst   func(addr string) bool
	Zone      string
	ServerKey ed25519.PublicKey
	// Resolvers are recursive resolvers (host:port) to tunnel through. All are used at once.
	// May be empty when Discovery is enabled.
	Resolvers []string
	// Discovery finds more resolvers that carry the tunnel.
	Discovery Discovery
	// SafeQName is the name length every path starts at; some networks drop longer names (Iran
	// ~101). Paths probe up to MaxQName. Defaults 101 and 253.
	SafeQName, MaxQName int
	// Hold is how long the server may hold an idle poll before a path has an RTT
	// estimate. Once a path has one, each poll holds clamp(2*effRTT, 200ms, 1s)
	// instead; see path.adaptiveHold. Default 500ms.
	Hold time.Duration
	// MaxInflight caps queries outstanding across all paths. Default 128; at most 1,024, which
	// keeps pending queries well inside the DNS ID space.
	MaxInflight int
	// MaxPathWindow caps one path's queries outstanding. Default 32.
	MaxPathWindow int
	// MaxAnswer caps the DNS answer size (bytes) paths may probe up to. By default every path
	// starts at 512, which every network delivers, and grows only while larger answers keep
	// arriving: some networks silently drop large DNS responses (they look like amplification).
	// Default 1232.
	MaxAnswer int
	// StartAtMaxAnswer makes every path begin at the MaxAnswer class instead of probing up
	// from 512 (manual 1232: a good network stays at the highest cap from the first query).
	// It is not a hard pin: the usual 512-byte canary guard still compares large answers
	// against small ones and steps the path down if large answers are being dropped, so a
	// bad network falls back instead of never connecting. A stepped-down path retries the
	// failed class after a bounded, growing cooldown, so a transient failure does not
	// pin it below the chosen size for the whole session.
	StartAtMaxAnswer bool
	StreamWindow     uint64 // per-stream receive window. Default 256 KiB.
	SendBuffer       int    // per-stream send buffer. Default 64 KiB.
	MaxStreams       int    // Default 64; at most 256, so stream control frames fit the session's queue.
	// UpBudgetMin/UpBudgetMax (1.0.5-beta35) bound the session-wide budget
	// for unacked upstream bytes across all streams: ~3 s of the measured
	// ack rate, clamped to [UpBudgetMin, UpBudgetMax]. 0 (the default)
	// disables it. See session.upBudgetLocked.
	UpBudgetMin int
	UpBudgetMax int
	// DataGrade (1.0.5-beta35): when true, stream data rides only on
	// "data-grade" paths — at the full query name length (MaxQName) and
	// with loss below dataGradeMaxLoss — whenever at least one such path
	// is usable. Other paths still carry polls, acks and probes. See
	// dataGradeLocked.
	DataGrade bool
	// SessionIdle retires a session with no streams and no authenticated answer for this long:
	// the next Dial handshakes again rather than reuse a session the server may have ended
	// (an idle client sends nothing, and the reference server forgets a session after 2
	// minutes of silence). Keep it below the server's idle timeout. Default 90s.
	SessionIdle time.Duration
	// TCP controls TCP/53 paths: "auto" (default) adds one for a resolver whose UDP path never
	// answers, "on" adds one for every resolver up front, "only" uses TCP alone, "off" never
	// (except for resolvers StreamOnly reports).
	TCP string
	// StreamOnly reports resolvers that only speak a stream transport (DNS over
	// TCP, or DNS over TLS through DialTCP, e.g. port 853): they get a TCP path
	// from the start and never a UDP one, which would only time out, whatever
	// TCP says, "off" included. Optional. It runs with the client's lock held, including
	// when discovery adds a resolver, so it must return quickly and not call the Client.
	StreamOnly func(resolver string) bool
	// AlsoTCP (vendored change, unbar 1.0.5-beta51) reports resolvers that
	// get a TCP/53 path next to their UDP one from the start, as TCP "on"
	// does for every resolver: the resolver scan's vetting client uses it
	// for resolvers that answered over both in stage 1, so both transports
	// are verified even with TCP "auto". Optional; same rules as StreamOnly.
	AlsoTCP func(resolver string) bool
	// ListenPacket opens the client's UDP socket, and DialTCP its TCP/53 connections; a VPN
	// client points them past its own tunnel, a test harness through a proxy. Defaults: net.
	ListenPacket func(ctx context.Context, network, address string) (net.PacketConn, error)
	DialTCP      func(ctx context.Context, network, address string) (net.Conn, error)
	Logger       *slog.Logger
}

// maxLimitClass is the answer-size class for MaxAnswer (512 + 48*class bytes).
func (c *Config) maxLimitClass() int {
	if c.MaxAnswer <= 0 {
		return limitClasses - 1
	}
	return min(max((c.MaxAnswer-512)/48, 0), limitClasses-1)
}

func (c *Config) setDefaults() {
	if c.SafeQName <= 0 {
		c.SafeQName = 101
	}
	if c.MaxQName <= 0 {
		c.MaxQName = maxName
	}
	c.MaxQName = min(c.MaxQName, maxName)
	c.SafeQName = min(c.SafeQName, c.MaxQName)
	if c.Hold <= 0 {
		c.Hold = 500 * time.Millisecond
	}
	if c.MaxInflight <= 0 {
		c.MaxInflight = 128
	}
	c.MaxInflight = min(c.MaxInflight, maxInflightCap)
	if c.MaxPathWindow <= 0 {
		c.MaxPathWindow = 32
	}
	if c.StreamWindow == 0 {
		c.StreamWindow = 256 << 10
	}
	if c.SendBuffer <= 0 {
		c.SendBuffer = 64 << 10
	}
	if c.MaxStreams <= 0 {
		c.MaxStreams = 64
	}
	if c.SessionIdle <= 0 {
		c.SessionIdle = 90 * time.Second
	}
	c.MaxStreams = min(c.MaxStreams, maxStreamsCap)
	if c.Logger == nil {
		c.Logger = slog.New(slog.DiscardHandler)
	}
	if c.TCP == "" {
		c.TCP = "auto"
	}
	if c.ListenPacket == nil {
		var lc net.ListenConfig
		c.ListenPacket = lc.ListenPacket
	}
	if c.DialTCP == nil {
		d := &net.Dialer{Timeout: 5 * time.Second}
		c.DialTCP = d.DialContext
	}
	c.Discovery.setDefaults()
}

const (
	// maxInflightCap caps MaxInflight whatever it's set to. With expired queries kept for
	// lateGrace too, pending queries stay far below the 65,536 DNS IDs.
	maxInflightCap = 1024
	// adaptedMaxInflightHigh is the ceiling the adaptive MaxInflight cap may
	// rise to: 512, the value that collapsed the tunnel in the 1.0.49 field
	// test when raised blindly — so the cap only ever rises to it under the
	// rise rule in updateAdaptedMaxInflightLocked (pinned at the current cap
	// on a clean network), and falls back at once when the median loss
	// spikes. (1.0.5-beta10)
	adaptedMaxInflightHigh = 512
	// adaptRiseLoss / adaptFallLoss are the median-loss thresholds for the
	// adaptive MaxInflight cap and the want bonus: rise only below 0.15,
	// fall at once above 0.30. The median is over CARRIER paths (see
	// medianCarrierLossRateLocked), not the whole pool: the beta12 field
	// test showed the pool median stays high while the carriers are clean,
	// so the cap and the bonus never engaged. The beta8 loss cap still uses
	// the pool median. The gap between the thresholds is hysteresis, so
	// the cap does not flap on a network hovering at one threshold.
	// (1.0.5-beta10, carrier median 1.0.5-beta13)
	adaptRiseLoss = 0.15
	adaptFallLoss = 0.30
	// carrierMinSuccesses / carrierMinOutcomes define a CARRIER path for
	// the adaptive cap and want bonus (see medianCarrierLossRateLocked): a
	// verified path with at least 10 successes (on-time or late —
	// successes counts late arrivals too, see onLateSuccess) — a path
	// delivering data reaches that in seconds, while a barely-tried path
	// does not — and at least 10 outcomes recorded in the last
	// lossWindow (10 s), so it is carrying traffic right now, not
	// idling on a decayed rate.
	// (1.0.5-beta13)
	carrierMinSuccesses = 10
	carrierMinOutcomes  = 10
	// adaptRiseFrac is the fraction of the current effective cap that must
	// be live before the cap may rise: live >= 90% of the cap means the
	// download is actually pinned at it, not merely busy. (1.0.5-beta10)
	adaptRiseFrac = 0.9
	// (1.0.5-beta26) stage 2: the adaptive per-path window cap (winCap).
	// winCap starts at pathWindowStart — 64, the proven stage-1 value
	// (beta25: no collapse at 64), so a session never performs below
	// beta25 even if the raise gate stays closed — and may rise by
	// winCapRaiseStep, at most once per winCapRaiseEvery, to
	// pathWindowHigh, on a clean, full path; it drops back to
	// pathWindowFloor (32) at once on loss, RTT inflation, or suspension.
	// The drop floor is the floor, and re-ramping after a drop is allowed:
	// the 1.0.44 lesson is that loss here is censorship, not congestion,
	// so the window must never be pinned low — only the raised headroom
	// above the floor is ever taken away.
	//   - raise: loss below winCapRaiseLoss over at least
	//     winCapMinOutcomes in the last lossWindow, and effRTT below
	//     winCapRaiseRTT x baseEffRTT (the resolver queue is not filling).
	//     effRTT, not raw srtt: srtt mostly sees the fast tail.
	//   - drop: loss above winCapDropLoss, or effRTT above
	//     winCapDropRTT x baseEffRTT, or the path is suspended.
	// The adaptive logic governs in every regime, single- and
	// multi-path alike (1.0.5-beta30): the ≥3-carrier freeze is removed
	// — the beta28 field test on the full resolver pool showed the clean
	// paths saturated at MaxPathWindow 64 while the backlog was full, so
	// the frozen ceiling was the binding constraint on liveQ in
	// multi-path mode. The freeze's original reason (winCap starting at
	// 32, before any path has the 100 outcomes the first raise needs)
	// no longer applies since beta27 raised the start to 64.
	// (1.0.5-beta27) the gates were retuned on the beta26 field test: the
	// good path's loss (~0.10) sat above the old 0.05 raise gate, so the
	// window never rose from 32 — the raise gate is now 0.15 and the drop
	// gate 0.25, keeping the hysteresis gap, and the start is 64.
	// (1.0.5-beta28) the RTT baseline is now matched to the quantity the
	// gates measure: the old baseRTT was the minimum on-time srtt, while
	// effRTT returns lateSrtt whenever late answers exist — late answers
	// are slow by definition, so lateSrtt runs 2-4x srtt and the raise
	// gate (effRTT < 1.5x min-srtt) could almost never open while the
	// drop gate fired easily, pinning the window at 32 in all three
	// beta27 field tests. baseEffRTT is the minimum effRTT instead, so
	// a path with late answers is judged against its own slow tail.
	// (1.0.5-beta29) the ceiling rises to 128: beta28's field test proved
	// the ramp reaches and holds 96 cleanly (liveQ equals the window sum,
	// want above it), so the next step is 128. 256 stays out: 256/path x
	// 2 paths is 512 in flight, the total that collapsed the tunnel in
	// 1.0.49.
	// (1.0.5-beta30) the ≥3-carrier freeze is removed (see above): the
	// same raise/drop logic now governs in all regimes. With ~6 clean
	// paths at 128 each the total (768) exceeds the global cap (512
	// high), so the global cap binds instead — that is expected; it is
	// the safety valve.
	// (1.0.5-beta31) the ceiling rises to 192: beta30's field test proved
	// the multi-path unfreeze works — clean paths ramp to 128 and hold,
	// the 93 MB file downloaded fully, liveQ stays ~383 below the global
	// cap (512) while want and the backlog are full, so the window is
	// still the bottleneck. 256 stays out: 256/path x 2 paths is 512 in
	// flight, the total that collapsed the tunnel in 1.0.49.
	// (1.0.5-beta32) the ceiling rises to 256, the end point: beta31's
	// field test proved 192 reaches and holds — one path held 192 for
	// ~60 s in the download log, best 20 s window ~4.1 Mbps (the highest
	// pool-test peak yet), session healthy, liveQ stays ~380 below the
	// global cap (512) while want (385) and the backlog (255) are full,
	// so the window is still the bottleneck: the evidence gate for 256 is
	// met. 2 paths x 256 is 512 in flight, exactly the total that
	// collapsed the tunnel in 1.0.49 — the safety valves that did not
	// exist then (loss-gated global cap, per-path drop on loss/RTT/
	// suspension, floor 32) bound it now. Field protocol: test
	// single-8.8.8.8 first, watch for collapse, drop back to 192 if it
	// collapses.
	pathWindowFloor  = 32
	pathWindowStart  = 64
	pathWindowHigh   = 256
	winCapRaiseStep  = 16.0
	winCapRaiseEvery = 2 * time.Second
	// adaptEvery (1.0.5-beta48) is the most often fillLocked runs the
	// adapt hooks (MaxInflight, winCap, want bonus).
	adaptEvery        = 100 * time.Millisecond
	winCapRaiseLoss   = 0.15
	winCapDropLoss    = 0.25
	winCapMinOutcomes = 100
	winCapRaiseRTT    = 1.5
	winCapDropRTT     = 2.0
	// baseEffRTTWindow is how long a baseEffRTT baseline stays valid: the
	// minimum effRTT observed within it, re-seeded from the current
	// effRTT once it goes stale.
	baseEffRTTWindow = 60 * time.Second
	// wantBonusMax is the bonus added to the backlog term in wantQueries
	// when the server queue is saturated (backlog == saturatedBacklog):
	// 2+255+128 = 385, still below the 512 effective MaxInflight cap.
	// The bonus is loss-gated by updateWantBonusLocked, with the same
	// thresholds as the adaptive MaxInflight cap. (1.0.5-beta11)
	wantBonusMax = 128
	// saturatedBacklog is the backlog value that means the server queue is
	// saturated: the server reports queued packets in one byte, capped at
	// 255, so 255 means "at least 255 packets queued". (1.0.5-beta11)
	saturatedBacklog = 255
	// maxPending is a hard ceiling on pending queries (live and expired), so a free DNS ID
	// always exists and newTxnLocked's random pick always terminates.
	maxPending = 60000

	limitClasses = 16 // answer limit = 512 + 48*class
	// outcomeWindow is the loss ring: timestamped outcomes, so lossRate can count only
	// the last lossWindow. 256 slots hold minutes of outcomes at the per-path rates
	// seen in the field (a few per second), so the window is age-limited, not ring-limited.
	outcomeWindow = 256
	// lossWindow is how far back lossRate looks: long enough to usually hold at least
	// ~100 outcomes on a busy path, short enough that one loss burst stops dominating
	// the rate once it ages out. See lossRate.
	lossWindow = 10 * time.Second
	// lossMemoryHalfLife is how fast a path's last measured loss rate decays once its
	// 10 s outcome window has emptied: halved per interval, so a burst stops
	// dominating the rate instead of the path reading as healthy at once.
	// See lossRate. (1.0.5-beta8)
	lossMemoryHalfLife = 30 * time.Second
	// probeBudget is how many queries may be in flight on probe-class paths
	// (lossRate >= 0.5, or any path but the best-scoring one) at once: enough to
	// keep their loss rates fresh, few enough that traffic still concentrates
	// on the best path. See pickPathLocked. (1.0.5-beta8)
	probeBudget = 2
	// pollCreditMax caps the poll credit bucket: wantQueries counts at most 128 of
	// it, so the bucket can ride out a burst of data answers without growing
	// without bound. pollCreditDecay is how fast the bucket halves with no data
	// answers. (1.0.5-beta8; beta11 raised the counted share 32 -> 128, so the
	// credit term reaches 32+128 = 160.)
	pollCreditMax   = 128
	pollCreditDecay = 5 * time.Second
	// carrierIdleFloorAge is how long the Psiphon carrier may
	// receive nothing (with no backlog/credit/pending/hole)
	// before its 96 poll floor decays to the plain 32 floor.
	carrierIdleFloorAge = 30 * time.Second
	lateGrace           = 3 * time.Second
	helloRetry          = time.Second
	maxHelloPaths       = 16
	// idlePollFirst is the first gap between slow polls while no data is flowing; the
	// gap doubles after each idle poll, to idlePollMax. See fillLocked.
	idlePollFirst = 500 * time.Millisecond
	idlePollMax   = 10 * time.Second
	// idlePollMaxScreenOff is the idle-poll gap cap while the host
	// reports the screen off (SetScreenOn): nobody is waiting on
	// the tunnel, so a truly idle session polls at most twice a
	// minute. It stays well under the server's 2-minute session
	// idle timeout and Config.SessionIdle (90s), and it only ever
	// paces a truly idle session — busy sessions never arm the
	// gap (see fillLocked), so an upload is never slowed.
	idlePollMaxScreenOff = 30 * time.Second
	// warmupPollCap caps outstanding polls while a session is warming up (no
	// verified path yet, or the first warmupWindow after the first hello), so
	// polls can't crowd data and verification out of the path windows. See
	// fillLocked. (1.0.5-beta12: the old "any path unverified" rule never ended
	// when dead resolvers never verified.)
	warmupPollCap = 4
	warmupWindow  = 3 * time.Second
)

// Client tunnels streams through DNS.
type Client struct {
	cfg Config
	z   zone
	pc  net.PacketConn

	mu      sync.Mutex
	paths   []*path
	pending map[uint16]*pendingQuery
	sess    *clientSession
	wakeCh  chan struct{}
	done    chan struct{}
	once    sync.Once

	cands          []string // discovery candidates, in order
	candIdx        int
	lastCand       time.Time
	cachedVerified int
	cacheQ         chan []string // the latest verified set, for storeCache
	cacheDone      chan struct{} // closed once storeCache has flushed and exited

	lastDump time.Time
	// lastWarmup/lastLivePolls are the previous fillLocked pass's warm-up flag and
	// live poll count, for the SOAR_DEBUG dump in run(). Guarded by Client.mu.
	// (1.0.5-beta8)
	lastWarmup    bool
	lastLivePolls int
	// adaptedMaxInflight is the adaptive cap on queries outstanding across
	// all paths: it starts at cfg.MaxInflight and may rise to 512 only when
	// pinned on a clean network, falling back at once on loss (see
	// updateAdaptedMaxInflightLocked). Guarded by Client.mu.
	// (1.0.5-beta10)
	adaptedMaxInflight int
	// (1.0.7-beta20) collapse guard: collapseCap (0 = off) caps the
	// in-flight total after many paths were suspended at once; it rises by
	// collapseStep every collapseStepEvery. Guarded by Client.mu.
	collapseCap           int
	screenOff             atomic.Bool   // host screen state (SetScreenOn); paces idle polls
	fleetAlive, fleetSusp atomic.Int32  // (beta25) published for close records
	abandonedUp           atomic.Uint64 // (beta26) across sessions
	sentUp, retxUp        atomic.Uint64 // (beta27) stream payload put on the wire, and the re-sent part, across sessions
	endLogMu              sync.Mutex    // (beta26) guards endLog
	endLog                []string      // (beta26) session-end records, drained with the stream closes
	lastStreamDiag        time.Time     // (beta29)
	collapseAt            time.Time
	collapseStepAt        time.Time
	// lastIdleSweep is the last run() pass that closed idle streams; the sweep runs at
	// most once every 10 s. Guarded by Client.mu.
	lastIdleSweep time.Time
	// lastAdapt is the last fillLocked pass that ran the adapt hooks
	// (1.0.5-beta48); they run at most once per adaptEvery.
	lastAdapt time.Time
	// (1.0.7) Per-pass snapshot for fillLocked's send loop, valid while
	// passOn: the loss-penalty cap, each path's live (unexpired) queries, and
	// the queries sent since the loop last counted. Only sendLocked adds to
	// c.pending while a pass runs (answers and expiry need c.mu), so the
	// counts kept from these stay exact. Guarded by Client.mu.
	passOn      bool
	passLossCap float64
	passLive    map[*path]int
	passAdded   []*pendingQuery

	// 1.0.43 diagnostics (counters only, no behaviour): authenticated answers
	// split data vs empty, and downstream stream bytes, so the
	// loss rate can be checked against what actually arrived. All guarded by
	// Client.mu; see onAnswer, expireLocked, failLocked and onLateSuccess.
	ansData   int
	ansEmpty  int
	downBytes uint64 // payload bytes (len(plain)-2) of data-carrying answers
	// upBytes counts upstream payload bytes the server acknowledged,
	// each byte once (session.onAckedBytes / stream.onAcked). Unlike
	// the countingConn totals in core, this is what actually crossed
	// the DNS link — the dashboard's real upload speed. Atomic: the
	// ack hook runs under the session lock, outside Client.mu.
	// (1.0.51)
	upBytes atomic.Uint64
	// rawUp / rawDown count every DNS packet the client sends to or
	// receives from resolvers, with an estimated 28-byte IPv4+UDP (or
	// 40-byte TCP/IP) header each: queries, answers, polls, probes and
	// resends. This is what the phone's data plan pays for, unlike
	// upBytes/downBytes, which are only the payload inside.
	rawUp, rawDown atomic.Uint64
	peerCap        atomic.Int64 // (1.0.7-beta12) server stream cap learned from a refusal, 0 unknown

	// Server liveness for the app's server failover (unbar 1.0.5), guarded by Client.mu.
	// lastServerAuth is the last answer the server authenticated (data, poll or hello) on any
	// session; unlike clientSession.lastAuth it survives a re-handshake. errAns/lastErrAns count
	// unauthenticated error answers (SERVFAIL, REFUSED, unsigned NXDOMAIN, TC): a resolver that
	// returns them is reachable, so a run of them with no authenticated answer points at the
	// server (or its zone), not at the resolvers. started is when the client was created.
	lastServerAuth time.Time
	// askingSince is when the first query (hello, data or poll, on any session or path) went
	// out since the last authenticated answer; zero while nothing has been asked since. The
	// server is "silent" for now-askingSince: a client that asks nothing is idle, not cut off.
	askingSince time.Time
	lastErrAns  time.Time
	errAns      int
	started     time.Time
}

type path struct {
	// (1.0.7-beta19) per-resolver query rate cap (see rateOKLocked).
	rlRate    float64 // queries/s allowed now (0: not started)
	rlTokens  float64
	rlAt      time.Time // last token refill
	rlAdjAt   time.Time // last rate adjustment
	addr      *net.UDPAddr
	lastAnsAt time.Time // (beta29) when any answer last came back on this path
	tcp       *tcpLink  // nil for UDP
	sibling   bool      // a TCP path was added for this UDP path
	candidate bool      // added by discovery; pruned if it never answers
	created   time.Time
	// doomed: when a candidate with no RTT estimate first looked failed; it is pruned only
	// lateGrace later, so a late answer can still teach it its round trip (upstream v0.2.6, #20).
	doomed time.Time
	qtype  uint16 // record type carrying answers: TXT, or AAAA where TXT is refused
	srtt   time.Duration
	rttvar time.Duration
	hasRTT bool
	// lateSrtt/lateRttvar track the same EWMA over answers that arrived
	// after their query had already expired. On paths where most answers
	// are late, srtt mostly sees the fast tail: onLateSuccess must not
	// move it (the query was already counted lost), and only onLate
	// samples a late round trip into it, when the RTO looks too short.
	// An RTO built from srtt alone is shorter than the path's real
	// answer time and the path keeps expiring its own queries and
	// suspending itself. The late estimator lets the deadline learn
	// how long the path actually takes; see effRTT and onLateSuccess.
	lateSrtt   time.Duration
	lateRttvar time.Duration
	hasLateRTT bool
	cwnd       float64
	ssthresh   float64
	// 1.0.5-beta26 stage 2: the adaptive per-path window cap. winCap
	// starts at pathWindowStart (64, the proven stage-1 value) and may
	// rise to pathWindowHigh on a clean, full path; it drops back to the
	// floor (32) at once on loss, RTT inflation, or suspension. capWin is
	// updateWinCapLocked maintains once per fill pass: capWin follows
	// winCap in every regime (1.0.5-beta30: the ≥3-carrier freeze is
	// removed). baseEffRTT is the minimum
	// effRTT observed in the last baseEffRTTWindow, with when it was
	// observed: the baseline the raise/drop RTT gates judge queueing
	// against. It must be the same quantity the gates measure (effRTT,
	// not the on-time srtt): a path whose answers mostly arrive late has
	// a lateSrtt far above its srtt, so a min-srtt baseline would pin its
	// window at the floor (1.0.5-beta28). lastWinRaise is when winCap
	// last rose — a drop arms it too, so a re-ramp needs 2 s of clean
	// conditions after a drop.
	winCap       float64
	capWin       float64
	baseEffRTT   time.Duration
	baseEffRTTAt time.Time
	lastWinRaise time.Time
	inflight     int
	outcomes     [outcomeWindow]lossOutcome // one fate per query, with when it was recorded
	outIdx       int
	outN         int
	// lastRate/lastAt are the last loss rate the outcome window actually measured, and
	// when: once the 10 s window has emptied, lossRate returns this rate decayed
	// (halved per lossMemoryHalfLife) instead of 0, so a path that went quiet after
	// a loss burst doesn't read as healthy the moment its window empties.
	// (1.0.5-beta8)
	lastRate float64
	lastAt   time.Time
	// outSeq counts every record() write, monotonically: it lets a late answer tell
	// whether the outcome slot its loss went into is still that loss, or has since
	// been reused by the ring (see onLateSuccess). outEpoch counts the times the
	// outcome window was reset outright (failLocked, TXT refused), which reuses
	// slots without advancing the ring.
	outSeq   uint64
	outEpoch uint64

	// 1.0.43 diagnostics (counters only, no behaviour): per-path expiry and
	// late-arrival counts, and the server hold each authenticated answer
	// reported (plain[0] units of 10 ms). late : never is the drop-vs-delay
	// discriminator: a high late share means answers are delayed, a high never
	// share means they are dropped.
	lateArrivals int
	expPoll      int
	expData      int
	neverArrived int
	heldSum      time.Duration
	heldN        int
	heldMax      time.Duration
	consec       int
	suspended    time.Time
	// cwndAtSuspend is the window the path had when onLoss suspended it;
	// a late answer proving the path alive restores it (see onLateSuccess).
	// Only meaningful while the path is suspended.
	cwndAtSuspend float64
	dead          bool

	// (1.0.7-beta23) Backoff for a path that has never answered: after
	// unverifiedFreeFails failed queries, its next vetting probe waits
	// unvNext (5 s doubling to 5 min, see unverifiedBackoff). The beta22
	// field log had ten dead resolvers probed ~82 times each in 3 min.
	// Never removed: a private or recovering resolver still gets a probe
	// every 5 minutes at worst.
	unvFails int
	unvNext  time.Time

	// (1.0.7-beta24) Light reply latency by the path whose answer carried
	// the first downstream bytes after a light request: tests whether the
	// slow light replies ride slow (bulk) paths.
	lightN, lightSlowN int
	lightSum           time.Duration

	nameLen    int // current QNAME cap
	probeFails int // consecutive failed name-length probes (reset by any success at MaxQName)
	probing    bool
	probeNext  time.Time // earliest a new name-length probe may start (cooldown / re-validation due)
	successes  int

	// Answer size (class: 512+48*class bytes). sizeOK is the largest class shown to arrive and
	// sizeCeil the smallest shown not to (or one past maxClass). While probing, test is the class
	// under trial; queries alternate between it and sizeOK so the two are judged side by side.
	sizeOK         int
	sizeAssumed    bool // sizeOK was assumed at start (StartAtMaxAnswer), not yet proven by an answer
	sizeCeil       int
	maxClass       int
	test           int       // class on trial (0: none); == sizeCeil only for a ceiling retest
	sizeBlocked    time.Time // no probing until then
	sizeRetest     time.Time // earliest a settled ceiling (sizeOK+1 == sizeCeil) may be retried
	sizeSince      int       // successes at sizeOK since the last change
	sizeFails      int       // consecutive failed trials, for backoff
	sizeFailedEver bool      // some class has failed on this path (stats; survives a retest pass)
	testProven     int       // actually-large successes in the current trial
	sizeEpoch      uint64    // bumped whenever the size windows reset; invalidates late-loss refs
	testWin        outcomes  // outcomes at the class on trial (or at sizeOK, when guarding it)
	baseWin        outcomes  // outcomes of the comparison queries sent alongside
	alt            int
	lastHello      time.Time

	verified    bool // has answered at least once
	lastSuccess time.Time
	nextSeq     uint64
	maxAnswered uint64 // highest seq answered + 1
	// maxPollAnswered is the highest seq of a poll answered + 1. The server releases held polls
	// in the order they arrived, so a poll overtaken by later polls is lost, while one overtaken
	// by data queries, which the server answers at once, may just be held.
	maxPollAnswered uint64
}

// lossOutcome is one query fate in a path's loss window: whether the query was lost,
// and when the outcome was recorded, so lossRate can count only recent outcomes
// instead of the last few ring slots.
type lossOutcome struct {
	lost bool
	at   time.Time
}

type pendingQuery struct {
	txn      uint16
	p        *path
	sess     *clientSession
	question []byte
	sent     time.Time
	deadline time.Time
	pn       uint64
	hello    bool
	probe    bool
	expired  bool
	// lostDue (beta36): when an expired query's loss is reported to the
	// server (frLost), unless its answer arrives late first.
	lostDue time.Time
	seq     uint64 // per-path send order
	scout   bool   // carries no data: a hello or a probe of an unverified path
	// poll: carries no stream or control frames, so the server may hold it (SPEC §7.2) while
	// it answers later data queries at once.
	poll     bool
	errRcode int  // an error answer arrived (-1: none); it may be forged, so we keep waiting
	errTC    bool // that answer was truncated
	class    int  // the answer-size class this query asked for
	// hold is the server hold this query asked for (the path's adaptiveHold at send
	// time): the deadline, the early-expiry margin and the holdClass byte all read
	// this one value, so they can never disagree. (1.0.5-beta8)
	hold time.Duration
	// lossIdx/lossSeq/lossEpoch locate the outcome slot failLocked's onLoss wrote for
	// this query (the pre-call p.outIdx and p.outSeq, and the window epoch), so a
	// late answer can overwrite that loss instead of appending a new success.
	// lossRecorded is false when no loss was recorded (e.g. the TXT-refused branch
	// of failLocked, which resets the window instead of calling onLoss).
	lossIdx      int
	lossSeq      uint64
	lossEpoch    uint64
	lossRecorded bool
	// sizeLoss locates the answer-size fate slot failLocked recorded for this
	// query, so a late answer can flip that loss to a success in place
	// instead of appending a second outcome. sizeLateCounted makes that
	// late size accounting run at most once per query.
	sizeLoss        sizeFateRef
	sizeLateCounted bool
}

type clientSession struct {
	*session
	sid         uint16
	eph         *ecdh.PrivateKey // cleared once the handshake completes (1.0.7)
	ephPub      []byte           // eph's public key, kept to check late hello replies
	ready       chan struct{}
	established bool
	backlog     int
	used        bool      // a stream has been opened on it; guarded by session.mu
	firstHello  time.Time // when its first hello went out; guarded by Client.mu
	lastAuth    time.Time // last authenticated answer; guarded by Client.mu
	// unanswered is when the first query since the last authenticated answer went out (zero if
	// none has); guarded by Client.mu.
	unanswered time.Time
	// 1.0.44 ack-clocking and idle polling, guarded by Client.mu (see wantQueries and
	// fillLocked): dataSinceFill counts data-carrying answers since the last fill, each
	// earning the next query; idleAt/idleGap pace the slow poll while no data is flowing
	// (idleAt is when the next idle poll may go out, idleGap the current gap, 0 until
	// the first idle poll arms it at idlePollFirst). 1.0.45: "no data is flowing" means
	// truly idle — no streams, no control frames, no data in flight. A busy session
	// never arms the gap (see fillLocked).
	dataSinceFill int
	idleAt        time.Time
	idleGap       time.Duration
	// 1.0.5-beta8 poll credit bucket, guarded by Client.mu (see wantQueries):
	// each data-carrying answer earns 1/(1-lossBest) credit (capped at 5 per
	// answer, bucket capped at pollCreditMax), each poll sent spends 1. The
	// bucket lets a busy session poll above the 32 floor, up to 160, while it
	// is earning data answers; it decays (halved per pollCreditDecay with no
	// data answers) and resets to 0 when the session retires idle.
	pollCredit float64
	lastDataAt time.Time // when the last data-carrying answer arrived; zero if none yet
	// 1.0.5-beta11 saturated-backlog want bonus, guarded by Client.mu (see
	// updateWantBonusLocked): 0 or wantBonusMax (128). wantQueries adds it
	// to the backlog term only while the server queue is saturated
	// (backlog == saturatedBacklog); with no streams it never applies.
	wantBonus int
}

// errSessionIdle ends a session retired for idling; see Config.SessionIdle.
var errSessionIdle = errors.New("soar: session idle")

// unusedSessionIdle retires a session that has never carried a stream. The server ends such a
// session 15 s after its hello (SPEC 7.4), much sooner than an idle one. It is left behind when
// a Dial's context ends mid-handshake, as when another transport wins a race, and the
// handshake completes anyway.
const unusedSessionIdle = 10 * time.Second

// freshSessionGrace spares a session that has only just come up from unusedSessionIdle: a Dial
// waiting on its handshake is about to open a stream on it.
const freshSessionGrace = time.Second

// busy reports whether the session has streams open or frames still to deliver.
func (cs *clientSession) busy() bool {
	cs.mu.Lock()
	defer cs.mu.Unlock()
	return cs.busyLocked()
}

func (cs *clientSession) busyLocked() bool {
	return len(cs.streams) > 0 || len(cs.ctrlQ) > 0 || cs.dataInFlight()
}

// retireIfIdle ends an established session that has sat idle for limit, or for
// unusedSessionIdle if it never carried a stream, checking and closing under one lock so a
// stream can't open in between. Called with Client.mu held (for lastAuth and firstHello).
func (cs *clientSession) retireIfIdle(now time.Time, limit time.Duration) {
	cs.mu.Lock()
	defer cs.mu.Unlock()
	since := cs.lastAuth
	if !cs.used {
		limit = min(limit, unusedSessionIdle)
		// The server times an unused session from its hello, and a retried hello gets the
		// same session back, so a slow handshake has already used up part of the limit.
		if !cs.firstHello.IsZero() && now.Sub(cs.lastAuth) >= freshSessionGrace {
			since = cs.firstHello
		}
	}
	if !cs.closed && now.Sub(since) >= limit && !cs.busyLocked() {
		cs.pollCredit = 0 // 1.0.5-beta8: a retired session earns nothing again
		cs.closeLocked(errSessionIdle)
	}
}

func (cs *clientSession) isClosed() bool {
	if cs.session == nil {
		return false
	}
	cs.mu.Lock()
	defer cs.mu.Unlock()
	return cs.closed
}

// NewClient starts a client. It handshakes lazily on the first Dial.
func NewClient(cfg Config) (*Client, error) {
	cfg.setDefaults()
	if len(cfg.ServerKey) != ed25519.PublicKeySize {
		return nil, errors.New("soar: client needs the server's Ed25519 public key")
	}
	z, err := parseZone(cfg.Zone)
	if err != nil {
		return nil, err
	}
	if z.maxPayload(cfg.SafeQName) < 2+pubLen {
		return nil, errors.New("soar: SafeQName too short to carry a handshake under this zone")
	}
	if len(cfg.Resolvers) == 0 && !cfg.Discovery.Enabled {
		return nil, errors.New("soar: no resolvers and discovery is off")
	}
	pc, err := cfg.ListenPacket(context.Background(), "udp", ":0")
	if err != nil {
		return nil, err
	}
	c := &Client{cfg: cfg, z: z, pc: pc, pending: make(map[uint16]*pendingQuery),
		wakeCh: make(chan struct{}, 1), done: make(chan struct{}), started: time.Now()}
	c.adaptedMaxInflight = cfg.MaxInflight // (1.0.5-beta10) base cap; rises only via updateAdaptedMaxInflightLocked
	for _, r := range cfg.Resolvers {
		if err := c.addPathLocked(r); err != nil {
			cfg.Logger.Warn("bad resolver", "resolver", r, "err", err)
		}
	}
	if len(c.paths) == 0 && !cfg.Discovery.Enabled {
		pc.Close()
		return nil, errors.New("soar: no usable resolvers")
	}
	if cfg.Discovery.Enabled {
		c.cands = cfg.Discovery.candidates()
		if cfg.Discovery.Cache != nil {
			c.cacheQ, c.cacheDone = make(chan []string, 1), make(chan struct{})
			go c.storeCache(cfg.Discovery.Cache)
		}
	}
	go c.readLoop()
	go c.run()
	return c, nil
}

func (c *Client) addPathLocked(r string) error {
	ua, err := net.ResolveUDPAddr("udp", r)
	if err != nil {
		return err
	}
	for _, p := range c.paths {
		if p.addr.String() == ua.String() {
			return nil
		}
	}
	if c.cfg.TCP == "only" || (c.cfg.StreamOnly != nil && c.cfg.StreamOnly(r)) {
		c.paths = append(c.paths, c.newPath(ua, true))
		return nil
	}
	c.paths = append(c.paths, c.newPath(ua, false))
	if c.cfg.TCP == "on" || (c.cfg.TCP != "off" && c.cfg.AlsoTCP != nil && c.cfg.AlsoTCP(r)) {
		c.paths[len(c.paths)-1].sibling = true
		c.paths = append(c.paths, c.newPath(ua, true))
	}
	return nil
}

func (c *Client) newPath(ua *net.UDPAddr, tcp bool) *path {
	p := &path{addr: ua, cwnd: 4, ssthresh: float64(c.cfg.MaxPathWindow), winCap: pathWindowStart, capWin: float64(c.cfg.MaxPathWindow), created: time.Now(),
		nameLen: c.cfg.SafeQName, sizeCeil: c.cfg.maxLimitClass() + 1, maxClass: c.cfg.maxLimitClass(), qtype: typeTXT}
	if c.cfg.StartAtMaxAnswer {
		p.sizeOK = p.maxClass
		p.sizeAssumed = p.sizeOK > 0
	}
	if tcp {
		p.tcp = c.startTCP(ua.String())
	}
	return p
}

// addTCPSiblingsLocked gives a TCP path to each resolver whose UDP path has failed repeatedly
// without ever answering.
func (c *Client) addTCPSiblingsLocked() {
	if c.cfg.TCP != "auto" {
		return
	}
	for _, p := range c.paths {
		if p.tcp == nil && !p.sibling && !p.verified && p.outN >= 2 {
			p.sibling = true
			tp := c.newPath(p.addr, true)
			tp.candidate = p.candidate
			c.paths = append(c.paths, tp)
		}
	}
}

// Close shuts the client down.
func (c *Client) Close() error {
	c.once.Do(func() {
		// Under c.mu, so no snapshot is queued for the cache after the worker's final flush.
		c.mu.Lock()
		close(c.done)
		if c.sess != nil && c.sess.session != nil {
			c.sess.close(ErrClosed)
		}
		c.mu.Unlock()
		c.pc.Close()
		if c.cacheDone != nil {
			select {
			case <-c.cacheDone: // the newest verified set is stored
			case <-time.After(2 * time.Second):
			}
		}
	})
	return nil
}

func (c *Client) wake() { signal(c.wakeCh) }

// SetScreenOn tells the client whether the host screen is on.
// With it off, a truly idle session's slow poll gap may grow to
// idlePollMaxScreenOff instead of idlePollMax (battery/data).
// Turning the screen back on clamps an already-armed long gap
// back to the screen-on cap and makes the next idle poll due at
// once (then wakes the loop): after up to 30s of screen-off gaps
// path health may be stale, and the first dial after wake should
// not land on a dead path. Safe to call at any time; hosts that
// never call it keep the screen-on behaviour.
func (c *Client) SetScreenOn(on bool) {
	c.screenOff.Store(!on)
	if on {
		c.mu.Lock()
		if cs := c.sess; cs != nil {
			if cs.idleGap > idlePollMax {
				cs.idleGap = idlePollMax
			}
			if now := time.Now(); cs.idleAt.After(now) {
				cs.idleAt = now
			}
		}
		c.mu.Unlock()
	}
	c.wake()
}

// idlePollCap is the current idle-poll gap cap.
func (c *Client) idlePollCap() time.Duration {
	if c.screenOff.Load() {
		return idlePollMaxScreenOff
	}
	return idlePollMax
}

// DialContext opens a stream to addr (host:port) through the tunnel.
func (c *Client) DialContext(ctx context.Context, network, addr string) (net.Conn, error) {
	if len(addr) == 0 || len(addr) > 255 {
		return nil, errors.New("soar: bad address")
	}
	var cs *clientSession
	var st *stream
	var waited int
	var deadline time.Time
	for {
		var err error
		if cs, err = c.session(ctx); err != nil {
			return nil, err
		}
		cs.mu.Lock()
		st, err = cs.openStream()
		if err == nil {
			cs.used = true
			break
		}
		cs.mu.Unlock()
		// (1.0.7-beta11) At the stream cap, wait for a slot instead of failing at once. Apps
		// answer a failed connect by dialing again right away, so a burst (Telegram reopening
		// every connection to a DC, the field log of 2026-12-19 22:27:45-48: 52 dials failed
		// in 3 s, Telegram's own among them, and the tunnel health check with them) kept the
		// cap full. Streams free up as closes are acked, a round trip or two away.
		if errors.Is(err, errTooManyStreams) {
			if waited == 0 {
				deadline = time.Now().Add(streamSlotWait)
			}
			if time.Now().After(deadline) {
				return nil, err
			}
			waited++
			t := time.NewTimer(streamSlotPoll)
			select {
			case <-ctx.Done():
				t.Stop()
				return nil, err
			case <-t.C:
			}
			continue
		}
		// Another Dial retired the session as idle between our getting it and opening a stream:
		// the next call handshakes afresh.
		if !errors.Is(err, errSessionIdle) {
			return nil, err
		}
	}
	st.sbuf = append(append(st.sbuf, byte(len(addr))), addr...)
	st.spending.add(0, uint64(len(st.sbuf)))
	st.dst = addr
	cs.mu.Unlock()
	c.wake()
	return &Conn{st: st, local: c.pc.LocalAddr(), remote: tunnelAddr(addr)}, nil
}

// streamSlotWait bounds how long a dial waits for a free stream at the cap, and
// streamSlotPoll how often it looks.
const (
	streamSlotWait = 10 * time.Second
	streamSlotPoll = 100 * time.Millisecond
)

type tunnelAddr string

func (a tunnelAddr) Network() string { return "soar" }
func (a tunnelAddr) String() string  { return string(a) }

// session returns an established session, handshaking if needed.
func (c *Client) session(ctx context.Context) (*clientSession, error) {
	c.mu.Lock()
	cs := c.sess
	if cs != nil && cs.established {
		cs.retireIfIdle(time.Now(), c.cfg.SessionIdle)
	}
	if cs != nil && cs.isClosed() {
		cs = nil
	}
	if cs == nil {
		eph, err := ecdh.X25519().GenerateKey(rand.Reader)
		if err != nil {
			c.mu.Unlock()
			return nil, err
		}
		cs = &clientSession{eph: eph, ready: make(chan struct{})}
		c.sess = cs
		for _, p := range c.paths {
			p.lastHello = time.Time{}
		}
	}
	c.mu.Unlock()
	c.wake()
	select {
	case <-cs.ready:
		if cs.session == nil {
			return nil, ErrClosed
		}
		return cs, nil
	case <-ctx.Done():
		return nil, ctx.Err()
	case <-c.done:
		return nil, ErrClosed
	}
}

func (c *Client) run() {
	timer := time.NewTimer(time.Hour)
	defer timer.Stop()
	for {
		now := time.Now()
		c.mu.Lock()
		c.expireLocked(now)
		c.checkLivenessLocked(now)
		c.discoverLocked(now)
		c.addTCPSiblingsLocked()
		c.fillLocked(now)
		// 1.0.44: close streams that have gone quiet (zero bytes, no progress for
		// 120 s) so they stop holding the session open; at most once every 10 s,
		// and only while a session exists.
		if c.sess != nil && c.sess.session != nil && now.Sub(c.lastIdleSweep) >= 10*time.Second {
			c.lastIdleSweep = now
			c.sess.mu.Lock()
			c.sess.session.closeIdleStreams(now)
			c.sess.mu.Unlock()
		}
		if c.cfg.DiagDst != nil && now.Sub(c.lastStreamDiag) >= streamDiagEvery {
			c.lastStreamDiag = now
			c.streamDiagLocked(now)
		}
		if debugOn && now.Sub(c.lastDump) > 250*time.Millisecond {
			c.lastDump = now
			line := ""
			for _, p := range c.paths {
				tr := "u"
				if p.tcp != nil {
					tr = "t"
				}
				// 1.0.43 diagnostics: succ is on-time successes (successes counts late
				// ones too); held is the mean/max server hold this path reported.
				meanHeld := time.Duration(0)
				if p.heldN > 0 {
					meanHeld = p.heldSum / time.Duration(p.heldN)
				}
				line += fmt.Sprintf(" [%s/%s cw=%.1f cap=%.0f in=%d rtt=%v loss=%.2f v=%v succ=%d late=%d exp=%d never=%d held=%v/%v size=%d/%d/%d]", p.addr.IP, tr, p.cwnd, p.capWin, p.inflight, p.srtt.Round(time.Millisecond), p.lossRate(), p.verified, p.successes-p.lateArrivals, p.lateArrivals, p.expPoll+p.expData, p.neverArrived, meanHeld.Round(time.Millisecond), p.heldMax.Round(time.Millisecond), p.sizeOK, p.sizeCeil, p.test)
			}
			// 1.0.5-beta8: the last fill pass's warm-up flag and live poll count, so a
			// stalled dump line shows whether polls were capped by warm-up or by want.
			line += fmt.Sprintf(" warmup=%v livePolls=%d", c.lastWarmup, c.lastLivePolls)
			if c.sess != nil && c.sess.session != nil {
				c.sess.mu.Lock()
				line += fmt.Sprintf(" backlog=%d sent=%d lostQ=%d dataAns=%d emptyAns=%d downBytes=%d upBytes=%d", c.sess.backlog, len(c.sess.sent), len(c.sess.lostQ), c.ansData, c.ansEmpty, c.downBytes, c.upBytes.Load())
				c.sess.mu.Unlock()
			}
			dbg("cli paths%s", line)
		}
		next := c.nextDeadlineLocked(now)
		c.mu.Unlock()
		timer.Reset(next)
		select {
		case <-c.wakeCh:
		case <-timer.C:
		case <-c.done:
			return
		}
	}
}

// idleWake is how long run() sleeps, unless woken, when quietLocked finds
// nothing that needs the one-second floor (1.0.7: the floor used to hold
// forever, waking the radio-idle client once a second all night).
const idleWake = 30 * time.Second

// quietLocked reports whether nothing in the client needs a periodic pass:
// no queries pending, no handshake or busy session, no idle poll overdue and
// no collapse cap regrowing. Every timed event left (an idle poll, a
// suspension ending, a candidate's pace or pruning) has its own deadline in
// nextDeadlineLocked, and anything new (a Dial, a write, an answer) wakes
// run() at once. Caller holds c.mu.
func (c *Client) quietLocked(now time.Time) bool {
	if len(c.pending) > 0 || c.collapseCap > 0 || debugOn || c.cfg.DiagDst != nil {
		return false
	}
	cs := c.sess
	if cs == nil {
		return true
	}
	if !cs.established || cs.session == nil {
		return false // handshaking: hellos are retried on the floor
	}
	cs.mu.Lock()
	defer cs.mu.Unlock()
	if cs.closed {
		return true
	}
	// An idle session is quiet only while its next idle poll is scheduled:
	// a poll that is due but found no path is retried on the floor.
	return !cs.busyLocked() && cs.unanswered.IsZero() && cs.backlog == 0 &&
		!cs.idleAt.IsZero() && cs.idleAt.After(now)
}

func (c *Client) nextDeadlineLocked(now time.Time) time.Duration {
	next := now.Add(time.Second)
	if c.quietLocked(now) {
		next = now.Add(idleWake)
	}
	for _, q := range c.pending {
		d := q.deadline
		if q.expired {
			d = d.Add(lateGrace)
			if !q.lostDue.IsZero() && q.lostDue.Before(d) {
				d = q.lostDue
			}
		}
		if d.Before(next) {
			next = d
		}
	}
	for _, p := range c.paths {
		if p.suspended.After(now) && p.suspended.Before(next) {
			next = p.suspended
		}
		// A candidate waiting out its late grace is pruned when it ends (upstream v0.2.6).
		if !p.doomed.IsZero() && !p.verified && !p.hasRTT && p.outN >= 3 {
			if t := p.doomed.Add(lateGrace); t.Before(next) {
				next = t
			}
		}
		// (1.0.7) An unverified TCP candidate is pruned 10 s after it was
		// added (discoverLocked); wake for it now that an idle client
		// sleeps past the one-second floor.
		if p.candidate && !p.verified && p.tcp != nil {
			if t := p.created.Add(10*time.Second + time.Millisecond); t.After(now) && t.Before(next) {
				next = t
			}
		}
	}
	// 1.0.44: wake for the next idle poll, or the slow poll would wait out the
	// default above and poll slower than its gap.
	if c.sess != nil && c.sess.session != nil && !c.sess.idleAt.IsZero() && c.sess.idleAt.After(now) && c.sess.idleAt.Before(next) {
		next = c.sess.idleAt
	}
	// Discovery adds one candidate per pass: wake when the pace allows the next, or on a
	// network where nothing answers it would decay to the default above.
	if c.wantsCandidateLocked(now) {
		if t := c.lastCand.Add(c.cfg.Discovery.Pace); t.Before(next) {
			next = t
		}
	}
	return max(next.Sub(now), time.Millisecond)
}

// (1.0.7-beta19) Per-resolver query rate cap. A public resolver rate-limits a
// client that sends it hundreds of queries a second: in the beta18 field log
// four resolvers carried most of the load (one at ~320 q/s), then went to
// 0.25-0.38 loss together and the upload fell from ~83 to ~20 KB/s while ~40
// other paths sat nearly idle. Each path starts at pathRateStart q/s, grows
// 10% a second while its loss stays under pathRateGoodLoss, up to
// pathRateMax, and is cut to 70% each second its loss is over
// pathRateBadLoss, down to pathRateMin. TCP paths are not capped.
const (
	pathRateStart    = 200.0
	pathRateMin      = 30.0
	pathRateMax      = 250.0 // (beta21) was 1000: one resolver carried ~48% of answers in the beta20 log, then failed
	pathRateGoodLoss = 0.10
	pathRateBadLoss  = 0.20
)

func (p *path) rateOKLocked(now time.Time) bool {
	if p.tcp != nil {
		return true
	}
	if p.rlRate == 0 {
		p.rlRate, p.rlTokens, p.rlAt, p.rlAdjAt = pathRateStart, pathRateStart, now, now
	}
	if now.Sub(p.rlAdjAt) >= time.Second {
		switch loss := p.lossRate(); {
		case loss > pathRateBadLoss:
			p.rlRate = max(p.rlRate*0.7, pathRateMin)
		case loss < pathRateGoodLoss:
			p.rlRate = min(p.rlRate*1.1, pathRateMax)
		}
		p.rlAdjAt = now
	}
	burst := p.rlRate // one second's worth: a fill burst is not throttled
	if dt := now.Sub(p.rlAt).Seconds(); dt > 0 {
		p.rlTokens = min(p.rlTokens+p.rlRate*dt, burst)
		p.rlAt = now
	}
	return p.rlTokens >= 1
}

// unverifiedFreeFails is how many failed queries a never-answered path gets
// before its vetting probes back off (1.0.7-beta23).
const unverifiedFreeFails = 3

// deadVerifiedAfter is how long a verified path must go without an answer
// before its failures count toward the same backoff (1.0.7-beta24).
const deadVerifiedAfter = 30 * time.Second

// unverifiedBackoff is the wait before the next vetting probe of a path that
// has failed n queries without ever answering: (1.0.7-beta27) 5 s, doubling,
// capped at 5 min (was 2 s to 60 s). The path is never removed:
// 10.10.10.10 and 10.255.255.254 are likely the network's own DNS and answer
// now and then.
func unverifiedBackoff(n int) time.Duration {
	k := n - unverifiedFreeFails
	if k > 6 {
		k = 6
	}
	return min(5*time.Second<<k, 5*time.Minute)
}

// consecFailBackoff (1.0.7-beta27): a verified path with this many
// consecutive losses backs off the same way, without waiting for
// deadVerifiedAfter.
const consecFailBackoff = 10

func (p *path) usable(now time.Time) bool {
	return !p.dead && !p.suspended.After(now) && (p.tcp == nil || p.tcp.up.Load())
}

// effRTT is the RTT estimate the deadline is built from: the on-time EWMA,
// or the late-answer EWMA when it says the path is slower. A path whose
// answers mostly arrive late has an on-time srtt that only reflects the
// fast tail, so a deadline built from it expires queries the path would
// have answered, and the path suspends itself for being slow.
func (p *path) effRTT() (srtt, rttvar time.Duration) {
	srtt, rttvar = p.srtt, p.rttvar
	if p.hasLateRTT && p.lateSrtt > srtt {
		srtt, rttvar = p.lateSrtt, p.lateRttvar
	}
	return srtt, rttvar
}

// adaptiveHold is how long the server may hold an idle poll on p: twice the path's
// effective RTT, so a fast path's polls turn around quickly instead of waiting out
// the fixed 500 ms, clamped to [200ms, 1s]. The 200 ms floor is below it a poll
// returns empty before the server can attach data; the 1 s ceiling is below the
// server's 1.5 s MaxHold, and longer holds occupy cwnd/inflight slots and the
// server's held queue while delaying poll loss detection. A path with no RTT
// estimate yet falls back to the configured Hold. (1.0.5-beta8)
func (p *path) adaptiveHold(fallback time.Duration) time.Duration {
	if !p.hasRTT && !p.hasLateRTT {
		return fallback
	}
	srtt, _ := p.effRTT()
	return min(max(2*srtt, 200*time.Millisecond), time.Second)
}

// holdClassOf is the hold-class byte a hold encodes in the query header: units of
// 100 ms, capped at 15 (SPEC §7.2).
func holdClassOf(hold time.Duration) int {
	return min(int(hold/(100*time.Millisecond)), 15)
}

// rto is how long a query on p may take before it's presumed lost, excluding any hold.
func (p *path) rto() time.Duration {
	if !p.hasRTT && !p.hasLateRTT {
		return time.Second
	}
	srtt, rttvar := p.effRTT()
	return min(max(srtt+max(4*rttvar, 50*time.Millisecond), 200*time.Millisecond), maxRTO)
}

// maxRTO caps rto (upstream Soar v0.2.6, #18: was 3 s). Recursive resolvers retry upstream on
// their own timers, so a slow path can take several seconds; a late answer arrives up to
// lateGrace past the first 1 s timeout, so up to about 4 s, and the cap leaves room above that.
const maxRTO = 6 * time.Second

// lossRate is the share of queries lost over the last lossWindow (10 s). The old
// 20-slot ring read 1.0 after a single loss burst on a path with thousands of
// successes, because the ring held only the burst; a time window counts every
// outcome in the window, so bursts age out and long-lived paths report their real
// rate. With fewer than 100 outcomes in the window it uses all of them; with none
// in the window it returns the last measured rate decayed (halved per
// lossMemoryHalfLife) instead of 0: a path that went quiet after a loss burst must
// not read as healthy the moment its window empties, or the pick-path score would
// pile traffic onto it and the suspension trigger would trust a stale 0.
// (1.0.5-beta8 amnesia fix.) With no outcomes at all it returns 0.
func (p *path) lossRate() float64 {
	if p.outN == 0 {
		return p.decayedLastRate()
	}
	now := time.Now()
	n, lost := 0, 0
	for i := range p.outN {
		o := p.outcomes[i]
		if now.Sub(o.at) <= lossWindow {
			n++
			if o.lost {
				lost++
			}
		}
	}
	if n == 0 {
		return p.decayedLastRate()
	}
	rate := float64(lost) / float64(n)
	p.lastRate, p.lastAt = rate, now
	return rate
}

// decayedLastRate is the last window rate, halved per lossMemoryHalfLife since it
// was measured; 0 when no rate was ever measured.
func (p *path) decayedLastRate() float64 {
	if p.lastAt.IsZero() {
		return 0
	}
	return p.lastRate * math.Pow(0.5, float64(time.Since(p.lastAt))/float64(lossMemoryHalfLife))
}

// recentOutcomes counts the outcomes the path recorded within the last
// lossWindow (10 s): how much traffic it is carrying right now. A path with
// no recent outcomes is idle, suspended, or only getting the probe trickle,
// and must not count as a carrier — its lossRate would be the decayed last
// rate, which drifts toward 0 as its window empties and would read a dead
// path as clean. (1.0.5-beta13)
func (p *path) recentOutcomes() int {
	now := time.Now()
	n := 0
	for i := range p.outN {
		if now.Sub(p.outcomes[i].at) <= lossWindow {
			n++
		}
	}
	return n
}

func (p *path) record(lost bool) {
	p.outcomes[p.outIdx] = lossOutcome{lost: lost, at: time.Now()}
	p.outIdx = (p.outIdx + 1) % outcomeWindow
	p.outN = min(p.outN+1, outcomeWindow)
	p.outSeq++
}

func (p *path) onSuccess(now time.Time, rtt time.Duration) {
	p.record(false)
	p.consec = 0
	p.verified = true
	p.unvFails, p.unvNext = 0, time.Time{}
	p.lastSuccess = now
	p.successes++
	if rtt > 0 {
		p.sampleRTT(rtt)
	}
	if p.cwnd < p.ssthresh {
		p.cwnd++
	} else {
		p.cwnd += 1 / p.cwnd
	}
	// (1.0.5-beta26) the ceiling is the adaptive capWin updateWinCapLocked
	// maintains once per fill pass — winCap in every regime (1.0.5-beta30:
	// the ≥3-carrier freeze is removed) — never MaxPathWindow directly,
	// so winCap may rise above it, to 128.
	p.cwnd = min(p.cwnd, p.capWin)
}

// onLateSuccess records an authenticated answer that arrived after its query had
// already expired, for liveness only: it unfreezes lastSuccess/successes and resets
// the consecutive-loss run, so the path is not suspended again for a loss that has
// already been answered. It must not grow cwnd or move srtt — the query was already
// counted lost (failLocked ran onLoss) and its RTT is stale. Answer-size
// accounting for the late answer is separate (sizeLateOutcome, at the call
// sites): it flips the recorded size loss in place rather than appending.
// The query's inflight slot was already given back by
// failLocked, so this touches no inflight bookkeeping. The outcome window does NOT
// get a new success appended: record() is append-only, so appending here would leave
// the original loss slot in the window and the loss rate would keep counting an
// answered query as lost, while also double-counting the query. Instead the loss
// slot itself is overwritten with false (failLocked stored its index in q), which
// is what actually stops the loss rate counting it. The overwrite is skipped if
// the slot has since been reused — outcomeWindow or more records written after the
// loss, or a window reset in between — in which case the loss stays counted: a
// stale overwrite could flip a newer outcome.
// A late answer is also proof the path is alive right now, so if the path is
// currently suspended, the suspension is lifted and the window is restored to
// what the suspension cut it from (cwndAtSuspend), never below the current window:
// a live path must not sit parked at the 2.0 floor until its backoff elapses while
// its answers do arrive. A path that is not suspended gets no window change — the
// answer is late, so it must not grow cwnd.
func (p *path) onLateSuccess(now time.Time, q *pendingQuery, held time.Duration) {
	// Upstream Soar v0.2.6 (#18): a late poll's round trip, less the server's hold, is a
	// sample too, but only while p's rto looks too short: no estimate yet, or a run of two or
	// more expiries, and nothing on p answered in time since this poll was sent. Decided
	// before this answer updates consec and lastSuccess. A path answering on time is left
	// alone, since a late answer there may be a resolver's own retry.
	samplePoll := q != nil && q.poll && (!p.hasRTT && !p.hasLateRTT || p.consec >= 2) &&
		p.lastSuccess.Before(q.sent)
	if q != nil && q.lossRecorded && q.lossIdx >= 0 && q.lossIdx < outcomeWindow &&
		q.lossEpoch == p.outEpoch && p.outSeq-q.lossSeq <= outcomeWindow {
		// Only the lost flag flips: the outcome keeps its original time, so it
		// still counts (as a success) in the same loss window it was lost in.
		p.outcomes[q.lossIdx].lost = false
	}
	p.consec = 0
	p.verified = true
	p.unvFails, p.unvNext = 0, time.Time{}
	p.lastSuccess = now
	p.successes++
	p.lateArrivals++
	// Feed the late answer's age into the late RTT estimator (data queries
	// only — a poll's age includes the server hold, which the deadline
	// already adds separately). The age is the path's real answer time;
	// without it, srtt only ever sees the fast tail and the RTO stays
	// shorter than the path actually takes, so the path keeps expiring
	// its own queries. Same EWMA smoothing as onSuccess. This must not
	// move srtt itself: the query was already counted lost, and the
	// pick-path score reads srtt.
	if q != nil && (!q.poll || samplePoll) {
		// A late answer can only arrive within deadline+lateGrace of
		// sending; anything older is a caller that never set sent, and
		// must not poison the estimator.
		age := now.Sub(q.sent)
		if q.poll {
			age -= held
		}
		if age > 0 && age <= 10*time.Second {
			if !p.hasLateRTT {
				p.lateSrtt, p.lateRttvar, p.hasLateRTT = age, age/2, true
			} else {
				d := p.lateSrtt - age
				if d < 0 {
					d = -d
				}
				p.lateRttvar = (3*p.lateRttvar + d) / 4
				p.lateSrtt = (7*p.lateSrtt + age) / 8
			}
			// (1.0.5-beta28) the late estimator feeds effRTT, so the
			// matched baseline follows it here as well as in sampleRTT.
			p.noteEffRTT()
		}
	}
	if !p.suspended.IsZero() && p.suspended.After(now) {
		p.suspended = time.Time{}
		// (1.0.5-beta26) the restore is capped at the adaptive ceiling:
		// a path whose raised headroom was dropped (winCap back to the
		// 32 floor) restarts at the floor, not at the raised window the
		// suspension cut it from. The floor is the proven default, never
		// the 2.0 floor 1.0.44 removed, and re-ramping is allowed.
		p.cwnd = min(max(p.cwnd, p.cwndAtSuspend), p.capWin)
	}
}

// sampleRTT folds a query's round trip, less any time the server held it, into srtt and rttvar
// (RFC 6298 §2).
func (p *path) sampleRTT(rtt time.Duration) {
	if rtt <= 0 {
		return
	}
	if !p.hasRTT {
		p.srtt, p.rttvar, p.hasRTT = rtt, rtt/2, true
	} else {
		d := p.srtt - rtt
		if d < 0 {
			d = -d
		}
		p.rttvar = (3*p.rttvar + d) / 4
		p.srtt = (7*p.srtt + rtt) / 8
	}
	// (1.0.5-beta28) the baseline follows the same quantity the gates
	// measure: see noteEffRTT.
	p.noteEffRTT()
}

// noteEffRTT refreshes the matched RTT baseline after either input to
// effRTT changed — the on-time srtt (via sampleRTT) or the lateSrtt (via
// onLateSuccess): baseEffRTT is the minimum effRTT observed in the last
// baseEffRTTWindow. A baseline older than the window is re-seeded from
// the current effRTT, so a path that got slower long ago does not keep a
// low baseline forever. A path with no estimate yet (baseEffRTT == 0)
// blocks both the raise and the RTT drop, exactly as the old min-srtt
// baseline did. (1.0.5-beta28)
func (p *path) noteEffRTT() {
	eff, _ := p.effRTT()
	if eff <= 0 {
		return
	}
	if p.baseEffRTT == 0 || eff < p.baseEffRTT || time.Since(p.baseEffRTTAt) > baseEffRTTWindow {
		p.baseEffRTT, p.baseEffRTTAt = eff, time.Now()
	}
}

// onLate takes the round trip of a query that was sent at sent and answered after it expired, as
// a sample only when p's rto looks too short: p has no estimate yet, or its last two queries or
// more expired, and nothing on it was answered in time since this one was sent (see onAnswer). A
// single late answer on a path that's otherwise on time is left alone.
//
// The first estimate an unverified path gets this way clears its losses, which were timeouts too
// short for it, not signs that it's dead: they would rank it behind dead resolvers, and get a
// candidate dropped before a query could use what it learned. That happens once: a candidate that
// keeps failing with the learned timeout is dropped as before.
//
// (1.0.5-beta5, N1): restored from merge-1.0.5 @ c4fd500 — beta3 deleted it, so a late answer no
// longer seeded srtt and the first-estimate loss forgiveness was gone. It MUST run before
// onLateSuccess at both late-answer call sites: onLateSuccess resets consec and moves
// lastSuccess, which would hide the "rto too short" condition onLate reads.
func (p *path) onLate(sent time.Time, rtt time.Duration) {
	if (!p.hasRTT || p.consec >= 2) && p.lastSuccess.Before(sent) {
		first := !p.hasRTT
		p.sampleRTT(rtt)
		if first && p.hasRTT && !p.verified {
			p.outN, p.outIdx, p.consec = 0, 0, 0
			p.lastRate, p.lastAt = 0, time.Time{} // the losses were timeouts, not loss
			p.outEpoch++                          // the window was reset: any outstanding loss slot is stale
		}
	}
}

// onLoss counts runs of losses. Random loss is scattered among successes; a resolver's
// rate limit drops every query past its budget, so overload shows up as consecutive losses.
// 1.0.44: loss no longer cuts cwnd. The loss here is censorship, not congestion: cutting
// the window on every loss run pinned windows at 2.0 while the loss rate stayed high, and
// the window then never recovered. The window now only ever grows (onSuccess, up to
// MaxPathWindow) or floors on suspension below; MaxInflight stays the hard cap on
// queries outstanding.
func (p *path) onLoss(now time.Time) {
	p.record(true)
	// Suspension-trap guard: a suspension ends with consec still >= 5 and lastSuccess
	// stale, so the very next loss would re-suspend the path at once and it would only
	// ever get one fresh attempt per suspension. Once a suspension has expired, the
	// path gets a fresh run: consec restarts at 0, so re-suspension needs five fresh
	// consecutive losses. (A success resets consec outright via onSuccess, and a late
	// answer does the same via onLateSuccess.) Cleared here, on the first loss after
	// expiry, so this runs once per suspension episode.
	if !p.suspended.IsZero() && now.After(p.suspended) {
		p.consec = 0
		p.suspended = time.Time{}
	}
	p.consec++
	// Suspension needs evidence the path is really failing, not just a
	// run of losses: five consecutive expiries AND a recent loss rate
	// above half AND no success for 2 s. A healthy path whose answers
	// mostly arrive on time (field log 2026-11-22: 95% on-time, loss
	// ~0.16) used to suspend on a 2 s network blip and park at a
	// quarter window, and the parked paths shrank the total window
	// until the tunnel decayed 35 -> 3 KB/s. A genuinely dead path
	// still suspends once its window fills with losses.
	// 1.0.5-beta8: the backoff cap scales with the loss rate at trigger,
	// 5 s at 0.5 rising linearly to 15 s at 1.0: a barely-failing path is
	// retried sooner than a dead one. The first suspension is usually
	// consec 5, so 1 s either way; the cap only bites on repeat
	// suspensions, where the old fixed 15 s kept a recovering path
	// parked longest.
	lr := p.lossRate()
	if p.consec >= 5 && lr > 0.5 && now.Sub(p.lastSuccess) > 2*time.Second {
		capBackoff := min(max(5*time.Second+time.Duration((lr-0.5)*20*float64(time.Second)), 5*time.Second), 15*time.Second)
		backoff := min(time.Duration(1<<min(p.consec-5, 4))*time.Second, capBackoff)
		p.suspended = now.Add(backoff)
		// No window cut on suspension: the loss here is the network
		// dropping packets, not congestion, and cutting a healthy
		// path's window on a blip is what starved the tunnel.
		// Remember the window at suspension time; a late answer
		// proving the path alive restores it in onLateSuccess.
		p.cwndAtSuspend = p.cwnd
	}
}

// linkDown fails the queries in flight on a TCP link whose connection just closed.
func (c *Client) linkDown(l *tcpLink) {
	c.mu.Lock()
	now := time.Now()
	for _, q := range c.pending {
		if q.p.tcp == l && !q.expired && q.deadline.After(now) {
			q.deadline = now
		}
	}
	c.mu.Unlock()
	c.wake()
}

func (c *Client) anyUsableLocked(now time.Time) bool {
	for _, o := range c.paths {
		if o.verified && o.usable(now) {
			return true
		}
	}
	return false
}

// Answer-size control works like path-MTU discovery, but every verdict is a side-by-side
// comparison, because the losses that matter here are size-specific: some networks silently drop
// large DNS answers (they look like amplification), sometimes only once there's volume. Rate
// limits, random loss and outages hit small and large answers alike and must not move the size.
//
// Trial: once sizeOK has earned it, queries alternate between a larger class and sizeOK — the
// largest allowed first, then binary search below a failure. The trial passes if the larger class
// loses about as much as sizeOK did meanwhile, and fails if it loses clearly more.
// Guard: at a proven size above 512, every 4th query is a 512-byte canary; if the proven size
// starts losing clearly more than the canaries, it fails the same way.
//
// Both verdicts compare query fates, and every fate counts on both sides. That symmetry is
// load-bearing: an idle answer is small whatever cap was requested, so filtering small
// successes out of the large side while still counting its losses (whose would-be size is
// unknown) and counting every canary success manufactures excess large-side loss out of
// ordinary size-blind loss, and steps a proven or manual size down without cause. Counting
// the small success as a fate does not prove the cap, though: promotion and clearing an
// assumed size still require answers that actually crossed larger than the previous cap
// (testProven / proven below). Under load the server fills the cap, so real large-answer
// policing still shows up as excess fate loss against the canaries and steps the path down.
//
// A failed ceiling is not permanent: once the path has settled one class below it, the
// ceiling class is retried as an ordinary trial after a long, growing cooldown
// (sizeRetest), so a transient policing episode — or a manual 1232 that stepped down —
// can recover within the session without oscillating.
const (
	trialSamples = 16 // outcomes per side before a trial can pass
	earnTrial    = 8  // successes at sizeOK before a trial

	// sizeRetestBase is the first cooldown before a settled ceiling is
	// retried; it doubles per consecutive size failure, capped at
	// sizeRetestMax. Long on purpose: the gain is one 48-byte class, and
	// whatever polices large answers may penalise repeat offenders.
	sizeRetestBase = 15 * time.Minute
	sizeRetestMax  = 2 * time.Hour
	// sizeLateRetestDelay bounds how soon a late actually-large answer
	// that contradicts a failed ceiling may bring its retest forward.
	sizeLateRetestDelay = 5 * time.Minute
)

// worse reports whether a loses significantly more than b: by over a quarter of queries and by
// more than 3 standard errors of the difference, so loss that hits both alike never counts.
// Callers judge once per full window, not after every outcome, so noise gets few chances.
func worse(a, b *outcomes) bool {
	ka, kb := a.lostCount(), b.lostCount()
	gap := float64(ka)/float64(a.n) - float64(kb)/float64(b.n)
	pool := float64(ka+kb) / float64(a.n+b.n)
	se := math.Sqrt(pool * (1 - pool) * (1/float64(a.n) + 1/float64(b.n)))
	return gap > max(0.25, 3*se)
}

// blatant catches heavy size-specific loss early, at fixed checkpoints so chance gets few
// tries: nearly all large answers lost while every small one arrived.
func blatant(a, b *outcomes) bool {
	return (a.n == 8 || a.n == 16 || a.n == 24) && b.n >= 4 && a.lostCount()*8 >= a.n*7 && b.lostCount() == 0
}

func (p *path) nextClass() int {
	p.alt++
	switch {
	case p.test > 0:
		if p.alt%2 == 0 {
			return p.test
		}
		return p.sizeOK
	case p.sizeOK > 0 && p.alt%4 == 0:
		return 0
	}
	return p.sizeOK
}

// sizeFateRef locates one recorded answer-size fate, so a late answer can
// flip its own loss slot to a success instead of appending a second outcome
// for the same query. epoch/seq guard against the windows having reset or
// the ring slot having been reused in the meantime.
type sizeFateRef struct {
	win, idx   int
	seq, epoch uint64
}

const (
	sizeWinNone = iota
	sizeWinTest
	sizeWinBase
)

// sizeProven reports whether an answer of answerLen bytes actually proves
// its class: it crossed the network larger than the previous class's cap.
// An idle answer is small whatever cap was requested, so its arrival alone
// proves nothing about the cap (trial/assumed queries ask the server to
// pad, so proof still arrives idle when the server supports it).
func sizeProven(class, answerLen int) bool {
	return class == 0 || answerLen > 512+48*(class-1)
}

// resetSizeWindows clears both fate windows and invalidates every
// outstanding sizeFateRef into them.
func (p *path) resetSizeWindows() {
	p.testWin, p.baseWin = outcomes{}, outcomes{}
	p.testProven = 0
	p.sizeEpoch++
}

func (p *path) recordSizeFate(win int, lost bool) sizeFateRef {
	o := &p.testWin
	if win == sizeWinBase {
		o = &p.baseWin
	}
	idx, seq := o.record(lost)
	return sizeFateRef{win: win, idx: idx, seq: seq, epoch: p.sizeEpoch}
}

// sizeOutcome records one query fate. answerLen is the actual DNS answer
// length (0 when lost). Every fate is recorded on its side, small idle
// successes included, so step-down verdicts only ever compare like with
// like (see the accounting note above); proven is tracked separately and
// is the only thing that can promote a size or clear an assumed one. The
// returned ref locates a recorded loss for sizeLateOutcome.
func (p *path) sizeOutcome(class int, lost bool, answerLen int, now time.Time) sizeFateRef {
	proven := sizeProven(class, answerLen)
	var ref sizeFateRef
	switch {
	case p.test > 0: // a trial
		switch class {
		case p.test:
			ref = p.recordSizeFate(sizeWinTest, lost)
			if !lost && proven {
				p.testProven++
			}
		case p.sizeOK:
			ref = p.recordSizeFate(sizeWinBase, lost)
		default:
			return sizeFateRef{}
		}
		p.sizeTrialVerdict(now)
	case p.sizeOK > 0 && (class == p.sizeOK || class == 0): // guarding a proven size
		if class == 0 {
			ref = p.recordSizeFate(sizeWinBase, lost)
		} else {
			ref = p.recordSizeFate(sizeWinTest, lost)
		}
		if p.sizeGuardVerdict(now) {
			return ref
		}
		fallthrough
	default:
		if class == p.sizeOK && !lost {
			p.sizeSince++
			if proven {
				p.sizeAssumed = false
			}
		}
		p.maybeStartSizeTrial(now)
	}
	return ref
}

// sizeTrialVerdict judges the current trial from its fate windows. Passing
// additionally requires trialSamples actually-large answers: a window full
// of small idle successes is comparable evidence against failing the trial,
// but it is no proof the larger size crosses, so the trial simply continues
// (windows rolling) until large answers arrive or excess loss fails it.
func (p *path) sizeTrialVerdict(now time.Time) {
	full := p.testWin.n >= 2*trialSamples && p.baseWin.n >= 2*trialSamples
	switch {
	case blatant(&p.testWin, &p.baseWin) || full && worse(&p.testWin, &p.baseWin):
		p.sizeFailed(p.test, p.sizeOK, now)
	case full && p.testProven >= trialSamples:
		// (beta36) No absolute loss bar: worse() above already fails a
		// size that loses clearly more than sizeOK. On Iranian resolvers
		// with 45-90% loss the old "at most half lost" rule meant the
		// trial could never pass, so 22 of 48 paths in the beta35 log sat
		// at 512 bytes.
		// Not measurably worse, and large answers really arrived: keep
		// the larger size. A retest pass (the trial class was the
		// settled ceiling) proves the ceiling evidence stale, so the
		// ceiling reopens and ordinary binary probing resumes above;
		// if higher classes still fail, they fail as ordinary trials
		// with their own backoff and retest cooldown.
		retest := p.sizeCeil == p.test
		p.sizeOK, p.test, p.sizeSince, p.sizeFails = p.test, 0, 0, 0
		p.sizeAssumed = false
		if retest {
			p.sizeCeil = p.maxClass + 1
		}
		p.resetSizeWindows()
	}
}

// sizeGuardVerdict judges a proven/assumed size against its 512-byte
// canaries, reporting whether it failed. A full window that is not worse
// resets, so idle fate evidence never accumulates across windows.
func (p *path) sizeGuardVerdict(now time.Time) bool {
	full := p.testWin.n >= len(p.testWin.lost) && p.baseWin.n >= 8
	if blatant(&p.testWin, &p.baseWin) || full && worse(&p.testWin, &p.baseWin) {
		// (1.0.5-beta5, claim 23): a failed guard steps down ONE
		// class, not to 512 — sizeFailed's back argument is the
		// new sizeOK, and the failed class becomes the ceiling.
		p.sizeFailed(p.sizeOK, p.sizeOK-1, now)
		return true
	}
	if full {
		p.resetSizeWindows()
	}
	return false
}

// maybeStartSizeTrial starts the next answer-size trial once sizeOK has
// earned it: ordinary binary probing while there is room below the
// ceiling, or — once settled one class below a failed ceiling — a bounded
// retest of that ceiling after its cooldown. The retest is an ordinary
// trial (padded, side-by-side, proven-gated), and failing it pushes the
// next retest out by the growing sizeRetestBackoff, so recovery cannot
// oscillate faster than that cooldown.
func (p *path) maybeStartSizeTrial(now time.Time) {
	if p.test > 0 || p.sizeSince < earnTrial || !now.After(p.sizeBlocked) {
		return
	}
	switch {
	case p.sizeOK+1 < p.sizeCeil:
		if p.sizeCeil > p.maxClass { // nothing has failed yet: try the largest
			p.test = p.maxClass
		} else {
			p.test = (p.sizeOK + p.sizeCeil) / 2
		}
	case p.sizeOK+1 == p.sizeCeil && p.sizeCeil <= p.maxClass &&
		!p.sizeRetest.IsZero() && !now.Before(p.sizeRetest):
		p.test = p.sizeCeil
	default:
		return
	}
	if p.test <= p.sizeOK {
		p.test = 0
		return
	}
	p.resetSizeWindows()
}

// sizeLateOutcome folds an authenticated answer that arrived after its
// query had already expired (and been recorded lost) into the size
// accounting, exactly once. If its loss slot is still in the current
// windows it flips to a success in place — no second outcome is appended —
// and an actually-large answer counts toward trial proof / clears an
// assumed size, with the verdict re-judged on the corrected window. If the
// loss already drove a verdict (windows reset, ceiling set), one late
// sample does not instantly restore the size; it only brings the bounded
// ceiling retest forward, since a large answer demonstrably crossed.
func (p *path) sizeLateOutcome(q *pendingQuery, answerLen int, now time.Time) {
	if q == nil || q.sizeLateCounted {
		return
	}
	q.sizeLateCounted = true
	ref := q.sizeLoss
	q.sizeLoss = sizeFateRef{}
	proven := sizeProven(q.class, answerLen)
	if ref.win != sizeWinNone && ref.epoch == p.sizeEpoch {
		win := &p.testWin
		if ref.win == sizeWinBase {
			win = &p.baseWin
		}
		// The slot is still this query's only if the ring has not
		// wrapped back onto it since the loss was recorded.
		if ref.idx >= 0 && ref.idx < len(win.lost) &&
			win.seq-ref.seq <= uint64(len(win.lost)) && win.lost[ref.idx] {
			win.lost[ref.idx] = false
			switch {
			case p.test > 0:
				if ref.win == sizeWinTest && proven {
					p.testProven++
				}
				p.sizeTrialVerdict(now)
			case p.sizeOK > 0 && (q.class == p.sizeOK || q.class == 0):
				p.sizeGuardVerdict(now)
			}
		}
	}
	// An answer larger than the previous cap proves the current sizeOK
	// too, whatever class was asked for (e.g. a late top-class answer
	// after a step-down proves the class stepped down to).
	if p.sizeOK == 0 || answerLen > 512+48*(p.sizeOK-1) {
		p.sizeAssumed = false
	}
	if proven && q.class > 0 && q.class >= p.sizeCeil && p.test == 0 {
		deadline := now.Add(sizeLateRetestDelay)
		if p.sizeRetest.IsZero() || p.sizeRetest.After(deadline) {
			p.sizeRetest = deadline
		}
		if p.sizeBlocked.After(deadline) {
			p.sizeBlocked = deadline
		}
	}
	if p.test == 0 && q.class == p.sizeOK {
		p.sizeSince++
		p.maybeStartSizeTrial(now)
	}
}

// sizeRetestBackoff is the cooldown before a settled ceiling may be
// retried, doubling per consecutive size failure.
func sizeRetestBackoff(fails int) time.Duration {
	return min(sizeRetestBase<<min(max(fails, 0), 3), sizeRetestMax)
}

// sizeFailed records that answers of class don't arrive: it becomes the ceiling and the path
// falls back to class back. Trials back off exponentially, since whatever polices large answers
// may penalise repeat offenders and a bigger size isn't worth provoking it. The ceiling itself
// is retried after the longer sizeRetestBackoff once the path has settled below it.
func (p *path) sizeFailed(class, back int, now time.Time) {
	p.sizeCeil = min(p.sizeCeil, max(class, 1))
	p.sizeOK = min(back, p.sizeCeil-1)
	p.sizeFailedEver = true
	// sizeAssumed is deliberately left alone: an assumed start that steps
	// down is still assumed until an answer at the new size arrives, and a
	// proven size falling back to a proven size was never assumed.
	p.test, p.sizeSince = 0, 0
	p.resetSizeWindows()
	backoff := min(10*time.Second*time.Duration(1<<(2*min(p.sizeFails, 4))), 30*time.Minute)
	p.sizeBlocked = now.Add(backoff)
	p.sizeRetest = now.Add(sizeRetestBackoff(p.sizeFails))
	p.sizeFails++
}

// outcomes is a small sliding window of query fates. seq counts every
// record ever written into the window, so a late answer can tell whether
// its loss slot has since been reused by the ring.
type outcomes struct {
	lost [32]bool
	i, n int
	seq  uint64
}

func (o *outcomes) lostCount() int {
	k := 0
	for j := range o.n {
		if o.lost[j] {
			k++
		}
	}
	return k
}

// record appends one fate, returning its ring slot and sequence number.
func (o *outcomes) record(lost bool) (int, uint64) {
	idx, seq := o.i, o.seq
	o.lost[idx] = lost
	o.i = (o.i + 1) % len(o.lost)
	o.n = min(o.n+1, len(o.lost))
	o.seq++
	return idx, seq
}

// sizeTruncated: an answer of this class came back truncated (TC), so it's too big here.
func (p *path) sizeTruncated(class int, now time.Time) {
	if class > 0 {
		p.sizeFailed(class, min(p.sizeOK, class-1), now)
	}
}

func (c *Client) expireLocked(now time.Time) {
	// (1.1.0 beta20) A carrier hole may form after a query expired
	// and its lost report was deferred; while the hole blocks the
	// ordered carrier at zero, deferred reports go out at once
	// (see failLocked).
	carrierHole := false
	if cs := c.sess; cs != nil && cs.session != nil {
		cs.mu.Lock()
		carrierHole = cs.carrierHoleLocked()
		cs.mu.Unlock()
	}
	for txn, q := range c.pending {
		if q.expired {
			if !q.lostDue.IsZero() && (carrierHole || !now.Before(q.lostDue)) {
				c.reportLostLocked(q)
			}
			if now.After(q.deadline.Add(lateGrace)) {
				// 1.0.43 diagnostic: expired and still unanswered after the late
				// grace — the answer never arrived, as opposed to arriving late.
				q.p.neverArrived++
				delete(c.pending, txn)
			}
			continue
		}
		// Packet threshold: a query overtaken by three or more later answers on this path
		// was answered. For a poll, that later query must itself be a poll: the server
		// answers data queries at once while it holds polls, so being overtaken by those
		// is no sign of loss, but it releases held polls in arrival order, so a later poll
		// answered first means this one was lost. (seq counts every query, so with data
		// queries in between this can be the very next poll; the margin below still
		// allows for reordering.)
		answered := q.p.maxAnswered
		if q.poll {
			answered = q.p.maxPollAnswered
		}
		// The time margin matches the query's deadline: a poll may be held by the server
		// for up to its hold, so the margin adds it, as the deadline does. Without it a held
		// poll is declared lost while the server is still entitled to hold it.
		// The margin uses the effective RTT (see effRTT): with the
		// on-time estimate alone, a query on a slow-but-alive path is
		// expired early as soon as four later answers overtake it.
		srtt, rttvar := q.p.effRTT()
		margin := srtt + 2*rttvar
		if q.poll {
			margin += q.hold
		}
		// 1.0.5-beta8: back to upstream's four (v0.2.6): eight let a lost query sit
		// through twice as many answers before its slot freed.
		early := q.p.hasRTT && answered >= q.seq+4 && now.Sub(q.sent) > margin
		if now.Before(q.deadline) && !early {
			continue
		}
		q.expired = true
		// A held error answer may be forged, so it only counts once no real answer came in the
		// whole deadline; expired early by the packet threshold, the real one may yet arrive.
		trusted := !now.Before(q.deadline)
		if q.errTC && trusted {
			q.p.sizeTruncated(q.class, now) // answers this size get truncated here
		}
		c.failLocked(q, now, q.errRcode == rcodeRefused && trusted)
	}
}

// deadSessionAfter ends a session that gets no authenticated answer for this long while queries
// are outstanding. The server's signed "unknown session" reply is the fast path, but its signing
// is rate-limited, so this is what guarantees recovery when the server forgot us.
// (1.0.7-beta26) 15 s -> 45 s: a fleet-wide stall of 15-20 s (beta25 log,
// 13:40:29 and 13:42:09, 28-43 resolvers suspended together) ended the session
// and aborted every Telegram connection mid-part, so every part in flight was
// sent again. The server's signed "unknown session" reply still ends a
// session the server really forgot at once.
const deadSessionAfter = 45 * time.Second

// nameProbeInterval (1.0.48) is the cooldown after a failed name-length probe and the
// re-validation interval for a promoted path: a path that failed its probes retries after
// this long, and a promoted path re-proves MaxQName this often. Long enough that a
// transient loss burst cannot burn the attempts, short enough that a path recovers
// within ~90 s when conditions improve.
const nameProbeInterval = 90 * time.Second

// The clock runs from the first query sent since the last authenticated answer, not from the
// answer itself, so an idle session isn't presumed lost the moment traffic resumes.
func (c *Client) checkLivenessLocked(now time.Time) {
	cs := c.sess
	if cs == nil || !cs.established || cs.unanswered.IsZero() {
		return
	}
	if now.Sub(cs.unanswered) >= deadSessionAfter {
		cs.close(errors.New("soar: no authenticated answers; session presumed lost"))
	}
}

// failLocked handles a query that got no usable answer.
func (c *Client) failLocked(q *pendingQuery, now time.Time, refused bool) {
	p := q.p
	// 1.0.43 diagnostic: every failed query counts once, split by whether it
	// carried stream data or was an idle poll.
	if q.poll {
		p.expPoll++
	} else {
		p.expData++
	}
	p.inflight--
	// (beta24) A verified path that has answered nothing for
	// deadVerifiedAfter backs off the same way (10.10.10.10 in the beta23
	// log: 84 answers, then 643 unanswered queries in 5 min).
	if !p.verified || now.Sub(p.lastSuccess) > deadVerifiedAfter || p.consec >= consecFailBackoff {
		p.unvFails++
		if p.unvFails >= unverifiedFreeFails {
			p.unvNext = now.Add(unverifiedBackoff(p.unvFails))
		}
	}
	if q.probe {
		p.probing = false
		p.probeFails++
		// 1.0.48: demotion is probe-specific, not loss-triggered. The old
		// code demoted a promoted path on any 3 consecutive losses, which
		// at field loss rates (5-14%) fires every few seconds — ordinary
		// loss is not evidence that long names fail. A failed probe is
		// only weak evidence on its own (one query can always be lost),
		// so a promoted path demotes only after two consecutive failed
		// probes with no authenticated answer in between; the next probe
		// is one interval away either way, so the attempts cannot burn
		// in a single loss burst.
		p.probeNext = now.Add(nameProbeInterval)
		if p.probeFails >= 2 && p.nameLen > c.cfg.SafeQName {
			p.nameLen = c.cfg.SafeQName
			p.probeFails = 0
		}
	}
	if refused && p.qtype == typeTXT {
		// Some resolvers refuse TXT (seen in Iran): carry answers in AAAA records instead.
		p.qtype = typeAAAA
		p.outN, p.outIdx, p.consec, p.suspended = 0, 0, 0, time.Time{}
		p.lastRate, p.lastAt = 0, time.Time{} // the window was reset: no rate survives it
		p.outEpoch++                          // the window was reset: any outstanding loss slot is stale
	} else {
		if refused {
			p.consec += 2
		}
		// Record where onLoss is about to write this query's loss, so a late
		// answer can overwrite that slot instead of appending a new outcome.
		q.lossIdx, q.lossSeq, q.lossEpoch, q.lossRecorded = p.outIdx, p.outSeq, p.outEpoch, true
		p.onLoss(now)
		q.sizeLoss = p.sizeOutcome(q.class, true, 0, now)
		// Never suspend every path: with nothing in flight nothing can recover, and the
		// session would be presumed lost. The last usable one keeps probing at a window of 1.
		if p.suspended.After(now) && !c.anyUsableLocked(now) {
			p.suspended = time.Time{}
		}
	}
	if q.hello || q.sess == nil || q.sess.session == nil {
		return
	}
	cs := q.sess
	cs.mu.Lock()
	cs.declareLost(q.pn)
	if refused || !q.expired {
		cs.queueLostLocked(q.pn)
	} else if cs.carrierHoleLocked() {
		// (1.1.0 beta20) The Psiphon carrier is one ordered stream:
		// out-of-order bytes behind a missing piece deliver nothing,
		// so the download sits at zero for the whole lostReportDelay
		// plus the re-send round trip. Report at once while a hole
		// blocks the carrier; the cost is a duplicate re-send
		// (dropped by offset) for each answer that still arrives
		// late during the hole, against seconds of zero — and
		// every genuinely lost data answer is a future hole
		// repaired early. Non-Psiphon sessions keep the beta36
		// delay.
		cs.queueLostLocked(q.pn)
	} else {
		// (beta36) The server re-sends a reply the moment it hears the
		// query was lost, so a late answer then arrives twice. In the
		// beta35 download log about 20% of queries expired and almost
		// half of those were answered late; their replies went out again
		// (20 MB delivered, 33 MB on the wire). Report the loss only if
		// no late answer came within lostReportDelay.
		q.lostDue = now.Add(lostReportDelay)
	}
	cs.mu.Unlock()
}

// lostReportDelay (beta36) is how long an expired query waits for a late
// answer before its loss is reported to the server.
const lostReportDelay = 1200 * time.Millisecond

// reportLostLocked sends the deferred loss report of an expired query.
// Caller holds Client.mu.
func (c *Client) reportLostLocked(q *pendingQuery) {
	q.lostDue = time.Time{}
	cs := q.sess
	if cs == nil || cs.session == nil {
		return
	}
	cs.mu.Lock()
	cs.queueLostLocked(q.pn)
	cs.mu.Unlock()
}

// wantQueries is how many queries the session wants outstanding with nothing else to send.
// 1.0.44: ack-clocked. The old fixed floor of 32 flooded polls every cycle even when
// most answers came back empty (field: ~90% empty), and the 1.0.42 floor of 8 was still
// a rate limiter in its own right. Now each data-carrying answer since the last fill
// (dataAnswers, read and reset by fillLocked once per pass) earns the next query, so
// the poll rate follows the data rate instead of the cycle rate.
// 1.0.45: ack-clocking alone starved busy sessions in the field (1.0.44: paths
// healthy, windows at 32, yet ~1-5 KB/s — no data answers arrived, so credit stayed
// 0 and the session fell into idle polling with streams open). While streams are
// open the floor is 32 again, the proven 1.0.43 value: guaranteed query volume
// matters more than the empty-poll flood, which 1.0.43 showed causes no resolver
// rate-limiting. A session with no streams at all keeps the slow poll below.
// 1.0.47: the 32 floor itself became the throttle in the field (1.0.46: held
// polls occupy ~half the per-path window slots for up to 500 ms, crowding out
// data queries and capping upstream at ~5.4 KB/s). The floor is 8: enough held
// polls for the server to always have one to answer, while freeing ~24 slots
// for data queries. The 1.0.45 stream-aware idle fix is untouched, so a busy
// session still never idles.
// 1.0.49: the 1.0.48 field test showed the download is poll-rate-limited
// (~100 answers/s at the floor of 8, Go down ~50-94 KB/s) while the upload
// already runs near the MaxInflight ceiling — and with name_len=253 each
// data query now carries ~5x the payload, so held polls crowd data out
// far less than they did at 101. The floor is 16: the midpoint between
// the working 8 and the crowding 32. If the field test shows the upload
// regressing, the floor goes back to 8.
// 1.0.5-beta7: floor raised to 32 for the field test, to lift the
// poll-rate limit on downloads on lossy networks. If the upload
// regresses, the floor goes back to 16.
// 1.0.5-beta8: the floor is a credit bucket, not a fixed count. Each
// data-carrying answer earns 1/(1-lossBest) credit (see earnPollCreditLocked),
// each poll sent spends 1, so a session earning data answers may poll up to
// 128 above the floor — 160 in all — while a session earning nothing stays at
// the beta7 floor of 32. Only the bucket's contribution is clamped to 128:
// the backlog term (2+backlog) can exceed 160 when the server has data queued
// and must stay as-is, still bounded by MaxInflight. With no streams the want
// stays 0-1 exactly as before: an idle session never earns credit.
// 1.0.5-beta11: (A) when the server queue is saturated (backlog == 255, the
// one-byte cap) the backlog term gains the loss-gated wantBonus (0 or 128),
// so want reaches 2+255+128 = 385 — still below the 512 effective
// MaxInflight cap. The bonus is computed once per fill pass by
// updateWantBonusLocked and only takes effect while saturated. (B) The
// credit term counts up to 128 of the bucket instead of 32.
func (cs *clientSession) wantQueries() int {
	if len(cs.streams) == 0 {
		if len(cs.toAck) > 0 || cs.dataInFlight() {
			return 1
		}
		return 0
	}
	backlogTerm := 2 + cs.backlog
	if cs.backlog == saturatedBacklog {
		backlogTerm += cs.wantBonus
	}
	floor := 32
	// (1.1.0) While the Psiphon carrier stream is active the poll
	// floor is 96, not 32. All Psiphon traffic is inside that one
	// ordered stream: when a lost answer stalls it, no data
	// answers arrive, poll credit decays, and want collapsed to
	// the 32 floor exactly when queries were needed to clock
	// acks, grants and hole repair back — then the burst refilled
	// credit and polls flooded, overshooting into loss again
	// (beta19 burst/zero sawtooth). 96 stays under the server's
	// 128 held-query cap and under every other guard (path
	// windows, per-resolver rate cap, loss-gated MaxInflight),
	// and applies only while a priority stream exists, so
	// non-Psiphon tuning is unchanged.
	// The 96 floor decays back to 32 when the carrier is idle:
	// no bytes waiting, no server backlog, no hole, no poll
	// credit and nothing received on it for carrierIdleFloorAge.
	// An idle Psiphon tunnel otherwise held 96 polls outstanding
	// indefinitely (battery/data) for traffic that is not there;
	// the first new byte/backlog/credit restores 96 at once.
	// Caller holds cs.mu.
	now := time.Now()
	for _, st := range cs.streams {
		if st != nil && st.upPriority {
			if cs.backlog > 0 || cs.pollCredit >= 1 || st.wantsSend() ||
				len(st.rgot) > 0 || now.Sub(st.upLastDown) < carrierIdleFloorAge {
				floor = 96
			}
			break
		}
	}
	return max(floor, backlogTerm, 32+min(int(cs.pollCredit), 128))
}

// decayPollCredit halves the poll bucket per pollCreditDecay with no data answers.
// Called once per fillLocked pass; lastDataAt advances to now so the decay
// compounds correctly across passes. (1.0.5-beta8)
func (cs *clientSession) decayPollCredit(now time.Time) {
	if cs.pollCredit <= 0 || cs.lastDataAt.IsZero() {
		return
	}
	if elapsed := now.Sub(cs.lastDataAt); elapsed >= pollCreditDecay {
		cs.pollCredit *= math.Pow(0.5, float64(elapsed)/float64(pollCreditDecay))
		cs.lastDataAt = now
	}
}

// updateWantBonusLocked moves the saturated-backlog want bonus once per fill
// pass (called from fillLocked, under Client.mu), with the same loss gating
// as the adaptive MaxInflight cap (same thresholds, same hysteresis):
//   - Rise: carrier median loss over at least 3 carrier paths below 0.15
//     raises the bonus to wantBonusMax (128). The bonus only takes effect
//     in wantQueries while the server queue is saturated (backlog == 255),
//     so a clean network arms it and the download uses it as soon as the
//     server has data queued.
//   - Fall: carrier median loss above 0.30 over at least 3 carrier paths
//     drops the bonus to 0 at once. The fall uses the carrier
//     signal too: in the target scenario the pool median is ~0.9, so a
//     pool-median fall would undo every rise at once and the bonus could
//     never stay armed. Safety is preserved because the fall fires the
//     moment the carriers themselves get lossy — the 1.0.49 collapse was
//     mass losses on the paths carrying traffic, and that is exactly what
//     the carrier signal measures.
//   - Hold: with fewer than 3 carrier paths the bonus stays where it is
//     (1.0.5-beta13 review fix S2). The old fall fired here at once —
//     and beta13 counts fast-churning carriers, not slow-moving verified
//     paths, so a single carrier suspension (1-15 s) flapped the bonus
//     128 -> 0. Trade-off, decided explicitly: a 1-2 carrier session
//     that is genuinely lossy no longer falls fast — the beta8 loss cap
//     (still the pool median) and path suspensions remain the guards.
//   - Between 0.15 and 0.30 the bonus stays where it is.
//
// The bonus never applies with no streams (wantQueries returns 0/1 there).
// (1.0.5-beta11, carrier median 1.0.5-beta13)
func (c *Client) updateWantBonusLocked() {
	cs := c.sess
	if cs == nil {
		return
	}
	median, n := c.medianCarrierLossRateLocked()
	if n >= 3 && median > adaptFallLoss {
		cs.wantBonus = 0
		return
	}
	if n >= 3 && median < adaptRiseLoss {
		cs.wantBonus = wantBonusMax
	}
}

// updateWinCapLocked adapts the per-path window cap (winCap) once per fill
// pass (called from fillLocked, under Client.mu). (1.0.5-beta26 stage 2)
//
// Each path is raised or dropped by its own signal (see dropWinCapLocked /
// raiseWinCapLocked), and its ceiling (capWin) and ssthresh follow winCap,
// so cwnd grows toward winCap — in every regime, single- and multi-path
// alike. (1.0.5-beta30) the ≥3-carrier freeze is removed: the beta28 field
// test on the full resolver pool showed the clean paths saturated at
// MaxPathWindow 64 while the backlog was full, so the frozen ceiling was
// the binding constraint on liveQ in multi-path mode. The freeze's
// original reason — winCap starting at 32, before any path has the 100
// outcomes the first raise needs — no longer applies since beta27 raised
// the start to 64, the proven stage-1 value. The hook manages the ceiling
// (capWin/ssthresh) only; it never cuts cwnd itself. Only the drop cuts
// cwnd (to the 32 floor), as the design orders. The global
// effectiveMaxInflight cap (256/512) still sits above everything and is
// unchanged.
func (c *Client) updateWinCapLocked(now time.Time) {
	for _, p := range c.paths {
		if p.dropWinCapLocked(now) {
			p.capWin = p.winCap
			p.ssthresh = p.winCap
			continue
		}
		p.raiseWinCapLocked(now)
		p.capWin = max(p.winCap, pathWindowFloor)
		p.ssthresh = p.winCap
	}
}

// dropWinCapLocked drops p's winCap to the floor (and clamps cwnd down to
// it) when any drop trigger fires: the path's loss rises above
// winCapDropLoss, its effRTT exceeds winCapDropRTT x baseEffRTT, or it is
// suspended. A path already at the floor has nothing to take away. A drop
// arms the raise cadence, so a re-ramp needs winCapRaiseEvery of clean
// conditions after it — re-ramping is allowed, only the raised headroom
// above the floor is ever taken away (1.0.44). Returns true when it
// dropped. Caller must hold Client.mu. (1.0.5-beta26)
func (p *path) dropWinCapLocked(now time.Time) bool {
	if p.winCap <= pathWindowFloor {
		return false
	}
	drop := false
	if p.lossRate() > winCapDropLoss {
		drop = true
	} else if p.baseEffRTT > 0 {
		if eff, _ := p.effRTT(); eff > time.Duration(winCapDropRTT*float64(p.baseEffRTT)) {
			drop = true
		}
	}
	if !drop && p.suspended.After(now) {
		drop = true
	}
	if !drop {
		return false
	}
	p.winCap = pathWindowFloor
	p.cwnd = min(p.cwnd, pathWindowFloor)
	p.lastWinRaise = now
	return true
}

// raiseWinCapLocked raises p's winCap by winCapRaiseStep (up to
// pathWindowHigh), at most once per winCapRaiseEvery, only when ALL hold:
// the path is verified and really full (inflight >= cwnd-1); its loss is
// below winCapRaiseLoss over at least winCapMinOutcomes in the last
// lossWindow; and its effRTT is below winCapRaiseRTT x baseEffRTT (the
// resolver queue is not filling) — effRTT, not raw srtt, because srtt
// mostly sees the fast tail. The loss count reuses the outcome-window
// machinery: recentOutcomes and lossRate both count only outcomes
// recorded within lossWindow (10 s), over the timestamped outcome ring.
// Caller must hold Client.mu. (1.0.5-beta26)
func (p *path) raiseWinCapLocked(now time.Time) {
	if p.winCap >= pathWindowHigh || !p.verified {
		return
	}
	if now.Sub(p.lastWinRaise) < winCapRaiseEvery {
		return
	}
	if float64(p.inflight) < p.cwnd-1 {
		return
	}
	if p.recentOutcomes() < winCapMinOutcomes || p.lossRate() >= winCapRaiseLoss {
		return
	}
	if p.baseEffRTT <= 0 {
		return
	}
	if eff, _ := p.effRTT(); eff >= time.Duration(winCapRaiseRTT*float64(p.baseEffRTT)) {
		return
	}
	p.winCap = min(p.winCap+winCapRaiseStep, pathWindowHigh)
	p.lastWinRaise = now
}

func (c *Client) fillLocked(now time.Time) {
	// (1.0.5-beta48) The three adapt hooks below scan every path's
	// 256-outcome ring (and sort medians) under c.mu. run() calls
	// fillLocked on every wake, which under load is hundreds of times a
	// second, while their inputs move on a 10 s loss window and a raise
	// is allowed only every 2 s. Run them at most once per adaptEvery;
	// a drop reacts at most adaptEvery later.
	if c.lastAdapt.IsZero() || now.Sub(c.lastAdapt) >= adaptEvery || now.Before(c.lastAdapt) {
		c.lastAdapt = now
		// (1.0.5-beta10) Adapt the MaxInflight cap, before any send
		// decision reads it below.
		c.updateAdaptedMaxInflightLocked()
		// (1.0.7-beta20) collapse guard, after both.
		c.updateCollapseLocked(now)
		// (1.0.5-beta26) Adapt the per-path window caps on the same cadence.
		c.updateWinCapLocked(now)
		// (1.0.5-beta11) Adapt the saturated-backlog want bonus on the same
		// loss signal, before any send decision reads want below.
		c.updateWantBonusLocked()
	}
	cs := c.sess
	if cs == nil || len(c.pending) >= maxPending {
		return
	}
	if !cs.established {
		c.sendHellosLocked(cs, now)
		return
	}
	if cs.isClosed() {
		return
	}
	// 1.0.44 ack-clocking: read and reset the data-answer credit once per fill, so
	// the whole pass shares one count. A pass that sends nothing loses the credit;
	// the session recovers through the idle poll below, or at once if it has data
	// to send or the server reports backlog. (The credit still paces the idle
	// poll below; the poll floor itself now comes from the pollCredit bucket,
	// see wantQueries.)
	credit := cs.dataSinceFill
	cs.dataSinceFill = 0
	// 1.0.5-beta8: the bucket decays with no data answers, once per pass.
	cs.decayPollCredit(now)
	// 1.0.5-beta12 warm-up priority: warm-up lasts only while the session is
	// actually warming up — no verified path yet, or the first warmupWindow
	// after the first hello. The old rule ("any path unverified") never ended:
	// dead resolvers that never verify kept warmup true for the whole session,
	// capping live polls at warmupPollCap (4) while want was 385 (field-proven
	// in the beta11 Irancell test: liveQ stuck at 7-13). Dead stragglers still
	// get their verification probes via the loop below, and the cap still
	// applies while the session is young or unverified; data queries are
	// unaffected either way.
	warmup := !cs.firstHello.IsZero() && now.Sub(cs.firstHello) < warmupWindow
	if !warmup {
		verified := false
		for _, p := range c.paths {
			if p.verified {
				verified = true
				break
			}
		}
		warmup = !verified
	}
	// 1.0.5-beta8: keep the last pass's warm-up flag for the SOAR_DEBUG dump.
	c.lastWarmup = warmup
	// Keep one probe on each unverified path, so new and recovering resolvers get vetted, but
	// only while there's real traffic: a lost probe's ack and LOST bookkeeping mustn't count, or
	// it would beget another probe and an idle session would never go quiet.
	busy := cs.busy()
	// 1.0.45: a busy session never idles — clear any idle backoff armed while it was
	// quiet, so a stale idleAt (up to 10 s out) can't delay the next fill and the
	// session polls at the floor rate at once. A session that goes idle again
	// afterwards restarts its slow poll at idlePollFirst.
	if busy {
		cs.idleGap = 0
		cs.idleAt = time.Time{}
	}
	for _, p := range c.paths {
		if !busy {
			break
		}
		if c.liveQueriesLocked() >= c.effectiveMaxInflightLocked() || len(c.pending) >= maxPending {
			break
		}
		if !p.verified && p.inflight == 0 && p.usable(now) && !p.unvNext.After(now) {
			c.sendDataLocked(cs, p, now, false)
		}
	}
	lightFastUsed := false // (beta20) one fast-path light query per pass
	// (1.0.7) Count the live queries and take the loss cap once per pass;
	// each send below then adds its own query to the counts instead of the
	// loop rescanning c.pending (up to maxPending) per query.
	c.beginPassLocked()
	defer c.endPassLocked()
	inflight, polls, livePolls, dataOut := 0, 0, 0, 0
	count := func(q *pendingQuery) {
		if !q.expired {
			inflight++
			if !q.scout {
				polls++
				if q.poll {
					livePolls++
				} else {
					dataOut++
				}
			}
		}
	}
	for _, q := range c.pending {
		count(q)
	}
	// (1.0.7) Holes are scanned once per pass: within one pass the clock
	// doesn't move, so a rescan finds no hole past its wait that the first
	// didn't (or had no token for).
	cs.mu.Lock()
	cs.scanHolesLocked(now)
	cs.mu.Unlock()
	prioUrgentUsed := false // (1.1.0 beta20) one gate-jumping query per pass
	for {
		for _, q := range c.passAdded {
			count(q)
		}
		c.passAdded = c.passAdded[:0]
		// 1.0.5-beta8: keep the last pass's live poll count for the SOAR_DEBUG dump.
		c.lastLivePolls = livePolls
		if inflight >= c.effectiveMaxInflightLocked() || len(c.pending) >= maxPending {
			return
		}
		cs.mu.Lock()
		repair := len(cs.repairs) > 0
		hasData := cs.hasData() || repair
		// (1.0.7-beta27) a hole repair rides the fast path like light data.
		light := cs.lightWaitingLocked() || repair
		want := cs.wantQueries()
		backlog := cs.backlog
		prioGate, prioUrgent := cs.prioGateLocked(now)
		prioGate = hasData && prioGate
		prioUrgent = prioUrgent || repair
		cs.mu.Unlock()
		if !hasData && polls >= want {
			return
		}
		// (1.1.0 beta19/20) Pacing gate for the Psiphon carrier:
		// carrier bytes of any amount (download ACKs, window
		// adjusts, genuine upload) do not justify queries beyond
		// want+32 in one pass; they ride the top-up queries that
		// answers and expiries clock back in. Bounds liveQ near
		// the designed operating point (want floor 96 + 32 = the
		// server's 128 held cap, growing with backlog/credit)
		// instead of draining 16 KiB of accumulated ACKs with
		// ~160 queries at once (beta20 liveQ 253-285, want 96).
		// One urgent query per pass still jumps the gate so
		// control frames, loss reports and hole repairs leave at
		// once; build packs them first. No deadlock: polls below
		// the cap send at once, and every answer/expiry refills.
		if prioGate && inflight >= want+32 {
			if !prioUrgent || prioUrgentUsed {
				return
			}
			prioUrgentUsed = true
		}
		// (1.0.7-beta19) Slot reserve by limiting bulk, never by adding
		// queries (the beta13 lesson): with only bulk upload waiting, new data
		// queries stop lightReserveQ short of the in-flight cap, so a light
		// request (Telegram's main connection, a handshake) finds a free slot
		// at once. In the beta18 field log liveQ sat at 511-512 of 512 for
		// ~3.5 min and light replies took 4 s on average, up to 147 s.
		if hasData && !light && polls >= want && inflight >= c.effectiveMaxInflightLocked()-lightReserveQ {
			return
		}
		// This send is a poll (nothing to send): it goes out only if warm-up still
		// leaves it a slot, and, while idle, only once per idle gap.
		// 1.0.45: idle means truly idle — no streams open, nothing in the control
		// queue, no data in flight. A session with streams open is busy even when
		// no data answers have arrived lately: on this path answers are dropped,
		// not just absent, so "no answers" must never be read as "nothing to do".
		// A session with queued data (backlog > 0), data to send, or a data query
		// still unanswered is not idle either, so it keeps its queries at the
		// floor rate.
		if !hasData {
			if warmup && livePolls >= warmupPollCap {
				return
			}
			if !busy && credit == 0 && backlog == 0 && dataOut == 0 && now.Before(cs.idleAt) {
				return
			}
		}
		var p *path
		if hasData {
			// (1.0.5-beta37) data goes to a data-grade path; with every one
			// at its window, a poll elsewhere only while polls are short of
			// want — never the rest of maxQ.
			var gated bool
			if light && !lightFastUsed {
				// (1.0.7-beta20) the first query of a pass that carries
				// light data goes to the fastest clean path.
				p = c.pickFastPathLocked(now)
				lightFastUsed = p != nil
			}
			if p == nil {
				p, gated = c.pickDataPathLocked(now)
			}
			if p == nil && gated && livePolls < want {
				p = c.pickPathLocked(now, nil)
			}
		} else {
			p = c.pickPathLocked(now, nil)
		}
		if p == nil {
			return
		}
		// An idle poll goes out: the next one waits out the gap, which doubles (to
		// idlePollMax) while nothing comes back with data. A data answer resets the
		// gap in onAnswer. (1.0.45: only a truly idle session arms the gap — see
		// the idle test above.)
		if !busy && !hasData && credit == 0 && backlog == 0 && dataOut == 0 {
			if cs.idleGap == 0 {
				cs.idleGap = idlePollFirst
			}
			cs.idleAt = now.Add(cs.idleGap)
			cs.idleGap = min(2*cs.idleGap, c.idlePollCap())
		}
		c.sendDataLocked(cs, p, now, true)
	}
}

// medianLossRateLocked is the median lossRate over verified paths, and how
// many verified paths contributed. With fewer than 3 verified paths the
// median is untrustworthy (same threshold as adaptiveLossCapLocked). This is
// the POOL median: it still feeds the beta8 loss cap (adaptiveLossCapLocked),
// which wants the health of the whole pool. The adaptive cap and the want
// bonus use the carrier median instead (medianCarrierLossRateLocked).
// Caller must hold Client.mu. (1.0.5-beta10)
func (c *Client) medianLossRateLocked() (median float64, n int) {
	var rates []float64
	for _, p := range c.paths {
		if p.verified {
			rates = append(rates, p.lossRate())
		}
	}
	n = len(rates)
	if n == 0 {
		return 0, 0
	}
	return medianFloat64(rates), n
}

// medianCarrierLossRateLocked is the median lossRate over CARRIER paths only,
// and how many carriers contributed: verified paths with at least
// carrierMinSuccesses successes (on-time or late) and at least
// carrierMinOutcomes outcomes in the last lossWindow, that are usable
// right now. The pool median
// measures pool health, but on a lossy network most of the pool is lossy
// even while the few paths carrying the download are clean — in the beta12
// field test the pool median never dropped below the 0.15 rise gate, so the
// adaptive cap and the want bonus never engaged while liveQ sat pinned at
// 256. The carrier median measures the paths the download actually depends
// on instead, so the cap and the bonus can rise on a clean carrier set.
//
// Stale carriers cannot drag the median down (optimistic bias): a path that
// stops carrying traffic — suspended, dead, or merely unpicked — records no
// new outcomes, so its window empties within lossWindow and recentOutcomes
// drops below carrierMinOutcomes; and a suspended path is excluded outright
// by usable(). A carrier that starts losing, by contrast, keeps recording
// loss outcomes (onLoss records every expiry), so it stays in the set with
// a rising lossRate and the fall still fires. With fewer than 3 carriers
// the median is untrustworthy, same threshold as the pool median.
// Caller must hold Client.mu. (1.0.5-beta13)
func (c *Client) medianCarrierLossRateLocked() (median float64, n int) {
	now := time.Now()
	var rates []float64
	for _, p := range c.paths {
		if p.verified && p.successes >= carrierMinSuccesses && p.usable(now) && p.recentOutcomes() >= carrierMinOutcomes {
			rates = append(rates, p.lossRate())
		}
	}
	n = len(rates)
	if n == 0 {
		return 0, 0
	}
	return medianFloat64(rates), n
}

// effectiveMaxInflightLocked is the cap fillLocked and the hello/duplicate
// sends enforce: the adapted cap, clamped to [cfg.MaxInflight, 512]. When
// cfg.MaxInflight is already >= 512 (some tests set 1024) the effective cap
// is cfg.MaxInflight, never lower. Caller must hold Client.mu.
// (1.0.5-beta10)
func (c *Client) effectiveMaxInflightLocked() int {
	eff := c.rawMaxInflightLocked()
	if c.collapseCap > 0 {
		eff = min(eff, c.collapseCap)
	}
	return eff
}

// (1.0.7-beta20) Collapse guard. In the beta19 field log 15-20 unrelated
// resolvers lost everything together about every 2 minutes (the server
// dropped nothing: 157 of 12M datagrams), and right after each collapse the
// cap jumped back to 512 (and the since-removed upload boost to 816), so the next one
// followed. When at least collapseFrac of the paths are suspended at once,
// the in-flight total is halved (not below collapseMinCap) and then grows
// back by collapseStep every collapseStepEvery.
const (
	collapseFrac      = 0.25
	collapseMinPaths  = 8
	collapseMinCap    = 128
	collapseStep      = 32
	collapseStepEvery = 2 * time.Second
)

// updateCollapseLocked runs on the adapt cadence, under Client.mu.
func (c *Client) updateCollapseLocked(now time.Time) {
	alive := 0
	for _, p := range c.paths {
		if !p.dead {
			alive++
		}
	}
	susp := c.suspendedPathsLocked(now)
	// (beta25) Fleet snapshot for the stream close records (read under the
	// session's own lock, so it is published atomically, not locked).
	c.fleetAlive.Store(int32(alive))
	c.fleetSusp.Store(int32(susp))
	if alive >= collapseMinPaths && float64(susp) >= collapseFrac*float64(alive) {
		if c.collapseCap == 0 || now.Sub(c.collapseAt) >= 5*time.Second {
			base := c.rawMaxInflightLocked()
			if c.collapseCap > 0 {
				base = min(base, c.collapseCap)
			}
			c.collapseCap = max(base/2, collapseMinCap)
			c.collapseAt, c.collapseStepAt = now, now
		}
		return
	}
	if c.collapseCap > 0 && now.Sub(c.collapseStepAt) >= collapseStepEvery {
		c.collapseCap += collapseStep
		c.collapseStepAt = now
		if c.collapseCap >= c.rawMaxInflightLocked() {
			c.collapseCap = 0
		}
	}
}

// rawMaxInflightLocked is the in-flight cap before the collapse guard.
func (c *Client) rawMaxInflightLocked() int {
	if c.cfg.MaxInflight >= adaptedMaxInflightHigh {
		return c.cfg.MaxInflight
	}
	eff := min(max(c.adaptedMaxInflight, c.cfg.MaxInflight), adaptedMaxInflightHigh)
	return eff
}

// suspendedPathsLocked counts paths suspended right now. Caller holds Client.mu.
func (c *Client) suspendedPathsLocked(now time.Time) int {
	n := 0
	for _, p := range c.paths {
		if p.verified && !p.dead && p.suspended.After(now) {
			n++
		}
	}
	return n
}

// updateAdaptedMaxInflightLocked moves the adapted cap once per fill pass
// (called from fillLocked, under Client.mu):
//   - Rise: live queries at >= 90% of the current effective cap, with the
//     carrier median loss over at least 3 carrier paths below 0.15 — the
//     download is actually pinned at the cap on a clean carrier set —
//     raises the cap to 512. Beta9 field telemetry (liveQ 5-8 against
//     maxQ 256) showed the 256 cap is not binding on a lossy network, so
//     an unpinned client never rises.
//   - Fall: carrier median loss over at least 3 carrier paths above 0.30
//     drops the cap back to cfg.MaxInflight at once. The fast fallback is
//     the guard against the 1.0.49 collapse, where a blind 512 drove mass
//     consecutive losses, path suspensions and cwnd floors. The fall uses
//     the carrier signal, not the pool median: in the target scenario the
//     pool median is ~0.9, so a pool-median fall would undo every rise at
//     once and the cap could never stay at 512.
//   - Hold: with fewer than 3 carrier paths the cap stays where it is
//     (1.0.5-beta13 review fix S2) — a transient carrier suspension
//     must not flap the cap 512 -> 256. Same trade-off as the want
//     bonus: a 1-2 carrier session that is genuinely lossy no longer
//     falls fast; the beta8 loss cap and suspensions remain the guards.
//
// The base cap cfg.MaxInflight is never modified. (1.0.5-beta10, carrier
// median 1.0.5-beta13)
func (c *Client) updateAdaptedMaxInflightLocked() {
	if c.cfg.MaxInflight >= adaptedMaxInflightHigh {
		return
	}
	median, n := c.medianCarrierLossRateLocked()
	if n >= 3 && median > adaptFallLoss {
		c.adaptedMaxInflight = c.cfg.MaxInflight
		return
	}
	if n >= 3 && median < adaptRiseLoss && float64(c.liveQueriesLocked()) >= adaptRiseFrac*float64(c.effectiveMaxInflightLocked()) {
		c.adaptedMaxInflight = adaptedMaxInflightHigh
	}
}

// adaptiveLossCapLocked is the loss penalty cap for pickPathLocked: the median loss
// rate over verified paths, shifted and clamped to [0.5, 0.9]. Healthy (median ~0)
// caps at 0.5 (max 2x penalty); lossy (median >= 0.4) caps at 0.9 (max 10x); a
// median ~0.3 lands at ~0.8, the beta7 behaviour. With fewer than 3 verified paths
// the median is untrustworthy and the cap is the beta7 value, 0.8.
// (1.0.5-beta8)
func (c *Client) adaptiveLossCapLocked() float64 {
	median, n := c.medianLossRateLocked()
	if n < 3 {
		return 0.8
	}
	return min(max(0.5+median, 0.5), 0.9)
}

// medianFloat64 is the median of v (sorted in place); 0 for an empty slice.
func medianFloat64(v []float64) float64 {
	if len(v) == 0 {
		return 0
	}
	slices.Sort(v)
	mid := len(v) / 2
	if len(v)%2 == 1 {
		return v[mid]
	}
	return (v[mid-1] + v[mid]) / 2
}

// bestLossRateLocked is the lowest lossRate over verified paths; 0 when none is
// verified. The poll credit earn rate keys off the best path, not the answering
// one: a data answer proves the best path is delivering, whatever path carried it.
// (1.0.5-beta8)
func (c *Client) bestLossRateLocked() float64 {
	best := 0.0
	found := false
	for _, p := range c.paths {
		if p.verified {
			if lr := p.lossRate(); !found || lr < best {
				best, found = lr, true
			}
		}
	}
	return best
}

// earnPollCreditLocked credits the poll bucket for one data-carrying answer: the
// answer earns 1/(1-lossBest) polls, capped at 5 per answer (a near-dead best
// path would otherwise mint unbounded credit), with the bucket capped at
// pollCreditMax. (1.0.5-beta8)
func (c *Client) earnPollCreditLocked(cs *clientSession, now time.Time) {
	earn := 1 / (1 - c.bestLossRateLocked())
	cs.pollCredit = min(cs.pollCredit+min(earn, 5), pollCreditMax)
	cs.lastDataAt = now
}

// pickPathLocked returns the path with a free slot and the earliest expected answer.
func (c *Client) pickPathLocked(now time.Time, exclude *path) *path {
	return c.pickPathFilteredLocked(now, exclude, nil)
}

// pickDataPathLocked (1.0.5-beta37) picks the next path for a query that
// should carry stream data. Under Config.DataGrade, while a data-grade path is
// usable, only data-grade paths are candidates. ok is false when data-grade
// paths exist but all are at their window: the caller then must not spend a
// slot on a short-name path, which would only send a poll (beta36 log: a
// name_len=101 path with window 256 took ~500 of 512 slots as empty polls,
// emptyAns +470/s, while the upload crawled at ~1.6 KB/s).
// pickFastPathLocked (1.0.7-beta20) picks the path with the lowest RTT
// estimate among verified, clean (loss < fastPathMaxLoss) paths with window
// room, for a query that carries light data: Telegram's main connection
// waited 10-12 s on average in the beta19 log while slow paths carried it.
// nil when there is none.
const fastPathMaxLoss = 0.20

func (c *Client) pickFastPathLocked(now time.Time) *path {
	gate := c.cfg.DataGrade && c.anyDataGradeLocked(now)
	var best *path
	var bestRTT time.Duration
	for _, p := range c.paths {
		if !p.verified || !p.usable(now) || float64(p.inflight) >= p.cwnd || p.lossRate() >= fastPathMaxLoss {
			continue
		}
		if gate && !c.isDataGradeLocked(p) {
			continue
		}
		if !p.rateOKLocked(now) {
			continue
		}
		srtt, _ := p.effRTT()
		if srtt <= 0 {
			continue
		}
		if best == nil || srtt < bestRTT {
			best, bestRTT = p, srtt
		}
	}
	return best
}

func (c *Client) pickDataPathLocked(now time.Time) (p *path, gated bool) {
	if !c.cfg.DataGrade || !c.anyDataGradeLocked(now) {
		return c.pickPathLocked(now, nil), false
	}
	return c.pickPathFilteredLocked(now, nil, c.isDataGradeLocked), true
}

// beginPassLocked takes fillLocked's per-pass snapshot (see passOn).
func (c *Client) beginPassLocked() {
	c.passOn = true
	c.passLossCap = c.adaptiveLossCapLocked()
	if c.passLive == nil {
		c.passLive = make(map[*path]int)
	}
	clear(c.passLive)
	for _, q := range c.pending {
		if !q.expired {
			c.passLive[q.p]++
		}
	}
	c.passAdded = c.passAdded[:0]
}

func (c *Client) endPassLocked() {
	c.passOn = false
	c.passAdded = c.passAdded[:0]
}

func (c *Client) pickPathFilteredLocked(now time.Time, exclude *path, allow func(*path) bool) *path {
	var capLoss float64
	if c.passOn {
		capLoss = c.passLossCap
	} else {
		capLoss = c.adaptiveLossCapLocked()
	}
	type cand struct {
		p     *path
		score float64
		loss  float64
	}
	var cands []cand
	bestIdx := -1
	for _, p := range c.paths {
		if p == exclude || (allow != nil && !allow(p)) {
			continue
		}
		if !p.usable(now) || float64(p.inflight) >= p.cwnd || (!p.verified && p.inflight > 0) || p.unvNext.After(now) {
			continue
		}
		if !p.rateOKLocked(now) {
			continue
		}
		// Score by the effective RTO (see effRTT): the on-time srtt
		// alone reflects only the fast tail on a path whose answers
		// mostly arrive late, so scoring by it picks slow paths as if
		// they were fast.
		rtt := p.rto()
		// 1.0.5-beta8: the loss penalty cap adapts to the median loss over
		// verified paths (see adaptiveLossCapLocked): 0.5 when healthy, up
		// to 0.9 when lossy, 0.8 with too few proven paths. A fixed cap
		// either freezes high-loss paths out (0.9: their lossRate stops
		// updating while traffic piles onto the few lowest-loss paths) or
		// spreads traffic too thinly (0.5: a 2x cap barely prefers good
		// paths on a lossy network).
		loss := p.lossRate()
		score := float64(rtt) * (1 + float64(p.inflight)/p.cwnd) / (1 - min(loss, capLoss))
		cands = append(cands, cand{p, score, loss})
		if bestIdx < 0 || score < cands[bestIdx].score {
			bestIdx = len(cands) - 1
		}
	}
	if bestIdx < 0 {
		return nil
	}
	best := cands[bestIdx]
	// Probe reserve (1.0.5-beta8): keep at most probeBudget queries in flight on
	// probe-class paths — lossRate >= 0.5, or any path but the best-scoring one —
	// so their loss rates stay measured instead of freezing while all traffic
	// concentrates on the best path. While fewer than probeBudget probe queries
	// are out, the next pick goes to the best probe-class path with a free slot;
	// once the budget is full, the best path overall wins. With no proven
	// (verified) path the reserve does not apply: verification traffic must
	// flow unimpeded.
	proven := false
	for _, cd := range cands {
		if cd.p.verified {
			proven = true
			break
		}
	}
	if !proven {
		return best.p
	}
	isProbe := func(cd cand) bool { return cd.loss >= 0.5 || cd.p != best.p }
	probeInflight := 0
	if c.passOn {
		// (1.0.7) from the pass snapshot: each path appears once in cands.
		for _, cd := range cands {
			if isProbe(cd) {
				probeInflight += c.passLive[cd.p]
			}
		}
	} else {
		probeSet := make(map[*path]bool, len(cands))
		for _, cd := range cands {
			if isProbe(cd) {
				probeSet[cd.p] = true
			}
		}
		for _, q := range c.pending {
			if !q.expired && probeSet[q.p] {
				probeInflight++
			}
		}
	}
	if probeInflight < probeBudget {
		probeBestIdx := -1
		for i := range cands {
			if isProbe(cands[i]) && (probeBestIdx < 0 || cands[i].score < cands[probeBestIdx].score) {
				probeBestIdx = i
			}
		}
		if probeBestIdx >= 0 {
			return cands[probeBestIdx].p
		}
	}
	return best.p
}

func (c *Client) newTxnLocked() uint16 {
	for {
		var b [2]byte
		rand.Read(b[:])
		t := binary.BigEndian.Uint16(b[:])
		if _, ok := c.pending[t]; !ok {
			return t
		}
	}
}

// liveQueriesLocked counts queries awaiting an answer (not yet given up on).
func (c *Client) liveQueriesLocked() int {
	n := 0
	for _, q := range c.pending {
		if !q.expired {
			n++
		}
	}
	return n
}

func (c *Client) sendHellosLocked(cs *clientSession, now time.Time) {
	payload := make([]byte, 2, 2+pubLen)
	payload = append(payload, cs.eph.PublicKey().Bytes()...)
	sent := 0
	// Least recently tried first (never-tried paths before all), so with more resolvers than
	// maxHelloPaths the retries rotate through all of them.
	order := slices.Clone(c.paths)
	slices.SortStableFunc(order, func(a, b *path) int { return a.lastHello.Compare(b.lastHello) })
	for _, p := range order {
		if sent >= maxHelloPaths || c.liveQueriesLocked() >= c.effectiveMaxInflightLocked() || len(c.pending) >= maxPending {
			break
		}
		if !p.usable(now) || p.inflight > 0 || now.Sub(p.lastHello) < helloRetry {
			continue
		}
		p.lastHello = now
		if cs.firstHello.IsZero() {
			cs.firstHello = now
		}
		c.sendLocked(p, &pendingQuery{p: p, sess: cs, hello: true, scout: true}, payload, now, time.Second)
		sent++
	}
}

// dataGradeMaxLoss (1.0.5-beta35): a path at or above this loss rate is
// too lossy to carry stream data. The beta32 upload log had paths at
// 0.94-1.0 loss holding data queries until expiry, each one a stranded
// chunk to retransmit.
const dataGradeMaxLoss = 0.9

// isDataGradeLocked reports whether p may carry stream data under
// Config.DataGrade: verified, at the full name length (name_len=101 paths
// carry ~1/3 of the payload per query — ~42 B vs ~135 B in the beta32
// log — for the same slot in the global inflight cap), and loss below
// dataGradeMaxLoss. Caller holds Client.mu.
func (c *Client) isDataGradeLocked(p *path) bool {
	return p.verified && p.nameLen >= c.cfg.MaxQName && p.lossRate() < dataGradeMaxLoss
}

// anyDataGradeLocked reports whether some usable path is data-grade. With
// none (all paths short or lossy), every verified path carries data as
// before, so DataGrade can never stall an upload. Caller holds Client.mu.
func (c *Client) anyDataGradeLocked(now time.Time) bool {
	for _, p := range c.paths {
		if p.usable(now) && c.isDataGradeLocked(p) {
			return true
		}
	}
	return false
}

func (c *Client) sendDataLocked(cs *clientSession, p *path, now time.Time, allowDup bool) {
	// Checked here, before a packet is built, so every data send (fill, probes of unverified
	// paths, the tail copy) respects the ceiling; a packet built but never sent would sit in
	// the session's sent map with no query to fail it.
	if len(c.pending) >= maxPending {
		return
	}
	// 1.0.48: periodic re-probing. After two failed probes the counter
	// resets once the cooldown has passed, so a path whose probes failed
	// early — or that was demoted — tries again instead of staying at the
	// safe length for the session.
	if p.probeFails >= 2 && !now.Before(p.probeNext) {
		p.probeFails = 0
	}
	nameLen := p.nameLen
	probe := false
	if !p.probing && p.successes >= 3 && !now.Before(p.probeNext) && p.probeFails < 2 {
		if p.nameLen < c.cfg.MaxQName {
			nameLen, probe, p.probing = c.cfg.MaxQName, true, true
		} else {
			// Re-validation probe for a promoted path: the send is already
			// at MaxQName, the probe flag only marks it for outcome tracking.
			probe, p.probing = true, true
		}
	}
	budget := c.z.maxPayload(nameLen) - 4 - tagLen - 1
	if !p.verified {
		budget = minPlain // probe: don't strand data on a path that may be dead
	} else if c.cfg.DataGrade && !probe && !c.isDataGradeLocked(p) && c.anyDataGradeLocked(now) {
		// (1.0.5-beta35) a short-name or near-dead path carries no stream
		// data while a data-grade path is usable: see dataGradeLocked.
		budget = minPlain
	}
	// 1.0.5-beta8: the hold is per-path and per-query — twice this path's effective
	// RTT, clamped — and the one value stored on the query feeds the holdClass byte,
	// the deadline and the early-expiry margin, so they can never disagree.
	hold := p.adaptiveHold(c.cfg.Hold)
	holdClass := holdClassOf(hold)
	class := p.nextClass()
	hdr := byte(holdClass<<4 | class)
	// During an answer-size trial (or while a manual top size is still
	// assumed) ask the server to pad its answer to the requested cap, via
	// PING: an old server ignores it and the trial then only completes
	// under real download, never on small idle answers.
	pad := class > 0 && (p.test > 0 || p.sizeAssumed)
	prefix := []byte{hdr}
	if pad {
		prefix = append(prefix, frPing)
		budget--
	}

	cs.mu.Lock()
	pn, plain, data, pkt := cs.build(prefix, budget, now, 0)
	if pkt != nil {
		// Floor for session-level loss declaration (see onAck): this packet may not be
		// declared lost before its own path's RTO has passed, whatever the global ACK
		// RTT says. Set under cs.mu, so it is in place before the query can be acked.
		pkt.lossFloor = p.rto()
	}
	if probe {
		// Pad to the length under test (inside the seal), or a short probe would "prove" it.
		for len(plain) < 1+budget {
			plain = append(plain, frPadding)
		}
	}
	dup := allowDup && pkt != nil && len(pkt.streams) > 0 && p.verified && !cs.hasData()
	payload := cs.seal.sealUp(cs.sid, pn, plain)
	cs.mu.Unlock()
	dbg("cli send pn=%d path=%s plain=%x", pn, p.addr, plain)

	timeout := p.rto()
	if !data {
		timeout += hold
	}
	if cs.unanswered.IsZero() {
		cs.unanswered = now
	}
	q := &pendingQuery{p: p, sess: cs, pn: pn, probe: probe, scout: !p.verified, poll: !data, class: class, hold: hold}
	c.sendLocked(p, q, payload, now, timeout)
	// 1.0.5-beta8: one poll out spends one credit (only when the query actually
	// went out: a skipped send keeps its credit).
	if !data && c.pending[q.txn] == q {
		cs.pollCredit = max(cs.pollCredit-1, 0)
	}
	// The tail of an upload (often a whole request) goes out twice, on another path if there is one.
	if dup {
		// A different resolver, so the copies don't share a failure; the same one if it's all we have.
		p2 := c.pickPathLocked(now, p)
		if p2 == nil || !p2.verified {
			p2 = c.pickPathLocked(now, nil)
		}
		if p2 != nil && p2.verified && c.liveQueriesLocked() < c.effectiveMaxInflightLocked() {
			cs.mu.Lock()
			ok := cs.requeue(pkt)
			cs.mu.Unlock()
			if ok {
				c.sendDataLocked(cs, p2, now, false)
			}
		}
	}
}

func (c *Client) sendLocked(p *path, q *pendingQuery, payload []byte, now time.Time, timeout time.Duration) {
	q.txn = c.newTxnLocked()
	q.errRcode = -1
	msg := appendQuery(make([]byte, 0, 300), q.txn, payload, c.z, p.qtype, 1232)
	end, err := skipName(msg, hdrLen)
	if err != nil {
		return
	}
	q.question = msg[hdrLen : end+4]
	if c.askingSince.IsZero() {
		c.askingSince = now
	}
	q.sent, q.deadline = now, now.Add(timeout)
	q.seq = p.nextSeq

	p.nextSeq++
	c.pending[q.txn] = q
	if c.passOn {
		c.passAdded = append(c.passAdded, q)
		c.passLive[p]++
	}
	p.inflight++
	p.rlTokens-- // (1.0.7-beta19) per-resolver rate cap
	if p.tcp != nil {
		p.tcp.send(msg)
		return
	}
	if _, err := c.pc.WriteTo(msg, p.addr); err != nil {
		c.cfg.Logger.Debug("send failed", "resolver", p.addr, "err", err)
	} else {
		c.rawUp.Add(uint64(len(msg) + 28))
	}
}

func (c *Client) readLoop() {
	buf := make([]byte, 4096)
	for {
		n, _, err := c.pc.ReadFrom(buf)
		if err != nil {
			select {
			case <-c.done:
				return
			default:
			}
			var ne net.Error
			if errors.As(err, &ne) && ne.Timeout() {
				continue
			}
			return
		}
		c.rawDown.Add(uint64(n + 28))
		c.onAnswer(buf[:n])
	}
}

func (c *Client) onAnswer(msg []byte) {
	a, err := parseAnswer(msg)
	if err != nil {
		dbg("cli parse err %v len=%d", err, len(msg))
		return
	}
	now := time.Now()
	c.mu.Lock()
	u := c.onAnswerLocked(a, now)
	c.mu.Unlock()
	// (1.0.7) The signature on a "no such session" answer is checked
	// outside c.mu: an injector that matches txn and question could
	// otherwise stall run() and every Dial with one verify per packet.
	// The query is looked up again afterwards.
	if u != nil && ed25519.Verify(c.cfg.ServerKey, unknownSessionMsg(u.q.question), u.sig) {
		c.mu.Lock()
		c.onUnknownSessionLocked(u, now)
		c.mu.Unlock()
	}
	c.wake()
}

// unknownSessionCheck is a "no such session" answer awaiting its signature check.
type unknownSessionCheck struct {
	q   *pendingQuery
	txn uint16
	sig []byte
}

// onUnknownSessionLocked acts on a signed "no such session" answer: the
// session ends, and the query fails unless it had already expired. Nothing
// happens if the query was retired, or the session closed, meanwhile.
// Caller holds c.mu.
func (c *Client) onUnknownSessionLocked(u *unknownSessionCheck, now time.Time) {
	q := u.q
	cs := q.sess
	if c.pending[u.txn] != q || cs == nil || !cs.established {
		return
	}
	cs.close(errors.New("soar: server lost the session"))
	if !q.expired {
		delete(c.pending, u.txn)
		c.failLocked(q, now, false)
	}
}

// onAnswerLocked handles a parsed answer; a "no such session" answer that
// needs its signature checked is returned instead, for the caller to verify
// outside c.mu. Caller holds c.mu.
func (c *Client) onAnswerLocked(a *answer, now time.Time) (unknown *unknownSessionCheck) {
	q := c.pending[a.txn]
	// Off-path injectors can't match the question; on-path ones fail authentication below.
	if q == nil || !bytes.EqualFold(a.question, q.question) {
		dbg("cli no match txn=%d q=%v", a.txn, q != nil)
		return
	}
	p := q.p
	p.lastAnsAt = now // (beta29) for the stream diagnostics
	late := q.expired
	if a.tc || a.rcode != rcodeOK || !a.hasTXT {
		// Any answer that is not an authenticated one still proves the resolver answers.
		// Counted before the forged/late filters below: for liveness only, it changes nothing.
		c.errAns++
		c.lastErrAns = now
		if a.rcode == rcodeNXDomain {
			// Only a reply the server signed over this question ends the session; an unsigned
			// NXDOMAIN may be injected, so it's ignored like a forged NOERROR.
			cs := q.sess
			if !q.hello && cs != nil && cs.established && len(a.txt) == sigLen {
				return &unknownSessionCheck{q: q, txn: a.txn, sig: bytes.Clone(a.txt)}
			}
			return
		}
		if late || q.errRcode >= 0 {
			return
		}
		// An unauthenticated answer may be injected (China's GFW forges them on UDP/53), so it
		// never cuts the wait for the real one short or changes the path. It's only recorded:
		// if no authenticated answer comes by the deadline, it says why the query failed.
		dbg("cli err answer rcode=%d tc=%v txt=%v path=%s", a.rcode, a.tc, a.hasTXT, p.addr)
		q.errRcode, q.errTC = a.rcode, a.tc
		if a.tc {
			q.errRcode = rcodeServFail
		}
		return
	}
	if q.hello {
		c.onHelloLocked(q, a.txt, a.size, now)
		return
	}
	cs := q.sess
	if cs == nil || cs.session == nil {
		return
	}
	cs.mu.Lock()
	pn, plain, err := cs.open.openDown(a.txt, q.pn, func(trunc uint16) uint64 {
		return decodePN(cs.largestRecv, cs.haveRecv, trunc)
	})
	if err != nil || len(plain) < 2 {
		cs.mu.Unlock()
		dbg("cli auth fail pn=%d err=%v", pn, err)
		return // forged or corrupt: keep waiting for the real answer
	}
	delete(c.pending, a.txn)
	cs.lastAuth, cs.unanswered = now, time.Time{}
	c.lastServerAuth, c.askingSince = now, time.Time{}
	// The liveness clock runs from the first query since the last authenticated answer. With
	// other queries still out it restarts now rather than stopping: if every path then goes
	// dead, nothing new is sent to restart it, and the session must still be presumed lost.
	for _, o := range c.pending {
		if !o.expired && !o.hello && o.sess == cs {
			cs.unanswered = now
			break
		}
	}
	p.maxAnswered = max(p.maxAnswered, q.seq+1)
	if q.poll {
		p.maxPollAnswered = max(p.maxPollAnswered, q.seq+1)
	}
	dbg("cli recv pn=%d for up=%d plain=%x", pn, q.pn, plain)
	held := time.Duration(plain[0]) * 10 * time.Millisecond
	cs.backlog = int(plain[1])
	// 1.0.43 diagnostic: receive() only ever sets rxData, so reset it first —
	// otherwise every answer after the first data packet would read as data.
	// Read it right after receive() returns: true means this answer carried
	// stream or control frames, false means it was an empty (poll) answer.
	cs.rxData = false
	if _, err := cs.receive(pn, plain[2:], now); err != nil {
		cs.closeLocked(err)
	}
	for _, l := range cs.lightLat { // (beta24) light latency by carrying path
		p.lightN++
		p.lightSum += l
		if l > lightSlow {
			p.lightSlowN++
		}
	}
	cs.lightLat = cs.lightLat[:0]
	data := cs.rxData
	if data {
		c.ansData++
		c.downBytes += uint64(max(len(plain)-2-cs.rxPad, 0))
		// 1.0.44 ack-clocking: a data-carrying answer earns the next query
		// (fillLocked reads this count); it also restarts the idle poll gap,
		// so a session that goes quiet after data starts its slow poll at
		// idlePollFirst instead of mid-backoff.
		cs.dataSinceFill++
		// 1.0.5-beta8: a data answer also earns poll credit (see
		// earnPollCreditLocked), so a session earning data may poll above
		// the 32 floor.
		c.earnPollCreditLocked(cs, now)
		cs.idleGap = 0
		cs.idleAt = time.Time{}
	} else {
		c.ansEmpty++
	}
	p.heldSum += held
	p.heldN++
	p.heldMax = max(p.heldMax, held)
	if sp := cs.sent[q.pn]; sp != nil {
		cs.acked(sp)
	}
	cs.mu.Unlock()
	if late {
		// The query already counted as lost. Its round trip is a sample only if no answer on
		// this path came in time since it was sent: then rto is too short for the path, which
		// would otherwise never learn how slow it is, and every query on it would keep expiring
		// before its answer. A path answering on time is left alone, since a late answer there
		// may be a resolver's own retry, whose round trip the client can't measure.
		// (1.0.5-beta5, N1): onLate FIRST — onLateSuccess below resets consec and moves
		// lastSuccess, which would hide the condition onLate reads.
		p.onLate(q.sent, now.Sub(q.sent)-held)
		// The answer authenticated and its bytes were delivered, so for liveness the
		// path did answer — but the query was already counted lost, and failLocked
		// already gave its inflight slot back, so this updates liveness only.
		p.onLateSuccess(now, q, held)
		// For answer size, the late answer's actual length is real
		// evidence: it flips its recorded size loss in place (or, if
		// that loss already drove a verdict, brings the ceiling
		// retest forward) instead of leaving the loss standing.
		p.sizeLateOutcome(q, a.size, now)
		return
	}
	p.inflight--
	if q.probe {
		p.probing = false
		p.nameLen = c.cfg.MaxQName
		p.probeFails = 0
		p.probeNext = now.Add(nameProbeInterval)
	} else if p.nameLen >= c.cfg.MaxQName {
		// A promoted path proves MaxQName on every authenticated answer,
		// so a lone failed probe earlier cannot demote it later: only
		// consecutive probe failures with no success in between count.
		p.probeFails = 0
	}
	p.onSuccess(now, now.Sub(q.sent)-held)
	p.sizeOutcome(q.class, false, a.size, now)
	return nil
}

func (c *Client) onHelloLocked(q *pendingQuery, reply []byte, answerLen int, now time.Time) {
	cs := q.sess
	p := q.p
	var sid uint16
	var up, down *packetCipher
	var err error
	if cs.eph == nil {
		// (1.0.7) Established, the private key is gone: a late reply to a
		// retried hello is only authenticated, for the path's liveness, and
		// returns below before any key would be derived.
		_, _, err = verifyHelloReply(c.cfg.ServerKey, cs.ephPub, reply)
	} else {
		sid, up, down, err = clientFinish(c.cfg.ServerKey, cs.eph, reply)
	}
	if err != nil {
		return // forged
	}
	delete(c.pending, q.txn)
	c.lastServerAuth, c.askingSince = now, time.Time{}
	if !q.expired {
		p.inflight--
		p.onSuccess(now, now.Sub(q.sent))
	} else {
		// As with a late data answer: without the sample, a resolver slower than the first 1 s
		// timeout probes with that timeout again, and discovery drops it before it can learn.
		// (1.0.5-beta5, N1): onLate FIRST, same ordering as onAnswer.
		p.onLate(q.sent, now.Sub(q.sent))
		// Same late-answer liveness treatment as onAnswer: the hello authenticated,
		// but failLocked already counted the loss and gave the slot back.
		p.onLateSuccess(now, q, 0)
		p.sizeLateOutcome(q, answerLen, now)
	}
	if cs.established {
		return
	}
	cfg := streamConfig{StreamWindow: c.cfg.StreamWindow, SendBuffer: c.cfg.SendBuffer, MaxStreams: c.cfg.MaxStreams, UpBudgetMin: c.cfg.UpBudgetMin, UpBudgetMax: c.cfg.UpBudgetMax}
	cs.session = newSession(true, cfg, up, down)
	// (1.0.7-beta12) A server's stream cap learned on an earlier session holds for this one.
	cs.session.peerCap = int(c.peerCap.Load())
	cs.session.onPeerCap = func(n int) { c.peerCap.Store(int64(n)) }
	// (1.0.51) True upstream wire counter: acked bytes, each once.
	cs.session.onAckedBytes = func(n uint64) { c.upBytes.Add(n) }
	cs.session.fleetNote = func() (int32, int32) { return c.fleetAlive.Load(), c.fleetSusp.Load() }
	cs.session.onAbandoned = func(n uint64) { c.abandonedUp.Add(n) }
	cs.session.onWireUp = func(sent, retx uint64) { c.sentUp.Add(sent); c.retxUp.Add(retx) }
	cs.session.onSessionEnded = func(rec string) {
		c.endLogMu.Lock()
		if len(c.endLog) < 16+streamDiagCap { // (beta29) room beside the tg: records
			c.endLog = append(c.endLog, rec)
		}
		c.endLogMu.Unlock()
	}
	cs.wakeFn = c.wake
	cs.sid = sid
	cs.established = true
	cs.lastAuth = now
	close(cs.ready)
	// (1.0.7) The X25519 private key is not needed past the handshake.
	cs.ephPub = cs.eph.PublicKey().Bytes()
	cs.eph = nil
}

// streamDiagEvery (beta29) is the period of the per-stream uplink records.
const streamDiagEvery = 2 * time.Second

// streamDiagCap bounds the per-stream records kept between drains.
const streamDiagCap = 40

// streamDiagLocked (beta29) logs, for each stream DiagDst picks that has
// upload in flight or queued, where it stands with tgnet's 25 s timer and the
// uplink scheduler, and its oldest unacked byte: which packet, query and
// resolver carried it and how long that resolver has been silent. Set beside
// the time since the stream's last reply, it tells a slow path from a
// starving schedule. Caller holds c.mu.
func (c *Client) streamDiagLocked(now time.Time) {
	cs := c.sess
	if cs == nil || cs.session == nil {
		return
	}
	pnQuery := map[uint64]*pendingQuery{}
	for _, q := range c.pending {
		if q.pn != 0 {
			if o := pnQuery[q.pn]; o == nil || q.sent.After(o.sent) {
				pnQuery[q.pn] = q
			}
		}
	}
	s := cs.session
	s.mu.Lock()
	var recs []string
	part := s.partEstLocked()
	slack := s.upDeadlineSlackLocked()
	for _, id := range s.rr {
		st := s.streams[id]
		if st == nil || st.dst == "" || !c.cfg.DiagDst(st.dst) {
			continue
		}
		unacked := st.upSentHi - min(st.upSentHi, st.sbase)
		pend := st.pendingLocked()
		if unacked == 0 && pend == 0 {
			continue
		}
		state := "-"
		switch {
		case s.isLightLocked(id):
			state = "light"
		case !st.upPartAt.IsZero() && now.Sub(st.upPartAt) < s.partReplyWaitLocked():
			state = "wait"
		case st.upUrgent:
			state = "urgent"
		case st.upHeld:
			state = "held"
		case st.upDeferred:
			state = "deferred"
		}
		since := st.upSentHi - min(st.upSentHi, st.upSentAtDown)
		dl := st.upLastDown.Add(tgRecvTimeout - slack).Sub(now)
		rec := fmt.Sprintf("id=%d dst=%s down=%.1fs sentSince=%dK part=%dK dl=%+.1fs st=%s unacked=%dK pend=%dK",
			id, st.dst, now.Sub(st.upLastDown).Seconds(), since>>10, part>>10, dl.Seconds(), state, unacked>>10, pend>>10)
		if unacked > 0 {
			// The newest packet that carried the oldest unacked byte.
			var hp *sentPkt
			for _, p := range s.sent {
				for _, r := range p.streams {
					if r.id == id && r.lo <= st.sbase && st.sbase < r.hi && (hp == nil || p.pn > hp.pn) {
						hp = p
					}
				}
			}
			rec += fmt.Sprintf(" hole=%.1fs", now.Sub(st.holeAt).Seconds())
			if hp != nil {
				rec += fmt.Sprintf(" holePn=%d", hp.pn)
				if q := pnQuery[hp.pn]; q != nil && q.p != nil {
					ans := -1.0
					if !q.p.lastAnsAt.IsZero() {
						ans = now.Sub(q.p.lastAnsAt).Seconds()
					}
					rec += fmt.Sprintf(" holeQ=%.1fs path=%s lim=%d pathAns=%.1fs", now.Sub(q.sent).Seconds(), q.p.addr, 512+48*q.p.sizeOK, ans)
				} else {
					rec += " holeQ=none"
				}
			} else {
				rec += " holePn=none"
			}
		}
		recs = append(recs, rec)
	}
	s.mu.Unlock()
	if len(recs) == 0 {
		return
	}
	// One record per tick: "tg: <stream> | <stream> ...".
	rec := "tg: " + strings.Join(recs, " | ")
	c.endLogMu.Lock()
	n := 0
	for _, r := range c.endLog {
		if strings.HasPrefix(r, "tg: ") {
			n++
		}
	}
	if n < streamDiagCap {
		c.endLog = append(c.endLog, rec)
	}
	c.endLogMu.Unlock()
}
