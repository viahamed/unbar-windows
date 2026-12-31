// Package core is the shared Unbar tunnel core, built once and used by both
// the Android app (gomobile .aar) and the iOS app (gomobile .xcframework).
//
// It wraps the DNS-tunnel client (see go.mod,
// pinned to v0.2.7) and adds the data plane on top of it:
//
// - SOCKS5 mode: a local SOCKS5 proxy on 127.0.0.1:port that dials through
// the tunnel. Used by the Android app as the SOCKS option.
// - VPN mode: the TUN file descriptor handed in by the platform is run
// through a minimal pure-Go TCP/IP stack; TCP is proxied through the
// tunnel and DNS (UDP/53) is answered via direct UDP first (fast, one
// round trip) with DNS-over-HTTPS through the tunnel as fallback
// (a default tunnel server only allows ports 80/443, so plain DNS on
// TCP/53 would be refused). Used by the Android VpnService and the
// iOS NEPacketTunnelProvider.
// - Geo bypass: .ir domains and Iranian IP ranges route directly, never
// through the tunnel.
// - Bandwidth limits and live stats (bytes up/down, round-trip time).
//
// The API is deliberately gomobile-friendly: only strings, ints, bools and
// errors cross the boundary. The platform never sees a net.Conn or a
// context; it passes a TUN file descriptor as an int and reads stats as JSON.
//
// The app ships with NO pre-configured server. The user adds a server
// (zone + server public key) in settings; Start is called with those values.
package core

import (
	"context"
	"crypto/ed25519"
	_ "embed"
	"encoding/base64"
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"math/rand"
	mrand "math/rand/v2"
	"net"
	"net/http"
	"net/netip"
	"sort"
	"strings"
	"sync"
	"sync/atomic"
	"syscall"
	"time"

	"github.com/getlantern/soar"
)

//go:embed ir-resolvers.txt
var irResolversData string

// bundledIRResolvers is the app's bundled Iranian DNS resolver list:
// the bundled pre-verified list (data/resolvers/ir.txt, v0.2.5
// snapshot 2026-05) merged 2026-11-17 with four additional scanned lists
// (dns_scanned_7, dns-resolvers-all-2026-10-21, DnsResolver_9,
// client_resolvers_1_10), deduplicated and kept Iran-only (5695 entries),
// then live-probed from inside Iran (2307 answered, 2026-11-17).
// It is embedded here so Discovery-OFF mode
// can use the exact same list as explicit resolvers; the tunnel client
// only exposes its own list through Discovery, so a static mode needs
// its own copy.
//
// The file lists IP:port entries (ports baked in, :53) so the bundled
// list needs no runtime normalization. normalizeResolverEntry stays as a
// safety net for entries without a port: a bare entry would fail in
// the client's addPathLocked, which calls net.ResolveUDPAddr("udp", r) and
// REQUIRES a port — that was the 1.0.9 "no usable resolvers" bug.
// (1.0.33): the merged file carries duplicate IPs; the loader
// dedupes them. The list is 2,452 entries.
// (1.0.35): global/cloud resolvers removed (see the test comment);
// this file is Iranian-only. Public resolvers live in
// public-resolvers.txt — see bundledResolvers.
var bundledIRResolvers = parseBundledResolverList(irResolversData)

//go:embed public-resolvers.txt
var publicResolversData string

// bundledPublicResolvers (2026-12-04, viahamed's request; synced
// 2026-12-27) is the list of 183 public resolvers — every public
// provider/variant that can carry plain DNS on port 53, family
// filtering included; only encrypted-DNS-only services (no port 53,
// e.g. Mullvad, UncensoredDNS) are left out, since the tunnel cannot
// pass through them. IPv4 and IPv6, each checked against the
// provider's documentation (see the file). They form one built-in
// list with the Iranian resolvers, ranked together by
// loss/quality/speed with no reserved slots: see bundledResolvers
// and interleaveResolvers.
var bundledPublicResolvers = parseBundledResolverList(publicResolversData)

// bundledResolvers is the full built-in list (2,635 = 2,452 Iranian
// + 183 public): the Iranian list first (in file order), then the
// public resolvers. Entries in both lists appear once, at their
// Iranian position. This is what Discovery-OFF mode and the Test
// scan use as "the built-in list"; Discovery mode interleaves the
// two instead (interleaveResolvers) so neither queue blocks the
// other.
var bundledResolvers = func() []string {
	out := append([]string(nil), bundledIRResolvers...)
	seen := make(map[string]struct{}, len(out))
	for _, e := range out {
		seen[e] = struct{}{}
	}
	for _, e := range bundledPublicResolvers {
		if _, dup := seen[e]; !dup {
			seen[e] = struct{}{}
			out = append(out, e)
		}
	}
	return out
}()

// interleaveResolvers merges secondary into primary spread evenly
// through it (proportional to their sizes), preserving each list's
// internal order and dropping duplicates. Discovery candidates use
// it for the public resolvers inside the Iranian list: Soar vets
// candidates before its bundled in-country list, so appending all
// 183 public resolvers as candidates queued them ahead of every
// Iranian resolver and delayed the first Iranian vetting by ~1 min
// (183 candidates at discovery concurrency, most timing out).
// Interleaved, Iranian resolvers lead the queue and public ones
// join throughout; both are then ranked by the same
// loss/quality/speed score — one list, no reserved slots.
func interleaveResolvers(primary, secondary []string) []string {
	total := len(primary) + len(secondary)
	out := make([]string, 0, total)
	seen := make(map[string]struct{}, total)
	pi, si := 0, 0
	for i := 0; i < total; i++ {
		// Bresenham-style spread: take from secondary exactly
		// when its proportional share of the output grows.
		takeSecondary := si < len(secondary) &&
			(pi >= len(primary) || (i+1)*len(secondary)/total > i*len(secondary)/total)
		var next string
		if takeSecondary {
			next = secondary[si]
			si++
		} else {
			next = primary[pi]
			pi++
		}
		if _, dup := seen[next]; dup {
			continue
		}
		seen[next] = struct{}{}
		out = append(out, next)
	}
	return out
}

// parseBundledResolverList reads one embedded resolver file: one
// "IP:port" (IPv6 as "[addr]:port") per line, "#" comments and blank
// lines skipped, duplicates dropped (first occurrence wins).
func parseBundledResolverList(data string) []string {
	var out []string
	seen := make(map[string]struct{})
	for _, line := range strings.Split(data, "\n") {
		line = strings.TrimSpace(line)
		if line == "" || strings.HasPrefix(line, "#") {
			continue
		}
		entry := normalizeResolverEntry(line)
		// the merged file carries 33 duplicate IPs. A
		// duplicate is probed twice (inflating the responding
		// counter) but stored once in the results map, so
		// Responding (2147) never matched Copy-all (2114). Dedup
		// here so the two agree.
		if _, dup := seen[entry]; dup {
			continue
		}
		seen[entry] = struct{}{}
		out = append(out, entry)
	}
	return out
}

// normalizeResolverEntry appends the default DNS port (:53) to a resolver
// entry that has no port. Entries that already carry one (any ":" present,
// e.g. "1.1.1.1:53" or an IPv6 "[::1]:53") are returned unchanged.
//
// (2026-12-04, IPv6): a bare IPv6 address ("2001:4860:4860::8888", which
// also contains ":") or a bracketed one without a port ("[2a09::]") gets
// brackets and :53 — "2001:4860:4860::8888" alone is not a valid UDP
// address (net.ResolveUDPAddr: "too many colons"). A zone on a
// link-local address ("fe80::1%wlan0") is kept.
func normalizeResolverEntry(entry string) string {
	entry = strings.TrimSpace(entry)
	if entry == "" {
		return entry
	}
	if strings.HasPrefix(entry, "[") && strings.HasSuffix(entry, "]") {
		return entry + ":53"
	}
	if a, err := netip.ParseAddr(entry); err == nil {
		return netip.AddrPortFrom(a, 53).String()
	}
	if strings.Contains(entry, ":") {
		return entry
	}
	return entry + ":53"
}

// expandResolverEntries parses a comma-separated custom resolver list
// into individual "host:port" entries. A plain entry is kept as-is
// (existing behaviour). An entry with "/" is a CIDR range and expands
// to the addresses in the range, each with port :53 (e.g.
// "2.188.21.0/24" becomes "2.188.21.1:53" ... "2.188.21.254:53").
// 1.0.3: in IPv4 ranges of /30 or wider, addresses ending in .0 or
// .255 (network/broadcast addresses, never resolvers) are skipped;
// /31 and /32 keep every address.
//
// Safety caps: a single range with more than maxResolverRangeSize
// addresses (larger than a /20) is skipped entirely, and the total
// expanded list is capped at maxExpandedResolvers entries. Since
// 1.0.3 neither is silent: expandResolverEntriesWarn reports both
// (and unparseable CIDR entries) as warnings, which Start and
// SetProbeResolvers publish in Stats() ("resolverListWarnings",
// "resolverListDropped") and CheckResolverList returns. This never
// errors and never panics.
const (
	maxResolverRangeSize = 4096
	maxExpandedResolvers = 5000
)

func expandResolverEntries(resolvers string) []string {
	out, _, _ := expandResolverEntriesWarn(resolvers)
	return out
}

// expandResolverEntriesWarn is expandResolverEntries plus the
// user-facing warnings for everything it left out, and dropped: how
// many addresses were not used because of the two caps.
func expandResolverEntriesWarn(resolvers string) (out []string, warnings []string, dropped int) {
	warnings = []string{}
	seen := make(map[string]struct{})
	cappedOut := 0
	add := func(entry string) {
		if _, dup := seen[entry]; dup {
			return
		}
		if len(out) >= maxExpandedResolvers {
			seen[entry] = struct{}{}
			cappedOut++
			return
		}
		seen[entry] = struct{}{}
		out = append(out, entry)
	}
	for _, entry := range strings.Split(resolvers, ",") {
		entry = strings.TrimSpace(entry)
		if entry == "" {
			continue
		}
		if !strings.Contains(entry, "/") {
			// normalized, so a bare IPv4/IPv6 address
			// gets its:53 (IPv6 bracketed) like the Kotlin side does.
			add(normalizeResolverEntry(entry))
			continue
		}
		_, ipnet, err := net.ParseCIDR(entry)
		if err != nil {
			warnings = append(warnings, fmt.Sprintf("Ignored %q: not a valid IP range.", entry))
			continue
		}
		ones, bits := ipnet.Mask.Size()
		if bits-ones > 12 {
			n := "more than a million"
			if bits-ones < 31 {
				n = fmt.Sprintf("%d", 1<<(bits-ones))
			}
			warnings = append(warnings, fmt.Sprintf("Skipped %s: %s addresses; ranges are limited to /%d (%d addresses).", entry, n, bits-12, maxResolverRangeSize))
			if bits-ones < 31 {
				dropped += 1 << (bits - ones)
			} else {
				dropped += 1 << 30
			}
			continue
		}
		count := 1 << (bits - ones)
		base := ipnet.IP
		v4 := base.To4()
		if v4 != nil {
			base = v4
		}
		skipEdges := v4 != nil && ones <= 30
		for i := 0; i < count; i++ {
			ip := addIPOffset(base, i)
			if skipEdges && (ip[3] == 0 || ip[3] == 255) {
				continue
			}
			// JoinHostPort brackets IPv6 ("[2001:db8::1]:53"); plain
			// concatenation produced "2001:db8::1:53", which is not
			// a valid UDP address.
			add(net.JoinHostPort(ip.String(), "53"))
		}
	}
	if cappedOut > 0 {
		warnings = append(warnings, fmt.Sprintf("The list is limited to %d resolvers; %d more were not used.", maxExpandedResolvers, cappedOut))
		dropped += cappedOut
	}
	return out, warnings, dropped
}

// setResolverListWarningsLocked records (and logs) the warnings from
// expanding the custom resolver list. Caller holds t.mu.
func (t *Tunnel) setResolverListWarningsLocked(warnings []string, dropped int) {
	if warnings == nil {
		warnings = []string{}
	}
	t.resolverListWarnings = warnings
	t.resolverListDropped = dropped
	for _, w := range warnings {
		log.Printf("event=resolver_list_warning msg=%q", w)
	}
}

// CheckResolverList expands a comma-separated custom resolver
// list exactly as Start / SetProbeResolvers will, without touching any
// tunnel, and returns JSON for the settings screen:
//
//	{"count":4094,"dropped":8192,"warnings":["Skipped 10.0.0.0/19:..."]}
//
// count is how many resolvers will be used, dropped how many addresses
// were left out by the /20 range limit and the 5000-entry cap, and
// warnings the user-facing reasons (empty array when nothing was left
// out). Edge addresses .0/.255 skipped in IPv4 ranges are not counted
// as dropped and produce no warning.
func CheckResolverList(resolvers string) string {
	out, warnings, dropped := expandResolverEntriesWarn(resolvers)
	b, _ := json.Marshal(struct {
		Count    int      `json:"count"`
		Dropped  int      `json:"dropped"`
		Warnings []string `json:"warnings"`
	}{len(out), dropped, warnings})
	return string(b)
}

// addIPOffset returns base + offset, treating the address bytes as a
// big-endian integer. base must be a 4-byte (IPv4) or 16-byte (IPv6)
// address; the result has the same length.
func addIPOffset(base net.IP, offset int) net.IP {
	out := make(net.IP, len(base))
	copy(out, base)
	carry := offset
	for i := len(out) - 1; i >= 0 && carry > 0; i-- {
		sum := int(out[i]) + (carry & 0xFF)
		out[i] = byte(sum)
		carry = (carry >> 8) + (sum >> 8)
	}
	return out
}

// Tunnel owns one tunnel client and the data plane built on it.
type Tunnel struct {
	mu       sync.Mutex
	client   *soar.Client
	zone     string
	serverIP string
	// serverKey / vetCountry / vetTCPMode are the server
	// credentials stored at Start, so a scan can
	// Soar-vet its responders even when the tunnel is not
	// running: the vetting client needs the same zone + key +
	// country + TCP mode as the main client. Set by Start on
	// connect; SetVetCredentials sets them from the
	// selected server's config without starting, so a scan
	// before the first connect can vet too.
	serverKey  ed25519.PublicKey
	vetCountry string
	vetTCPMode string
	// scanTransport is the stage-1 scan transport set by
	// SetScanTransport: scanTransportUDP (default, the pre-1.0.3
	// behaviour) or scanTransportUDPTCP (a resolver passes when it
	// answers over UDP or TCP/53). Guarded by mu.
	scanTransport string
	// serverCountry is the ISO country code of the tunnel server
	// (e.g. "DE"), from a geoip lookup through the tunnel. "" until
	// resolved or when the lookup fails. Shown on the status card
	// next to the server IP ("IP: <ip> (DE)"); Stats() exposes it
	// under "serverCountry".
	serverCountry string
	// geoError is the reason the latest country lookup attempt
	// failed, "" when it succeeded or never ran. Stats() exposes it
	// under "geoError" so the app can log WHY the country tag is
	// missing instead of showing a blank. Updated by
	// resolveServerCountry after every failed attempt (the app logs
	// it once per session).
	geoError string
	// geoCacheZone/geoCacheCountry/geoCacheAt: per-server country
	// cache. Once the country is known for a server
	// (keyed by zone, country code only — nothing sensitive), it
	// is not re-fetched on reconnect within this process: the
	// lookup runs at most once per zone per geoCacheTTL. Guarded
	// by t.mu, like serverCountry.
	geoCacheZone    string
	geoCacheCountry string
	geoCacheAt      time.Time
	// geoBlockedUntil: hard backoff for the geoip service.
	// After it answers HTTP 429/403 it is not retried until this time
	// (minutes), so a rate-limited service is never hammered. Guarded
	// by t.mu. Cleared when the process restarts (next session).
	// (1.0.7, L9) One service now; ip-api.com (primary) was dropped.
	geoBlockedUntil time.Time
	// dohClientMu/dohClient: a shared DNS-over-HTTPS client whose
	// connections ride the DNS tunnel (see doh.go). Created lazily,
	// once; shared by the TUN data plane and the SOCKS5 UDP relay.
	dohClientMu sync.Mutex
	// psiphon is the Psiphon-in-Unbar state (psiphon.go); nil
	// until SetPsiphon. Guarded by mu for the pointer itself.
	psiphon   *psiphonState
	dohClient *http.Client
	// dohKey/dohCtx/dohCancel bind dohClient to one Psiphon
	// generation (mode + dohEpoch, doh.go): a toggle, country
	// change or Auto reconnect rotates to a fresh transport and
	// cancels the old generation's in-flight requests, so a
	// pooled connection dialled on the old exit never carries a
	// query for the new one. Guarded by dohClientMu.
	dohKey    string
	dohCtx    context.Context
	dohCancel context.CancelFunc
	// dohBypassClient: geo/manual-bypass names resolve through
	// the Unbar tunnel only, never the Psiphon exit (a foreign
	// CDN answer would then be dialled direct from the real IP).
	dohBypassClient *http.Client
	dohBypassKey    string
	dohBypassCtx    context.Context
	dohBypassCancel context.CancelFunc
	// dohMu/dohCalls: DoH requests in flight, keyed by endpoint and
	// ID-zeroed query, so identical concurrent queries share one
	// request (1.0.5-beta48, doh.go dohDo).
	dohMu    sync.Mutex
	dohCalls map[string]*dohCall

	// data plane
	tun     *tunDevice
	socks   *socksServer
	socksOn bool
	// Connection sharing over a hotspot/LAN (share.go).
	share      *socksServer
	shareAllow *shareAllowList
	// httpProxy is the local HTTP proxy (CONNECT + plain HTTP) for
	// the Windows sidecar (decision 9/14): the system-proxy button
	// (WinINet) takes an HTTP proxy, not SOCKS. Dormant unless
	// StartHTTPProxy is called — no behaviour change for
	// Android/iOS paths.
	httpProxy   *httpProxyServer
	httpProxyOn bool
	// internalSocks is the dedicated loopback SOCKS5 server the
	// Windows VPN service's hev bridge connects to. It is
	// separate from the user SOCKS proxy: random ephemeral port,
	// per-session credentials, never LAN, never the stored proxy
	// password. Nil outside Windows VPN mode.
	internalSocks *socksServer
	// physicalInterfaceIndex pins this tunnel's own physical
	// sockets to the real uplink in Windows VPN mode (physical.go).
	physicalInterfaceIndex int
	geoOn                  bool
	bypass                 []string
	geo                    *geoBypass
	limiter                *limiter
	// mtu is the TUN interface MTU the user chose (default 1400). The
	// Go tunstack (fallback data plane) sizes its TCP segments from it,
	// and the Kotlin side passes the same value to the tunnel bridge and
	// to VpnService.Builder.setMtu, so all three agree. Clamped to
	// [1280, 1500]: 1280 is the IPv6 minimum, 1500 the Ethernet MTU.
	mtu int
	// maxAnswer is the DNS answer-size cap the user chose:
	// 0 = Auto (paths probe from 512 up to 1232 bytes), 1232 = manual
	// top size (paths start and stay at 1232, guarded by the canary
	// fallback), otherwise a Soar class boundary 512+48k (see
	// SetMaxAnswer). Start() passes it to the
	// Soar client as MaxAnswer. A manual value caps how much
	// downstream data one DNS answer may carry; smaller answers are
	// more likely to arrive on a lossy path, larger ones carry more
	// data per round-trip. Takes effect on the next connect.
	maxAnswer int
	up        atomic.Int64
	down      atomic.Int64
	rttMs     atomic.Int64
	// openStreams counts live tunnel streams opened by dialTunnel
	// (every SOCKS/HTTP/internal dial through the tunnel), decremented
	// once when the stream conn closes. Stats reports it (max with
	// the proxy session count) as activeStreams: proxy sessions
	// alone undercount — one HTTP proxy session dials a stream per
	// request, and short sessions can open and close between the
	// UI's 1 s polls, leaving the card on 0 during real traffic.
	openStreams atomic.Int64
	// dialErrMu guards dialErrSeq and dialErrs.
	// (1.0.4, H7): diagnostic logging switch, off by default.
	// When off, recordDialError stores only a fixed error kind —
	// never the destination and never the raw error text, which
	// can carry it — so Stats() (and the in-app log fed from it)
	// cannot leak visited destinations. The app sets this from
	// its Diagnostic logs setting via SetDiagnosticLogging
	// before connecting.
	diagnosticLogs atomic.Bool
	// (1.0.5-beta4, battery) screenOff is true while the phone's
	// screen is off (SetScreenOn). The zero value means "screen on",
	// so a host that never calls SetScreenOn (iOS, tests) keeps the
	// screen-on behaviour. Read by probeResolversLoop.
	screenOff  atomic.Bool
	dialErrMu  sync.Mutex
	dialErrSeq int64
	// dialErrs is the last dialErrCap failed SOCKS dials (oldest
	// first), each with a sequence number. DIAGNOSTIC: the
	// SOCKS handler logs nothing, so without this the reason a dial
	// failed (timeout/DNS/refused) is invisible. Stats() exposes
	// them so the app can show them in View logs.
	dialErrs []dialError
	// maxStreams is the tunnel client stream cap set at Start.
	// 0 until Start runs. Stats() reports it so the app can confirm
	// the cap is actually in effect. the cap is
	// soarMaxStreams, 128 now, not 256.
	maxStreams int
	// resolvers configured at Start (explicit list). Discovery mode with
	// an empty list uses the tunnel client's bundled resolvers, whose count
	// the client does not expose — Stats reports the probe-list count
	// (the bundled 2,635) instead, so the UI always has a real total.
	resolverTotal int
	// resolvers is the explicit resolver list passed to the tunnel client (host:port).
	resolvers []string
	// probeList is the FULL list the Test button scans: the bundled
	// Iranian list in Built-in mode (discovery on), the custom list
	// in Custom mode (discovery off). It is separate from
	// `resolvers`, which is the working list handed to the client
	// (the fast-start seed — top 24 by quality (effective RTT) —
	// in Built-in mode, the custom list in
	// Custom mode, empty in Built-in mode with no memory — the
	// client then uses its bundled lists via discovery). The
	// background 30s loop NEVER probes this list (see
	// probeHealthyLoop); only the manual Test button scans it.
	probeList []string
	// resolverListWarnings / resolverListDropped: what the
	// last Start / SetProbeResolvers left out of the custom resolver
	// list (oversized ranges, the 5000 cap, invalid ranges), for
	// Stats(). Guarded by mu. Never nil after NewTunnel.
	resolverListWarnings []string
	resolverListDropped  int
	// healthyProbeList is the pool the background 30s loop
	// re-probes: the remembered verified resolvers (the whole
	// pool in Built-in mode, the custom list in Custom mode),
	// refreshed whenever a full scan lands or a sync merges new
	// verified paths. The loop probes a rotating 16-entry window
	// per round (see probeHealthyOnce), so it stays cheap even
	// with ~600 entries. Empty until a full scan (or a connect
	// with remembered resolvers) supplies one.
	healthyProbeList []string
	// healthyProbeMiss counts consecutive missed probes per
	// healthy-list resolver (guarded by healthyProbeMu). A
	// resolver that misses healthyProbeEvictMisses probes in a
	// row is evicted from healthyProbeList, so the healthy count
	// shrinks and the user knows to re-run the Test button for
	// replacements. A single answer resets its counter to 0.
	healthyProbeMiss map[string]int
	healthyProbeMu   sync.Mutex
	// discoveryCandidates is the rest of the remembered pool
	// (pool minus the fast-start seed), handed to the Soar client
	// as Discovery.Candidates at Start: Discovery vets
	// them before the bundled lists and keeps Want=24 healthy,
	// replacing dead ones itself. Set via SetDiscoveryCandidates
	// before Start, like setMaxAnswer.
	discoveryCandidates []string
	// userCandidates: Custom / Import mode with a
	// verified pool — the rest of the pool and the user's whole raw
	// list (ranges allowed). When set and Discovery is off, Start
	// expands it, drops the explicit seed, and runs Soar Discovery
	// over these alone (no country, so no bundled list): the session
	// starts from the healthy pool and replaces dead paths from the
	// user's own list, like Built-in. Set via SetUserCandidates.
	userCandidates []string
	// healthyProbeCursor is where the next 30s probe round starts
	// in healthyProbeList (1.0.53 rotation): the list is now the
	// whole pool (~600), so each round probes only the next 16.
	healthyProbeCursor int
	// healthyProbeGen counts SetHealthyProbeResolvers calls,
	// so a probe round that raced a list replacement does not move
	// the fresh list's cursor.
	healthyProbeGen uint64
	// healthyResolvers is the Soar-verified healthy count (atomic):
	// how many resolver paths the tunnel client reports as verified
	// and not suspended on the last Stats() read. A plain-DNS reply
	// alone NEVER counts here (hard rule): stage 1 only proves a
	// resolver answers DNS, not that it carries the tunnel.
	healthyResolvers atomic.Int32
	// probeMu guards probeResults.
	probeMu sync.Mutex
	// probeResults is the stage-1 (plain DNS + RTT) result per
	// resolver from the last full probe round: whether it answered
	// and how fast. "Responding" is a weak signal only — it never
	// means healthy. Rebuilt on every probe round.
	probeResults map[string]resolverProbe
	// scanVerified is the stage-2 result of the last full scan
	// the resolvers the scan itself Soar-vetted (addr
	// + RTT + loss), ranked by effective RTT (RTT/(1-loss)).
	// no longer capped at 16 —
	// the whole responding list is vetted and every verified
	// path is kept. published LIVE — vetResolvers
	// stores the current list on every poll, so Stats() shows
	// the count rising during vetting instead of 0 until the
	// vet finishes. Guarded by probeMu, alongside probeResults.
	// Empty until a scan vets something — in particular it
	// stays empty when the scan ran before the first connect
	// (no server credentials to vet with).
	scanVerified []verifiedResolver
	// scanRunning is true while a stage-1 full scan is in progress
	// (background 30s loop or a TestResolvers one-off scan).
	scanRunning atomic.Bool
	// testedResolvers counts how many resolvers the current (or most
	// recent) stage-1 full scan has probed so far. Stats() exposes it
	// under "testedResolvers" so the scan UI can show real progress
	// (tested / total) instead of only a spinner. Reset to 0 when a
	// scan starts, incremented as each probe completes.
	testedResolvers atomic.Int32
	// respondingResolvers is the LIVE stage-1 count: how
	// many resolvers have answered so far in the current (or most
	// recent) full scan. Unlike probeResults — written only when
	// the whole scan finishes — this atomic is incremented as each
	// probe completes, so Stats() shows real progress during a
	// scan instead of a stale 0. Reset to 0 when a scan starts.
	respondingResolvers atomic.Int32
	// scanMu guards scanCancel, scanStartPending and
	// scanStopPending.
	scanMu sync.Mutex
	// scanCancel cancels the current full scan (Stop button). Nil
	// when no scan is running.
	scanCancel context.CancelFunc
	// scanStartPending is true from TestResolvers until the scan
	// goroutine installs scanCancel (or gives up). A StopScan landing
	// in that window sets scanStopPending, and the scan cancels
	// itself as soon as it starts: a Stop pressed right after Start
	// is never lost (Android re-sends stopScan after testResolvers
	// for the same window). A Stop with no scan pending or running
	// stays a no-op, so it can never cancel a later scan.
	scanStartPending bool
	scanStopPending  bool
	// scanPaused is true while the current full scan is paused
	// (Pause button): the probe loop waits while it is set, and
	// Stop still wins over a pause. Reset to false when a scan
	// starts.
	scanPaused atomic.Bool
	// scanStage is the current/most recent full scan's stage for the
	// Android 3-stage stepper: 0 = no scan yet, 1 = DNS + RTT
	// screening, 2 = Soar handshake vetting, 3 = ranking/saving
	// (reached when vetting finished; scanDone separates a completed
	// scan from one stopped mid-stage). scanTotal is the stage-1
	// list size, so the UI can show "Scanned: x / y" live.
	scanStage atomic.Int32
	scanTotal atomic.Int32
	scanDone  atomic.Bool
	// (1.0.7, H3) scanPauseMu guards pausing/resuming; scanResume is
	// made on Pause and closed on Resume, so paused scan workers block
	// on it instead of polling scanPaused every 100 ms (32 workers ×
	// 10/s while the user left a scan paused).
	scanPauseMu sync.Mutex
	scanResume  chan struct{}
	state       atomic.Value // "stopped" | "connecting" | "connected"
	stopCh      chan struct{}
	stopOnce    sync.Once
	// startupSem bounds how many tunnel streams may be in their
	// STARTUP phase at once. When ~124 streams open at
	// once in VPN mode, none completes its connection preface
	// because the limited DNS query budget is split across all of
	// them — they all stall, pile up, and new dials time out.
	// Bounding startup to maxStartupStreams slots means each
	// starting stream gets enough budget to complete its preface;
	// established streams do not hold a slot. Acquired in Dial,
	// released on first response, after startupSlotMaxHold, or on
	// close — whichever comes first.
	startupSem chan struct{}
	// Network test (1.0.5, nettest.go): created on first use.
	// Geo files (1.0.5, geofiles.go).
	geoFiles    geoFilesState
	netTestOnce sync.Once
	netTest     *netTestState
	// soarSnap caches the last PathStats/Established/Liveness
	// read from the Soar client. Those calls take the client's lock,
	// which its send loop holds across a UDP write; on a congested
	// network one write can block, and Stats() (polled by the UI and
	// the failover policy) used to block with it. Stats now waits at
	// most soarSnapWait for a fresh read and otherwise returns the
	// last snapshot; one refresh runs at a time.
	soarSnapMu     sync.Mutex
	soarSnap       *soarSnapshot
	soarRefreshing atomic.Bool
	// IPv6 (2026-12-04, ipv6.go). ipv6State is whether IPv6
	// destinations work THROUGH the tunnel (the server's IPv6 egress):
	// ipv6StateUnknown until the first check, then ipv6StateOK or
	// ipv6StateNo. Only OK lets the data planes hand out AAAA records
	// and forward IPv6; Unknown and No keep the fast-fail behaviour.
	// ipv6CheckedAt is the unix-ms time of the last verdict,
	// ipv6Fails the run of IPv6 tunnel dials that failed while OK,
	// ipv6Kick asks the check loop for an early re-check.
	ipv6State     atomic.Int32
	ipv6CheckedAt atomic.Int64
	ipv6Fails     atomic.Int32
	ipv6Kick      chan struct{}
	// ipv6FailMu / ipv6LastFailHost: the destination of the last
	// counted IPv6 failure, so one dead destination failing
	// repeatedly counts once (noteIPv6Failure).
	ipv6FailMu       sync.Mutex
	ipv6LastFailHost string
	// deviceIPv6 is whether the phone itself has a usable IPv6 route
	// on its physical network (deviceHasIPv6), read at Start and by
	// every background probe round: IPv6 resolvers are skipped without
	// it, and geo-bypassed IPv6 destinations can only go direct with it.
	deviceIPv6 atomic.Bool
	// networkResolvers / networkResolversPreferred are the
	// physical network's own DNS servers for THIS session only (see
	// SetNetworkResolvers). Never part of the stored pool: Stats lists
	// them under "networkResolvers" so the app can keep them out.
	// Guarded by mu.
	networkResolvers          []string
	networkResolversPreferred []string
	// dnsSession is this Tunnel's process-unique DNS epoch seed
	// (doh.go): the shared DNS cache outlives a Tunnel, so its
	// namespace must never repeat across reconnects — answers fetched
	// through one server/exit are not served (fresh or stale) as if
	// fetched through the next. Guarded by mu; 0 until assigned
	// (NewTunnel, or lazily by psiphonMode for a literal Tunnel).
	dnsSession int64
}

// NewTunnel creates a Tunnel. It is not started; call Start.
// (1.0.4, M6): the core starts with geo bypass off until the app applies the stored/fresh-install choice — .ir traffic goes
// through the tunnel unless the user explicitly opts in.
func NewTunnel() *Tunnel {
	t := &Tunnel{geoOn: false, mtu: 1400, stopCh: make(chan struct{}), startupSem: make(chan struct{}, maxStartupStreams), ipv6Kick: make(chan struct{}, 1), dnsSession: nextDNSEpoch()}
	t.state.Store("stopped")
	t.geo = newGeoBypass()
	return t
}

// SetVetCredentials stores the server zone + public key (and the
// vetting country/TCP mode) used by the scan's stage-2 Soar
// vetting, without starting the tunnel. vetting used to
// read t.zone/t.serverKey, which Start() only sets on connect —
// so a scan in a fresh app session (before any connect) had no
// credentials and vetting always returned empty. The app now calls
// this from the selected server's config before TestResolvers, so
// vetting works whether or not the tunnel ever started.
// (1.0.5-beta5, claim 3): invalid input (empty zone or a bad key)
// CLEARS the stored credentials instead of being ignored —
// otherwise a test or scan with no server selected would run
// stages 2-3 against the previous server's zone/key. The app must
// call this with empty strings when no server is selected.
func (t *Tunnel) SetVetCredentials(zone, serverKeyB64, country, tcpMode string) {
	zone = strings.TrimSpace(zone)
	keyBytes, err := base64.StdEncoding.DecodeString(serverKeyB64)
	if zone == "" || err != nil || len(keyBytes) != ed25519.PublicKeySize {
		t.mu.Lock()
		defer t.mu.Unlock()
		t.zone = ""
		t.serverKey = nil
		t.vetCountry = ""
		t.vetTCPMode = ""
		return
	}
	t.mu.Lock()
	defer t.mu.Unlock()
	t.zone = zone
	t.serverKey = ed25519.PublicKey(keyBytes)
	t.vetCountry = country
	t.vetTCPMode = tcpMode
}

// SetMaxAnswer sets the DNS answer-size cap. It takes effect on the
// NEXT connect only (1.0.3: Soar v0.2.5 fixes each path's answer-size
// class when the path is created, from unexported config, and has no
// API to change it on a running client).
//
// 0 = Auto (paths probe from 512 up to 1232 bytes). 1232 is a
// distinct manual choice: paths start at 1232 from the first query
// and stay there unless the canary guard proves large answers are
// being dropped, in which case they step down (see
// soar.Config.StartAtMaxAnswer).
// Soar only works in answer-size classes of 512+48k bytes (k = 0..15):
// 512, 560, 608, 656, 704, 752, 800, 848, 896, 944, 992, 1040, 1088,
// 1136, 1184, 1232. A class-boundary value is stored as is. The legacy
// values 768 and 1024 are still accepted and stored as the
// class Soar actually uses for them, 752 and 992. Anything else is
// coerced to Auto (0).
func (t *Tunnel) SetMaxAnswer(n int) {
	t.mu.Lock()
	defer t.mu.Unlock()
	t.maxAnswer = normalizeMaxAnswer(n)
}

// normalizeMaxAnswer maps a requested answer cap to the value Soar
// applies (see SetMaxAnswer).
func normalizeMaxAnswer(n int) int {
	switch {
	case n == 768 || n == 1024:
		return 512 + (n-512)/48*48 // 752, 992
	case n >= 512 && n <= 1232 && (n-512)%48 == 0:
		return n
	default:
		return 0
	}
}

// SetMTU sets the TUN interface MTU used by the Go tunstack (fallback
// data plane). Clamped to [1280, 1500]. The Kotlin side passes the same
// value to the tunnel bridge and to VpnService.Builder.setMtu, so the
// MTU is consistent across the whole VPN data plane. Takes effect on
// the next connect (and for the fallback stack, on the next AttachTun).
// 0 = Auto — the app layer resolves it to the measured
// effective MTU before calling SetMTU; if 0 ever reaches here it
// clamps to 1280 (the safe value).
func (t *Tunnel) SetMTU(mtu int) {
	t.mu.Lock()
	defer t.mu.Unlock()
	if mtu < 1280 {
		mtu = 1280
	}
	if mtu > 1500 {
		mtu = 1500
	}
	t.mtu = mtu
}

// clientConfig builds the Soar client config for Start. MaxPathWindow
// is 64 (1.0.5-beta24, stage-1 window experiment): the client's default
// is 32, and the 1.0.26/1.0.27 forced cap (8) throttled single-path
// throughput to ~1/10th of it. A single path tops out at its window, so
// 32 caps a single resolver at ~1 Mbps (32 x ~1000 B / ~250 ms RTT);
// 64 should roughly double it if the resolver tolerates the wider
// window. Since the Soar client's stage-2 adaptive window
// (soar 1.0.5-beta26/beta30/beta32) MaxPathWindow is NOT a cap: it only
// seeds a new path's ceiling and ssthresh until the first fill pass,
// after which the per-path winCap governs (start 64, floor 32, up to
// pathWindowHigh 256 on a clean, full path), so a path's window can
// reach 256. That ramp is field-proven (beta31/32), so it is left as is
// rather than clamped to 64. MaxAnswer is the user's setting (0 = Auto, the
// Soar default; otherwise 512/768/1024/1232). MaxStreams is
// soarMaxStreams (1.0.8; 128 since 1.0.5-beta48, the stock server's
// cap): a higher ceiling than the client's default 64 — headroom
// against the "too many streams" wall, not a throttle. MaxInflight
// is soarMaxInflight: the 1.0.48 field test showed the
// upload query rate near the 128 default's ceiling (~700/s), so the
// cap is raised from 128 to 256 — see the const's comment for why
// not 512 (the adaptive cap may still rise to 512 under the loss
// gate, 1.0.5-beta10).
func clientConfig(zone string, key ed25519.PublicKey, res []string, discoveryEnabled bool, country, tcpMode string, maxAnswer int, candidates []string) soar.Config {
	return soar.Config{
		Zone:      zone,
		ServerKey: key,
		Resolvers: res,
		Discovery: soar.Discovery{Enabled: discoveryEnabled, Country: country, Candidates: candidates,
			// Want 24 healthy paths, not the 16 default:
			// the session keeps a deeper bench of carriers. At ~1-in-5
			// clean (as the beta12 field log suggested), 24 gives
			// ~89% odds of 3 clean carriers at once, vs ~65% at 16,
			// for the same per-resolver load — the polls spread wider.
			// Only read when Discovery is enabled; the vetting
			// clients below pass discoveryEnabled=false and ignore it.
			Want: 24},
		TCP:         tcpMode,
		MaxStreams:  soarMaxStreams, // 1.0.8: default 64 is too few for VPN mode
		MaxInflight: soarMaxInflight,
		// stage-1 window experiment: per-path window 32 -> 64.
		// only the initial ceiling now: the client's
		// adaptive winCap may take a path to 256 (see the comment above).
		MaxPathWindow:    64,
		MaxAnswer:        maxAnswer,
		StartAtMaxAnswer: maxAnswer == 1232,
		// session-wide upload budget: ~3 s of the
		// measured ack rate, clamped to 128-512 KiB, instead of up to
		// 64 KiB x every open stream (~2 MB queued in the beta32 log).
		UpBudgetMin: 128 << 10,
		UpBudgetMax: 512 << 10,
		// per-stream send buffer 64 -> 512 KiB. It caps a
		// stream's unacked bytes, so at a 2-4 s DNS round trip one upload
		// connection moved at most 16-32 KB/s: about the rate a 512 KB
		// Telegram part needs to land inside tgnet's 25 s receive timeout,
		// so parts timed out and were sent again (27.8 MB for 8.5 MB).
		// The session budget above still bounds the total. Takes effect
		// only with a server window to match (soar-server -stream-window).
		SendBuffer: 512 << 10,
		// per-stream receive (download) window 256 KiB -> 1 MiB.
		// One stream's download is capped near window / RTT: about
		// 128 KB/s at a 2 s DNS round trip with 256 KiB, about 512 KB/s
		// with 1 MiB. It only takes effect with a server whose per-stream
		// send buffer is that large too (unbar-server 'set send-buffer
		// 1048576'); a stock server sends at most 256 KiB ahead, so
		// nothing changes there. Memory is used only while the
		// receiving app reads slower than the tunnel delivers.
		StreamWindow: 1 << 20,
		// stream data only on full-length, loss < 0.9
		// paths while one is usable (soar.Config.DataGrade).
		DataGrade: true,
		// 1.0.3: larger UDP socket buffers (udpbuf.go).
		ListenPacket: clientListenPacket,
		DialTCP:      physicalDialContext,
	}
}

// Start configures the tunnel client and connects to the server.
// zone is the delegated zone, e.g. "r.example.net".
// serverKeyB64 is the base64 (standard) encoding of the 32-byte Ed25519
// server public key.
// resolvers is a comma-separated "host:port" list; empty means Discovery only.
// discoveryEnabled turns on Discovery (bundled Iran resolver list plus the
// device's own resolvers). country is the ISO code for Discovery, e.g. "IR".
// tcpMode is "auto" (default), "on", "only" or "off".
func (t *Tunnel) Start(zone, serverKeyB64, resolvers string, discoveryEnabled bool, country, tcpMode string) error {
	t.mu.Lock()
	defer t.mu.Unlock()
	if t.client != nil {
		return errors.New("tunnel already started")
	}
	// A stopped Tunnel is single-use: Stop closes stopCh
	// once (stopOnce) and it is never reopened, so a restarted tunnel's
	// background loops, limiter waits and startup gates would see it
	// closed and quit at once. Refuse instead; the app makes a new
	// Tunnel for every connect.
	select {
	case <-t.stopCh:
		return errors.New("tunnel was stopped; create a new one")
	default:
	}
	zone = strings.TrimSpace(zone)
	if zone == "" {
		return errors.New("zone is empty")
	}
	keyBytes, err := base64.StdEncoding.DecodeString(strings.TrimSpace(serverKeyB64))
	if err != nil || len(keyBytes) != ed25519.PublicKeySize {
		return errors.New("server public key must be base64 of 32 bytes")
	}
	if tcpMode == "" {
		tcpMode = "auto"
	}
	var res []string
	expanded, listWarnings, listDropped := expandResolverEntriesWarn(resolvers)
	t.setResolverListWarningsLocked(listWarnings, listDropped)
	res = expanded
	// Discovery OFF with no explicit list means "use the internal Iran
	// list": substitute the bundled pre-verified Iranian resolvers as
	// the explicit list (the tunnel client only exposes them through Discovery, so a
	// static mode needs its own copy). Discovery ON with an empty list
	// keeps it empty — the tunnel client then uses its bundled lists via discovery.
	if !discoveryEnabled && len(res) == 0 {
		res = append([]string(nil), bundledResolvers...)
	}
	v6 := deviceHasIPv6()
	t.deviceIPv6.Store(v6)
	if !v6 {
		log.Printf("event=ipv6_device available=false")
	}
	var candidates []string
	res, candidates = t.sessionResolverListsLocked(res, discoveryEnabled, v6, country)
	t.ipv6State.Store(ipv6StateUnknown)
	t.ipv6CheckedAt.Store(0)
	if netRes := t.sessionNetworkResolversLocked(); len(netRes) > 0 {
		t.healthyProbeMu.Lock()
		t.mergeNetworkProbeLocked(netRes)
		t.healthyProbeMu.Unlock()
	}
	soarDiscovery, discCountry := discoveryEnabled, country
	var userList []string
	if !discoveryEnabled && len(t.userCandidates) > 0 {
		var uw []string
		var ud int
		userList, uw, ud = expandResolverEntriesWarn(strings.Join(t.userCandidates, ","))
		t.setResolverListWarningsLocked(uw, ud)
		candidates = userCandidateList(res, userList, v6)
		if len(candidates) > 0 {
			soarDiscovery, discCountry = true, ""
		}
		log.Printf("event=user_pool seeds=%d candidates=%d", len(res), len(candidates))
	}
	cfg := clientConfig(zone, ed25519.PublicKey(keyBytes), res, soarDiscovery, discCountry, tcpMode, t.maxAnswer, candidates)
	t.maxStreams = soarMaxStreams
	// keep the server credentials so a later scan can
	// Soar-vet its responders even when this client is gone
	// (vetResolvers builds its own short-lived client).
	t.serverKey = ed25519.PublicKey(keyBytes)
	t.vetCountry = country
	t.vetTCPMode = tcpMode
	// The probe list (stage 1 / Test button) is the FULL list for the
	// mode: the bundled Iranian list in Built-in mode, the custom list
	// in Custom mode. It is separate from `res` (the working list for
	// the client), so the Test button always scans the full list even
	// when fast reconnect handed the client only the remembered 24.
	// Strictly per-mode: in Custom mode the probe list is
	// the custom list even when it is empty (scan nothing) — it does
	// NOT inherit `res`' bundled fallback, so Test never silently
	// scans the built-in 2,635 (2,452 Iranian + 183 public) in Custom mode.
	probeList := expanded
	if len(userList) > 0 {
		// the full user list, not just the seed.
		probeList = userList
	}
	if discoveryEnabled {
		probeList = append([]string(nil), bundledResolvers...)
	}
	t.probeList = probeList
	t.resolverTotal = len(probeList)
	t.resolvers = append([]string(nil), res...)
	t.healthyResolvers.Store(0)
	t.state.Store("connecting")
	// DiagDst left unset: the per-stream "tg:" uplink records
	// are no longer produced or shown in the app Logs.
	client, err := soar.NewClient(cfg)
	if err != nil {
		t.state.Store("stopped")
		return err
	}
	t.client = client
	// The screen state may already be off (connect from a tile
	// or Always-on with the screen dark): hand it to the client
	// so its idle polls pace for battery from the first gap.
	client.SetScreenOn(!t.screenOff.Load())
	t.zone = zone
	// Verify the tunnel by dialing a well-known host through it. This also
	// warms the session so the first real connection is fast.
	// (1.1.0, faster connect) The probe goes first and alone: the
	// server-IP, country and healthy-resolver lookups used to dial
	// at the same moment and compete with the handshake for the
	// first stream slots. They start once the probe lands, or
	// after 5s if it is still running, so a slow handshake never
	// delays them for long and the first real traffic wins.
	probeDone := make(chan struct{})
	go func() {
		defer close(probeDone)
		t.probe()
	}()
	go func() {
		select {
		case <-probeDone:
		case <-time.After(5 * time.Second):
		case <-t.stopCh:
			return
		}
		// Find the server IP (IP-echo through the tunnel) so Stats can
		// report it on the status card.
		go t.resolveServerIP()
		// Find the server country alongside it; the IP display never
		// waits on the geo lookup (see resolveServerCountry).
		go t.resolveServerCountry()
		// Re-probe the remembered healthy resolvers (top 24) with a
		// real DNS query, every 30s, so Resolver Health reflects
		// reality instead of assuming all healthy. The full list is
		// scanned ONLY by the manual Test button.
		go t.probeResolversLoop()
	}()
	// (2026-12-04) Is IPv6 usable through the tunnel? Checked once
	// connected, then re-checked (ipv6.go).
	go t.ipv6CheckLoop()
	// A connection can stay up for days: check hourly whether
	// the geo lists have become a day old (maybeAutoUpdateGeo gates the
	// actual download on geo bypass, connected state and its daily
	// attempt limit).
	go t.geoAutoUpdateLoop()
	// (1.1.0) Psiphon, when the user enabled it, starts now that
	// the Unbar client exists: its server connections ride this
	// tunnel via the internal upstream SOCKS (psiphon.go).
	// In a goroutine: Start holds t.mu, which the Psiphon
	// check needs; it proceeds as soon as Start returns.
	go t.startPsiphonIfEnabled()
	return nil
}

// probe dials a well-known host through the tunnel to confirm it works and
// to measure round-trip time.
func (t *Tunnel) probe() {
	start := time.Now()
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	conn, err := t.dialInternal(ctx, "tcp", "example.com:443")
	if err != nil {
		return
	}
	conn.Close()
	t.rttMs.Store(time.Since(start).Milliseconds())
	t.state.Store("connected")
	// (1.0.5; daily refresh in 1.0.6): fetch missing or day-old geo
	// lists (bypass on, at most one automatic attempt a day).
	t.maybeAutoUpdateGeo()
}

// tunnelHTTPClient returns an HTTP client whose connections are dialled
// through the DNS tunnel (t.Dial), so the request exits from the server.
// Shared by the IP-echo, geo and latency lookups.
//
// (1.0.5-beta4, battery) Keep-alives are off: these are one-shot
// requests, and an idle keep-alive connection held its tunnel stream
// open until the far server closed it, which kept Soar in its busy
// poll floor while the phone was otherwise idle.
func (t *Tunnel) tunnelHTTPClient(timeout time.Duration) *http.Client {
	tr := &http.Transport{
		DialContext: func(ctx context.Context, network, addr string) (net.Conn, error) {
			return t.dialInternal(ctx, network, addr)
		},
		TLSHandshakeTimeout: 15 * time.Second,
		DisableKeepAlives:   true,
	}
	return &http.Client{Transport: tr, Timeout: timeout}
}

// geoipURL / geoipHost is the geoip endpoint the country lookup
// asks. url is the HTTPS endpoint, host the:443 address
// NewRoundTripper pre-dials (and waits for OPENED) before the first
// request.
//
// The 1.0.13 endpoints were retired (api.ip.sb 403, ipapi.co
// 429). (1.0.7, L9) The 1.0.14 primary, https://ip-api.com/json/,
// is removed too: its free tier answers every HTTPS request with
// 403 "SSL unavailable for this endpoint", so each session spent a
// tunnel stream on it and blocked it for 10 min before falling back.
// The trace endpoint (plain text, `loc=XX` line) is now the only
// service; fetchCountryCode still parses both formats.
const (
	geoipURL  = "https://www.cloudflare.com/cdn-cgi/trace"
	geoipHost = "www.cloudflare.com:443"
)

// geoRateLimitBlock is how long a geoip service is skipped after it
// answers HTTP 429/403 (1.0.14 hard backoff): never hammer a
// rate-limited service.
const geoRateLimitBlock = 10 * time.Minute

// geoCacheTTL is how long a cached per-server country code is trusted
// within one process, a known country is never re-fetched.
const geoCacheTTL = 24 * time.Hour

// resolveServerCountry finds the server's country code for the status
// card by asking a geoip service through the tunnel and parsing its
// `country_code` field (e.g. "DE"). Best effort; it runs alongside
// resolveServerIP and never blocks the server-IP display: the two
// lookups write different fields.
//
// Each attempt rides a tunnel stream the server has CONFIRMED
// open to the geoip service (NewRoundTripper waits for OPENED): a
// destination dial that fails on the server surfaces as a clean dial
// error instead of a reset in the middle of the TLS handshake, and no
// request bytes are spent on a stream that was never opened. The loop
// keeps retrying with backoff for the whole session (slowing to every
// geoSlowRetry after geoFastRetries failures, 1.0.7 M7) instead of
// giving up after a fixed count: on this
// tunnel a failed destination dial fails FAST ("stream reset by
// peer"), so the old fixed 20+5 retries burned out in ~100s even
// though the tunnel may recover later. The latest failure reason is
// kept in geoError (Stats() "geoError") so the app can log WHY the
// tag is missing; the app logs it once per session.
//
// Honest limit: if the stall itself keeps every destination dial
// failing, the tag still stays blank until the stall is fixed — this
// only makes each attempt cheaper and keeps trying. (The stall was
// fixed in 1.0.14 by FWD_UDP and the tag is shown; the retry loop
// stays as the robustness mechanism. The PathStats diagnostics
// are the next step for the stall itself.)
func (t *Tunnel) resolveServerCountry() {
	// Per-server cache: if this zone's country is already
	// known in this process, use it and never re-fetch.
	t.mu.Lock()
	if t.geoCacheCountry != "" && t.geoCacheZone == t.zone && time.Since(t.geoCacheAt) < geoCacheTTL {
		t.serverCountry = t.geoCacheCountry
		t.geoError = ""
		t.mu.Unlock()
		return
	}
	// Clear any stale failure from a previous session.
	t.geoError = ""
	t.mu.Unlock()
	backoff := 3 * time.Second
	const maxBackoff = 30 * time.Second
	for failures := 0; ; {
		select {
		case <-t.stopCh:
			return
		default:
		}
		// A service that answered HTTP 429/403 is skipped
		// until its hard-backoff time passes: wait instead of
		// hammering it.
		t.mu.Lock()
		blockedUntil := t.geoBlockedUntil
		t.mu.Unlock()
		if wait := time.Until(blockedUntil); wait > 0 {
			select {
			case <-t.stopCh:
				return
			case <-time.After(wait):
			}
			continue
		}
		if cc, reason, status := fetchCountryCodeConfirmed(t, geoipURL, geoipHost); cc != "" {
			t.mu.Lock()
			t.serverCountry = cc
			t.geoError = ""
			t.geoCacheZone = t.zone
			t.geoCacheCountry = cc
			t.geoCacheAt = time.Now()
			t.mu.Unlock()
			return
		} else {
			// Hard backoff: a 429/403 means the service
			// is rate-limiting this egress IP — do not retry it
			// for minutes.
			if status == http.StatusTooManyRequests || status == http.StatusForbidden {
				t.mu.Lock()
				t.geoBlockedUntil = time.Now().Add(geoRateLimitBlock)
				t.mu.Unlock()
				reason += " (rate-limited, skipping service for 10m)"
			}
			if len(reason) > 200 {
				reason = reason[:200]
			}
			t.mu.Lock()
			t.geoError = reason
			t.mu.Unlock()
		}
		failures++
		wait := backoff
		if failures >= geoFastRetries {
			// (1.0.7, M7) After ~6 fast failures (about 1.5 min) the
			// egress to the service is likely blocked: retry only
			// every geoSlowRetry, not every 30 s for the whole
			// session — each attempt opens a tunnel stream and
			// keeps Soar out of idle.
			wait = geoSlowRetry
		}
		select {
		case <-t.stopCh:
			return
		case <-time.After(wait):
		}
		if backoff < maxBackoff {
			backoff *= 2
			if backoff > maxBackoff {
				backoff = maxBackoff
			}
		}
	}
}

// geoFastRetries / geoSlowRetry (1.0.7, M7): the country lookup
// retries with 3 s..30 s backoff for its first geoFastRetries
// failures, then every geoSlowRetry until it succeeds or the tunnel
// stops.
const (
	geoFastRetries = 6
	geoSlowRetry   = 12 * time.Minute
)

// confirmedHTTPClient builds an HTTP client whose first request to
// addr rides a tunnel stream the server has CONFIRMED open to addr:
// NewRoundTripper waits for OPENED, so a destination dial that fails
// on the server surfaces here as a dial error instead of a reset in
// the middle of the TLS handshake, and no request bytes are spent on
// a stream that was never opened. The caller closes the transport
// (closeRoundTripper) when the attempt is done.
func (t *Tunnel) confirmedHTTPClient(ctx context.Context, addr string) (*http.Client, error) {
	t.mu.Lock()
	client := t.client
	t.mu.Unlock()
	if client == nil {
		return nil, errors.New("tunnel not started")
	}
	rt, err := client.NewRoundTripper(ctx, addr)
	if err != nil {
		return nil, err
	}
	return &http.Client{Transport: rt}, nil
}

// closeRoundTripper releases a confirmed transport's pre-dialed
// connection (when no request took it) and its idle connections.
// The concrete transport type is unexported, so it is closed
// through the io.Closer interface it implements.
func closeRoundTripper(client *http.Client) {
	if c, ok := client.Transport.(interface{ Close() error }); ok {
		_ = c.Close()
	}
}

// fetchCountryCodeConfirmed asks one geoip service for the egress
// country code over a tunnel stream the server has confirmed open to
// that service (see confirmedHTTPClient). The attempt is bounded by
// one 60s context shared by the pre-dial wait and the request, so a
// slow-but-working destination dial is not cut off by a second
// timer. Returns the upper-cased code, or "" plus a short reason and
// the HTTP status code (0 when no HTTP response was received, so the
// caller can hard-back off on 429/403).
func fetchCountryCodeConfirmed(t *Tunnel, url, host string) (string, string, int) {
	ctx, cancel := context.WithTimeout(context.Background(), 60*time.Second)
	defer cancel()
	client, err := t.confirmedHTTPClient(ctx, host)
	if err != nil {
		return "", "dial: " + err.Error(), 0
	}
	defer closeRoundTripper(client)
	return fetchCountryCode(client, url, ctx)
}

// fetchCountryCode asks one geoip service for the egress country code
// through the tunnel and parses the response. Two formats:
// JSON with a `country_code`/`countryCode` field (kept for any JSON
// service; ip-api.com was dropped in 1.0.7); the
// trace endpoint returns plain text with a `loc=XX` line. The
// request is bounded by the caller's ctx. Returns the upper-cased
// code, or "" plus a short failure reason and the HTTP status code
// (0 when no HTTP response was received).
func fetchCountryCode(client *http.Client, url string, ctx context.Context) (string, string, int) {
	req, err := http.NewRequestWithContext(ctx, "GET", url, nil)
	if err != nil {
		return "", "request: " + err.Error(), 0
	}
	resp, err := client.Do(req)
	if err != nil {
		return "", "network: " + err.Error(), 0
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return "", fmt.Sprintf("HTTP %d", resp.StatusCode), resp.StatusCode
	}
	body, err := io.ReadAll(io.LimitReader(resp.Body, 4096))
	if err != nil {
		return "", "read: " + err.Error(), resp.StatusCode
	}
	// Plain-text trace format (the trace endpoint): a `loc=XX` line.
	if cc := parseTraceLoc(body); cc != "" {
		return cc, "", resp.StatusCode
	}
	var geo struct {
		CountryCode    string `json:"country_code"`
		CountryCodeAlt string `json:"countryCode"`
	}
	if err := json.Unmarshal(body, &geo); err != nil {
		return "", "bad JSON: " + err.Error(), resp.StatusCode
	}
	cc := strings.ToUpper(strings.TrimSpace(geo.CountryCode))
	if cc == "" {
		cc = strings.ToUpper(strings.TrimSpace(geo.CountryCodeAlt))
	}
	if cc == "" {
		return "", "empty countryCode", resp.StatusCode
	}
	return cc, "", resp.StatusCode
}

// parseTraceLoc extracts the country code from a fallback-service trace
// body (lines like `loc=DE`). Returns "" when no valid `loc=` line
// is present.
func parseTraceLoc(body []byte) string {
	for _, line := range strings.Split(string(body), "\n") {
		line = strings.TrimSpace(line)
		if !strings.HasPrefix(line, "loc=") {
			continue
		}
		cc := strings.ToUpper(strings.TrimSpace(strings.TrimPrefix(line, "loc=")))
		if len(cc) == 2 {
			return cc
		}
		return ""
	}
	return ""
}

// TestLatency measures the real tunnel latency for DISPLAY: an HTTP GET
// to https://www.gstatic.com/generate_204 through the tunnel, timed to
// response. The endpoint returns HTTP 204 with no body, so time-to-
// response is the measurement. Returns milliseconds, or -1 on failure.
//
// This replaces the dial-based latency for display: dialling through an
// established tunnel session only opens a stream and returns ~1ms, not
// the real network RTT. The dial-based Test() is kept unchanged for
// health/connectivity checks.
func (t *Tunnel) TestLatency() int64 {
	client := t.tunnelHTTPClient(15 * time.Second)
	start := time.Now()
	ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, "GET", "https://www.gstatic.com/generate_204", nil)
	if err != nil {
		return -1
	}
	resp, err := client.Do(req)
	if err != nil {
		return -1
	}
	_, _ = io.Copy(io.Discard, resp.Body)
	resp.Body.Close()
	if resp.StatusCode != http.StatusNoContent && resp.StatusCode != http.StatusOK {
		return -1
	}
	return time.Since(start).Milliseconds()
}

// resolveServerIP finds the server IP for the status card by asking an
// IP-echo service ("what is my IP") through the tunnel. The request exits
// from the tunnel server, so the address the service sees IS the server IP.
// This replaces the old NS lookup: the zone publishes no NS
// and no A records — only an SOA — so a DNS lookup can never find an IP,
// no matter how many times it retries. The tunnel client itself never needs the server
// IP (the resolvers route the queries), which is why the zone has no such
// records. The echo services are tried in order; the fetch retries until
// the tunnel is up (Start launches this before the probe finishes). If
// every echo service fails, the server IP simply stays blank — there is
// no fallback that leaves the tunnel (the old NS lookup to 1.1.1.1 /
// 8.8.8.8 was removed 1.0.5, item 2: it queried outside the tunnel and
// could never answer for a zone with no NS records anyway).
func (t *Tunnel) resolveServerIP() {
	// (1.0.5-beta4, battery) No keep-alive: see tunnelHTTPClient.
	tr := &http.Transport{
		DialContext: func(ctx context.Context, network, addr string) (net.Conn, error) {
			return t.dialInternal(ctx, network, addr)
		},
		TLSHandshakeTimeout: 15 * time.Second,
		DisableKeepAlives:   true,
	}
	client := &http.Client{Transport: tr, Timeout: 20 * time.Second}
	for i := 0; i < 20; i++ {
		select {
		case <-t.stopCh:
			return
		default:
		}
		if ip := fetchEgressIP(client); ip != "" {
			t.mu.Lock()
			t.serverIP = ip
			t.mu.Unlock()
			return
		}
		select {
		case <-t.stopCh:
			return
		case <-time.After(3 * time.Second):
		}
	}
	// Echo services all failed; the server IP stays blank (no
	// out-of-tunnel fallback — see the doc comment above).
}

// fetchEgressIP asks an IP-echo service for the public IP as seen from the
// internet, through the tunnel. Returns "" on any failure.
func fetchEgressIP(client *http.Client) string {
	for _, u := range []string{"https://api.ipify.org", "https://ifconfig.me/ip", "https://checkip.amazonaws.com"} {
		ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
		req, err := http.NewRequestWithContext(ctx, "GET", u, nil)
		if err != nil {
			cancel()
			continue
		}
		resp, err := client.Do(req)
		if err != nil {
			cancel()
			continue
		}
		body, err := io.ReadAll(io.LimitReader(resp.Body, 64))
		resp.Body.Close()
		cancel()
		if err != nil {
			continue
		}
		if ip := net.ParseIP(strings.TrimSpace(string(body))); ip != nil {
			return ip.String()
		}
	}
	return ""
}

// resolverProbe is one resolver's stage-1 (plain DNS + RTT) result
// from the last full probe round.
type resolverProbe struct {
	Responding bool
	RTTMs      int64
	// Transport (1.0.3) is which transports answered the stage-1
	// probe: "udp", "tcp" or "udp+tcp"; "" when not responding.
	Transport string
}

// healthyProbeEvictMisses is how many consecutive background
// probes a healthy-list resolver may miss before it is evicted
// from the list (3 misses = 90s of silence at the 30s tick).
const healthyProbeEvictMisses = 3

// probeResolversLoop re-probes the remembered healthy resolvers
// (top 24) with a real DNS query every 30s, so Resolver Health
// reflects reality instead of assuming all healthy. This is the
// cheap permanent probe: 16 queries per round, not the full
// 2,635. The full list is scanned ONLY by the manual Test button
// (TestResolvers). A resolver that misses 3 probes in a row is
// evicted from the healthy list, so the healthy count shrinks
// and the user knows to re-run Test for replacements.
//
// (1.0.5-beta4, battery) With the screen off (SetScreenOn) a round
// runs only every probeIntervalScreenOff (2 min) and over UDP only;
// the 30s tick keeps running so the normal cadence resumes within
// 30s of the screen turning on. Screen on is unchanged.
func (t *Tunnel) probeResolversLoop() {
	t.probeHealthyOnce()
	lastRound := time.Now()
	ticker := time.NewTicker(probeIntervalScreenOn)
	defer ticker.Stop()
	for {
		select {
		case <-t.stopCh:
			return
		case <-ticker.C:
			if t.screenOff.Load() && time.Since(lastRound) < probeIntervalScreenOff-time.Second {
				continue
			}
			lastRound = time.Now()
			t.probeHealthyOnce()
		}
	}
}

// Background probe cadence: 30s with the screen on,
// 2 min with it off. Vars so tests can shorten them.
var (
	probeIntervalScreenOn  = 30 * time.Second
	probeIntervalScreenOff = 2 * time.Minute
)

// SetHealthyProbeResolvers sets the pool the background 30s
// loop re-probes: the remembered verified resolvers (the whole
// pool in Built-in mode, the custom list in Custom mode), as a
// comma-separated string (gomobile binds a plain string, the
// same as Start/SetProbeResolvers). The Kotlin / Swift side
// calls it after a scan lands (and at connect, with the stored
// pool), so the loop never needs the full 2,635. An empty string
// means the loop has nothing to probe until a full scan supplies
// one. It also resets every miss counter and the rotation cursor
// to 0, since a fresh list is healthy by definition.
//
// the session's network DNS servers (SetNetworkResolvers)
// are re-appended, so a handoff never drops them from the probe.
func (t *Tunnel) SetHealthyProbeResolvers(addrsCsv string) {
	t.mu.Lock()
	netRes := t.sessionNetworkResolversLocked()
	t.mu.Unlock()
	t.healthyProbeMu.Lock()
	defer t.healthyProbeMu.Unlock()
	var addrs []string
	for _, a := range strings.Split(addrsCsv, ",") {
		if a = strings.TrimSpace(a); a != "" {
			addrs = append(addrs, a)
		}
	}
	t.healthyProbeList = addrs
	t.healthyProbeMiss = make(map[string]int, len(addrs))
	t.healthyProbeCursor = 0
	t.healthyProbeGen++
	t.mergeNetworkProbeLocked(netRes)
}

// SetUserCandidates sets the Custom / Import user
// candidates (see Tunnel.userCandidates): a comma-separated list of
// resolvers and ranges. Must be called before Start; empty clears it.
func (t *Tunnel) SetUserCandidates(csv string) {
	t.mu.Lock()
	defer t.mu.Unlock()
	var out []string
	for _, a := range strings.Split(csv, ",") {
		if a = strings.TrimSpace(a); a != "" {
			out = append(out, a)
		}
	}
	t.userCandidates = out
}

// userCandidateList is list minus the seeds, deduped,
// in order, with IPv6 dropped when the phone has no IPv6 route.
func userCandidateList(seeds, list []string, v6 bool) []string {
	seen := make(map[string]bool, len(seeds)+len(list))
	for _, a := range seeds {
		seen[a] = true
	}
	var out []string
	for _, a := range list {
		if !seen[a] {
			seen[a] = true
			out = append(out, a)
		}
	}
	return dropIPv6Resolvers(out, v6)
}

// SetDiscoveryCandidates sets the extra resolvers the Soar client
// vets as Discovery candidates at Start: the remembered
// pool minus the fast-start seed. Must be called before Start —
// Start reads it when building the client config. An empty string
// clears it. The latency-test probe bridge never sets it, so a
// test uses only the seed.
func (t *Tunnel) SetDiscoveryCandidates(addrsCsv string) {
	t.mu.Lock()
	defer t.mu.Unlock()
	var addrs []string
	for _, a := range strings.Split(addrsCsv, ",") {
		if a = strings.TrimSpace(a); a != "" {
			addrs = append(addrs, a)
		}
	}
	t.discoveryCandidates = addrs
}

// AddDiscoveryCandidates feeds fresh resolvers into the RUNNING client
// (1.0.5-beta13, scan #1 live candidate feed): a scan that lands
// mid-session Soar-verifies resolvers the session has never tried, and
// without this they only reach the client on the next connect — the
// candidate list is otherwise fixed at Start. The client dedups
// against its paths and queued candidates and vets the new ones when
// healthy < Want. Safe while disconnected: with no client the feed is
// staged in discoveryCandidates for the next Start (1.0.5-beta13
// review fix S6) instead of silently dropping it. Safe to call
// repeatedly: re-feeding an already-known resolver is a no-op.
// The tunnel pointer is snapshotted under t.mu and the client is
// called after releasing it, like Stats (D1) — never hold t.mu
// during a client call.
func (t *Tunnel) AddDiscoveryCandidates(addrsCsv string) {
	var addrs []string
	for _, a := range strings.Split(addrsCsv, ",") {
		if a = strings.TrimSpace(a); a != "" {
			addrs = append(addrs, a)
		}
	}
	if len(addrs) == 0 {
		return
	}
	t.mu.Lock()
	client := t.client
	if client == nil {
		// No running client (scan landed while disconnected, or
		// before Start): stage the feed in discoveryCandidates so
		// the next Start picks it up. SetDiscoveryCandidates at
		// connect replaces this list, so staged entries never
		// outlive the pool they came from (the scan already saved
		// them there). Dedup against the staged list and the input.
		seen := make(map[string]bool, len(t.discoveryCandidates))
		for _, a := range t.discoveryCandidates {
			seen[a] = true
		}
		added := 0
		for _, a := range addrs {
			if !seen[a] {
				seen[a] = true
				t.discoveryCandidates = append(t.discoveryCandidates, a)
				added++
			}
		}
		total := len(t.discoveryCandidates)
		t.mu.Unlock()
		if added > 0 {
			log.Printf("event=discovery_candidates_staged added=%d total=%d", added, total)
		}
		return
	}
	t.mu.Unlock()
	added := client.AddDiscoveryCandidates(addrs)
	if added > 0 {
		log.Printf("event=discovery_candidates_fed added=%d", added)
	}
}

// probeHealthyOnce is the background 30s round: one real DNS
// query per resolver in a rotating window of the pool (16 per
// round, 1.0.53), in parallel (8-way semaphore, same as the full
// scan). A full pass over a ~600-entry pool takes ~19 min. A
// resolver that answers resets its miss counter to 0; one that
// misses increments it, and after healthyProbeEvictMisses
// consecutive misses it is evicted from the list. The healthy
// count in Stats() (Soar-verified paths) is untouched by this —
// eviction only shrinks the probed set, and the app drops the
// evicted resolvers from the stored pool (see probeResolvers in
// Stats()). If the list is empty there is nothing to probe (a
// full scan has not run yet).
func (t *Tunnel) probeHealthyOnce() {
	t.healthyProbeMu.Lock()
	list := append([]string(nil), t.healthyProbeList...)
	n := len(list)
	if n == 0 {
		t.healthyProbeMu.Unlock()
		return
	}
	// Rotating window: the next probeBatchSize entries, wrapping
	// around; the cursor advances by the window size each round.
	const probeBatchSize = 16
	count := probeBatchSize
	if n < count {
		count = n
	}
	start := t.healthyProbeCursor % n
	gen := t.healthyProbeGen
	t.healthyProbeMu.Unlock()
	// 1.0.3: probe over the same transports as the scan, so a
	// resolver kept by a UDP+TCP scan (it answers only over TCP)
	// is not evicted by UDP-only background probes.
	t.mu.Lock()
	mode := normalizeScanTransport(t.scanTransport)
	t.mu.Unlock()
	// (1.0.5-beta4, battery) Screen off: UDP only, no TCP connects.
	// A resolver that misses over UDP in a UDP+TCP-mode round like
	// this is neither a hit nor a miss (it may answer only over TCP),
	// so a screen-off spell never evicts a TCP-only resolver.
	udpOnlyRound := mode == scanTransportUDPTCP && t.screenOff.Load()
	if udpOnlyRound {
		mode = scanTransportUDP
	}
	window := make([]string, 0, count)
	// (2026-12-04, IPv6): without an IPv6 route on the phone an IPv6
	// resolver is skipped this round — neither a hit nor a miss — so a
	// spell on an IPv4-only network never evicts it from the pool.
	v6 := deviceHasIPv6()
	t.deviceIPv6.Store(v6)
	for i := 0; i < count; i++ {
		if a := list[(start+i)%n]; v6 || !resolverIsIPv6(a) {
			window = append(window, a)
		}
	}
	// 1.0.3: the cursor is set AFTER the round, from the post-eviction
	// list. It used to be advanced up front by count on the
	// pre-eviction length: every resolver evicted in the window
	// shifted the rest of the list left, so the next round skipped
	// that many resolvers (and with a shorter list the modulo landed
	// somewhere else entirely). Now the next round starts at the
	// first resolver after the window that is still in the list.
	defer func() {
		t.healthyProbeMu.Lock()
		defer t.healthyProbeMu.Unlock()
		if t.healthyProbeGen != gen {
			return // list replaced meanwhile; its cursor is already 0
		}
		t.healthyProbeCursor = nextHealthyCursor(list, start, count, t.healthyProbeList)
	}()
	var wg sync.WaitGroup
	sem := make(chan struct{}, 8)
	for _, r := range window {
		wg.Add(1)
		go func(addr string) {
			defer wg.Done()
			sem <- struct{}{}
			defer func() { <-sem }()
			healthy, _, _ := probeResolverMode(addr, mode)
			t.healthyProbeMu.Lock()
			defer t.healthyProbeMu.Unlock()
			if healthy {
				t.healthyProbeMiss[addr] = 0
				return
			}
			if udpOnlyRound {
				return // UDP miss in a UDP-only round: not counted (see above)
			}
			t.healthyProbeMiss[addr]++
			if t.healthyProbeMiss[addr] >= healthyProbeEvictMisses {
				kept := t.healthyProbeList[:0]
				for _, a := range t.healthyProbeList {
					if a != addr {
						kept = append(kept, a)
					}
				}
				t.healthyProbeList = kept
				delete(t.healthyProbeMiss, addr)
			}
		}(r)
	}
	wg.Wait()
}

// nextHealthyCursor returns where the next background probe round
// starts in cur (the list after this round's evictions): the index of
// the first resolver following the window [start, start+count) of
// prev (the list the round was planned on) that is still in cur.
// 0 when none is (or cur is empty).
func nextHealthyCursor(prev []string, start, count int, cur []string) int {
	if len(cur) == 0 || len(prev) == 0 {
		return 0
	}
	pos := make(map[string]int, len(cur))
	for i, a := range cur {
		if _, ok := pos[a]; !ok {
			pos[a] = i
		}
	}
	for j := 0; j < len(prev); j++ {
		if i, ok := pos[prev[(start+count+j)%len(prev)]]; ok {
			return i
		}
	}
	return 0
}

// SetProbeResolvers sets the full resolver list the stage-1 prober
// and the Test button scan use, from the current settings — without
// starting a tunnel. It mirrors how Start derives the probe list:
// Built-in mode (discovery on) scans the bundled list;
// Custom mode (discovery off) scans only the given list. Strictly
// per-mode: an empty custom list means an empty probe list
// (the scan is a no-op) — it no longer falls back to the bundled
// list, so Test in Custom mode never silently scans the built-in
// 2,635. A fresh tunnel object has an empty probe list (only Start
// sets it), so without this the Test button on a never-connected
// tunnel would be a no-op.
func (t *Tunnel) SetProbeResolvers(resolvers string, discoveryEnabled bool) {
	t.mu.Lock()
	defer t.mu.Unlock()
	res, listWarnings, listDropped := expandResolverEntriesWarn(resolvers)
	t.setResolverListWarningsLocked(listWarnings, listDropped)
	probeList := res
	if discoveryEnabled {
		probeList = append([]string(nil), bundledResolvers...)
	}
	t.probeList = probeList
	t.resolverTotal = len(probeList)
}

// TestResolvers starts a one-off stage-1 FULL scan of the
// configured resolvers in the background and returns immediately;
// Stats reports "scanRunning": true while it runs. This is the
// ONLY full-scan trigger — the background 30s loop probes only
// the remembered healthy 24 (see probeResolversLoop). Safe to
// call when the tunnel is not started: with no configured
// resolver list it is a no-op, and it never blocks the caller.
// If a scan is already in progress the call is a no-op.
func (t *Tunnel) TestResolvers() {
	t.mu.Lock()
	hasList := len(t.probeList) > 0
	t.mu.Unlock()
	if !hasList {
		return
	}
	t.scanMu.Lock()
	if t.scanCancel == nil {
		// A new start forgets a Stop meant for an earlier one.
		t.scanStartPending = true
		t.scanStopPending = false
	}
	t.scanMu.Unlock()
	go t.probeResolversOnce()
}

// scanWorkers is the full scan's fixed probe concurrency: with a 2s
// per-probe deadline the worst case for the 2,635 built-in list is
// ~2.5 min.
const scanWorkers = 32

// waitScanRunnable blocks while the scan is paused and reports
// whether the scan may continue (false once ctx is cancelled — Stop
// wins over Pause).
func (t *Tunnel) waitScanRunnable(ctx context.Context) bool {
	for {
		if ctx.Err() != nil {
			return false
		}
		t.scanPauseMu.Lock()
		if !t.scanPaused.Load() {
			t.scanPauseMu.Unlock()
			return true
		}
		resume := t.scanResume
		t.scanPauseMu.Unlock()
		// (1.0.7, H3) Block until Resume closes the channel (or Stop
		// cancels ctx) instead of a 100 ms poll.
		select {
		case <-ctx.Done():
			return false
		case <-resume:
		}
	}
}

// setScanPaused (1.0.7, H3) sets the pause flag and, on resume, wakes
// every worker blocked in waitScanRunnable.
func (t *Tunnel) setScanPaused(paused bool) {
	t.scanPauseMu.Lock()
	defer t.scanPauseMu.Unlock()
	if paused {
		if !t.scanPaused.Load() {
			t.scanResume = make(chan struct{})
			t.scanPaused.Store(true)
		}
		return
	}
	if t.scanPaused.Load() {
		t.scanPaused.Store(false)
		if t.scanResume != nil {
			close(t.scanResume)
		}
		t.scanResume = nil
	}
}

func (t *Tunnel) probeResolversOnce() {
	// One scan at a time: a TestResolvers call that lands while the
	// background loop (or another test scan) is running is a no-op,
	// and a loop tick during a test scan just skips.
	if !t.scanRunning.CompareAndSwap(false, true) {
		// The running scan owns the slot; this start did not happen.
		t.scanMu.Lock()
		if t.scanCancel != nil {
			t.scanStartPending = false
			t.scanStopPending = false
		}
		t.scanMu.Unlock()
		return
	}
	defer t.scanRunning.Store(false)
	t.testedResolvers.Store(0)
	t.respondingResolvers.Store(0)
	t.setScanPaused(false)
	t.scanStage.Store(1)
	t.scanDone.Store(false)
	// a new scan clears the previous scan's vetted
	// list up front, so a stopped or empty scan never shows
	// stale verified results.
	t.probeMu.Lock()
	t.scanVerified = nil
	t.probeMu.Unlock()
	// Cancellable context for the Stop button: StopScan closes it,
	// which stops launching new probes and frees any probe waiting
	// for a semaphore slot or for a pause to end.
	ctx, cancel := context.WithCancel(context.Background())
	t.scanMu.Lock()
	t.scanCancel = cancel
	stopEarly := t.scanStopPending
	t.scanStartPending = false
	t.scanStopPending = false
	t.scanMu.Unlock()
	if stopEarly {
		// Stop was pressed before this goroutine got here: the scan
		// ends at once with nothing probed (not a completed scan).
		cancel()
	}
	defer func() {
		t.scanMu.Lock()
		t.scanCancel = nil
		t.scanMu.Unlock()
		cancel()
	}()
	t.mu.Lock()
	list := append([]string(nil), t.probeList...)
	mode := normalizeScanTransport(t.scanTransport)
	t.mu.Unlock()
	// The bundled list is sorted by address, so a scan that is
	// stopped or paused early only ever saw the 2.x (TCI) block. Shuffle it so
	// every part of the list, and every ISP, gets probed from the start.
	mrand.Shuffle(len(list), func(i, j int) { list[i], list[j] = list[j], list[i] })
	t.scanTotal.Store(int32(len(list)))
	if len(list) == 0 {
		t.probeMu.Lock()
		t.probeResults = nil
		t.probeMu.Unlock()
		return
	}
	results := make(map[string]resolverProbe, len(list))
	var resMu sync.Mutex
	var wg sync.WaitGroup
	// finish writes the (possibly partial, when stopped) results.
	finish := func() {
		t.probeMu.Lock()
		t.probeResults = results
		t.probeMu.Unlock()
	}
	// 1.0.3: a fixed pool of scanWorkers workers pulling the next
	// resolver from a shared index (was: one goroutine per resolver
	// gated by a 32-slot semaphore, which checked Pause only once,
	// before queueing on the semaphore — so after Pause every
	// already-queued goroutine still probed). Each worker checks
	// Stop and Pause before EVERY probe, so Pause takes effect
	// within one probe deadline (2s) and Stop likewise.
	var next atomic.Int64
	workers := scanWorkers
	if len(list) < workers {
		workers = len(list)
	}
	for w := 0; w < workers; w++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for {
				if !t.waitScanRunnable(ctx) {
					return // stopped
				}
				i := int(next.Add(1) - 1)
				if i >= len(list) {
					return
				}
				addr := list[i]
				healthy, rtt, transport := probeResolverMode(addr, mode)
				t.testedResolvers.Add(1)
				if healthy {
					t.respondingResolvers.Add(1)
				}
				resMu.Lock()
				results[addr] = resolverProbe{Responding: healthy, RTTMs: rtt.Milliseconds(), Transport: transport}
				resMu.Unlock()
			}
		}()
	}
	wg.Wait()
	if ctx.Err() != nil {
		// Stopped: keep what the in-flight probes found and return.
		finish()
		return
	}
	finish()
	// Stage 2: Soar-vet the responders. The scan
	// used to report verified=0 whenever the tunnel was not
	// connected, because "verified" came only from the live
	// client's paths — the scan never actually vetted what it
	// found. Now the responders get a real Soar handshake via
	// a short-lived vetting client, so the scan produces a
	// verified list whether or not the tunnel is running.
	// vet ALL stage-1 responders, not just the
	// fastest 64 — the vetting client takes the whole
	// responding list as its paths. Skipped when there is
	// nothing to vet or no server credentials yet (neither
	// Start nor SetVetCredentials has run). Runs inside the
	// scan, so scanRunning stays true and Stop still aborts
	// it via ctx.
	responding := make([]verifiedResolver, 0, len(results))
	// 1.0.3: resolvers that answered ONLY over TCP/53 in stage 1
	// (possible only in UDP+TCP scan mode) get a TCP path from the
	// start in the vetting client (soar StreamOnly) — a UDP path
	// would only time out, and TCP "auto" adds the TCP sibling too
	// late for the vetting window.
	tcpOnly := map[string]bool{}
	// resolvers that answered over BOTH in stage 1
	// get a TCP path next to the UDP one in the vetting client, so a
	// UDP + TCP scan verifies both transports whatever the TCP mode
	// setting is. Before, with TCP "auto" the vetting client only
	// opened TCP for a resolver whose UDP never answered, so every
	// dual resolver was verified (and saved) as UDP only.
	bothTCP := map[string]bool{}
	for addr, r := range results {
		if r.Responding {
			responding = append(responding, verifiedResolver{Addr: addr, RTTMs: r.RTTMs, Transport: r.Transport})
			switch r.Transport {
			case "tcp":
				tcpOnly[addr] = true
			case "udp+tcp":
				bothTCP[addr] = true
			}
		}
	}
	// Stage 1 still ranks by raw RTT: one probe per
	// resolver carries no loss rate, so there is nothing to rank by
	// quality here. Quality ranking happens at stage 2, in
	// verifiedResolversFrom, where the vetting client's PathStats
	// carry a recent loss per path.
	sort.Slice(responding, func(i, j int) bool { return responding[i].RTTMs < responding[j].RTTMs })
	addrs := make([]string, 0, len(responding))
	for _, vr := range responding {
		addrs = append(addrs, vr.Addr)
	}
	t.scanStage.Store(2)
	verified := t.vetResolvers(ctx, addrs, tcpOnly, bothTCP)
	t.probeMu.Lock()
	t.scanVerified = verified
	t.probeMu.Unlock()
	if ctx.Err() != nil {
		return // stopped during vetting: not a completed scan
	}
	// Stage 3 (ranking + saving) is the app's pool save; the core
	// marks it reached + done so the stepper completes.
	t.scanStage.Store(3)
	t.scanDone.Store(true)
}

// vetResolvers verifies the given resolver addrs via Soar
// handshake (stage 2): it spins up a short-lived Soar client
// with exactly these resolvers (discovery OFF), waits until
// paths verify or vetTimeout, and returns ALL the verified
// ones (addr + RTT + loss), ranked by effective RTT. Returns nil when vetting
// is impossible (no server credentials yet — neither Start
// nor SetVetCredentials has run), when nothing verified, or
// when the scan was stopped (ctx done). The client is always
// closed before returning. no 16 cap — the whole
// responding list is vetted and every verified path is
// returned; the app ranks them and saves the top 24.
func (t *Tunnel) vetResolvers(ctx context.Context, addrs []string, tcpOnly, bothTCP map[string]bool) []verifiedResolver {
	if len(addrs) == 0 {
		return nil
	}
	t.mu.Lock()
	zone := t.zone
	key := t.serverKey
	country := t.vetCountry
	tcpMode := t.vetTCPMode
	maxAnswer := t.maxAnswer
	t.mu.Unlock()
	if zone == "" || len(key) == 0 {
		return nil
	}
	if maxAnswer == 1232 {
		// Manual 1232 forces the top size on the real connection; the
		// scan still probes at Auto so vetting/ranking measure the
		// network instead of assuming it is good.
		maxAnswer = 0
	}
	cfg := clientConfig(zone, key, addrs, false, country, tcpMode, maxAnswer, nil)
	if len(tcpOnly) > 0 {
		cfg.StreamOnly = func(r string) bool { return tcpOnly[r] }
	}
	if len(bothTCP) > 0 {
		// The scan asked for both: a TCP "off" setting doesn't stop it.
		if cfg.TCP == "off" {
			cfg.TCP = "auto"
		}
		cfg.AlsoTCP = func(r string) bool { return bothTCP[r] }
	}
	uniqueAddrs := countUnique(addrs)
	vc, err := soar.NewClient(cfg)
	if err != nil {
		return nil
	}
	defer vc.Close()
	// a fresh client never handshakes on its own — the
	// session is only created by DialContext (or the RoundTripper),
	// so without a Dial no path ever becomes Verified and vetting
	// always returned empty (the 1.0.33 "soar verified still
	// empty" field report). Open one lightweight stream to force
	// the handshake; the paths that carry it become Verified and
	// are what we return. The destination itself does not matter
	// for vetting. Bounded by vetTimeout so a slow handshake
	// cannot hang the scan.
	dialCtx, dialCancel := context.WithTimeout(ctx, vetTimeout)
	conn, err := vc.DialContext(dialCtx, "tcp", "example.com:443")
	dialCancel()
	if err != nil {
		return nil
	}
	defer conn.Close()
	deadline := time.Now().Add(vetTimeout)
	for {
		select {
		case <-ctx.Done():
			return nil
		default:
		}
		verified := verifiedResolversFrom(vc.PathStats(), 0)
		// publish the verified list LIVE on every
		// poll, so the UI's stage-2 count rises during vetting
		// instead of sitting at 0 until the whole vet finishes
		// (the 1.0.35 field report: the scan looked stuck on
		// stage 1, then suddenly jumped to "Soar-verified:
		// 593"). Stats() reads t.scanVerified, so the count
		// the app shows is the live one now.
		t.probeMu.Lock()
		t.scanVerified = verified
		t.probeMu.Unlock()
		// no 16 cap — return early only when every
		// candidate has verified (a small Custom list finishes
		// fast); otherwise keep polling until the deadline so
		// the full responding list gets its chance.
		if len(verified) >= uniqueAddrs {
			return verified
		}
		if time.Now().After(deadline) {
			return verified
		}
		select {
		case <-ctx.Done():
			return nil
		case <-time.After(vetPollInterval):
		}
	}
}

// countUnique returns how many distinct strings ss holds.
func countUnique(ss []string) int {
	seen := make(map[string]struct{}, len(ss))
	for _, s := range ss {
		seen[s] = struct{}{}
	}
	return len(seen)
}

// StopScan cancels a running full scan (Stop button). In-flight
// probes finish (at most one 2s deadline each) and no new probes
// are launched; the partial results so far are kept. A Stop that
// lands after TestResolvers but before the scan goroutine is up is
// remembered and ends that scan as soon as it starts. A no-op when
// no scan is running or starting.
func (t *Tunnel) StopScan() {
	t.scanMu.Lock()
	cancel := t.scanCancel
	if cancel == nil && t.scanStartPending {
		// Started but its goroutine has not installed scanCancel
		// yet: remember the Stop (see scanStartPending).
		t.scanStopPending = true
	}
	t.scanMu.Unlock()
	if cancel != nil {
		cancel()
	}
}

// PauseScan pauses a running full scan (Pause button): probes
// already in flight finish, and no new probe starts until
// ResumeScan. Stop still wins over a pause. A no-op when no scan
// is running.
func (t *Tunnel) PauseScan() {
	t.setScanPaused(true)
}

// ResumeScan resumes a paused full scan.
func (t *Tunnel) ResumeScan() {
	t.setScanPaused(false)
}

// LastScanResult returns a JSON string with the full result of the
// last stage-1 full scan, for the scan UI:
// {"responding":[{"addr":"1.2.3.4:53","rttMs":42},...],"total":2499}.
// responding is every resolver that answered the last scan's DNS
// probe, sorted by RTT ascending; total is how many resolvers the
// last scan probed. Before any scan it returns
// {"responding":[],"total":0}. The responding entries are copied
// under probeMu, then sorted and marshalled outside the lock, so a
// concurrent scan is never blocked by the (possibly large) marshal.
// This is read-only: it never touches the connection logic or the
// verified list.
func (t *Tunnel) LastScanResult() string {
	t.probeMu.Lock()
	total := len(t.probeResults)
	responding := make([]verifiedResolver, 0, total)
	for addr, r := range t.probeResults {
		if r.Responding {
			responding = append(responding, verifiedResolver{Addr: addr, RTTMs: r.RTTMs, Transport: r.Transport})
		}
	}
	t.probeMu.Unlock()
	sort.Slice(responding, func(i, j int) bool { return responding[i].RTTMs < responding[j].RTTMs })
	b, _ := json.Marshal(struct {
		Responding []verifiedResolver `json:"responding"`
		Total      int                `json:"total"`
	}{Responding: responding, Total: total})
	return string(b)
}

// probeResolver sends one real DNS query (example.com A) to the resolver
// over UDP and reports whether a valid DNS response comes back, plus the
// round-trip time from just before the query is written to just after a
// valid reply is read. A plain TCP connect would only prove the port is
// open, not that it answers DNS. On any failure it returns (false, 0).
//
// 1.0.3: a reply counts only when it echoes our transaction ID AND our
// question (same name, case-insensitive, type A, class IN), has QR=1,
// RCODE=0, and carries at least one A record. A packet that does not
// match (wrong ID, wrong question — e.g. a late or spoofed reply) no
// longer fails the probe: reading continues until the deadline.
func probeResolver(addr string) (bool, time.Duration) {
	host, port, err := net.SplitHostPort(addr)
	if err != nil {
		host, port = addr, "53"
	}
	_, err = net.ResolveUDPAddr("udp", net.JoinHostPort(host, port))
	if err != nil {
		return false, 0
	}
	conn, err := physicalDialer(probeResolverTimeout).Dial("udp", net.JoinHostPort(host, port))
	if err != nil {
		return false, 0
	}
	defer conn.Close()
	// 2s deadline (was 3s): with 32 concurrent probes the worst
	// case for the 2,635 built-in list is ~2.5 min instead of ~15.
	_ = conn.SetDeadline(time.Now().Add(probeResolverTimeout))
	id := uint16(rand.Intn(0x10000))
	query := buildDNSQuery(id, "example.com")
	start := time.Now()
	if _, err := conn.Write(query); err != nil {
		return false, 0
	}
	resp := make([]byte, 2048)
	for {
		n, err := conn.Read(resp)
		if err != nil {
			return false, 0 // deadline (or socket error)
		}
		switch probeReplyVerdict(query, resp[:n]) {
		case probeReplyOK:
			return true, time.Since(start)
		case probeReplyBad:
			return false, 0
		}
		// probeReplyIgnore: not an answer to our query; keep reading.
	}
}

// probeResolverTimeout is one stage-1 probe's deadline.
const probeResolverTimeout = 2 * time.Second

// Stage-1 scan transports, see SetScanTransport.
const (
	scanTransportUDP    = "udp"
	scanTransportUDPTCP = "udp+tcp"
)

// normalizeScanTransport maps a SetScanTransport argument to
// scanTransportUDP or scanTransportUDPTCP. Anything that is not a
// recognised UDP+TCP spelling is UDP (the default).
func normalizeScanTransport(mode string) string {
	switch strings.ToLower(strings.TrimSpace(mode)) {
	case "udp+tcp", "udp_tcp", "udptcp", "udp,tcp", "both", "tcp":
		return scanTransportUDPTCP
	}
	return scanTransportUDP
}

// SetScanTransport sets the transports the resolver scan's
// stage 1 (and the background healthy-pool probe) uses:
// "udp" (default) — one UDP DNS query, the pre-1.0.3 behaviour; or
// "udp+tcp" — the same query over UDP and over TCP/53 in parallel,
// and a resolver passes when EITHER answers (each probe still has
// the 2s deadline, so a resolver costs at most ~2s either way).
// Unknown values fall back to "udp". Takes effect on the next scan
// (a running scan keeps the mode it started with) and on the next
// background probe round. Safe to call before Start.
func (t *Tunnel) SetScanTransport(mode string) {
	t.mu.Lock()
	defer t.mu.Unlock()
	t.scanTransport = normalizeScanTransport(mode)
}

// mergeTransport adds one path transport ("udp" / "tcp") to an
// accumulated transport tag ("", "udp", "tcp", "udp+tcp").
func mergeTransport(acc, add string) string {
	add = strings.ToLower(strings.TrimSpace(add))
	if add != "udp" && add != "tcp" {
		return acc
	}
	switch acc {
	case "":
		return add
	case add, "udp+tcp":
		return acc
	}
	return "udp+tcp"
}

// probeResolverMode runs the stage-1 probe for addr in the given scan
// mode and reports whether the resolver passed, its RTT (the faster
// transport that answered) and which transports answered ("udp",
// "tcp", "udp+tcp"; "" when none). In UDP mode it is probeResolver.
// In UDP+TCP mode the UDP and TCP probes run concurrently, so the
// worst case per resolver stays one probe deadline.
func probeResolverMode(addr, mode string) (bool, time.Duration, string) {
	if mode != scanTransportUDPTCP {
		ok, rtt := probeResolver(addr)
		if !ok {
			return false, 0, ""
		}
		return true, rtt, "udp"
	}
	type res struct {
		ok  bool
		rtt time.Duration
	}
	tcpCh := make(chan res, 1)
	go func() {
		ok, rtt := probeResolverTCP(addr)
		tcpCh <- res{ok, rtt}
	}()
	uOK, uRTT := probeResolver(addr)
	tr := <-tcpCh
	switch {
	case uOK && tr.ok:
		rtt := uRTT
		if tr.rtt < rtt {
			rtt = tr.rtt
		}
		return true, rtt, "udp+tcp"
	case uOK:
		return true, uRTT, "udp"
	case tr.ok:
		return true, tr.rtt, "tcp"
	}
	return false, 0, ""
}

// probeResolverTCP is probeResolver over TCP/53: it connects
// to the resolver, sends the same example.com A query with the
// RFC 1035 4.2.2 two-byte length prefix and applies the same reply
// validation (matching ID, echoed question, QR=1, RCODE=0, at least
// one A record). Messages that are not an answer to our query are
// skipped until the deadline. The RTT is measured from just before
// the query is written (after the TCP connect) to the valid reply,
// so it is comparable with the UDP probe. Connect + exchange share
// one probeResolverTimeout deadline. On any failure it returns
// (false, 0).
func probeResolverTCP(addr string) (bool, time.Duration) {
	host, port, err := net.SplitHostPort(addr)
	if err != nil {
		host, port = addr, "53"
	}
	deadline := time.Now().Add(probeResolverTimeout)
	d := physicalDialer(0)
	d.Deadline = deadline
	conn, err := d.Dial("tcp", net.JoinHostPort(host, port))
	if err != nil {
		return false, 0
	}
	defer conn.Close()
	_ = conn.SetDeadline(deadline)
	id := uint16(rand.Intn(0x10000))
	query := buildDNSQuery(id, "example.com")
	start := time.Now()
	if _, err := conn.Write(frameTCPDNS(query)); err != nil {
		return false, 0
	}
	for {
		msg, err := readTCPDNSMessage(conn)
		if err != nil {
			return false, 0 // deadline, EOF or a malformed frame
		}
		switch probeReplyVerdict(query, msg) {
		case probeReplyOK:
			return true, time.Since(start)
		case probeReplyBad:
			return false, 0
		}
	}
}

// frameTCPDNS prefixes a DNS message with its two-byte big-endian
// length, as DNS over TCP requires (RFC 1035 4.2.2).
func frameTCPDNS(msg []byte) []byte {
	out := make([]byte, 2+len(msg))
	binary.BigEndian.PutUint16(out[0:2], uint16(len(msg)))
	copy(out[2:], msg)
	return out
}

// readTCPDNSMessage reads one length-prefixed DNS message from r.
// A zero length is an error (no valid DNS message is empty).
func readTCPDNSMessage(r io.Reader) ([]byte, error) {
	var hdr [2]byte
	if _, err := io.ReadFull(r, hdr[:]); err != nil {
		return nil, err
	}
	n := int(binary.BigEndian.Uint16(hdr[:]))
	if n == 0 {
		return nil, errors.New("dns over tcp: zero-length message")
	}
	msg := make([]byte, n)
	if _, err := io.ReadFull(r, msg); err != nil {
		return nil, err
	}
	return msg, nil
}

type probeReply int

const (
	probeReplyIgnore probeReply = iota // not an answer to our query
	probeReplyOK                       // valid answer with an A record
	probeReplyBad                      // our answer, but an error / no A record
)

// probeReplyVerdict classifies one packet received for query.
func probeReplyVerdict(query, resp []byte) probeReply {
	if len(resp) < 12 || len(query) < 12 {
		return probeReplyIgnore
	}
	if resp[0] != query[0] || resp[1] != query[1] || resp[2]&0x80 == 0 {
		return probeReplyIgnore
	}
	if binary.BigEndian.Uint16(resp[4:6]) != 1 {
		return probeReplyIgnore
	}
	// Question echo: query's question section is bytes 12..end
	// (buildDNSQuery writes no compression and no extra sections).
	q := query[12:]
	if len(resp) < 12+len(q) || !dnsQuestionEqual(resp[12:12+len(q)], q) {
		return probeReplyIgnore
	}
	if resp[3]&0x0F != 0 {
		return probeReplyBad
	}
	an := int(binary.BigEndian.Uint16(resp[6:8]))
	off := 12 + len(q)
	for i := 0; i < an; i++ {
		n, ok := skipDNSName(resp, off)
		if !ok || n+10 > len(resp) {
			return probeReplyBad
		}
		typ := binary.BigEndian.Uint16(resp[n : n+2])
		class := binary.BigEndian.Uint16(resp[n+2 : n+4])
		rdlen := int(binary.BigEndian.Uint16(resp[n+8 : n+10]))
		if n+10+rdlen > len(resp) {
			return probeReplyBad
		}
		if typ == 1 && class == 1 && rdlen == 4 {
			return probeReplyOK
		}
		off = n + 10 + rdlen
	}
	return probeReplyBad
}

// dnsQuestionEqual compares two uncompressed question sections,
// ignoring ASCII case in the name (resolvers may apply 0x20 case
// randomisation or echo a normalised name).
func dnsQuestionEqual(a, b []byte) bool {
	if len(a) != len(b) {
		return false
	}
	for i := range a {
		x, y := a[i], b[i]
		if 'A' <= x && x <= 'Z' {
			x += 'a' - 'A'
		}
		if 'A' <= y && y <= 'Z' {
			y += 'a' - 'A'
		}
		if x != y {
			return false
		}
	}
	return true
}

// buildDNSQuery builds a minimal DNS query (one A question) for name.
func buildDNSQuery(id uint16, name string) []byte {
	var b []byte
	hdr := make([]byte, 12)
	binary.BigEndian.PutUint16(hdr[0:2], id)
	binary.BigEndian.PutUint16(hdr[2:4], 0x0100) // RD
	binary.BigEndian.PutUint16(hdr[4:6], 1)      // QDCOUNT
	b = append(b, hdr...)
	for _, label := range strings.Split(name, ".") {
		b = append(b, byte(len(label)))
		b = append(b, label...)
	}
	b = append(b, 0)
	q := make([]byte, 4)
	binary.BigEndian.PutUint16(q[0:2], 1) // QTYPE A
	binary.BigEndian.PutUint16(q[2:4], 1) // QCLASS IN
	return append(b, q...)
}

// Dial dials addr ("host:port") through the tunnel. The destination is
// bypassed (direct dial) when geo bypass is on and the host is Iranian
// (.ir domain or Iranian IP) or matches a user bypass entry.
// This is used by the SOCKS server and the netstack forwarder.
// bypassDirectDialTimeout caps one direct (geo-bypassed) dial
// attempt. a bypassed destination whose direct path is
// broken (e.g. an Iranian IPv6 range the phone's direct IPv6
// cannot reach) used to hang the SOCKS dial for the full 60s
// context and pile up streams on every retry. With a short
// direct attempt the dial falls back to the tunnel quickly
// instead of timing out.
const bypassDirectDialTimeout = 5 * time.Second

func (t *Tunnel) Dial(ctx context.Context, network, addr string) (net.Conn, error) {
	t.mu.Lock()
	client := t.client
	geoOn := t.geoOn
	bypass := t.bypass
	t.mu.Unlock()
	if client == nil {
		return nil, errors.New("tunnel not started")
	}
	host, _, err := net.SplitHostPort(addr)
	if err != nil {
		// (1.0.5-beta5, M1): never return the SplitHostPort error
		// itself — it embeds the requested address ("address
		// <addr>: missing port in address") and recordDialError
		// would store it. A fixed string carries the same meaning.
		return nil, errors.New("soar: bad address")
	}
	bypassFailed := false
	if t.shouldBypass(host, geoOn, bypass) {
		// geo-bypassed dials go direct first, but a
		// direct path that is broken must NOT hang the dial for
		// the whole SOCKS timeout and pile up streams. Try
		// direct with a short timeout; on failure fall back to
		// the tunnel so the destination still connects.
		directCtx, cancel := context.WithTimeout(ctx, bypassDirectDialTimeout)
		// Windows VPN mode: pin the direct dial to the physical
		// interface so it cannot loop into Wintun; the anti-rebind
		// Control below chains after the physical one.
		d := physicalDialer(0)
		if _, err := netip.ParseAddr(strings.Trim(host, "[]")); err != nil {
			// Hostname bypass: the system resolver must not
			// rebind it onto the phone LAN/loopback. Control
			// sees the resolved IP before connect; reject
			// non-global answers. An explicit private-IP
			// bypass rule (IP literal above) stays allowed.
			physical := d.Control
			d.Control = func(network, address string, c syscall.RawConn) error {
				if physical != nil {
					if err := physical(network, address, c); err != nil {
						return err
					}
				}
				h, _, err := net.SplitHostPort(address)
				if err != nil {
					return errors.New("bypass: bad resolved address")
				}
				a, err := netip.ParseAddr(h)
				if err != nil || !isGlobalAddr(a) {
					return errors.New("bypass: non-global resolved address")
				}
				return nil
			}
		}
		conn, derr := d.DialContext(directCtx, network, addr)
		cancel()
		if derr == nil {
			return conn, nil
		}
		// (1.0.5-beta5, M3): log only the error kind, never the
		// error itself — derr is a *net.OpError shaped "dial tcp
		// <dst-ip>:<port>: connect:...", so %v would put the
		// bypassed destination in the log on every fallback.
		log.Printf("event=bypass_fallback direct_err_kind=%s", dialErrKind(derr))
		bypassFailed = true
		// Fall through to the tunnel dial below.
	}
	if bypassFailed {
		// A geo-bypassed destination whose direct path failed
		// falls back to the Unbar tunnel, as before Psiphon —
		// never out through Psiphon: it was meant to stay off
		// the foreign exit entirely. Marked as a fallback so a
		// Psiphon toggle/country change, which does not move
		// its path, does not cut it (cutAppStreamsForPsiphonChange
		// cuts only *countingConn / *psiphonConn).
		conn, err := t.dialInternal(ctx, network, addr)
		if err != nil {
			return nil, err
		}
		return &bypassFallbackConn{Conn: conn}, nil
	}
	// (2026-12-04, IPv6): an IPv6 destination while the IPv6 check
	// says the server has no IPv6 egress fails at once, so the app
	// falls back to IPv4 instead of waiting on a stream the server
	// will refuse. Unknown (check still running) still tries.
	// (1.1.0) Same while Psiphon is on: its exit is IPv4-only, so
	// an IPv6 dial through it only hangs/refuses (beta6 phone log
	// 2026-12-28, data stuck). Geo-bypassed destinations above
	// already went direct (or fell back to the tunnel) and never
	// reach here.
	if isIPv6Literal(host) && (t.ipv6State.Load() == ipv6StateNo || t.psiphonEnabled()) {
		return nil, errIPv6Unavailable
	}
	// (1.1.0) Psiphon on: app traffic exits through Psiphon from
	// the chosen country. Fail-closed while Psiphon is not up yet
	// (dialPsiphon errors) — never leak out through Unbar alone.
	// Geo-bypassed destinations above still go direct.
	// Private/special IPv4 literals are refused locally, Psiphon
	// on or off: a Psiphon exit abroad cannot reach them, and
	// with Psiphon off the Unbar server would dial them from ITS
	// network (SSRF into the server's LAN) while the phone's own
	// LAN stays unreachable either way. Not dialled direct:
	// that would let a DNS answer rebind apps onto the phone's
	// LAN/loopback (see nonGlobalPrefixes). User bypass rules
	// ran above, so a LAN range the user explicitly bypassed
	// still goes direct; the TUN bridge's own 10.0.0.x
	// addressing never reaches Dial.
	if psiphonLocalOnlyAddr(host) {
		return nil, errPsiphonLocalDest
	}
	if t.psiphonEnabled() {
		return t.dialPsiphon(ctx, network, addr)
	}
	return t.dialTunnel(ctx, client, network, addr)
}

// bypassFallbackConn is a geo-bypassed destination's tunnel
// fallback stream (see Dial). Its own type keeps it out of the
// Psiphon-change cut; Unwrap and the half-close methods keep every
// wrapper-walking helper (ack signal, uplink queue, CloseWrite)
// working through it.
type bypassFallbackConn struct{ net.Conn }

func (c *bypassFallbackConn) Unwrap() net.Conn  { return c.Conn }
func (c *bypassFallbackConn) CloseWrite() error { return closeWriteErr(c.Conn) }
func (c *bypassFallbackConn) CloseRead() error  { return closeReadErr(c.Conn) }

// dialInternal dials straight into the DNS tunnel for the core's own
// traffic (probe, IP/country lookups, DoH, subscription fetch, and
// Psiphon's upstream connections): never through Psiphon, never
// geo-bypassed direct. This is what keeps Psiphon's server
// connections inside the Unbar tunnel without looping.
func (t *Tunnel) dialInternal(ctx context.Context, network, addr string) (net.Conn, error) {
	host, _, err := net.SplitHostPort(addr)
	if err != nil {
		return nil, errors.New("soar: bad address")
	}
	// Private/special literals and localhost names are refused
	// here too, not only on the app path: internal callers dial
	// hosts taken from subscription/geo/DoH/Psiphon data, and a
	// private literal would make the Unbar server dial its own
	// LAN/loopback (SSRF) — never a legitimate internal target,
	// which is always a public endpoint or a hostname.
	if psiphonLocalOnlyAddr(host) {
		return nil, errPsiphonLocalDest
	}
	t.mu.Lock()
	client := t.client
	t.mu.Unlock()
	if client == nil {
		return nil, errors.New("tunnel not started")
	}
	if isIPv6Literal(host) && t.ipv6State.Load() == ipv6StateNo {
		return nil, errIPv6Unavailable
	}
	return t.dialTunnel(ctx, client, network, addr)
}

// dialTunnel opens a stream to addr through the tunnel, never direct
// (no geo bypass). Dial's tunnel half; the IPv6 check uses it directly
// so its verdict is always about the tunnel.
func (t *Tunnel) dialTunnel(ctx context.Context, client *soar.Client, network, addr string) (net.Conn, error) {
	// Bound concurrent stream starts: acquire a startup
	// slot before opening the stream. Direct (bypassed) dials never
	// touch the tunnel, so they take no slot.
	//
	// DIAGNOSTIC (1.0.14, D4): log around client.DialContext().
	// The tunnel client's DialContext returns after queueing the destination
	// preface, it does NOT wait for the server's OPENED — so the
	// event is named `stream_allocated` (the stream exists; the
	// destination is not yet confirmed open).
	// The dialTimingConn below also logs the time of the first
	// Read()/Write() and the block duration of each first/slow
	// Read/Write, so the next test shows whether the stall is in
	// the dial, in the first byte, or in a later transfer.
	release, err := t.acquireStartupSlot(ctx)
	if err != nil {
		return nil, err
	}
	dialID := streamAllocSeq.Add(1)
	dialStart := time.Now()
	// (1.0.7, M8) The D4 lines are logged only with the connection
	// trace on (connOpLogEnabled, SetConnTrace), like D3 and the D2
	// socksLog lines.
	diag := connOpLogEnabled.Load()
	if diag {
		log.Printf("event=stream_allocated dial_id=%d phase=dial_start", dialID)
	}
	conn, err := client.DialContext(ctx, network, addr)
	dialMs := time.Since(dialStart).Milliseconds()
	if err != nil {
		release()
		if diag {
			log.Printf("event=stream_allocated dial_id=%d phase=dial_return dial_ms=%d err=%v", dialID, dialMs, err)
		}
		return nil, err
	}
	if diag {
		log.Printf("event=stream_allocated dial_id=%d phase=dial_return dial_ms=%d err=<nil>", dialID, dialMs)
	}
	timed := newDialTimingConn(conn, dialID, dialStart)
	// (1.0.7, M6) SetBandwidthLimit replaces t.limiter under t.mu:
	// read it under t.mu too (was an unlocked read, a data race).
	t.mu.Lock()
	lim := t.limiter
	t.mu.Unlock()
	t.openStreams.Add(1)
	return &countingConn{Conn: newStartupConn(timed, release), dialID: dialID, up: &t.up, down: &t.down, limiter: lim, onClose: func() { t.openStreams.Add(-1) }}, nil
}

// streamAllocSeq numbers stream_allocated diagnostics so concurrent
// dials to the same destination can be told apart in the log.
var streamAllocSeq atomic.Int64

// dialTimingSlowMs is the block-duration threshold above which every
// Read/Write on a tunnel connection is logged (1.0.14, D4). The
// first Read and first Write are always logged; logging EVERY
// Read/Write at line rate would flood the log, so later fast
// operations are silent and only stalls surface.
const dialTimingSlowMs = 250

// dialTimingConn wraps a tunnel connection and logs D4 timing: the
// time of the first Read()/Write() (relative to the DialContext
// start) and the block duration of each first/slow Read/Write.
// It sits directly under countingConn. (1.0.4, H7): it deliberately
// keeps no destination — the timing logs must never name one.
type dialTimingConn struct {
	net.Conn
	dialID    int64
	dialStart time.Time
	readOnce  sync.Once
	writeOnce sync.Once
}

func newDialTimingConn(c net.Conn, dialID int64, dialStart time.Time) *dialTimingConn {
	return &dialTimingConn{Conn: c, dialID: dialID, dialStart: dialStart}
}

// Unwrap returns the wrapped connection, so the SOCKS
// pipe watchdog can reach the Soar stream's AckedBytes (see ackedBytesOf).
func (c *dialTimingConn) Unwrap() net.Conn { return c.Conn }

// CloseWrite/CloseRead half-close the wrapped connection. The
// embedded net.Conn does not promote them (they are not in the
// interface), so without these the pipe's half-close was silently
// lost at the outermost wrapper and the peer never saw FIN until
// the full close.
func (c *dialTimingConn) CloseWrite() error { return closeWriteErr(c.Conn) }
func (c *dialTimingConn) CloseRead() error  { return closeReadErr(c.Conn) }

func (c *dialTimingConn) Read(b []byte) (int, error) {
	if !connOpLogEnabled.Load() { // (1.0.7, M8) D4 off with diagnostics off
		return c.Conn.Read(b)
	}
	start := time.Now()
	n, err := c.Conn.Read(b)
	blockMs := time.Since(start).Milliseconds()
	first := false
	c.readOnce.Do(func() {
		first = true
		log.Printf("event=stream_allocated dial_id=%d phase=first_read first_read_ms=%d read_block_ms=%d n=%d err=%v", c.dialID, start.Sub(c.dialStart).Milliseconds(), blockMs, n, err)
	})
	if !first && blockMs > dialTimingSlowMs {
		log.Printf("event=stream_allocated dial_id=%d phase=read_slow read_block_ms=%d n=%d err=%v", c.dialID, blockMs, n, err)
	}
	return n, err
}

func (c *dialTimingConn) Write(b []byte) (int, error) {
	if !connOpLogEnabled.Load() { // (1.0.7, M8) D4 off with diagnostics off
		return c.Conn.Write(b)
	}
	start := time.Now()
	n, err := c.Conn.Write(b)
	blockMs := time.Since(start).Milliseconds()
	first := false
	c.writeOnce.Do(func() {
		first = true
		log.Printf("event=stream_allocated dial_id=%d phase=first_write first_write_ms=%d write_block_ms=%d n=%d err=%v", c.dialID, start.Sub(c.dialStart).Milliseconds(), blockMs, n, err)
	})
	if !first && blockMs > dialTimingSlowMs {
		log.Printf("event=stream_allocated dial_id=%d phase=write_slow write_block_ms=%d n=%d err=%v", c.dialID, blockMs, n, err)
	}
	return n, err
}

// maxStartupStreams is the bound on concurrent stream startups
// (1.0.11, raised to 16 in 1.0.46). Four slots starved apps that
// open many connections at once: with a slow tunnel each stream
// held its slot the full 5 s, so only ~4 streams started at a
// time and the rest queued up to the 30 s acquire timeout.
// Sixteen slots let a burst (e.g. Telegram opening many chats)
// proceed while still bounding the pile-up.
const maxStartupStreams = 16

// startupSlotAcquireTimeout bounds the wait for a startup slot. If
// acquiring takes longer than this, the dial proceeds anyway (with a
// no-op release) rather than failing the connection — a stuck slot
// must never wedge the app.
const startupSlotAcquireTimeout = 30 * time.Second

// startupSlotMaxHold is the longest a stream may hold a startup slot:
// the slot is released on the first response, on close, or when this
// timer fires — whichever comes first. A var (not a const) so tests
// can shorten it.
var startupSlotMaxHold = 5 * time.Second

// acquireStartupSlot takes one startup slot, returning a release func
// that frees it exactly once (sync.Once). The caller must call the
// release, or hand it to newStartupConn, which calls it on first
// read / close / timeout.
//
// (1.0.7, M1) It also gives up when ctx is done (the dial's session
// closed) or the tunnel is stopped, instead of waiting up to
// startupSlotAcquireTimeout and then dialling with a dead context.
func (t *Tunnel) acquireStartupSlot(ctx context.Context) (func(), error) {
	timer := time.NewTimer(startupSlotAcquireTimeout)
	defer timer.Stop()
	select {
	case t.startupSem <- struct{}{}:
	case <-ctx.Done():
		return nil, ctx.Err()
	case <-t.stopCh:
		return nil, errTunnelStopped
	case <-timer.C:
		// Timed out waiting: proceed anyway with a no-op release.
		return func() {}, nil
	}
	var once sync.Once
	return func() {
		once.Do(func() { <-t.startupSem })
	}, nil
}

// errTunnelStopped (1.0.7, M1) is returned by a dial that was waiting
// for a startup slot when the tunnel stopped.
var errTunnelStopped = errors.New("tunnel stopped")

// startupConn wraps a tunnel connection and releases its startup slot
// when the stream's startup phase ends: on the first successful Read
// (the first response arrived), on Close, or after
// startupSlotMaxHold — whichever comes first. Established streams
// hold no slot, so the bound applies to startup only.
type startupConn struct {
	net.Conn
	release func()
	timer   *time.Timer
}

func newStartupConn(c net.Conn, release func()) *startupConn {
	sc := &startupConn{Conn: c, release: release}
	sc.timer = time.AfterFunc(startupSlotMaxHold, release)
	return sc
}

// Unwrap returns the wrapped connection, so the SOCKS
// pipe watchdog can reach the Soar stream's AckedBytes (see ackedBytesOf).
func (c *startupConn) Unwrap() net.Conn { return c.Conn }

// CloseWrite/CloseRead half-close the wrapped connection (see
// dialTimingConn). A half-close does not end the startup phase —
// the first response is still awaited — so the slot is not released.
func (c *startupConn) CloseWrite() error { return closeWriteErr(c.Conn) }
func (c *startupConn) CloseRead() error  { return closeReadErr(c.Conn) }

func (c *startupConn) Read(b []byte) (int, error) {
	n, err := c.Conn.Read(b)
	if n > 0 {
		c.release()
		c.timer.Stop()
	}
	return n, err
}

func (c *startupConn) Close() error {
	c.release()
	c.timer.Stop()
	return c.Conn.Close()
}

// userBypassMatch reports whether host matches a user bypass entry
// (the entry itself or a subdomain of it).
func userBypassMatch(host string, bypass []string) bool {
	h := strings.TrimSuffix(strings.ToLower(strings.Trim(host, "[]")), ".")
	for _, b := range bypass {
		b = normalizeBypassEntry(b)
		if b == "" {
			continue
		}
		// Windows custom lists also carry IP and CIDR entries.
		if prefix, err := netip.ParsePrefix(b); err == nil {
			if ip, err := netip.ParseAddr(h); err == nil && prefix.Contains(ip.Unmap()) {
				return true
			}
			continue
		}
		if h == b || strings.HasSuffix(h, "."+b) {
			return true
		}
	}
	return false
}

// shouldBypass reports whether host routes directly instead of through the
// tunnel: .ir domains, Iranian IPs, or a user bypass entry. An IP a
// user-bypass domain resolved to (learned from its DNS answer) also
// routes direct, geo on or off — in VPN mode the connect carries only
// the IP, so without the learned entry the domain rule never fired.
func (t *Tunnel) shouldBypass(host string, geoOn bool, bypass []string) bool {
	if userBypassMatch(host, bypass) {
		return true
	}
	if t.geo != nil {
		if ip, err := netip.ParseAddr(strings.Trim(host, "[]")); err == nil &&
			t.geo.isUserLearned(ip) {
			return true
		}
	}
	if !geoOn || t.geo == nil {
		return false
	}
	return t.geo.isIranian(host)
}

// learnBypassFromDNS is the one place both data planes teach the
// bypass rules from a DNS answer: the SOCKS resolveDNS path (Android
// VPN + SOCKS mode) and the TUN answerDNS path (iOS) both call it
// with every upstream/cache answer, so an Iranian or user-bypass
// domain's IPs are learned identically everywhere. (The SOCKS path
// never learned at all before, and user-bypass domains were learned
// nowhere.)
func (t *Tunnel) learnBypassFromDNS(query, resp []byte) {
	if t == nil || resp == nil {
		return
	}
	t.mu.Lock()
	geoOn, geo, bypass := t.geoOn, t.geo, t.bypass
	t.mu.Unlock()
	if geo != nil {
		geo.learnFromDNS(query, resp, geoOn, bypass)
	}
}

// AttachTun hands the TUN file descriptor to the core. The core runs the
// netstack on it and proxies TCP through the tunnel. Call after Start.
func (t *Tunnel) AttachTun(fd int) error {
	t.mu.Lock()
	defer t.mu.Unlock()
	if t.client == nil {
		return errors.New("tunnel not started")
	}
	if t.tun != nil {
		return errors.New("TUN already attached")
	}
	tun, err := newTunDevice(fd, t)
	if err != nil {
		return err
	}
	t.tun = tun
	return nil
}

// DetachTun stops the netstack. The tunnel client keeps running.
// (1.0.13, B3): the tun pointer is grabbed under t.mu and closed
// AFTER releasing the lock, so no long socket close runs under the
// global Tunnel.mu — same pattern as Stop().
func (t *Tunnel) DetachTun() error {
	t.mu.Lock()
	tun := t.tun
	t.tun = nil
	t.mu.Unlock()
	if tun == nil {
		return nil
	}
	return tun.close()
}

// StartSocks starts a local SOCKS5 proxy on 127.0.0.1:port that dials
// through the tunnel. username/password protect the LOCAL proxy; empty
// means no authentication.
// (1.0.4, M1): a password without a username is rejected — with no
// username the SOCKS handshake offers no-auth and the password would
// silently never be checked, so a user who set only a password would
// believe the proxy is protected when it is open to any local app.
// The reverse half pair is rejected too: a username with an empty
// password is auth anyone can pass (and many clients cannot send an
// empty password at all), so it must never look protected either.
func (t *Tunnel) StartSocks(port int, username, password string) error {
	return t.StartSocksOn("127.0.0.1", port, username, password, false, username != "")
}

// StartSocksOn starts the SOCKS5 proxy on host:port. host must be a
// loopback address ("127.0.0.1", "::1", "localhost") or "" (all
// interfaces); lan=true requires host "" and binds 0.0.0.0 so other
// devices on the local network can use the proxy, and UDP ASSOCIATE
// binds the address each client reached us on. auth says whether the
// shared proxy username/password is required: true means the
// credentials must be present (an error otherwise); false means the
// proxy runs without authentication — including in LAN mode, where
// it is then open to the whole local network (only ever by an
// explicit client choice; the control API only accepts auth:false
// when the client says so explicitly).
func (t *Tunnel) StartSocksOn(host string, port int, username, password string, lan bool, auth bool) error {
	if (username == "") != (password == "") {
		return errors.New("SOCKS needs both a username and a password, or neither")
	}
	if auth && (username == "" || password == "") {
		return errors.New("proxy authentication requires credentials")
	}
	switch host {
	case "", "127.0.0.1", "::1", "localhost":
	default:
		return errors.New("proxy bind host must be 127.0.0.1 or empty (all interfaces)")
	}
	if lan && host != "" {
		return errors.New("LAN mode binds all interfaces (empty host)")
	}
	if !lan && host == "" {
		return errors.New("loopback mode needs a loopback host")
	}
	t.mu.Lock()
	defer t.mu.Unlock()
	if t.client == nil {
		return errors.New("tunnel not started")
	}
	if t.socksOn {
		return errors.New("SOCKS proxy already running")
	}
	s, err := newSocksServerOn(host, port, username, password, t, auth, func(s *socksServer) {
		s.lanListen = lan
	})
	if err != nil {
		return err
	}
	t.socks = s
	t.socksOn = true
	return nil
}

// StopSocks stops the SOCKS5 proxy.
// (1.0.13, B1): the socks pointer is grabbed under t.mu and closed
// AFTER releasing the lock. The old code held t.mu for the whole
// socks.close(), which blocks in wg.Wait() — so bridge.stop() could
// never reach the non-blocking Tunnel.Stop() below, and Disconnect
// hung on "Disconnecting..." whenever a handler was stuck.
func (t *Tunnel) StopSocks() error {
	t.mu.Lock()
	s := t.socks
	t.socks = nil
	t.socksOn = false
	t.mu.Unlock()

	if s == nil {
		return nil
	}
	return s.close()
}

// StartHTTPProxy starts a local HTTP proxy on 127.0.0.1:port that
// dials through the tunnel (CONNECT + plain HTTP). username/password
// are the SAME credentials as the SOCKS proxy (decision 13: one
// user-chosen persistent username + password, never empty, shared by
// SOCKS 1080 + HTTP 8080); empty means no authentication.
// (1.0.4, M1): a password without a username is rejected, like
// StartSocks — with no username there is nothing to check the
// password against, so the proxy would be open while looking
// protected.
func (t *Tunnel) StartHTTPProxy(port int, username, password string) error {
	return t.StartHTTPProxyOn("127.0.0.1", port, username, password, false, username != "")
}

// StartHTTPProxyOn starts the HTTP proxy on host:port. Same host/lan
// contract as StartSocksOn: loopback host for loopback mode, empty
// host for LAN mode (binds 0.0.0.0); auth says whether the shared
// proxy username/password is required (see StartSocksOn).
func (t *Tunnel) StartHTTPProxyOn(host string, port int, username, password string, lan bool, auth bool) error {
	if password != "" && username == "" {
		return errors.New("HTTP proxy password requires a username")
	}
	if auth && (username == "" || password == "") {
		return errors.New("proxy authentication requires credentials")
	}
	switch host {
	case "", "127.0.0.1", "::1", "localhost":
	default:
		return errors.New("proxy bind host must be 127.0.0.1 or empty (all interfaces)")
	}
	if lan && host != "" {
		return errors.New("LAN mode binds all interfaces (empty host)")
	}
	if !lan && host == "" {
		return errors.New("loopback mode needs a loopback host")
	}
	t.mu.Lock()
	defer t.mu.Unlock()
	if t.client == nil {
		return errors.New("tunnel not started")
	}
	if t.httpProxyOn {
		return errors.New("HTTP proxy already running")
	}
	s, err := newHTTPProxyServerOn(host, port, username, password, t, lan, auth)
	if err != nil {
		return err
	}
	t.httpProxy = s
	t.httpProxyOn = true
	return nil
}

// StopHTTPProxy stops the HTTP proxy. Same lock discipline as
// StopSocks (1.0.13, B1): the pointer is grabbed under t.mu and
// closed AFTER releasing the lock, so a blocking close() can never
// freeze the UI or the disconnect flow.
func (t *Tunnel) StopHTTPProxy() error {
	t.mu.Lock()
	s := t.httpProxy
	t.httpProxy = nil
	t.httpProxyOn = false
	t.mu.Unlock()

	if s == nil {
		return nil
	}
	return s.close()
}

// SetBandwidthLimit sets up/down caps in bytes per second (0 = unlimited).
func (t *Tunnel) SetBandwidthLimit(upBytesPerSec, downBytesPerSec int64) {
	t.mu.Lock()
	defer t.mu.Unlock()
	t.limiter = newLimiter(upBytesPerSec, downBytesPerSec)
	// (1.0.14 A2) wire the tunnel stop signal into the limiter so a
	// wait() stuck on a refill returns promptly on Stop().
	t.limiter.stopCh = t.stopCh
}

// SetDiagnosticLogging enables or disables diagnostic logging that
// names destinations (1.0.4, H7). Off by default: the unconditional
// Go log lines never carry a destination, and recordDialError keeps
// only a fixed error kind. The app calls this from its Diagnostic logs
// setting before connecting; turning it on is what makes dial-error
// entries in Stats() carry the destination again.
//
// (Windows 1.0.8-beta3) The per-connection trace (D2 socksLog, D3
// logConnOp, D4 stream_allocated) no longer follows this switch. On
// Android those lines go to logcat only (there is no Go→LogStore
// bridge); on Windows the app forwards the core's stderr into its
// in-app log, so the switch turned on ~6 lines per connection plus
// every slow tunnel read — a dozen lines a second while browsing —
// that Android's in-app log never shows. The trace is now its own
// developer switch (SetConnTrace; unbar-core: UNBAR_CONN_TRACE=1).
// Unconditional lines (warnings, errors, lifecycle) are unchanged.
func (t *Tunnel) SetDiagnosticLogging(enabled bool) {
	t.diagnosticLogs.Store(enabled)
}

// SetConnTrace turns the per-connection trace (D2/D3/D4) on or off,
// package-wide (logConnOp and socksLog have no tunnel). Off by default.
func SetConnTrace(enabled bool) {
	connOpLogEnabled.Store(enabled)
}

// ConnTraceEnabled reports whether the per-connection trace is on.
func ConnTraceEnabled() bool {
	return connOpLogEnabled.Load()
}

// SetScreenOn tells the core whether the phone's screen is on
// (1.0.5-beta4, battery). With the screen off the background resolver
// probe runs every 2 min instead of 30s, over UDP only. (1.1.0) It
// also forwards to the Soar client: a truly idle session's slow
// poll gap may then grow to 30s instead of 10s. Busy sessions
// (an upload, open streams) never arm that gap, so traffic is
// never slowed. The default is on, so a host that never calls
// this keeps the screen-on behaviour. Safe to call at any time,
// before or after Start.
func (t *Tunnel) SetScreenOn(on bool) {
	t.screenOff.Store(!on)
	t.mu.Lock()
	client := t.client
	t.mu.Unlock()
	if client != nil {
		client.SetScreenOn(on)
	}
}

// SetGeoBypass enables or disables bypassing Iranian domains and IPs.
func (t *Tunnel) SetGeoBypass(enabled bool) {
	t.mu.Lock()
	t.geoOn = enabled
	t.mu.Unlock()
	// (1.0.5-beta2; daily refresh in 1.0.6) Turned on while connected:
	// fetch missing or day-old lists (subject to the once-a-day attempt
	// limit in maybeAutoUpdateGeo).
	if enabled {
		t.maybeAutoUpdateGeo()
	}
}

// SetBypassDomains sets additional domains/IPs/CIDRs to bypass.
// Entries may be comma-, semicolon- or newline-separated (the
// Windows UI edits one per line).
func (t *Tunnel) SetBypassDomains(domains string) {
	t.mu.Lock()
	// Windows lists may carry IPs/CIDRs and one entry per line;
	// splitBypassList normalizes and dedupes (Android passes CSV).
	t.bypass = splitBypassList(domains)
	geo := t.geo
	t.mu.Unlock()
	// IPs learned from the old list's domains must not stay direct
	// under the new one.
	if geo != nil {
		geo.clearUserLearned()
	}
}

// normalizeBypassEntry canonicalizes one custom bypass entry:
// trimmed, lower-case, no leading "*." and no trailing dot.
func normalizeBypassEntry(entry string) string {
	e := strings.TrimSpace(strings.ToLower(entry))
	e = strings.TrimPrefix(e, "*.")
	e = strings.TrimSuffix(e, ".")
	return e
}

// splitBypassList splits a user bypass list on commas, semicolons,
// whitespace and newlines (the UI edits one entry per line; older
// callers pass comma-separated), normalizes and dedupes.
func splitBypassList(list string) []string {
	fields := strings.FieldsFunc(list, func(r rune) bool {
		return r == ',' || r == ';' || r == ' ' || r == '\t' || r == '\r' || r == '\n'
	})
	seen := make(map[string]bool, len(fields))
	var out []string
	for _, f := range fields {
		e := normalizeBypassEntry(f)
		if e == "" || seen[e] {
			continue
		}
		seen[e] = true
		out = append(out, e)
	}
	return out
}

// SetPhysicalInterfaceIndex pins the core's own physical sockets
// (resolver traffic, direct bypass dials, probes) to a Windows
// interface index so they cannot loop into Wintun in VPN mode.
// Call before Start; 0 disables pinning (Proxy mode).
func (t *Tunnel) SetPhysicalInterfaceIndex(index int) {
	if index < 0 {
		index = 0
	}
	t.mu.Lock()
	t.physicalInterfaceIndex = index
	t.mu.Unlock()
	setPhysicalInterfaceIndex(index)
}

// StartInternalSocks starts the dedicated loopback SOCKS5 server
// for the Windows VPN bridge (hev) on an ephemeral port with
// per-session credentials and returns the port. Separate from the
// user proxy: never LAN, never the stored proxy password.
func (t *Tunnel) StartInternalSocks(username, password string) (int, error) {
	if username == "" || password == "" {
		return 0, errors.New("internal SOCKS requires credentials")
	}
	t.mu.Lock()
	defer t.mu.Unlock()
	if t.client == nil {
		return 0, errors.New("tunnel not started")
	}
	if t.internalSocks != nil {
		return 0, errors.New("internal SOCKS already running")
	}
	s, err := newSocksServerOn("127.0.0.1", 0, username, password, t, true, nil)
	if err != nil {
		return 0, err
	}
	t.internalSocks = s
	if addr, ok := s.ln.Addr().(*net.TCPAddr); ok {
		return addr.Port, nil
	}
	return 0, errors.New("internal SOCKS bound a non-TCP address")
}

// StopInternalSocks stops the VPN bridge SOCKS server, if running.
func (t *Tunnel) StopInternalSocks() error {
	t.mu.Lock()
	s := t.internalSocks
	t.internalSocks = nil
	t.mu.Unlock()
	if s == nil {
		return nil
	}
	return s.close()
}

// Stop closes everything: TUN, SOCKS proxy and the tunnel client.
//
// Stop must never hold t.mu during a blocking close: with
// ~124 stuck streams, client.Close() blocks, t.mu is held, and every
// other Go call (Stats, Dial, StopSocks) blocks too — freezing the UI
// and the disconnect flow. The pointers are therefore grabbed under
// t.mu, set to nil, and closed AFTER releasing the lock. The client
// close itself runs with a ~2s deadline: if it is still in progress,
// Stop returns anyway and the close finishes in the background —
// disconnect must never wait on it.
func (t *Tunnel) Stop() error {
	t.stopOnce.Do(func() { close(t.stopCh) })
	// (1.1.0) Psiphon stops with the tunnel; its controller and
	// internal upstream SOCKS close before the client does.
	t.stopPsiphon()
	t.stopDoH()
	t.mu.Lock()
	tun := t.tun
	t.tun = nil
	socks := t.socks
	t.socks = nil
	t.socksOn = false
	internalSocks := t.internalSocks
	t.internalSocks = nil
	physicalIndex := t.physicalInterfaceIndex
	t.physicalInterfaceIndex = 0
	share := t.share
	t.share, t.shareAllow = nil, nil
	httpProxy := t.httpProxy
	t.httpProxy = nil
	t.httpProxyOn = false
	client := t.client
	t.client = nil
	t.mu.Unlock()
	var err error
	if share != nil {
		_ = share.close()
	}
	if tun != nil {
		if e := tun.close(); e != nil {
			err = e
		}
	}
	if socks != nil {
		if e := socks.close(); e != nil && err == nil {
			err = e
		}
	}
	if internalSocks != nil {
		if e := internalSocks.close(); e != nil && err == nil {
			err = e
		}
	}
	if physicalIndex != 0 && getPhysicalInterfaceIndex() == physicalIndex {
		setPhysicalInterfaceIndex(0)
	}
	if httpProxy != nil {
		if e := httpProxy.close(); e != nil && err == nil {
			err = e
		}
	}
	if client != nil {
		done := make(chan error, 1)
		go func() { done <- client.Close() }()
		select {
		case e := <-done:
			if e != nil && err == nil {
				err = e
			}
		case <-time.After(2 * time.Second):
			// Close still in progress: return anyway; the
			// background goroutine finishes the cleanup.
		}
	}
	t.state.Store("stopped")
	return err
}

// soarMaxInflight is the tunnel client cap on queries outstanding across
// all paths (1.0.49: 512; 1.0.50: 256). The Soar default is 128 and the
// code cap is 1024. 512 was chosen because the 1.0.48 field test showed
// the upload rate already near the 128 cap at ~700 queries/s, while the
// download stayed poll-limited — but the 1.0.49 field test (2026-11-21,
// the field test (VPN mode) showed 512 collapses the tunnel: good for the first
// ~20 s (Go down ~69 KB/s), then mass consecutive losses (the
// resolver rate-limit signature) suspend paths, cwnd floors to 2.0,
// and Go up/down fall to ~5-13 KB/s with the answer rate at ~115-230/s
// (was ~400/s). 256 is the intermediate step chosen: twice the
// proven 128 ceiling, half the collapsing 512. The busy poll floor
// stays 16. If 256 still collapses, the cap goes back to 128;
// if the rate is pinned at 256 with no throttling, the next step is 512
// only with a congestion-aware (loss-adaptive) cap, not a blind raise.
// 1024 stays unused: ~7,300 queries/s would put ~240/s on each
// resolver (rate-limit risk), saturate the server's per-query crypto
// on a small VPS, and cost phone battery.
const soarMaxInflight = 256

// soarMaxStreams is the tunnel client stream cap. The tunnel client defaults
// to 64 and caps at 256 (maxStreamsCap = maxCtrlQueue/4); Unbar never
// set it, so VPN mode — all device traffic through one tunnel —
// exceeded 64 and every dial failed with a "too many streams" error from the tunnel client
// (1.0.7 log), while SOCKS mode stayed under 64. 256 is the absolute
// max the tunnel client allows; the server has its own cap (default 128), so the
// effective limit is min(client, server).
// Back to 256, with the test server run at -max-streams 256:
// the server resets a stream over its own cap at once, so both sides must
// match (beta44 ran 128 on both).
// 128 again, the stock server's default: field uploads peak
// near 50 streams, so 256 bought no speed, and a client above a stock
// server's cap only gets its extra streams reset.
// 256 again, matching Unbar's servers (-max-streams 256). A
// stock server at 128 no longer costs resets: the tunnel client reads a
// server's cap off its first over-cap refusal and holds new dials for a
// free slot from then on (soar notePeerCapLocked / DialContext).
const soarMaxStreams = 256

// Stage-2 vetting: after stage 1, the scan Soar-vets
// the responders so the scan itself produces a verified list —
// it no longer depends on the tunnel being connected.
// vetTimeout caps the wait for paths to verify; with the full
// responding list (1.0.35, ~1,900 paths) the window is 30s so
// the slow tail gets its chance. The loop returns early only
// when every candidate has verified.
const vetTimeout = 30 * time.Second
const vetPollInterval = 500 * time.Millisecond

// dialErrCap is how many failed SOCKS dials are kept for Stats().
const dialErrCap = 20

// dialError is one failed SOCKS dial, kept so the app can show it in
// View logs (the reason the dial failed: timeout/DNS/refused). With
// diagnostic logging off the message is only a fixed error kind —
// never the destination or the raw error text, which can carry it
// (1.0.5-beta5, M1). With diagnostic logging on it is the destination
// plus the full dial error, as before.
type dialError struct {
	Seq int64  `json:"seq"`
	Msg string `json:"msg"`
}

// dialErrKind classifies a dial failure without naming the
// destination: dial errors embed it ("dial tcp <ip>:<port>:...",
// "address <addr>: missing port in address"), so no caller may log
// or store err.Error() when diagnostic logging is off. Only these
// fixed kinds are ever stored or logged.
func dialErrKind(err error) string {
	if err == nil {
		return "none"
	}
	// Psiphon fail-closed/refused first: fixed kinds, no
	// addresses, so every held dial maps to the same stored
	// string and the app log coalesces the flood.
	if errors.Is(err, errPsiphonNotReady) {
		return "psiphon not connected"
	}
	if errors.Is(err, errPsiphonSwitchCut) {
		return "psiphon switch"
	}
	if errors.Is(err, errPsiphonLocalDest) {
		return "psiphon local dest"
	}
	if errors.Is(err, errPsiphonSocksRefused) {
		return "psiphon socks refused"
	}
	if errors.Is(err, errPsiphonSocksFailed) {
		return "psiphon socks failed"
	}
	if errors.Is(err, errPsiphonDial) {
		return "psiphon error"
	}
	if errors.Is(err, context.Canceled) {
		return "cancelled"
	}
	var addrErr *net.AddrError
	if errors.As(err, &addrErr) {
		return "invalid address"
	}
	if errors.Is(err, errIPv6Unavailable) {
		return "ipv6 unavailable"
	}
	// Pipe teardown errors used to collapse into a useless
	// err_kind=error (128 down + 101 up in one field log), so
	// the log could not tell a normal close from a lost tunnel
	// session. Classify the fixed shapes without ever copying
	// the raw text, which can name the destination.
	msg := err.Error()
	switch {
	case strings.Contains(msg, "no authenticated answers"):
		return "session lost"
	case errors.Is(err, net.ErrClosed) ||
		strings.Contains(msg, "use of closed network connection") ||
		msg == "soar: closed":
		return "closed"
	case errors.Is(err, io.EOF) || errors.Is(err, io.ErrUnexpectedEOF):
		return "eof"
	case errors.Is(err, context.Canceled):
		return "cancelled"
	case errors.Is(err, context.DeadlineExceeded):
		return "timeout"
	case strings.Contains(msg, "connection reset") ||
		strings.Contains(msg, "broken pipe") ||
		strings.Contains(msg, "connection aborted"):
		return "reset"
	case strings.Contains(msg, "connection refused") ||
		strings.Contains(msg, "actively refused"):
		return "refused"
	}
	var ne net.Error
	if errors.As(err, &ne) && ne.Timeout() {
		return "timeout"
	}
	var dnsErr *net.DNSError
	if errors.As(err, &dnsErr) {
		return "dns"
	}
	if errors.Is(err, syscall.ECONNREFUSED) {
		return "refused"
	}
	return "error"
}

// redactedDialError is the message recordDialError stores when
// diagnostic logging is off: a fixed string for the error kind, with
// no host, port or address anywhere in it.
func redactedDialError(err error) string {
	switch dialErrKind(err) {
	case "psiphon not connected":
		// Exact wording the app log coalesces on.
		return "psiphon not connected yet"
	case "psiphon switch":
		return "psiphon switch: in-flight dial cut"
	case "psiphon local dest":
		return "psiphon: private destination refused locally"
	case "psiphon socks refused":
		return "psiphon socks: connect refused" + psiphonPortClassSuffix(err)
	case "psiphon socks failed":
		return "psiphon socks: connect failed" + psiphonPortClassSuffix(err)
	case "psiphon error":
		return "psiphon dial error"
	case "cancelled":
		return "dial cancelled"
	case "invalid address":
		return "invalid address"
	case "ipv6 unavailable":
		return "ipv6 unavailable"
	case "timeout":
		return "dial timeout"
	case "dns":
		return "dns error"
	case "refused":
		return "connection refused"
	case "session lost":
		return "tunnel session lost"
	case "closed":
		return "connection closed"
	case "eof":
		return "connection ended"
	case "reset":
		return "connection reset"
	default:
		return "dial error"
	}
}

// recordDialError remembers one failed SOCKS dial. DIAGNOSTIC:
// the SOCKS handler logs nothing otherwise, so without this the reason
// a dial failed (timeout/DNS/refused) is invisible. One entry per
// failed dial; Stats() exposes the last dialErrCap and the app logs
// each one exactly once in View logs.
// (1.0.4, H7; 1.0.5-beta5, M1): when diagnostic logging is off (the
// default) neither the destination nor the raw error text is stored
// — only the fixed error kind — so the Stats() path can never leak
// visited destinations into the in-app log. err.Error() itself can
// carry the destination (a *net.AddrError, or a *net.OpError from a
// direct dial), so it is never stored with diagnostic logging off.
func (t *Tunnel) recordDialError(addr string, err error) {
	t.dialErrMu.Lock()
	defer t.dialErrMu.Unlock()
	t.dialErrSeq++
	msg := redactedDialError(err)
	if t.diagnosticLogs.Load() {
		msg = addr + ": " + err.Error()
	}
	t.dialErrs = append(t.dialErrs, dialError{Seq: t.dialErrSeq, Msg: msg})
	if len(t.dialErrs) > dialErrCap {
		t.dialErrs = t.dialErrs[len(t.dialErrs)-dialErrCap:]
	}
}

// verifiedResolver is one Soar-verified resolver path for Stats:
// the resolver address plus the tunnel client's own smoothed
// round-trip time for that path, in milliseconds.
type verifiedResolver struct {
	Addr  string `json:"addr"`
	RTTMs int64  `json:"rttMs"`
	// Loss is the share of the resolver's queries lost
	// over the recent outcome window (PathStat.Loss), for quality
	// ranking: a fast path that loses most queries ranks below a
	// slower lossless one. Nil means UNKNOWN — the path had too few
	// outcomes to measure (see lossMinOutcomes in
	// verifiedResolversFrom) — and is omitted on the wire, so the
	// Kotlin side can tell it from a measured clean 0.0, which IS
	// emitted ("loss": 0). Unknown ranks by raw RTT, exactly like
	// beta12. (1.0.5-beta13 review fix B2: a thin-sample loss must
	// not overwrite a live-measured loss on the Kotlin side, and a
	// measured clean 0 must still reset a stored lossy score.)
	Loss *float64 `json:"loss,omitempty"`
	// Transport is which transports carried this resolver:
	// "udp", "tcp" or "udp+tcp". For stage 2 it is the union of the
	// resolver's verified Soar paths (PathStat.Transport); for the
	// stage-1 LastScanResult list it is which probes answered.
	// Omitted when unknown, so older readers see the old shape.
	Transport string `json:"transport,omitempty"`
}

// effectiveRTTMs is the quality score a resolver is ranked by
// the measured RTT divided by the share of queries
// that arrive, RTT/(1-loss) — the expected time per successful
// answer. A 10ms path losing 90% of its queries scores 100ms, below
// a lossless 50ms path, so the seed and the pool rank carriers by
// delivered answers, not raw ping. Loss is clamped to [0, 0.95]: a
// fully-lossy path scores 20x its RTT instead of infinity, and a
// negative loss (never observed) counts as clean. Loss 0 scores
// exactly the RTT, so clean pools rank as before.
func effectiveRTTMs(rttMs int64, loss float64) float64 {
	if loss < 0 {
		loss = 0
	}
	if loss > 0.95 {
		loss = 0.95
	}
	return float64(rttMs) / (1 - loss)
}

// lossMinOutcomes is the minimum number of outcomes (on-time +
// late successes + expiries) a path needs before its Loss is
// trusted for ranking (1.0.5-beta13 review fix B2). A vetting path
// carries only a hello + a few probes, so a 2-outcome 0.5 loss
// would demote a 50ms resolver below a lossless 90ms one on noise
// — and a lucky 0 would erase a live-measured loss on the Kotlin
// side. Below the floor the loss is unknown (nil on the wire),
// and the resolver ranks by raw RTT.
const lossMinOutcomes = 10

// lossValue is the numeric loss for ranking: unknown (nil) counts as
// clean (0), so a path without loss data ranks by raw RTT.
func lossValue(loss *float64) float64 {
	if loss == nil {
		return 0
	}
	return *loss
}

// verifiedResolversFrom derives the Soar-verified resolver list from
// the tunnel client's path stats (stage 2): a path counts only when
// it is Verified (it has carried at least one authenticated answer —
// the handshake proof it carries the tunnel) and not Suspended
// (backed off after a run of losses), AND it has a real measured RTT:
// a path that never produced an on-time or a late answer time (RTT 0)
// is not healthy, however verified it looks on paper — it gave no
// real answer with a real ping to rank by. The exported path snapshot
// does not expose the client's internal consecutive-loss counter,
// so "not suspended" is the closest exported equivalent of the
// client's own healthy verdict (verified, usable, few consecutive
// losses); a path suspended after a loss run is already excluded.
// The address comes from PathStat.Resolver (host:port) and the RTT
// from PathStat.RTT (the client's effective RTT for the path — the
// on-time smoothed RTT, or the late-answer estimate when that is
// slower). Paths with no usable address are skipped.
// The list is ranked by effective RTT (RTT/(1-loss), see
// effectiveRTTMs), not raw ping: a fast lossy resolver ranks below a
// slower lossless one. Loss is only populated with at least
// lossMinOutcomes outcomes (1.0.5-beta13 review fix B2); a thinner
// path ranks by raw RTT (unknown loss, nil on the wire). cap truncates
// it when > 0; cap <= 0 returns
// the whole verified list (1.0.35: the scan's stage-2 vetting returns
// every verified path). Both current callers pass 0. It is never
// nil, so Stats always emits a JSON array.
func verifiedResolversFrom(pathStats []soar.PathStat, cap int) []verifiedResolver {
	verified := []verifiedResolver{}
	index := make(map[string]int, len(pathStats))
	for _, ps := range pathStats {
		if !ps.Verified || ps.Suspended {
			continue
		}
		if ps.Resolver == "" {
			continue
		}
		if ps.RTT <= 0 {
			continue // verified but never answered with a measurable time
		}
		// 1.0.3: one entry per resolver address. With TCP mode on
		// (or auto adding TCP siblings) a resolver has a UDP AND a
		// TCP path; counting both double-counted healthy resolvers
		// and broke vetResolvers' len(verified) >= len(addrs) early
		// exit. Keep the better path's RTT and loss (lowest
		// effective RTT, 1.0.5-beta13 — not the fastest raw ping).
		// The transport field carries which transports verified
		// (union of the resolver's paths: udp, tcp or udp+tcp).
		rtt := ps.RTT.Milliseconds()
		// (1.0.5-beta13 review fix B2) Loss only with enough
		// outcomes; below the floor it is unknown (nil), not 0.
		var loss *float64
		if ps.Succ+ps.Late+ps.Expired >= lossMinOutcomes {
			v := ps.Loss
			loss = &v
		}
		score := effectiveRTTMs(rtt, lossValue(loss))
		if i, dup := index[ps.Resolver]; dup {
			if score < effectiveRTTMs(verified[i].RTTMs, lossValue(verified[i].Loss)) {
				verified[i].RTTMs = rtt
				verified[i].Loss = loss
			}
			verified[i].Transport = mergeTransport(verified[i].Transport, ps.Transport)
			continue
		}
		index[ps.Resolver] = len(verified)
		verified = append(verified, verifiedResolver{Addr: ps.Resolver, RTTMs: rtt, Loss: loss, Transport: mergeTransport("", ps.Transport)})
	}
	sort.Slice(verified, func(i, j int) bool {
		return effectiveRTTMs(verified[i].RTTMs, lossValue(verified[i].Loss)) < effectiveRTTMs(verified[j].RTTMs, lossValue(verified[j].Loss))
	})
	if cap > 0 && len(verified) > cap {
		verified = verified[:cap]
	}
	return verified
}

// liveRTTMs is the current tunnel latency: the median smoothed
// RTT of the live (verified, not suspended) resolver paths, in
// milliseconds, 0 when no path is live yet. The connect-time
// probe value (t.rttMs) alone froze the latency card on one
// number for the whole session; the path RTTs move with every
// answer, so Stats reports this live value whenever it exists.
func liveRTTMs(pathStats []soar.PathStat) int64 {
	var rtts []int64
	for _, ps := range pathStats {
		if !ps.Verified || ps.Suspended || ps.RTT <= 0 {
			continue
		}
		rtts = append(rtts, ps.RTT.Milliseconds())
	}
	if len(rtts) == 0 {
		return 0
	}
	sort.Slice(rtts, func(i, j int) bool { return rtts[i] < rtts[j] })
	return rtts[len(rtts)/2]
}

// Stats returns a JSON string with live counters:
// {"up":bytes, "down":bytes, "rttMs":int, "state":"...","serverIP":"...",
// "serverCountry":"...", "healthyResolvers":int, "totalResolvers":int}.
//
// serverIP is the resolved IP of the tunnel server, empty until resolved.
// serverCountry is its ISO country code ("" until resolved or on failure).
// healthyResolvers is the Soar-VERIFIED count: how many resolver paths
// the tunnel client reports as verified and not suspended (see
// verifiedResolversFrom). A plain-DNS reply alone NEVER counts as
// healthy — stage 1 only proves a resolver answers DNS.
// respondingResolvers is the stage-1 count: how many of the explicit
// resolvers answered a real DNS query on the last probe round.
// verifiedResolvers is the Soar-verified path list (addr + the tunnel
// client's own srtt in ms + recent loss), ranked by effective RTT
// (RTT/(1-loss), 1.0.5-beta13), uncapped — both callers pass cap 0;
// verifiedCount is its length. scanRunning is true while a stage-1
// full scan is in progress. With no client (not connected),
// verifiedResolvers is empty and verifiedCount is 0.
func (t *Tunnel) Stats() string {
	t.mu.Lock()
	serverIP := t.serverIP
	serverCountry := t.serverCountry
	geoError := t.geoError
	totalResolvers := t.resolverTotal
	effectiveMtu := t.mtu
	maxStreams := t.maxStreams
	socks := t.socks
	httpProxy := t.httpProxy
	listWarnings := append([]string{}, t.resolverListWarnings...)
	listDropped := t.resolverListDropped
	scanTransport := normalizeScanTransport(t.scanTransport)
	// DIAGNOSTIC (1.0.14, D1): snapshot the tunnel client pointer
	// under t.mu, then release the lock before calling
	// PathStats()/Established() — never hold t.mu during the call.
	client := t.client
	// DIAGNOSTIC (1.0.14, D5): snapshot the limiter pointer so its
	// current rates can be read (under the limiter's own lock) and
	// reported below.
	limiter := t.limiter
	// (1.0.5-beta53 iOS) DNS queries the TUN stack dropped over its cap.
	tunDev := t.tun
	t.mu.Unlock()
	// Tunnel path health (1.0.14, D1). Nil client (not started) →
	// empty list + not established.
	pathStats := []soar.PathStat{}
	established := false
	// Server liveness (1.0.5, server failover): -1 means "no such event yet" (or no client).
	// serverSilentMs runs from the first query sent since the last authenticated server
	// answer (hellos included, so a server that never answers goes silent too); 0 when idle.
	serverSilentMs, resolverErrAgoMs, clientAgeMs := int64(-1), int64(-1), int64(-1)
	errAnswers := 0
	everAuth := false
	if client != nil {
		snap := t.readSoarSnapshot(client)
		pathStats = snap.paths
		established = snap.established
		lv := snap.liveness
		now := time.Now()
		serverSilentMs, resolverErrAgoMs, clientAgeMs, errAnswers, everAuth = livenessMs(lv, now)
	}
	// Current limit rates (1.0.14, D5): 0/0 means unlimited, so the
	// log proves the limiter's state in every test.
	var upLimit, downLimit int64
	if limiter != nil {
		limiter.mu.Lock()
		upLimit, downLimit = limiter.upRate, limiter.downRate
		limiter.mu.Unlock()
	}
	// True wire payload bytes: upstream bytes the server
	// acknowledged + downstream payload bytes of data answers —
	// what actually crossed the DNS link. The dashboard speeds and
	// session totals derive from these, not from "up"/"down"
	// (countingConn bytes handed to the Soar streams, which inflate
	// under backlog). 0/0 when the client is not started.
	var wireUp, wireDown uint64
	if client != nil {
		wireUp, wireDown = client.WireBytes()
	}
	// Every DNS byte on the network (queries, answers, polls, resends,
	// with IP/UDP headers): the usage cards count these, so they match
	// what the phone's data plan is charged.
	var rawUp, rawDown uint64
	if client != nil {
		rawUp, rawDown = client.RawBytes()
	}
	// Live SOCKS + HTTP proxy connection count (DIAGNOSTIC 1.0.8):
	// each open proxy connection holds one tunnel stream (via
	// Tunnel.Dial), so this is the live stream count to compare
	// against the MaxStreams cap. The Tunnel has at most one SOCKS
	// server and at most one HTTP proxy server at a time (StartSocks
	// / StartHTTPProxy refuse a second), so one read each covers
	// both VPN (internal bridge port) and SOCKS (user port) modes
	// plus the Windows HTTP proxy. Read outside t.mu: the counts
	// are the servers' own locks. Note it is an upper bound on
	// Tunnel streams — a connection still handshaking, or one the
	// geo bypass dialled directly, holds no tunnel stream (yet).
	activeStreams := 0
	if socks != nil {
		activeStreams = socks.activeTCPConns()
	}
	if httpProxy != nil {
		activeStreams += httpProxy.activeConns()
	}
	if open := int(t.openStreams.Load()); open > activeStreams {
		activeStreams = open
	}
	// Pipe byte totals + stall flags (DIAGNOSTIC 1.0.12): how much
	// data actually crossed the SOCKS bridge, and whether either
	// direction has stalled. Read outside t.mu (atomics).
	var socksUp, socksDown int64
	var pipeStallUp, pipeStallDown bool
	// UDP datagrams dropped by the per-session inflight cap.
	var udpDropped int64
	if socks != nil {
		socksUp, socksDown = socks.pipeTotals()
		udpDropped = socks.udpDropped.Load()
		pipeStallUp, pipeStallDown = socks.pipeStall()
	}
	// (1.0.5-beta53 iOS) Plus DNS queries the TUN stack (iOS VPN mode)
	// dropped over its inflight cap (tunDevice.dnsSlots).
	if tunDev != nil {
		udpDropped += tunDev.dnsDropped.Load()
	}
	state, _ := t.state.Load().(string)
	// Stage 2 (Soar vetting): the verified list is derived from the
	// tunnel client's own path stats, never from the stage-1 probe.
	// Uncapped: healthyResolvers is the true live count
	// (item 41) and the sync merges every live verified path into
	// the pool (item 40) — the live client only ever holds a few
	// dozen paths, so the payload stays small.
	verified := verifiedResolversFrom(pathStats, 0)
	// Live latency for the status card (see liveRTTMs); keep
	// t.rttMs current too so the SOCKS pipe grace timeout follows
	// the same live value instead of the connect-time probe.
	rttMs := liveRTTMs(pathStats)
	if rttMs > 0 {
		t.rttMs.Store(rttMs)
	} else {
		rttMs = t.rttMs.Load()
	}
	// healthyResolvers IS the Soar-verified count (hard rule: plain
	// DNS alone never counts as healthy).
	healthyResolvers := len(verified)
	t.healthyResolvers.Store(int32(healthyResolvers))
	// Effective Auto answer size: the largest answer limit a
	// healthy path has accepted (falling back to any verified
	// path); 0 until a path verifies. Settings shows this under
	// the Auto chip so the user sees what Auto measured/set.
	effectiveMaxAnswer := 0
	for _, p := range pathStats {
		if p.Healthy && p.AnswerLimit > effectiveMaxAnswer {
			effectiveMaxAnswer = p.AnswerLimit
		}
	}
	if effectiveMaxAnswer == 0 {
		for _, p := range pathStats {
			if p.Verified && p.AnswerLimit > effectiveMaxAnswer {
				effectiveMaxAnswer = p.AnswerLimit
			}
		}
	}
	// Stage 1 (plain DNS + RTT): how many resolvers have answered
	// so far. Live: incremented as each probe completes,
	// so the UI shows real progress during a scan instead of a
	// stale 0 — probeResults is only written when the whole scan
	// finishes. Responding only — a weak signal.
	respondingResolvers := int(t.respondingResolvers.Load())
	// Snapshot the dial-error ring (DIAGNOSTIC 1.0.7). Copy under the
	// lock so a concurrent recordDialError cannot race the marshal.
	// (1.0.4, H7): entries carry a destination only when diagnostic
	// logging is on — recordDialError strips it otherwise — so
	// Stats() never leaks destinations while it is off.
	t.dialErrMu.Lock()
	dialErrs := make([]dialError, len(t.dialErrs))
	copy(dialErrs, t.dialErrs)
	t.dialErrMu.Unlock()
	// healthyProbeCount is the size of the background probe list
	// (the pool, minus any resolver evicted after 3 missed
	// probes in a row). probeResolvers is the list itself, so
	// the app can drop evicted resolvers from the stored pool.
	t.healthyProbeMu.Lock()
	healthyProbeCount := len(t.healthyProbeList)
	probeResolvers := append([]string{}, t.healthyProbeList...)
	t.healthyProbeMu.Unlock()
	// Stage-2 result of the last full scan: the
	// resolvers the scan itself Soar-vetted, ranked by effective
	// RTT (RTT/(1-loss), 1.0.5-beta13), uncapped — every verified
	// resolver lands in the pool.
	// This is what the scan UI's stage 2 shows
	// and what gets saved to the remembered list — it is
	// independent of whether the tunnel is currently connected,
	// unlike verifiedResolvers (the live client's paths).
	// Never nil, so Stats always emits a JSON array.
	t.probeMu.Lock()
	scanVerified := append([]verifiedResolver{}, t.scanVerified...)
	t.probeMu.Unlock()
	t.mu.Lock()
	networkResolvers := append([]string{}, t.sessionNetworkResolversLocked()...)
	t.mu.Unlock()
	psiphonStats := t.psiphonSnapshot()
	b, _ := json.Marshal(map[string]interface{}{
		"up":   t.up.Load(),
		"down": t.down.Load(),
		// True wire payload bytes; see wireUp/wireDown above.
		"wireUp":             wireUp,
		"wireDown":           wireDown,
		"rawUp":              rawUp,
		"rawDown":            rawDown,
		"rttMs":              rttMs,
		"state":              state,
		"serverIP":           serverIP,
		"serverCountry":      serverCountry,
		"geoError":           geoError,
		"healthyResolvers":   healthyResolvers,
		"effectiveMaxAnswer": effectiveMaxAnswer,
		"effectiveMtu":       effectiveMtu,
		"totalResolvers":     totalResolvers,
		// 1.0.3: what the custom resolver list expansion left out
		// (see CheckResolverList). Empty array / 0 when nothing.
		"resolverListWarnings": listWarnings,
		"resolverListDropped":  listDropped,
		// Two-stage resolver health: stage-1 responders vs
		// stage-2 Soar-verified paths, plus whether a full scan is
		// currently running.
		"respondingResolvers": respondingResolvers,
		"verifiedResolvers":   verified,
		"verifiedCount":       len(verified),
		"scanVerified":        scanVerified,
		"scanVerifiedCount":   len(scanVerified),
		"healthyProbeCount":   healthyProbeCount,
		"probeResolvers":      probeResolvers,
		"scanRunning":         t.scanRunning.Load(),
		"scanPaused":          t.scanPaused.Load(),
		// 1.0.3: the stage-1 scan transport ("udp" | "udp+tcp").
		"scanTransport":   scanTransport,
		"testedResolvers": t.testedResolvers.Load(),
		"scanStage":       t.scanStage.Load(),
		"scanTotal":       t.scanTotal.Load(),
		"scanDone":        t.scanDone.Load(),
		"dialErrors":      dialErrs,
		"activeStreams":   activeStreams,
		"maxStreams":      maxStreams,
		"socksUp":         socksUp,
		"socksDown":       socksDown,
		"pipeStallUp":     pipeStallUp,
		"pipeStallDown":   pipeStallDown,
		"udpDropped":      udpDropped,
		// DIAGNOSTIC (1.0.14, D1): Tunnel resolver-path health
		// (one entry per resolver path) + whether a session with
		// the server is established.
		"pathStats":   pathStats,
		"established": established,
		// Server liveness for the app's automatic server failover.
		"serverSilentMs":   serverSilentMs,
		"serverEverAuth":   everAuth,
		"resolverErrAgoMs": resolverErrAgoMs,
		"errAnswers":       errAnswers,
		"clientAgeMs":      clientAgeMs,
		// DIAGNOSTIC (1.0.14, D5): active bandwidth limits in
		// bytes/s (0 = unlimited).
		"upLimit":   upLimit,
		"downLimit": downLimit,
		// (2026-12-04, IPv6) "ipv6": whether IPv6 works through the
		// tunnel ("ok" | "no" | "unknown" until checked), "ipv6Ok"
		// the same as a bool, "deviceIpv6" whether the phone has an
		// IPv6 route, "ipv6CheckedAt" unix ms of the last verdict.
		"ipv6":          ipv6StateName(t.ipv6State.Load()),
		"ipv6Ok":        t.ipv6Usable(),
		"deviceIpv6":    t.deviceIPv6.Load(),
		"ipv6CheckedAt": t.ipv6CheckedAt.Load(),
		// This session's network DNS servers
		// (SetNetworkResolvers): never to be stored in the pool.
		"networkResolvers": networkResolvers,
		// (1.1.0) Psiphon-in-Unbar state for Settings/Home.
		"psiphonEnabled":         psiphonStats.Enabled,
		"psiphonConnected":       psiphonStats.Connected,
		"psiphonRunning":         psiphonStats.Running,
		"psiphonAttempts":        psiphonStats.Attempts,
		"psiphonLastErr":         psiphonStats.LastErr,
		"psiphonRegion":          psiphonStats.Region,
		"psiphonRegions":         psiphonStats.Regions,
		"psiphonRegionsReported": psiphonStats.RegionsReported,
		"psiphonExitIP":          psiphonStats.ExitIP,
		"psiphonExitCountry":     psiphonStats.ExitCtry,
		"psiphonProgress":        psiphonStats.Progress,
	})
	return string(b)
}

// testHosts is the rotation pool for latency probes. Test() dials a
// different host on each call: dialling the same host every time lets
// the tunnel client serve the second and later probes from cache / a
// reused connection, so the wall-clock time measures a cache hit
// (~1ms) instead of the real tunnel RTT.
var testHosts = []string{
	"example.com:443",
	"example.org:443",
	"example.net:443",
	"cloudflare.com:443",
}

// testHostCounter picks the next probe host (round-robin).
var testHostCounter atomic.Int64

// Test dials a well-known host through the tunnel. It returns "" on
// success, or an error message. The host rotates on every call so
// each probe is a fresh end-to-end measurement.
func (t *Tunnel) Test() string {
	host := testHosts[int(testHostCounter.Add(1)-1)%len(testHosts)]
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	conn, err := t.dialInternal(ctx, "tcp", host)
	if err != nil {
		return err.Error()
	}
	conn.Close()
	return ""
}

// countingConn counts bytes and applies the bandwidth limiter.
// dialID is the D4 stream_allocated id for this connection, so the
// D3 logConnOp lines can be joined with the D4 lines by conn_id.
type countingConn struct {
	net.Conn
	dialID  int64
	up      *atomic.Int64
	down    *atomic.Int64
	limiter *limiter
	// onClose runs once, on the first Close (openStreams accounting).
	onClose   func()
	closeOnce sync.Once
}

// Close closes the stream and runs onClose exactly once, however
// many times the pipes call it.
func (c *countingConn) Close() error {
	err := c.Conn.Close()
	if c.onClose != nil {
		c.closeOnce.Do(c.onClose)
	}
	return err
}

// Unwrap returns the wrapped connection, so the SOCKS
// pipe watchdog can reach the Soar stream's AckedBytes (see ackedBytesOf).
func (c *countingConn) Unwrap() net.Conn { return c.Conn }

// CloseWrite/CloseRead half-close the wrapped connection (see
// dialTimingConn): this is the outermost tunnel wrapper, the one
// the SOCKS pipe and the TUN stack actually hold.
func (c *countingConn) CloseWrite() error { return closeWriteErr(c.Conn) }
func (c *countingConn) CloseRead() error  { return closeReadErr(c.Conn) }

func (c *countingConn) Read(b []byte) (int, error) {
	start := time.Now()
	n, err := c.Conn.Read(b)
	soarDur := time.Since(start)
	var limiterWait time.Duration
	if n > 0 {
		c.down.Add(int64(n))
		if c.limiter != nil {
			waitStart := time.Now()
			if werr := c.limiter.waitDown(n); werr != nil {
				// Tunnel stopped mid-wait: deliver the bytes just
				// read, but report the shutdown so the pipe exits
				// instead of stalling on the next op.
				err = werr
			}
			limiterWait = time.Since(waitStart)
		}
	}
	logConnOp(c.dialID, "read", len(b), limiterWait, soarDur, time.Since(start), n, err)
	return n, err
}

func (c *countingConn) Write(b []byte) (int, error) {
	start := time.Now()
	var limiterWait time.Duration
	if c.limiter != nil {
		waitStart := time.Now()
		if err := c.limiter.waitUp(len(b)); err != nil {
			limiterWait = time.Since(waitStart)
			logConnOp(c.dialID, "write", len(b), limiterWait, 0, time.Since(start), 0, err)
			return 0, err
		}
		limiterWait = time.Since(waitStart)
	}
	writeStart := time.Now()
	n, err := c.Conn.Write(b)
	soarDur := time.Since(writeStart)
	if n > 0 {
		c.up.Add(int64(n))
	}
	logConnOp(c.dialID, "write", len(b), limiterWait, soarDur, time.Since(start), n, err)
	return n, err
}

// livenessMs turns a Soar liveness snapshot into the Stats() millisecond fields:
// how long the server has left the client's queries unanswered (0 while nothing was asked
// since the last authenticated answer: an idle client is not cut off), time since the last
// unauthenticated error answer (-1: none), the client's age, the error-answer count, and
// whether the server ever authenticated an answer.
func livenessMs(lv soar.Liveness, now time.Time) (silent, errAgo, age int64, errAnswers int, everAuth bool) {
	age = now.Sub(lv.Started).Milliseconds()
	if !lv.AskingSince.IsZero() {
		silent = max(0, now.Sub(lv.AskingSince).Milliseconds())
	}
	everAuth = !lv.LastAuth.IsZero()
	errAgo = -1
	if !lv.LastErrAnswer.IsZero() {
		errAgo = max(0, now.Sub(lv.LastErrAnswer).Milliseconds())
	}
	return silent, errAgo, age, lv.ErrAnswers, everAuth
}

// DrainStreamLog (1.0.5-beta38, diagnostics) returns the Soar stream close
// records since the last call, one per line, oldest first: each
// upload-sized (or aborted) stream's age, bytes up/acked/down, the first
// way it began to end (app-close, app-closew, peer-fin, abort:<err>, with
// wd-stall /:wd-trickle /:wd-grace /:up-err /:down-err when the core
// closed it) and how many bytes were unacked then. A final
// "dropped=N" line appears when the bounded buffer overflowed. Empty when
// not connected or nothing ended.
func (t *Tunnel) DrainStreamLog() string {
	t.mu.Lock()
	client := t.client
	t.mu.Unlock()
	if client == nil {
		return ""
	}
	recs, dropped := client.DrainStreamCloses()
	// (1.0.7, H1) Soar appends " dst=<host:port>" to every close record
	// and the app writes these lines to its in-app Logs: destinations
	// stay out of them unless diagnostic logging is on (H7/M1 rule).
	if !t.diagnosticLogs.Load() {
		for i, r := range recs {
			recs[i] = stripDstField(r)
		}
	}
	if dropped > 0 {
		recs = append(recs, fmt.Sprintf("dropped=%d", dropped))
	}
	return strings.Join(recs, "\n")
}

// stripDstField (1.0.7, H1) removes every space-separated "dst=..."
// field from a stream close record, keeping the rest in order.
func stripDstField(rec string) string {
	if !strings.Contains(rec, "dst=") {
		return rec
	}
	f := strings.Fields(rec)
	out := f[:0]
	for _, x := range f {
		if !strings.HasPrefix(x, "dst=") {
			out = append(out, x)
		}
	}
	return strings.Join(out, " ")
}
