package core

// Network test: one tap answers "what gets through on THIS
// network?" for the DNS-only shutdown Unbar is built for. It is a
// read-only diagnostic: it never changes the running tunnel, the
// resolver memory or any setting. The app decides what to do with the
// recommendation (the user applies it for this network).
//
// Stages, each over the resolvers the app passes in (system DNS first,
// then remembered and custom ones):
//
//  1. Plain DNS: an A query for one.one.one.one over UDP and TCP/53.
//     Shows whether ordinary DNS works at all through each resolver,
//     and whether the answer is rewritten: that name's real answers
//     are only 1.1.1.1 and 1.0.0.1, so any other address is a
//     rewritten answer (DNS-poisoning censorship, or an in-country
//     "anti-sanction" resolver that rewrites names on purpose).
//     Stage 1 also opens verified TLS sessions to known addresses
//     (www.cloudflare.com, then 1.1.1.1 / 8.8.8.8) directly, with
//     no DNS, to tell a total shutdown from a DNS-only block.
//  2. Zone reach: a TXT query for a random name under the server's
//     zone, over UDP and TCP. The Unbar server answers such a name with
//     NOERROR/NODATA, so an answer means the resolver forwards our
//     queries to the server; SERVFAIL or silence means the delegation
//     is blocked on this resolver. When TXT fails, AAAA is tried too
//     (the record type Soar falls back to).
//  3. Tunnel: a short Soar handshake over the resolvers that reached
//     the zone. Each path that carries an authenticated answer reports
//     its transport, record type, answer size and RTT.
//
// The result carries a recommendation (TCP mode and answer size) and a
// plain-text report for sharing. The report never includes the server
// zone or key; resolver addresses are included because they are what
// the reader needs to act on.

import (
	"context"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"net/netip"
	"sort"
	"strings"
	"sync"
	"time"

	"github.com/getlantern/soar"
)

const (
	netTestQueryTimeout = 3 * time.Second
	netTestMaxResolvers = 12               // stage 1-2 cap; the app sends its best first
	netTestMaxVet       = 8                // stage 3 cap
	netTestVetTimeout   = 45 * time.Second // whole stage 3: verify, then size search
	// Stage 3 splits in two. Verify: until every resolver has an
	// authenticated path, at most netTestVerifyWait (the old 25s vet).
	// Size: then, while some verified path has not finished its answer-
	// size search, up to netTestSizeWait more. With a padding server
	// (unbar-server 1.0.11+) idle answers fill the cap, so trials prove
	// themselves in seconds; without padding nothing above 512 can be
	// proven while idle, so after netTestNoPadWait with no evidence the
	// vet stops as before.
	netTestVerifyWait = 25 * time.Second
	netTestSizeWait   = 20 * time.Second
	netTestNoPadWait  = 8 * time.Second
	netTestParallel   = 6

	dnsTypeA   = 1
	dnsTypeTXT = 16
)

// Outcome of one DNS query in the network test.
const (
	ntOK       = "ok"       // an answer to our question with RCODE NOERROR (or NXDOMAIN for zone reach)
	ntTimeout  = "timeout"  // no answer within netTestQueryTimeout
	ntServFail = "servfail" // RCODE 2
	ntRefused  = "refused"  // RCODE 5
	ntError    = "error"    // any other RCODE, or a reply that is not usable
	ntNoConn   = "noconn"   // could not even open the socket / TCP connect failed
)

// NetTestRow is one resolver's results.
type NetTestRow struct {
	Resolver    string `json:"resolver"`
	System      bool   `json:"system"` // passed in as the network's own DNS server
	PlainUDP    string `json:"plainUdp"`
	PlainTCP    string `json:"plainTcp"`
	ZoneUDP     string `json:"zoneUdp"`
	ZoneTCP     string `json:"zoneTcp"`
	ZoneAAAA    string `json:"zoneAaaa,omitempty"` // only tried when TXT did not reach
	Poisoned    bool   `json:"poisoned,omitempty"` // plain answer carried a forged address
	RTTMs       int64  `json:"rttMs"`              // fastest zone answer, 0 when none
	Verified    bool   `json:"verified"`
	Transport   string `json:"transport,omitempty"`  // "udp" / "tcp" of the verified path
	RecordType  string `json:"recordType,omitempty"` // "TXT" / "AAAA"
	AnswerLimit int    `json:"answerLimit,omitempty"`
	SizeFailed  bool   `json:"sizeFailed,omitempty"` // a bigger answer size failed on this path (1.0.5-beta5)
	TunnelRTTMs int64  `json:"tunnelRttMs,omitempty"`
}

// NetTestSummary is the verdict over all rows.
type NetTestSummary struct {
	Tested         int    `json:"tested"`
	PlainWorks     int    `json:"plainWorks"`     // resolvers with plain DNS on UDP or TCP
	Poisoned       int    `json:"poisoned"`       // resolvers whose plain answer was forged
	DirectTCP      bool   `json:"directTcp"`      // direct TCP/443 to a known address works (no DNS)
	DirectTCPState string `json:"directTcpState"` // "works", "blocked" or "unknown" (cancelled before a verdict)
	ZoneReach      int    `json:"zoneReach"`      // resolvers that reached the server
	ZoneReachUDP   int    `json:"zoneReachUdp"`   // ... over UDP
	ZoneReachTCP   int    `json:"zoneReachTcp"`   // ... over TCP
	Verified       int    `json:"verified"`       // resolvers with an authenticated tunnel path
	VerifiedUDP    int    `json:"verifiedUdp"`    //
	VerifiedTCP    int    `json:"verifiedTcp"`    //
	OnlyAAAA       bool   `json:"onlyAaaa"`       // every verified path uses AAAA (TXT refused)
	Verdict        string `json:"verdict"`        // "ok", "tcp_only", "zone_blocked", "dns_blocked", "no_server"
	RecTCPMode     string `json:"recTcpMode"`     // "" = no recommendation
	RecMaxAnswer   int    `json:"recMaxAnswer"`   // 0 = Auto (only meaningful when HasRec)
	HasRec         bool   `json:"hasRec"`         // a TCP mode + answer size is suggested
	BestResolvers  string `json:"bestResolvers"`  // comma-separated, fastest verified first
}

// NetTestResult is what NetworkTestResult returns (as JSON).
type NetTestResult struct {
	Running    bool           `json:"running"`
	Stage      int            `json:"stage"` // 0 idle, 1 plain, 2 zone, 3 tunnel, 4 done
	StartedAt  int64          `json:"startedAt"`
	FinishedAt int64          `json:"finishedAt"`
	Canceled   bool           `json:"canceled"`
	NoServer   bool           `json:"noServer"` // no server credentials: stages 2-3 skipped
	Rows       []NetTestRow   `json:"rows"`
	Summary    NetTestSummary `json:"summary"`
	Report     string         `json:"report"`
}

// netTestState lives in Tunnel (see netTest field) behind its own lock.
type netTestState struct {
	mu     sync.Mutex
	res    NetTestResult
	cancel context.CancelFunc
}

// StartNetworkTest starts the network test in the background over
// resolversCsv ("IP" or "IP:port", comma-separated, best first) and
// systemCsv (the network's own DNS servers; tested first and marked).
// It returns false when a test or a full resolver scan is already
// running, or when no resolver was given. Poll NetworkTestResult.
func (t *Tunnel) StartNetworkTest(systemCsv, resolversCsv string) bool {
	system := splitResolverCsv(systemCsv)
	others := splitResolverCsv(resolversCsv)
	isSystem := map[string]bool{}
	var list []string
	seen := map[string]bool{}
	for _, a := range system {
		if !seen[a] {
			seen[a] = true
			isSystem[a] = true
			list = append(list, a)
		}
	}
	for _, a := range others {
		if !seen[a] {
			seen[a] = true
			list = append(list, a)
		}
	}
	if len(list) == 0 {
		return false
	}
	if len(list) > netTestMaxResolvers {
		list = list[:netTestMaxResolvers]
	}
	if t.scanRunning.Load() {
		return false
	}
	st := t.netTestState()
	st.mu.Lock()
	if st.res.Running {
		st.mu.Unlock()
		return false
	}
	ctx, cancel := context.WithCancel(context.Background())
	st.cancel = cancel
	rows := make([]NetTestRow, len(list))
	for i, a := range list {
		rows[i] = NetTestRow{Resolver: a, System: isSystem[a]}
	}
	st.res = NetTestResult{Running: true, Stage: 1, StartedAt: time.Now().UnixMilli(), Rows: rows}
	st.mu.Unlock()

	t.mu.Lock()
	zone := t.zone
	key := t.serverKey
	country := t.vetCountry
	// (1.0.5-beta5, claim 14): the user's manual answer-size setting,
	// for capping the SUGGESTION below — the probe itself still runs
	// at Auto. t.maxAnswer is what the app last applied (global
	// setting, or the per-network saved value at connect time);
	// 0 = Auto, i.e. no cap.
	userMaxAnswer := t.maxAnswer
	t.mu.Unlock()
	// Probe at Auto (Soar's full size) so the answer limit each path
	// settles on is this network's real ceiling, whatever the user set.
	maxAnswer := 0

	go t.runNetworkTest(ctx, cancel, list, zone, key, country, maxAnswer, userMaxAnswer)
	return true
}

// StopNetworkTest cancels a running network test. The partial result
// stays readable, marked canceled.
func (t *Tunnel) StopNetworkTest() {
	st := t.netTestState()
	st.mu.Lock()
	c := st.cancel
	st.mu.Unlock()
	if c != nil {
		c()
	}
}

// NetworkTestResult returns the current or last network test as JSON.
func (t *Tunnel) NetworkTestResult() string {
	st := t.netTestState()
	st.mu.Lock()
	r := st.res
	r.Rows = append([]NetTestRow(nil), st.res.Rows...)
	st.mu.Unlock()
	if r.Rows == nil {
		r.Rows = []NetTestRow{}
	}
	b, _ := json.Marshal(r)
	return string(b)
}

func (t *Tunnel) netTestState() *netTestState {
	t.netTestOnce.Do(func() { t.netTest = &netTestState{} })
	return t.netTest
}

func (t *Tunnel) runNetworkTest(ctx context.Context, cancel context.CancelFunc, list []string, zone string, key []byte, country string, maxAnswer int, userMaxAnswer int) {
	st := t.netTestState()
	defer cancel()
	setStage := func(s int) {
		st.mu.Lock()
		st.res.Stage = s
		st.mu.Unlock()
	}
	update := func(i int, f func(r *NetTestRow)) {
		st.mu.Lock()
		f(&st.res.Rows[i])
		st.mu.Unlock()
	}

	// Stage 1: plain DNS (with poisoning check) and direct TCP.
	directTCP := make(chan string, 1)
	go func() { directTCP <- netTestDirectTCP(ctx) }()
	forEachParallel(ctx, len(list), func(i int) {
		u, pu, _ := dnsAskPlain(ctx, list[i], "udp")
		tc, pt, _ := dnsAskPlain(ctx, list[i], "tcp")
		update(i, func(r *NetTestRow) { r.PlainUDP, r.PlainTCP, r.Poisoned = u, tc, pu || pt })
	})
	direct := <-directTCP

	noServer := zone == "" || len(key) != 32
	if !noServer && ctx.Err() == nil {
		// Stage 2: zone reach.
		setStage(2)
		forEachParallel(ctx, len(list), func(i int) {
			u, du := dnsAsk(ctx, list[i], "udp", randomLabel()+"."+zone, dnsTypeTXT, true)
			tc, dt := dnsAsk(ctx, list[i], "tcp", randomLabel()+"."+zone, dnsTypeTXT, true)
			aaaa := ""
			var da time.Duration
			if u != ntOK && tc != ntOK {
				aaaa, da = dnsAsk(ctx, list[i], "udp", randomLabel()+"."+zone, dnsTypeAAAA, true)
			}
			best := int64(0)
			for _, d := range []struct {
				s string
				d time.Duration
			}{{u, du}, {tc, dt}, {aaaa, da}} {
				if d.s == ntOK && (best == 0 || d.d.Milliseconds() < best) {
					best = max(1, d.d.Milliseconds())
				}
			}
			update(i, func(r *NetTestRow) { r.ZoneUDP, r.ZoneTCP, r.ZoneAAAA, r.RTTMs = u, tc, aaaa, best })
		})

		// Stage 3: tunnel handshake over the resolvers that reached the zone.
		setStage(3)
		st.mu.Lock()
		rows := append([]NetTestRow(nil), st.res.Rows...)
		st.mu.Unlock()
		var vet []string
		tcpOnly := map[string]bool{}
		sort.SliceStable(rows, func(a, b int) bool { return rttRank(rows[a]) < rttRank(rows[b]) })
		for _, r := range rows {
			if len(vet) >= netTestMaxVet {
				break
			}
			if r.ZoneUDP == ntOK || r.ZoneAAAA == ntOK {
				vet = append(vet, ntNormalize(r.Resolver))
			} else if r.ZoneTCP == ntOK {
				a := ntNormalize(r.Resolver)
				vet = append(vet, a)
				tcpOnly[a] = true
			}
		}
		if len(vet) > 0 && ctx.Err() == nil {
			paths := netTestVet(ctx, zone, key, country, maxAnswer, vet, tcpOnly)
			st.mu.Lock()
			for i := range st.res.Rows {
				a := ntNormalize(st.res.Rows[i].Resolver)
				if p, ok := paths[a]; ok {
					r := &st.res.Rows[i]
					r.Verified = true
					r.Transport = p.Transport
					r.RecordType = p.RecordType
					r.AnswerLimit = p.AnswerLimit
					r.SizeFailed = p.SizeFailed
					r.TunnelRTTMs = max(1, p.RTT.Milliseconds())
				}
			}
			st.mu.Unlock()
		}
	}

	st.mu.Lock()
	st.res.Running = false
	st.res.Stage = 4
	st.res.FinishedAt = time.Now().UnixMilli()
	st.res.Canceled = ctx.Err() != nil
	st.res.NoServer = noServer
	st.res.Summary = summarizeNetTest(st.res.Rows, noServer, userMaxAnswer)
	st.res.Summary.DirectTCP = direct == ntDirectWorks
	st.res.Summary.DirectTCPState = direct
	st.res.Report = netTestReport(st.res)
	st.cancel = nil
	st.mu.Unlock()
}

func rttRank(r NetTestRow) int64 {
	if r.RTTMs == 0 {
		return 1 << 40
	}
	return r.RTTMs
}

// netTestVet runs one short Soar client over addrs and returns the
// verified path per resolver. It writes nothing to the scan state.
func netTestVet(ctx context.Context, zone string, key []byte, country string, maxAnswer int, addrs []string, tcpOnly map[string]bool) map[string]soar.PathStat {
	// tcpMode "on" lets TCP siblings join for the UDP resolvers too, so
	// a resolver that works on both shows its better transport.
	cfg := clientConfig(zone, key, addrs, false, country, "on", maxAnswer, nil)
	if len(tcpOnly) > 0 {
		cfg.StreamOnly = func(r string) bool { return tcpOnly[r] }
	}
	vc, err := soar.NewClient(cfg)
	if err != nil {
		return nil
	}
	defer vc.Close()
	vctx, vcancel := context.WithTimeout(ctx, netTestVetTimeout)
	defer vcancel()
	if conn, err := vc.DialContext(vctx, "tcp", "example.com:443"); err == nil {
		defer conn.Close()
	} else {
		return nil
	}
	out := map[string]soar.PathStat{}
	unique := countUnique(addrs)
	start := time.Now()
	var sizeStart time.Time // zero until the size phase begins
	for {
		cur := map[string]soar.PathStat{}
		for _, p := range vc.PathStats() {
			if !p.Verified {
				continue
			}
			prev, ok := cur[p.Resolver]
			// Keep the better path per resolver: UDP over TCP, then lower RTT.
			if !ok || (prev.Transport == "tcp" && p.Transport == "udp") ||
				(prev.Transport == p.Transport && p.RTT > 0 && p.RTT < prev.RTT) {
				cur[p.Resolver] = p
			}
		}
		// Newer stats replace older ones; a path that stopped being
		// listed keeps its last verified stats.
		for k, v := range cur {
			out[k] = v
		}
		now := time.Now()
		if sizeStart.IsZero() && (len(out) >= unique || now.Sub(start) >= netTestVerifyWait) {
			if len(out) == 0 {
				return out
			}
			sizeStart = now
		}
		if !sizeStart.IsZero() && netTestSizeDone(out, now.Sub(sizeStart)) {
			return out
		}
		select {
		case <-vctx.Done():
			return out
		case <-time.After(500 * time.Millisecond):
		}
	}
}

// netTestSizeDone reports whether the size phase of the vet can stop:
// every path has settled its answer size, the phase ran out of time, or
// (no padding server) nothing above 512 has been proven or failed after
// netTestNoPadWait, so waiting longer cannot prove anything.
func netTestSizeDone(paths map[string]soar.PathStat, elapsed time.Duration) bool {
	if elapsed >= netTestSizeWait {
		return true
	}
	settled, evidence := true, false
	for _, p := range paths {
		if !p.SizeSettled {
			settled = false
		}
		if p.AnswerLimit > 512 || p.SizeFailed {
			evidence = true
		}
	}
	if settled {
		return true
	}
	return !evidence && elapsed >= netTestNoPadWait
}

func summarizeNetTest(rows []NetTestRow, noServer bool, userMaxAnswer int) NetTestSummary {
	s := NetTestSummary{Tested: len(rows)}
	type best struct {
		addr string
		rtt  int64
	}
	var verified []best
	aaaaOnly := true
	maxLimit := 0
	anySizeFailed := false
	for _, r := range rows {
		if r.PlainUDP == ntOK || r.PlainTCP == ntOK {
			s.PlainWorks++
		}
		if r.Poisoned {
			s.Poisoned++
		}
		zu := r.ZoneUDP == ntOK || r.ZoneAAAA == ntOK
		if zu || r.ZoneTCP == ntOK {
			s.ZoneReach++
		}
		if zu {
			s.ZoneReachUDP++
		}
		if r.ZoneTCP == ntOK {
			s.ZoneReachTCP++
		}
		if r.Verified {
			s.Verified++
			if r.Transport == "tcp" {
				s.VerifiedTCP++
			} else {
				s.VerifiedUDP++
			}
			if r.RecordType != "AAAA" {
				aaaaOnly = false
			}
			if r.AnswerLimit > maxLimit {
				maxLimit = r.AnswerLimit
			}
			if r.SizeFailed {
				anySizeFailed = true
			}
			verified = append(verified, best{r.Resolver, r.TunnelRTTMs})
		}
	}
	s.OnlyAAAA = s.Verified > 0 && aaaaOnly
	sort.SliceStable(verified, func(a, b int) bool { return verified[a].rtt < verified[b].rtt })
	var names []string
	for _, v := range verified {
		names = append(names, v.addr)
	}
	s.BestResolvers = strings.Join(names, ",")

	switch {
	case noServer:
		s.Verdict = "no_server"
	case s.PlainWorks == 0 && s.ZoneReach == 0:
		s.Verdict = "dns_blocked"
	case s.Verified == 0 && s.ZoneReach == 0:
		s.Verdict = "zone_blocked"
	case s.Verified > 0 && s.VerifiedUDP == 0:
		s.Verdict = "tcp_only"
	case s.Verified > 0:
		s.Verdict = "ok"
	default:
		// The zone answers but no handshake completed: server down,
		// wrong key, or answers mangled on the way.
		s.Verdict = "zone_blocked"
	}
	switch {
	case s.Verified > 0 && s.VerifiedUDP == 0:
		s.RecTCPMode = "only"
	case s.Verified > 0 && s.VerifiedTCP > 0:
		s.RecTCPMode = "on"
	case s.Verified > 0:
		s.RecTCPMode = "auto"
	}
	if maxLimit > 0 {
		s.RecMaxAnswer = recommendedAnswerSize(maxLimit, anySizeFailed)
		// (1.0.5-beta5, claim 14): the suggestion must not exceed
		// the user's manual cap below the top size — a manual 512
		// must never be answered with Auto (0) or a bigger class
		// for this network. 0 (Auto) and manual 1232 impose no cap
		// here: a top-size result suggests Auto, never forced 1232.
		if userMaxAnswer > 0 && userMaxAnswer < 1232 && (s.RecMaxAnswer == 0 || s.RecMaxAnswer > userMaxAnswer) {
			s.RecMaxAnswer = userMaxAnswer
		}
	}
	s.HasRec = s.RecTCPMode != ""
	return s
}

// recommendedAnswerSize maps the largest answer size a verified path
// accepted to the Soar class it proved (512+48k), not to the nearest
// Settings chip below it: rounding 1136 down to 992 threw
// away up to 224 bytes per answer. 1232 (the top class) suggests Auto (0), not manual forced 1232;
// below 512 the smallest class is all that is left.
// (1.0.5-beta5, 512 bug): a 512 limit with NO bigger size ever
// failed means the vet ended before any size trial ran — nothing
// about the ceiling was proven, so the answer is Auto (0), not 512.
// Only when a bigger size actually failed is 512 a real ceiling.
func recommendedAnswerSize(limit int, anySizeFailed bool) int {
	switch {
	case limit >= 1232:
		return 0
	case limit <= 512:
		if !anySizeFailed {
			return 0
		}
		return 512
	default:
		return 512 + (limit-512)/48*48
	}
}

func netTestReport(r NetTestResult) string {
	var b strings.Builder
	fmt.Fprintf(&b, "Unbar network test, %s\n", time.UnixMilli(r.StartedAt).UTC().Format("2006-01-02 15:04 UTC"))
	s := r.Summary
	fmt.Fprintf(&b, "Verdict: %s\n", s.Verdict)
	fmt.Fprintf(&b, "Resolvers tested: %d, plain DNS: %d, reach server: %d (UDP %d, TCP %d), tunnel ok: %d (UDP %d, TCP %d)\n",
		s.Tested, s.PlainWorks, s.ZoneReach, s.ZoneReachUDP, s.ZoneReachTCP, s.Verified, s.VerifiedUDP, s.VerifiedTCP)
	if s.OnlyAAAA {
		b.WriteString("TXT answers are refused; tunnel uses AAAA\n")
	}
	if s.Poisoned > 0 {
		fmt.Fprintf(&b, "Rewritten DNS answers: %d of %d resolvers\n", s.Poisoned, s.Tested)
	}
	switch s.DirectTCPState {
	case ntDirectWorks:
		b.WriteString("Direct internet (TCP/443, no DNS): works\n")
	case ntDirectUnknown:
		b.WriteString("Direct internet (TCP/443, no DNS): unknown\n")
	default:
		// "blocked", and summaries built before DirectTCPState
		// existed (DirectTCP false).
		b.WriteString("Direct internet (TCP/443, no DNS): blocked\n")
	}
	if s.HasRec {
		size := "auto"
		if s.RecMaxAnswer > 0 {
			size = fmt.Sprint(s.RecMaxAnswer)
		}
		fmt.Fprintf(&b, "Suggested: TCP %s, answer size %s\n", s.RecTCPMode, size)
	}
	if r.Canceled {
		b.WriteString("(stopped before the end)\n")
	}
	b.WriteString("\nresolver | plain udp/tcp | server udp/tcp | tunnel\n")
	for _, row := range r.Rows {
		name := row.Resolver
		if row.System {
			name += " (network DNS)"
		}
		zone := row.ZoneUDP + "/" + row.ZoneTCP
		if row.ZoneAAAA != "" {
			zone += " aaaa:" + row.ZoneAAAA
		}
		if r.NoServer {
			zone = "-"
		}
		tun := "-"
		if row.Verified {
			tun = fmt.Sprintf("%s %s %dB %dms", row.Transport, row.RecordType, row.AnswerLimit, row.TunnelRTTMs)
		}
		fmt.Fprintf(&b, "%s | %s/%s | %s | %s\n", name, row.PlainUDP, row.PlainTCP, zone, tun)
	}
	return b.String()
}

// dnsAsk sends one query for name/qtype to addr over network ("udp" or
// "tcp") and classifies the answer. zoneMode accepts NOERROR (with or
// without records) and NXDOMAIN as "reached"; plain mode needs NOERROR
// with at least one record of qtype.
// plainName/plainAnswers: the stage-1 name and its only real A
// answers. Any other address in an answer is forged.
const plainName = "one.one.one.one"

var plainAnswers = map[string]bool{"1.1.1.1": true, "1.0.0.1": true}

// dnsAskPlain is stage 1 for one resolver/transport: the plain
// outcome plus whether the answer was poisoned.
func dnsAskPlain(ctx context.Context, addr, network string) (string, bool, time.Duration) {
	v, resp, d := dnsAskRaw(ctx, addr, network, plainName, dnsTypeA, false)
	return v, v == ntOK && answerPoisoned(resp), d
}

// answerPoisoned reports whether a NOERROR answer to plainName
// carries an A record outside plainAnswers.
func answerPoisoned(resp []byte) bool {
	if len(resp) < 12 {
		return false
	}
	an := int(binary.BigEndian.Uint16(resp[6:8]))
	off := 12
	n, ok := skipDNSName(resp, off)
	if !ok || n+4 > len(resp) {
		return false
	}
	off = n + 4
	for i := 0; i < an; i++ {
		n, ok := skipDNSName(resp, off)
		if !ok || n+10 > len(resp) {
			return false
		}
		typ := binary.BigEndian.Uint16(resp[n : n+2])
		rdlen := int(binary.BigEndian.Uint16(resp[n+8 : n+10]))
		if n+10+rdlen > len(resp) {
			return false
		}
		if typ == dnsTypeA && rdlen == 4 {
			ip := net.IPv4(resp[n+10], resp[n+11], resp[n+12], resp[n+13]).String()
			if !plainAnswers[ip] {
				return true
			}
		}
		off = n + 10 + rdlen
	}
	return false
}

// Direct-check outcomes (NetTestSummary.DirectTCPState).
const (
	ntDirectWorks   = "works"
	ntDirectBlocked = "blocked"
	ntDirectUnknown = "unknown"
)

// netTestDirectTargets are the known addresses dialled with no DNS,
// each verified against its hostname. Ordinary websites come first:
// the DoH endpoints (1.1.1.1 / dns.google) are themselves often IP-
// or SNI-blocked in Iran while ordinary international TLS still
// works, so with only those the check read "blocked" on networks
// where the internet was fine. www.cloudflare.com's long-standing
// anycast addresses serve a normal website certificate.
var netTestDirectTargets = []struct{ addr, name string }{
	{"104.16.123.96:443", "www.cloudflare.com"},
	{"104.16.124.96:443", "www.cloudflare.com"},
	{"1.1.1.1:443", "one.one.one.one"},
	{"8.8.8.8:443", "dns.google"},
}

// netTestDirectTCP checks direct internet with no DNS involved: a
// TLS handshake to a known address, certificate verified against
// the provider hostname. A bare TCP connect proved too little — a
// middlebox answering SYN-ACK itself (or a captive portal) read as
// "direct internet works" while nothing real got through. Either
// target completing the handshake means works; both failing means
// blocked; a cancelled test is unknown, never blocked (the user
// stopped it before a verdict).
func netTestDirectTCP(ctx context.Context) string {
	return netTestDirectTCPWith(ctx, netTestDirectTargets, nil)
}

func netTestDirectTCPWith(ctx context.Context, targets []struct{ addr, name string }, roots *x509.CertPool) string {
	for _, tg := range targets {
		if ctx.Err() != nil {
			return ntDirectUnknown
		}
		dctx, cancel := context.WithTimeout(ctx, netTestQueryTimeout)
		err := netTestDirectTLS(dctx, tg.addr, tg.name, roots)
		cancel()
		if err == nil {
			return ntDirectWorks
		}
		if ctx.Err() != nil {
			return ntDirectUnknown
		}
	}
	return ntDirectBlocked
}

// netTestDirectTLS opens one TLS session to addr and verifies the
// certificate against name (system roots unless roots is given,
// for tests).
func netTestDirectTLS(ctx context.Context, addr, name string, roots *x509.CertPool) error {
	// Windows VPN mode: pin to the physical interface, like the
	// DNS probes below, so the direct check cannot loop into
	// Wintun and report the tunnel as "direct".
	conn, err := physicalDialer(0).DialContext(ctx, "tcp", addr)
	if err != nil {
		return err
	}
	defer conn.Close()
	if dl, ok := ctx.Deadline(); ok {
		_ = conn.SetDeadline(dl)
	}
	tc := tls.Client(conn, &tls.Config{ServerName: name, RootCAs: roots, MinVersion: tls.VersionTLS12})
	return tc.HandshakeContext(ctx)
}

func dnsAsk(ctx context.Context, addr, network, name string, qtype uint16, zoneMode bool) (string, time.Duration) {
	v, _, d := dnsAskRaw(ctx, addr, network, name, qtype, zoneMode)
	return v, d
}

func dnsAskRaw(ctx context.Context, addr, network, name string, qtype uint16, zoneMode bool) (string, []byte, time.Duration) {
	addr = ntNormalize(addr)
	if _, _, err := net.SplitHostPort(addr); err != nil {
		return ntNoConn, nil, 0
	}
	var id [2]byte
	_, _ = rand.Read(id[:])
	query := buildDNSQueryType(binary.BigEndian.Uint16(id[:]), name, qtype)
	dctx, cancel := context.WithTimeout(ctx, netTestQueryTimeout)
	defer cancel()
	start := time.Now()
	conn, err := physicalDialer(0).DialContext(dctx, network, addr)
	if err != nil {
		if dctx.Err() != nil {
			return ntTimeout, nil, 0
		}
		return ntNoConn, nil, 0
	}
	defer conn.Close()
	deadline, _ := dctx.Deadline()
	_ = conn.SetDeadline(deadline)
	if network == "tcp" {
		if _, err := conn.Write(frameTCPDNS(query)); err != nil {
			return ntNoConn, nil, 0
		}
		resp, err := readTCPDNSMessage(conn)
		if err != nil {
			return ntTimeout, nil, 0
		}
		return classifyAnswer(query, resp, qtype, zoneMode), resp, time.Since(start)
	}
	if _, err := conn.Write(query); err != nil {
		return ntNoConn, nil, 0
	}
	buf := make([]byte, 4096)
	for {
		n, err := conn.Read(buf)
		if err != nil {
			if err == io.EOF {
				return ntNoConn, nil, 0
			}
			return ntTimeout, nil, 0
		}
		v := classifyAnswer(query, buf[:n], qtype, zoneMode)
		if v == "" {
			continue // not our answer
		}
		return v, buf[:n], time.Since(start)
	}
}

// classifyAnswer returns "" for a packet that is not an answer to query.
func classifyAnswer(query, resp []byte, qtype uint16, zoneMode bool) string {
	if len(resp) < 12 || len(query) < 12 {
		return ""
	}
	if resp[0] != query[0] || resp[1] != query[1] || resp[2]&0x80 == 0 {
		return ""
	}
	if binary.BigEndian.Uint16(resp[4:6]) != 1 {
		return ""
	}
	// The question only: the query also carries an EDNS0 OPT record
	// after it, which a response echoes (if at all) in its own
	// additional section, not after the question.
	qend, ok := skipDNSName(query, 12)
	if !ok || qend+4 > len(query) {
		return ""
	}
	q := query[12 : qend+4]
	if len(resp) < 12+len(q) || !dnsQuestionEqual(resp[12:12+len(q)], q) {
		return ""
	}
	switch resp[3] & 0x0F {
	case 0:
	case 2:
		return ntServFail
	case 3:
		if zoneMode {
			return ntOK
		}
		return ntError
	case 5:
		return ntRefused
	default:
		return ntError
	}
	if zoneMode {
		return ntOK
	}
	an := int(binary.BigEndian.Uint16(resp[6:8]))
	off := 12 + len(q)
	for i := 0; i < an; i++ {
		n, ok := skipDNSName(resp, off)
		if !ok || n+10 > len(resp) {
			return ntError
		}
		typ := binary.BigEndian.Uint16(resp[n : n+2])
		rdlen := int(binary.BigEndian.Uint16(resp[n+8 : n+10]))
		if n+10+rdlen > len(resp) {
			return ntError
		}
		if typ == qtype {
			return ntOK
		}
		off = n + 10 + rdlen
	}
	return ntError
}

// buildDNSQueryType is buildDNSQuery with a chosen QTYPE and an EDNS0
// OPT record (UDP size 1232), like the queries Soar itself sends.
func buildDNSQueryType(id uint16, name string, qtype uint16) []byte {
	q := buildDNSQuery(id, name)
	binary.BigEndian.PutUint16(q[len(q)-4:len(q)-2], qtype)
	binary.BigEndian.PutUint16(q[10:12], 1) // ARCOUNT
	opt := []byte{0, 0, 41, 0x04, 0xD0, 0, 0, 0, 0, 0, 0}
	return append(q, opt...)
}

func randomLabel() string {
	var b [6]byte
	_, _ = rand.Read(b[:])
	return "nt" + hex.EncodeToString(b[:])
}

// ntNormalize is normalizeResolverEntry that also brackets a bare IPv6.
func ntNormalize(entry string) string {
	entry = strings.TrimSpace(entry)
	if ip := net.ParseIP(entry); ip != nil {
		return net.JoinHostPort(ip.String(), "53")
	}
	if ip := net.ParseIP(strings.Trim(entry, "[]")); ip != nil && strings.HasPrefix(entry, "[") {
		return net.JoinHostPort(ip.String(), "53")
	}
	return normalizeResolverEntry(entry)
}

func splitResolverCsv(s string) []string {
	var out []string
	for _, p := range strings.Split(s, ",") {
		p = strings.TrimSpace(p)
		if p == "" {
			continue
		}
		// netip: accepts a zoned link-local IPv6 network
		// DNS server ("[fe80::1%wlan0]:53"), which net.ParseIP rejects.
		if _, err := netip.ParseAddr(strings.Trim(p, "[]")); err != nil {
			h, _, err := net.SplitHostPort(p)
			if err != nil {
				continue
			}
			if _, err := netip.ParseAddr(h); err != nil {
				continue
			}
		}
		out = append(out, p)
	}
	return out
}

func forEachParallel(ctx context.Context, n int, f func(i int)) {
	sem := make(chan struct{}, netTestParallel)
	var wg sync.WaitGroup
	for i := 0; i < n; i++ {
		if ctx.Err() != nil {
			break
		}
		sem <- struct{}{}
		wg.Add(1)
		go func(i int) {
			defer wg.Done()
			defer func() { <-sem }()
			f(i)
		}(i)
	}
	wg.Wait()
}
