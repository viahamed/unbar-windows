package core

// IPv6 support (2026-12-04, viahamed: "IPv6 should work like IPv4
// everywhere, used automatically when available and skipped when not,
// nothing silently dropped that could work").
//
// Two independent questions decide what IPv6 can do in a session:
//
// 1. Does the PHONE have IPv6 on its physical network? (deviceHasIPv6)
// Without it, IPv6 resolvers can never be reached, so they are
// left out of the Soar client's resolver and candidate lists (they
// would only hold Discovery slots until they time out) and the 30s
// background probe skips them instead of counting misses. A
// geo-bypassed (Iranian) IPv6 destination can only go direct with it.
//
// 2. Does IPv6 work THROUGH THE TUNNEL? That is the server's IPv6
// egress, which many servers do not have. ipv6CheckLoop answers it
// after connect with a real tunnelled TLS handshake to two
// well-known IPv6 addresses (Cloudflare and Google DNS on:443,
// verified against their hostnames), and re-checks on a timer and
// after a run of failed IPv6 dials. Only a positive answer
// (ipv6StateOK) lets the data planes hand out AAAA records and
// forward IPv6. While the answer is Unknown or No, today's
// fast-fail behaviour stays: AAAA gets an empty NOERROR (NODATA),
// an IPv6 TCP SYN gets a RST and UDP an ICMPv6 unreachable, and a
// SOCKS connect to an IPv6 literal fails at once — apps fall back
// to IPv4 immediately, nothing is black-holed.
//
// The no-leak rule is unchanged: IPv6 never goes around the tunnel,
// except a geo-bypassed Iranian destination, exactly like IPv4.

import (
	"context"
	"crypto/tls"
	"errors"
	"log"
	"net"
	"net/netip"
	"strings"
	"time"
)

const (
	ipv6StateUnknown int32 = iota
	ipv6StateOK
	ipv6StateNo
)

// errIPv6Unavailable is returned by Dial for an IPv6 destination while
// the server has no IPv6 egress.
var errIPv6Unavailable = errors.New("ipv6 not available through the tunnel")

// ipv6StateName is the Stats() spelling of an ipv6State value.
func ipv6StateName(s int32) string {
	switch s {
	case ipv6StateOK:
		return "ok"
	case ipv6StateNo:
		return "no"
	}
	return "unknown"
}

// ipv6Usable reports whether IPv6 destinations work through the tunnel
// right now (the check said so). Nil-safe for tests.
func (t *Tunnel) ipv6Usable() bool {
	return t != nil && t.ipv6State.Load() == ipv6StateOK
}

// appIPv6Usable reports whether an app IPv6 destination can actually
// be carried on the path app traffic takes right now. The Psiphon
// exit has no IPv6 (beta6 phone log 2026-12-28: server IPv6 ok, so
// AAAA was handed out, then every IPv6 dial through Psiphon was
// refused or hung and data stuck), so while Psiphon is on app IPv6
// is unusable even when the Unbar server itself has IPv6 egress:
// AAAA gets NODATA and IPv6 dials fail at once, apps fall back to
// IPv4 immediately. Geo-bypassed Iranian destinations are the one
// exception (dialled direct, see localDNSAnswer/acceptIPv6), and
// Psiphon's own upstream connections are unaffected (dialInternal
// still uses the tunnel's IPv6). Nil-safe for tests.
func (t *Tunnel) appIPv6Usable() bool {
	return t.ipv6Usable() && !t.psiphonEnabled()
}

// isIPv6Literal reports whether host (no port, no brackets) is an IPv6
// address. An IPv4-mapped address counts as IPv4.
func isIPv6Literal(host string) bool {
	a, err := netip.ParseAddr(strings.Trim(host, "[]"))
	return err == nil && a.Is6() && !a.Is4In6()
}

// resolverIsIPv6 reports whether a resolver entry ("ip:port",
// "[v6]:port" or a bare address) is an IPv6 resolver.
func resolverIsIPv6(entry string) bool {
	host, _, err := net.SplitHostPort(strings.TrimSpace(entry))
	if err != nil {
		host = strings.TrimSpace(entry)
	}
	return isIPv6Literal(host)
}

// deviceHasIPv6 reports whether the phone has a usable IPv6 route on
// its physical network: a UDP "connect" to a public IPv6 address (no
// packet is sent) must succeed and pick a global, non-ULA source
// address. With only link-local / ULA addresses or no IPv6 default
// route it fails at once (ENETUNREACH), so this never slows a connect.
// The app's own sockets are outside the VPN (Android excludes Unbar
// from its own VPN; iOS extension sockets bypass the tunnel), so this
// sees the physical network, not the TUN's fd00::2. A var so tests can
// pin it.
var deviceHasIPv6 = func() bool {
	// Windows VPN mode: the default route already points into
	// Wintun (fd00::2), so ask the pinned physical interface
	// directly whether it has a global IPv6 address.
	if index := getPhysicalInterfaceIndex(); index > 0 {
		iface, err := net.InterfaceByIndex(index)
		if err != nil {
			return false
		}
		addrs, err := iface.Addrs()
		if err != nil {
			return false
		}
		for _, a := range addrs {
			ipnet, ok := a.(*net.IPNet)
			if !ok {
				continue
			}
			if addr, ok := netip.AddrFromSlice(ipnet.IP); ok {
				addr = addr.Unmap()
				if addr.Is6() && addr.IsGlobalUnicast() && !addr.IsPrivate() {
					return true
				}
			}
		}
		return false
	}
	c, err := net.DialUDP("udp6", nil, &net.UDPAddr{IP: net.ParseIP("2001:4860:4860::8888"), Port: 53})
	if err != nil {
		return false
	}
	defer c.Close()
	la, ok := c.LocalAddr().(*net.UDPAddr)
	if !ok {
		return false
	}
	a, ok := netip.AddrFromSlice(la.IP)
	if !ok {
		return false
	}
	a = a.Unmap()
	return a.Is6() && a.IsGlobalUnicast() && !a.IsPrivate()
}

// dropIPv6Resolvers returns list without its IPv6 entries when v6 is
// false; list itself when v6 is true.
func dropIPv6Resolvers(list []string, v6 bool) []string {
	if v6 {
		return list
	}
	out := make([]string, 0, len(list))
	for _, r := range list {
		if !resolverIsIPv6(r) {
			out = append(out, r)
		}
	}
	return out
}

// --- the network's own DNS servers (session-only) ---

// SetNetworkResolvers hands the core the physical
// network's own DNS servers (comma-separated "ip:53" / "[v6]:53"; a
// link-local IPv6 keeps its zone, "[fe80::1%wlan0]:53"), for THIS
// session only. preferredCsv is the subset a network test on this
// network found carrying the tunnel. Call it before Start, like
// SetDiscoveryCandidates; an empty string clears it.
//
// In Built-in mode (Discovery on) Start adds them to the Soar client:
// the preferred ones at the front of the explicit resolvers (the fast
// start seed), the rest at the front of the Discovery candidates, so
// Soar's own vetting decides whether they carry the tunnel. Custom mode
// (Discovery off) is the user's explicit list and is left alone. They
// also join the 30s background probe list, so the same 3-miss eviction
// drops them from it when they stop answering (e.g. IPv6 dying in a
// shutdown). They are never persisted: they are not part of the probe
// list the app hands in, and Stats lists them under "networkResolvers"
// so the app keeps them out of the stored pool.
//
// Private, link-local and ULA servers are kept: they are reachable on
// that network, and the health probe decides. IPv6 servers are dropped
// at Start when the phone has no IPv6 route.
func (t *Tunnel) SetNetworkResolvers(allCsv, preferredCsv string) {
	all := normalizeResolverCsv(allCsv)
	pref := map[string]bool{}
	for _, p := range normalizeResolverCsv(preferredCsv) {
		pref[p] = true
	}
	var preferred, rest []string
	for _, a := range all {
		if pref[a] {
			preferred = append(preferred, a)
		} else {
			rest = append(rest, a)
		}
	}
	t.mu.Lock()
	t.networkResolvers = rest
	t.networkResolversPreferred = preferred
	t.mu.Unlock()
	t.healthyProbeMu.Lock()
	t.mergeNetworkProbeLocked(append(append([]string(nil), preferred...), rest...))
	t.healthyProbeMu.Unlock()
}

// normalizeResolverCsv splits a comma-separated resolver list into
// canonical "ip:port" / "[v6]:port" entries (net.UDPAddr spelling, the
// same as Soar's PathStats addresses), deduplicated, invalid ones dropped.
func normalizeResolverCsv(csv string) []string {
	var out []string
	seen := map[string]bool{}
	for _, raw := range strings.Split(csv, ",") {
		e := normalizeResolverEntry(raw)
		if e == "" {
			continue
		}
		ua, err := net.ResolveUDPAddr("udp", e)
		if err != nil || ua.IP == nil {
			continue
		}
		c := ua.String()
		if !seen[c] {
			seen[c] = true
			out = append(out, c)
		}
	}
	return out
}

// sessionNetworkResolvers returns this session's network resolvers,
// preferred first. Caller holds t.mu.
func (t *Tunnel) sessionNetworkResolversLocked() []string {
	return append(append([]string(nil), t.networkResolversPreferred...), t.networkResolvers...)
}

// mergeNetworkProbeLocked appends the network resolvers missing from the
// background probe list. Caller holds healthyProbeMu.
func (t *Tunnel) mergeNetworkProbeLocked(netRes []string) {
	if len(netRes) == 0 {
		return
	}
	in := make(map[string]bool, len(t.healthyProbeList))
	for _, a := range t.healthyProbeList {
		in[a] = true
	}
	if t.healthyProbeMiss == nil {
		t.healthyProbeMiss = map[string]int{}
	}
	for _, a := range netRes {
		if !in[a] {
			in[a] = true
			t.healthyProbeList = append(t.healthyProbeList, a)
		}
	}
}

// sessionResolverListsLocked builds the Soar client's explicit resolver
// list and Discovery candidates for Start from res (the explicit list
// Start derived) and the stored candidates. Caller holds t.mu.
//
//   - Built-in mode (Discovery on): this session's network DNS servers
//     join — the ones a network test found carrying the tunnel lead the
//     explicit seed, the others lead the candidates — and Soar vets them
//     like any other resolver.
//   - Without an IPv6 route on the phone (v6 false) IPv6 resolvers are
//     left out, so they neither hold a Discovery slot nor delay the
//     start. An explicit list that is ALL IPv6 is kept as is (the client
//     then reports the failure as before, rather than "no resolvers").
func (t *Tunnel) sessionResolverListsLocked(res []string, discoveryEnabled, v6 bool, country string) (outRes, candidates []string) {
	candidates = append([]string(nil), t.discoveryCandidates...)
	if discoveryEnabled {
		res = mergeFront(t.networkResolversPreferred, res)
		candidates = mergeFront(t.networkResolvers, candidates)
		// (1.1.0) One built-in list, all tested the same way: the
		// public resolvers are discovery candidates too, vetted
		// and ranked by the same loss/quality/speed score as
		// every Iranian resolver instead of only ever appearing
		// in a scan. No reserved slots: they earn their place
		// or not. They are interleaved through the Iranian
		// list (interleaveResolvers), not appended after the
		// remembered pool: Soar vets candidates before its
		// bundled in-country list, so a solid block of 183
		// public candidates delayed the first Iranian vetting
		// by ~1 min. Soar dedups its bundled entries against
		// the queue, so the Iranian entries here simply take
		// their interleaved place. A non-IR discovery country
		// has no core list to interleave with; public
		// candidates follow the remembered pool as before.
		if country == "" || strings.EqualFold(country, "IR") {
			candidates = mergeFront(candidates, interleaveResolvers(bundledIRResolvers, bundledPublicResolvers))
		} else {
			candidates = mergeFront(candidates, bundledPublicResolvers)
		}
	}
	if f := dropIPv6Resolvers(res, v6); len(f) > 0 {
		res = f
	}
	return res, dropIPv6Resolvers(candidates, v6)
}

// mergeFront returns front followed by the entries of rest not in front.
func mergeFront(front, rest []string) []string {
	if len(front) == 0 {
		return rest
	}
	seen := make(map[string]bool, len(front)+len(rest))
	out := make([]string, 0, len(front)+len(rest))
	for _, l := range [][]string{front, rest} {
		for _, a := range l {
			if !seen[a] {
				seen[a] = true
				out = append(out, a)
			}
		}
	}
	return out
}

// --- IPv6 through the tunnel: the check ---

// ipv6Targets are the IPv6 endpoints the check opens a TLS session to
// through the tunnel. Anycast DNS providers on:443 (a default server
// allows 80/443 only); the certificate is verified against the
// hostname, so a middlebox cannot fake a pass. Either one passing means
// IPv6 works.
var ipv6Targets = []struct{ addr, name string }{
	{"[2606:4700:4700::1111]:443", "one.one.one.one"},
	{"[2001:4860:4860::8888]:443", "dns.google"},
}

// ipv4Controls are the same providers over IPv4: when IPv6 fails, one
// of these must pass before the verdict is "no" — otherwise the tunnel
// itself is struggling and the verdict stays unknown (re-checked soon).
var ipv4Controls = []struct{ addr, name string }{
	{"1.1.1.1:443", "one.one.one.one"},
	{"8.8.8.8:443", "dns.google"},
}

// Check timing. A var block so tests can shorten it.
var (
	ipv6CheckTimeout    = 25 * time.Second // one TLS handshake through the tunnel
	ipv6RecheckOK       = 10 * time.Minute
	ipv6RecheckNoMin    = 2 * time.Minute
	ipv6RecheckNoMax    = 10 * time.Minute
	ipv6RecheckRetry    = 30 * time.Second // after an unknown verdict, doubling
	ipv6RecheckRetryMax = 10 * time.Minute // (1.0.5-beta4) cap of that backoff
	ipv6ConnectedPoll   = time.Second
)

// ipv6FailsToRecheck is how many IPv6 tunnel dials in a row may fail
// while the state is OK before the state drops back to unknown (AAAA
// suppressed again) and the loop re-checks at once.
const ipv6FailsToRecheck = 3

// ipv6TLSProbe opens one TLS session to target through the tunnel. A
// var so tests can replace the network part.
var ipv6TLSProbe = func(t *Tunnel, ctx context.Context, addr, name string) error {
	t.mu.Lock()
	client := t.client
	t.mu.Unlock()
	if client == nil {
		return errors.New("tunnel not started")
	}
	conn, err := t.dialTunnel(ctx, client, "tcp", addr)
	if err != nil {
		return err
	}
	defer conn.Close()
	if dl, ok := ctx.Deadline(); ok {
		_ = conn.SetDeadline(dl)
	}
	tc := tls.Client(conn, &tls.Config{ServerName: name, MinVersion: tls.VersionTLS12})
	return tc.HandshakeContext(ctx)
}

// anyProbePasses runs the probes to targets in parallel and reports
// whether at least one completed a TLS handshake.
func (t *Tunnel) anyProbePasses(targets []struct{ addr, name string }) bool {
	ctx, cancel := context.WithTimeout(context.Background(), ipv6CheckTimeout)
	defer cancel()
	res := make(chan bool, len(targets))
	// (1.0.7, L-T1) Read the probe func once, before the goroutines:
	// anyProbePasses returns on the first pass while the others still
	// run, and tests swap the ipv6TLSProbe var between checks.
	probe := ipv6TLSProbe
	for _, tg := range targets {
		go func(addr, name string) {
			res <- probe(t, ctx, addr, name) == nil
		}(tg.addr, tg.name)
	}
	for range targets {
		if <-res {
			return true
		}
	}
	return false
}

// checkIPv6Once runs one check and stores and returns its verdict.
func (t *Tunnel) checkIPv6Once() int32 {
	verdict := ipv6StateUnknown
	switch {
	case t.anyProbePasses(ipv6Targets):
		verdict = ipv6StateOK
	case t.anyProbePasses(ipv4Controls):
		verdict = ipv6StateNo
	}
	prev := t.ipv6State.Swap(verdict)
	t.ipv6CheckedAt.Store(time.Now().UnixMilli())
	t.ipv6Fails.Store(0)
	if prev != verdict {
		log.Printf("event=ipv6_check state=%s", ipv6StateName(verdict))
	}
	return verdict
}

// ipv6CheckLoop waits for the tunnel to connect, checks IPv6 through
// it, and re-checks: every ipv6RecheckOK while it works; after
// ipv6RecheckNoMin doubling to ipv6RecheckNoMax while it does not (a
// server can gain IPv6, and a reconnect starts a new loop anyway);
// after ipv6RecheckRetry, doubling to ipv6RecheckRetryMax, when the
// tunnel itself could not answer; and
// at once when a run of IPv6 dials failed (ipv6Kick). Ends on Stop.
func (t *Tunnel) ipv6CheckLoop() {
	for {
		if st, _ := t.state.Load().(string); st == "connected" {
			break
		}
		select {
		case <-t.stopCh:
			return
		case <-time.After(ipv6ConnectedPoll):
		}
	}
	noWait := ipv6RecheckNoMin
	// (1.0.5-beta4, battery) An unknown verdict backs off 30s -> 60s
	// -> 120s... capped at ipv6RecheckRetryMax, instead of a flat
	// 30s: unknown means the tunnel itself is struggling, and each
	// check costs up to 4 tunnelled TLS handshakes. Any other verdict
	// resets it; a network change restarts the tunnel and this loop.
	unknownWait := ipv6RecheckRetry
	for {
		var wait time.Duration
		switch t.checkIPv6Once() {
		case ipv6StateOK:
			wait, noWait = ipv6RecheckOK, ipv6RecheckNoMin
			unknownWait = ipv6RecheckRetry
		case ipv6StateNo:
			wait = noWait
			if noWait *= 2; noWait > ipv6RecheckNoMax {
				noWait = ipv6RecheckNoMax
			}
			unknownWait = ipv6RecheckRetry
		default:
			wait = unknownWait
			if unknownWait *= 2; unknownWait > ipv6RecheckRetryMax {
				unknownWait = ipv6RecheckRetryMax
			}
		}
		select {
		case <-t.stopCh:
			return
		case <-t.ipv6Kick:
		case <-time.After(wait):
		}
	}
}

// noteIPv6DialResult feeds the outcome of one IPv6 tunnel connection
// (failed before any byte came back, or got data) into the check: a run
// of ipv6FailsToRecheck failures while the state is OK drops it back to
// unknown — AAAA is suppressed again at once — and wakes the loop.
func (t *Tunnel) noteIPv6DialResult(ok bool) {
	if t == nil {
		return
	}
	if ok {
		t.ipv6Fails.Store(0)
		t.ipv6FailMu.Lock()
		t.ipv6LastFailHost = ""
		t.ipv6FailMu.Unlock()
		return
	}
	if t.ipv6Fails.Add(1) < ipv6FailsToRecheck {
		return
	}
	t.ipv6Fails.Store(0)
	if t.ipv6State.CompareAndSwap(ipv6StateOK, ipv6StateUnknown) {
		log.Printf("event=ipv6_check state=unknown reason=dial_failures")
	}
	select {
	case t.ipv6Kick <- struct{}{}:
	default:
	}
}

// ipv6FailureEvidence reports whether a failed IPv6 tunnel dial or
// stream says anything about the server's IPv6 egress. Timeouts
// (tunnel congestion), cancellations, a refused port at the
// destination and tunnel/session-level errors (stream cap, session
// lost, tunnel stopped) happen to IPv4 just the same: three of
// them in a row used to switch AAAA off until the next re-check.
func ipv6FailureEvidence(err error) bool {
	if err == nil ||
		errors.Is(err, errIPv6Unavailable) ||
		errors.Is(err, errTunnelStopped) ||
		errors.Is(err, context.Canceled) ||
		errors.Is(err, context.DeadlineExceeded) {
		return false
	}
	var ne net.Error
	if errors.As(err, &ne) && ne.Timeout() {
		return false
	}
	msg := strings.ToLower(err.Error())
	for _, s := range []string{"refused", "too many streams", "session", "timeout", "timed out"} {
		if strings.Contains(msg, s) {
			return false
		}
	}
	return true
}

// noteIPv6Failure feeds one failed IPv6 tunnel dial/stream to dest
// ("host:port" or a bare host) into the check, but only when the
// error is IPv6 evidence (ipv6FailureEvidence) and dest differs from
// the last counted failure: one dead destination retried by an app
// must not look like the server losing IPv6.
func (t *Tunnel) noteIPv6Failure(dest string, err error) {
	if t == nil || !ipv6FailureEvidence(err) {
		return
	}
	host := dest
	if h, _, e := net.SplitHostPort(dest); e == nil {
		host = h
	}
	t.ipv6FailMu.Lock()
	repeat := host != "" && host == t.ipv6LastFailHost
	t.ipv6LastFailHost = host
	t.ipv6FailMu.Unlock()
	if repeat {
		return
	}
	t.noteIPv6DialResult(false)
}

// --- DNS: AAAA follows the IPv6 state ---

// localDNSAnswer answers query locally when it must not go upstream: an
// AAAA question while app IPv6 cannot be carried (no IPv6 through the
// tunnel, or Psiphon on — its exit is IPv4-only) gets an
// empty NOERROR (NODATA), so apps use IPv4 at once instead of trying an
// IPv6 address that would only be refused. nil means "resolve normally".
// Shared by the TUN stack and the SOCKS5 DNS paths (FWD_UDP and UDP
// ASSOCIATE). A nil tunnel (tests) never answers locally.
//
// Exceptions: with an IPv6 route on the phone, the AAAA of a domain
// that is dialled directly is resolved — an Iranian domain with geo
// bypass on, or a user-bypass domain (bypassed regardless of geo) —
// since its IPv6 address never enters the tunnel/Psiphon exit.
func (t *Tunnel) localDNSAnswer(query []byte) []byte {
	if t == nil || t.appIPv6Usable() {
		return nil
	}
	qtype, ok := dnsQueryType(query)
	if !ok || qtype != dnsTypeAAAA {
		return nil
	}
	if t.deviceIPv6.Load() {
		t.mu.Lock()
		geoOn, geo, bypass := t.geoOn, t.geo, t.bypass
		t.mu.Unlock()
		if name, ok := dnsQuestionName(query); ok &&
			(userBypassMatch(name, bypass) || geoOn && geo != nil && geo.isIranianDomain(name)) {
			return nil
		}
	}
	return emptyDNSReply(query)
}
