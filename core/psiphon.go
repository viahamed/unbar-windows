package core

// Psiphon inside Unbar (1.1.0, Hamed 2026-12-27): when the user turns
// Psiphon on in Settings, app traffic exits through the Psiphon
// network from a chosen country, and Psiphon itself reaches its
// servers ONLY through the Unbar DNS tunnel:
//
//	apps -> Unbar SOCKS/TUN -> Psiphon local SOCKS -> Psiphon server
//	Psiphon server connections -> internal Unbar SOCKS -> DNS tunnel
//
// The chain is wired in the core, not with extra ports in the app:
// Tunnel.Dial (app traffic) dials through Psiphon's local SOCKS when
// Psiphon is enabled, and Psiphon's UpstreamProxyURL points at a
// private internal SOCKS server whose dial function is dialInternal
// (straight into the DNS tunnel, never back through Psiphon, so no
// loop). Fail-closed: while Psiphon is enabled but its tunnel is not
// up yet, app dials fail instead of leaking out through Unbar alone.
// Geo-bypassed (Iranian) destinations keep going direct, as before.
//
// Psiphon core: github.com/Psiphon-Labs/psiphon-tunnel-core (GPL-3.0,
// credited in About). Identity values are the public placeholder
// channel/sponsor IDs open-source embedders ship (Hiddify sing-box
// psiphon outbound defaults; Outline SDK example config), and the
// remote server list URL + signature keys are Psiphon's published
// public values used by those clients. No private config is embedded.

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"net/netip"
	"net/url"
	"os"
	"path/filepath"
	"runtime"
	"sort"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon"
	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon/common/parameters"
	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon/common/protocol"
	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon/common/tactics"
)

const (
	// Public placeholder identity (see file header).
	psiphonPropagationChannelID = "FFFFFFFFFFFFFFFF"
	psiphonSponsorID            = "FFFFFFFFFFFFFFFF"
	// Psiphon's published remote server list and its public
	// signature keys (public halves only; they verify that a server
	// list/entry really came from Psiphon).
	psiphonRemoteServerListURL = "https://s3.amazonaws.com//psiphon/web/mjr4-p23r-puwl/server_list_compressed"
	psiphonRemoteListSigKey    = "MIICIDANBgkqhkiG9w0BAQEFAAOCAg0AMIICCAKCAgEAt7Ls+/39r+T6zNW7GiVpJfzq/xvL9SBH5rIFnk0RXYEYavax3WS6HOD35eTAqn8AniOwiH+DOkvgSKF2caqk/y1dfq47Pdymtwzp9ikpB1C5OfAysXzBiwVJlCdajBKvBZDerV1cMvRzCKvKwRmvDmHgphQQ7WfXIGbRbmmk6opMBh3roE42KcotLFtqp0RRwLtcBRNtCdsrVsjiI1Lqz/lH+T61sGjSjQ3CHMuZYSQJZo/KrvzgQXpkaCTdbObxHqb6/+i1qaVOfEsvjoiyzTxJADvSytVtcTjijhPEV6XskJVHE1Zgl+7rATr/pDQkw6DPCNBS1+Y6fy7GstZALQXwEDN/qhQI9kWkHijT8ns+i1vGg00Mk/6J75arLhqcodWsdeG/M/moWgqQAnlZAGVtJI1OgeF5fsPpXu4kctOfuZlGjVZXQNW34aOzm8r8S0eVZitPlbhcPiR4gT/aSMz/wd8lZlzZYsje/Jr8u/YtlwjjreZrGRmG8KMOzukV3lLmMppXFMvl4bxv6YFEmIuTsOhbLTwFgh7KYNjodLj/LsqRVfwz31PgWQFTEPICV7GCvgVlPRxnofqKSjgTWI4mxDhBpVcATvaoBl1L/6WLbFvBsoAUBItWwctO2xalKxF5szhGm8lccoc5MZr8kfE0uxMgsxz4er68iCID+rsCAQM="
	psiphonServerEntrySigKey   = "sHuUVTWaRyh5pZwy4UguSgkwmBe0EHtJJkoF5WrxmvA="
	// Default exit is Auto/fastest: an empty EgressRegion lets
	// Psiphon pick the fastest exit (Hamed 2026-12-27).
	psiphonDefaultRegion = ""
)

// psiphonTCPProtocols are the TCP-carried tunnel protocols usable
// through the DNS tunnel (see LimitTunnelProtocols in
// runPsiphonOnce). LIGHT-TLS-TLS-SSH is TCP-carried too but
// tunnel-core excludes Light protocols with an upstream proxy
// (TunnelProtocolSupportsUpstreamProxy), so it can never be
// selected in this chain and is not listed.
var psiphonTCPProtocols = []string{
	"SSH", "OSSH", "TLS-OSSH", "SHADOWSOCKS-OSSH",
	"UNFRONTED-MEEK-OSSH", "UNFRONTED-MEEK-HTTPS-OSSH",
	"UNFRONTED-MEEK-SESSION-TICKET-OSSH",
	"FRONTED-MEEK-OSSH", "FRONTED-MEEK-HTTP-OSSH",
}

// Process-global tunnel-core singletons (datastore, notice writer)
// are shared by every Tunnel object in the app process.
var (
	// psiphonControllerSem serializes controller lifecycles across
	// Tunnel objects (capacity 1). A channel rather than a mutex so
	// a waiting run can give up on Stop or a settings change: with
	// a mutex, one slow-to-exit old controller held the next
	// Tunnel's supervisor in an uninterruptible Lock, fail-closed.
	psiphonControllerSem = make(chan struct{}, 1)
	// psiphonNoticeMu guards psiphonNoticeSet: the notice writer
	// is installed once per process, but a failed install is not
	// latched (a sync.Once kept the first error for the process
	// lifetime, failing every later run with notice_writer).
	psiphonNoticeMu  sync.Mutex
	psiphonNoticeSet bool
	// psiphonNoticeHandler is the current run's notice sink, or
	// nil between runs. The sink is a pointer so a finishing run
	// can clear the dispatcher only if it still points at that
	// run (func values are not comparable): a late notice after
	// the controller exits must not resurrect its state during
	// the supervisor's backoff.
	psiphonNoticeHandler atomic.Pointer[psiphonNoticeSink]
)

// psiphonNoticeSink is one controller run's notice handler.
type psiphonNoticeSink struct {
	handle func([]byte)
}

// psiphonDatastoreHeldDir is the data dir whose datastore this
// process holds one reference on for its whole lifetime. Guarded
// by psiphonControllerSem (only runPsiphonOnce touches it).
var psiphonDatastoreHeldDir string

// openPsiphonDataStore / closePsiphonDataStore are vars so tests
// can count opens/closes without a real datastore.
var (
	openPsiphonDataStore  = psiphon.OpenDataStore
	closePsiphonDataStore = psiphon.CloseDataStore
)

// holdPsiphonDataStore opens the datastore for config and keeps
// one process-lifetime reference on it, returning the release for
// this run's own reference. tunnel-core's datastore is
// reference-counted and nested open/close do not block on an
// in-progress ScanServerEntries, while the final close (and the
// next open) waits for every scan — including our async regions
// scan — and reopens the bolt file. On a country switch that
// close+reopen sat between the old controller's exit and the new
// controller's start, inside the fail-closed window, while a
// disconnect/reconnect hid it in the disconnect. Holding one
// reference removes it from the switch path; the datastore is
// the same file either way and the process owns it until exit.
// Caller holds psiphonControllerSem.
func holdPsiphonDataStore(config *psiphon.Config, dataDir string) (func(), error) {
	if psiphonDatastoreHeldDir != "" && psiphonDatastoreHeldDir != dataDir {
		// Data dir moved: drop the held reference so the old
		// datastore really closes before the new one opens.
		closePsiphonDataStore()
		psiphonDatastoreHeldDir = ""
	}
	if err := openPsiphonDataStore(config); err != nil {
		return nil, err
	}
	if psiphonDatastoreHeldDir == "" {
		// This open becomes the held reference; take a second
		// one for this run so its release cannot close the
		// datastore under the next switch.
		if err := openPsiphonDataStore(config); err != nil {
			closePsiphonDataStore()
			return nil, err
		}
		psiphonDatastoreHeldDir = dataDir
	}
	return closePsiphonDataStore, nil
}

// releaseHeldPsiphonDataStore closes the process-lifetime datastore
// reference (see holdPsiphonDataStore) when no controller run is in
// progress. A run in progress (another Tunnel's) keeps it: it is in
// use, and that run's exit path will not need it released.
func releaseHeldPsiphonDataStore() {
	select {
	case psiphonControllerSem <- struct{}{}:
	default:
		return
	}
	defer releasePsiphonController()
	if psiphonDatastoreHeldDir != "" {
		closePsiphonDataStore()
		psiphonDatastoreHeldDir = ""
	}
}

// setPsiphonNoticeHandler points the process-global notice
// dispatcher at this run's handler and returns the sink, so the
// run can clear it on exit with clearPsiphonNoticeHandler.
func setPsiphonNoticeHandler(h func([]byte)) (*psiphonNoticeSink, error) {
	sink := &psiphonNoticeSink{handle: h}
	psiphonNoticeHandler.Store(sink)
	psiphonNoticeMu.Lock()
	defer psiphonNoticeMu.Unlock()
	if psiphonNoticeSet {
		return sink, nil
	}
	if err := installPsiphonNoticeWriter(); err != nil {
		// Not latched: the next run tries again instead of
		// failing notice_writer until the process restarts.
		log.Printf("event=psiphon_notice_writer_failed")
		return sink, err
	}
	psiphonNoticeSet = true
	return sink, nil
}

// installPsiphonNoticeWriter installs the process-global notice
// dispatcher. A var so tests can make it fail.
var installPsiphonNoticeWriter = func() error {
	return psiphon.SetNoticeWriter(
		psiphon.NewNoticeReceiver(func(notice []byte) {
			if s := psiphonNoticeHandler.Load(); s != nil && s.handle != nil {
				s.handle(notice)
			}
		}))
}

// psiphonClientPlatform is tunnel-core's ClientPlatform for this
// build: tactics and server selection are per platform, so the
// Windows/iOS cores must not claim to be Android.
func psiphonClientPlatform() string {
	switch runtime.GOOS {
	case "android":
		return "Android"
	case "ios":
		return "iOS"
	case "windows":
		return "Windows"
	case "darwin":
		return "macOS"
	default:
		return runtime.GOOS
	}
}

// psiphonWaitWarn is how long a run may wait for the previous
// controller to exit before it logs event=psiphon_wait_prev.
var psiphonWaitWarn = 5 * time.Second

// acquirePsiphonController takes psiphonControllerSem, giving up
// (false) when the tunnel stops or wake fires (a settings change
// superseded this run). The caller releases with
// releasePsiphonController.
func (t *Tunnel) acquirePsiphonController(wake <-chan struct{}) bool {
	select {
	case psiphonControllerSem <- struct{}{}:
		return true
	default:
	}
	start := time.Now()
	warn := time.NewTimer(psiphonWaitWarn)
	defer warn.Stop()
	for {
		select {
		case psiphonControllerSem <- struct{}{}:
			if d := time.Since(start); d >= psiphonWaitWarn {
				log.Printf("event=psiphon_wait_prev_done ms=%d", d.Milliseconds())
			}
			return true
		case <-warn.C:
			log.Printf("event=psiphon_wait_prev ms=%d", time.Since(start).Milliseconds())
		case <-t.stopCh:
			return false
		case <-wake:
			return false
		}
	}
}

func releasePsiphonController() { <-psiphonControllerSem }

// clearPsiphonNoticeHandler detaches sink if the dispatcher still
// points at it. A newer run's sink is left alone.
func clearPsiphonNoticeHandler(sink *psiphonNoticeSink) {
	if sink != nil {
		psiphonNoticeHandler.CompareAndSwap(sink, nil)
	}
}

// psiphonState is the live Psiphon controller plus what Stats and the
// dial path need. Guarded by its own mutex; never held across a dial.
type psiphonState struct {
	mu        sync.Mutex
	enabled   bool
	region    string
	dataDir   string
	running   bool
	connected bool
	socksPort int
	// socksUnixPath is Psiphon's local SOCKS Unix socket path for
	// the current run (empty when the run fell back to the loopback
	// TCP port in socksPort; see psiphonSocksUnixPath). Exactly one
	// of the two names the live proxy.
	socksUnixPath string
	regions       []string
	// regionsReported: a regions scan has completed and applied
	// its result (possibly empty) on this Tunnel. Stats carries
	// it so the app can tell "reported empty" (clear the stored
	// country list) from "not reported yet" (keep it).
	regionsReported bool
	exitIP          string
	exitCtry        string
	cancel          context.CancelFunc
	upstream        *socksServer
	generation      int
	attempts        int
	lastErr         string
	// wakeCh is closed (and recreated) whenever wantGen changes,
	// so a supervisor sleeping in backoff retries at once with
	// the new settings instead of after the full backoff.
	wakeCh chan struct{}
	// loopActive: exactly one runPsiphon supervisor loop exists.
	loopActive bool
	// wantGen increments on every restart/stop; a controller run
	// whose wantGen is stale retries at once with the new settings
	// instead of backing off.
	wantGen int
	// runConnected records whether the current controller run
	// reached connected, so the supervisor can reset its backoff
	// after a good run. Reset at every run start: keying this on
	// wantGen instead meant one successful connect reset the
	// backoff for every later failed run under the same settings
	// (wantGen only moves on a settings change), so the backoff
	// never grew again.
	runConnected bool
	// dohEpoch is replaced with a fresh process-unique value
	// (nextDNSEpoch) on every Psiphon settings change and on an
	// Auto reconnect (Tunnels 0->1, where the exit country may
	// silently change). The DoH transport generation and DNS
	// cache namespace are bound to it (doh.go), so answers and
	// pooled connections from the previous exit are never reused
	// for the new one — and never collide with a previous
	// Tunnel's namespace in the process-global cache either.
	dohEpoch int64
	// regionsSeq orders AvailableEgressRegions scans: the
	// datastore scan runs off the notice writer (see
	// handlePsiphonNotice), so an older scan finishing late must
	// not overwrite a newer notice's list.
	regionsSeq int
	// regionsScanning / regionsPending single-flight the
	// datastore regions scan: notices can arrive in bursts (one
	// per establishment round, several per country switch), and
	// each used to spawn its own full unbounded scan. While a
	// scan runs, only the newest request is kept pending and run
	// once after it.
	regionsScanning bool
	regionsPending  *psiphonRegionsRequest
	// exitResolving / exitResolveGen / exitResolveEpoch coalesce
	// the exit-IP trace lookup: at most one resolver per
	// (generation, dohEpoch) pin, so reconnect flaps cannot pile
	// up resolvers racing to overwrite the exit IP.
	exitResolving    bool
	exitResolveGen   int
	exitResolveEpoch int64
	// restartAt is when the running controller was cancelled for
	// a toggle/country change, so the connected notice can log
	// how long the switch actually took (teardown + establish).
	// Cleared on any settings change, when a run ends without
	// connecting, and when the supervisor loop exits, so a later
	// unrelated connect never logs a stale switch_ms.
	restartAt time.Time
	// connectedSince is when the current tunnel came up, so a
	// drop logs how long it lived (beta16 FI: ~3min).
	connectedSince time.Time
	// diag is the current tunnel's safe diagnostic summary for
	// the psiphon_dropped log line: validated protocol and
	// diagnostic ID, byte totals, and allowlist-classified
	// Info/Warning counters. Notice text itself is never
	// stored or logged (it can carry addresses/hosts).
	diag psiphonDiag
	// dialSem caps concurrent dialPsiphon SOCKS handshakes
	// (psiphonDialHandshakeCap); established connections do
	// not hold a slot. Lazily made under mu.
	dialSem chan struct{}
	// dnsDialSem is the separate, small handshake cap for DoH
	// dials (dialPsiphonDNS): DNS must never queue behind the
	// app dials it is trying to resolve. Lazily made under mu.
	dnsDialSem chan struct{}
	// bootstrapping: this run is downloading the server list
	// because the chosen region had no usable entry (see
	// psiphon_bootstrap.go). The regions report is withheld
	// meanwhile (RegionsReported=false in Stats), so the app's
	// dead-region fallback cannot move the user off the chosen
	// country on a stale list that is about to be replaced.
	bootstrapping bool
	// usable is the chosen region's usable entry count at this
	// run's start (after any bootstrap), for progress lines.
	usable int
	// progress is a short human-readable progress line (server
	// list download, still establishing) the app logs on change.
	// Never carries addresses.
	progress string
	// regionsRaw is this generation's last unfiltered
	// AvailableEgressRegions list, re-filtered when tactics
	// restrictions arrive (handlePsiphonSkip).
	regionsRaw []string
}

// psiphonRegionsRequest is one pending AvailableEgressRegions
// scan (see regionsPending).
type psiphonRegionsRequest struct {
	gen     int
	seq     int
	regions []string
}

// psiphonDiag is the safe diagnostic summary of the current
// Psiphon tunnel, built only from validated notice fields and
// allowlist-classified Info/Warning messages (see
// classifyPsiphonInfoWarning). It exists so a drop log can say
// which protocol/server, how much crossed, how many port-forward
// failures preceded it, what kind of operate error ended it and
// how slow the last keepalive probe was — without ever logging
// notice text, which can carry server/app addresses and hosts.
// lastProbeRTTms is -1 until a probe RTT is seen; operateKind is
// "" until an operate tunnel error is classified.
type psiphonDiag struct {
	protocol       string
	diagID         string
	sent           int64
	received       int64
	pfFailures     int
	operateKind    string
	lastProbeRTTms int64
	tunnelFailed   bool
}

func newPsiphonDiag() psiphonDiag {
	return psiphonDiag{lastProbeRTTms: -1}
}

// resetCountersLocked clears the per-tunnel counters/totals,
// keeping the protocol/diagnostic ID identity. Caller holds p.mu.
func (d *psiphonDiag) resetCountersLocked() {
	protocol, diagID := d.protocol, d.diagID
	*d = newPsiphonDiag()
	d.protocol, d.diagID = protocol, diagID
}

// psiphonProtocolSafe keeps a notice protocol only when it is one
// of the TCP protocols this chain can dial; anything else (a
// future protocol, or text that is not a protocol at all) is
// reduced to "other", never logged raw.
func psiphonProtocolSafe(protocol string) string {
	for _, p := range psiphonTCPProtocols {
		if protocol == p {
			return protocol
		}
	}
	return "other"
}

// psiphonDiagIDSafe keeps a diagnostic ID only in tunnel-core's
// exact form: the first 8 base64 characters of the server entry
// tag (TagToDiagnosticID), or its "<unknown>" placeholder. An
// address, hostname or any other string a notice might carry in
// this field is reduced to "" (logged as diag=unknown).
func psiphonDiagIDSafe(id string) string {
	if id == "<unknown>" {
		return ""
	}
	if len(id) != 8 {
		return ""
	}
	for _, r := range id {
		if !(r == '+' || r == '/' ||
			(r >= '0' && r <= '9') || (r >= 'A' && r <= 'Z') || (r >= 'a' && r <= 'z')) {
			return ""
		}
	}
	return id
}

// psiphonNoticeClass is one allowlist-classified Info/Warning
// notice: a fixed kind plus the one safe number/kind extracted
// from it. diagID is the validated diagnostic ID the message
// named ("" when it named none or an invalid one), so a late
// notice from a previous tunnel cannot pollute the current
// tunnel's counters.
type psiphonNoticeClass struct {
	kind        string // pf_failures | probe_rtt | operate_error | tunnel_failed
	diagID      string
	pfFailures  int
	probeRTTms  int64
	operateKind string // timeout | eof | closed | other
}

// classifyPsiphonInfoWarning matches tunnel-core's Info/Warning
// message text against the exact formats this chain cares about
// and extracts only a count, a duration or an error kind. Every
// other message classifies as "" and is dropped. The message
// itself is never returned, stored or logged: the operate-error
// text in particular embeds the underlying error, which can name
// addresses and hosts.
func classifyPsiphonInfoWarning(msg string) psiphonNoticeClass {
	switch {
	case strings.HasPrefix(msg, "port forward failures for "):
		// "port forward failures for %s: %d" (diagnostic ID, total)
		rest := strings.TrimPrefix(msg, "port forward failures for ")
		diag, count, ok := strings.Cut(rest, ": ")
		if !ok {
			return psiphonNoticeClass{}
		}
		n, err := strconv.Atoi(strings.TrimSpace(count))
		if err != nil || n < 0 {
			return psiphonNoticeClass{}
		}
		return psiphonNoticeClass{
			kind: "pf_failures", diagID: psiphonDiagIDSafe(diag), pfFailures: n,
		}
	case strings.HasPrefix(msg, "Probe SSH keep-alive RTT: "):
		// "Probe SSH keep-alive RTT: %s" (a Go duration)
		d, err := time.ParseDuration(strings.TrimSpace(
			strings.TrimPrefix(msg, "Probe SSH keep-alive RTT: ")))
		if err != nil || d < 0 {
			return psiphonNoticeClass{}
		}
		return psiphonNoticeClass{kind: "probe_rtt", probeRTTms: d.Milliseconds()}
	case strings.HasPrefix(msg, "operate tunnel error for "):
		// "operate tunnel error for %s: %s" (diagnostic ID, error)
		rest := strings.TrimPrefix(msg, "operate tunnel error for ")
		diag, errText, ok := strings.Cut(rest, ": ")
		if !ok {
			return psiphonNoticeClass{}
		}
		kind := "other"
		lower := strings.ToLower(errText)
		switch {
		case strings.Contains(lower, "timed out") ||
			strings.Contains(lower, "timeout") ||
			strings.Contains(lower, "deadline exceeded"):
			kind = "timeout"
		case strings.Contains(lower, "eof"):
			kind = "eof"
		case strings.Contains(lower, "closed"):
			kind = "closed"
		}
		return psiphonNoticeClass{
			kind: "operate_error", diagID: psiphonDiagIDSafe(diag), operateKind: kind,
		}
	case strings.HasPrefix(msg, "tunnel failed: "):
		// "tunnel failed: %s" (diagnostic ID)
		diag := strings.TrimSpace(strings.TrimPrefix(msg, "tunnel failed: "))
		return psiphonNoticeClass{
			kind: "tunnel_failed", diagID: psiphonDiagIDSafe(diag),
		}
	}
	return psiphonNoticeClass{}
}

// applyPsiphonNoticeClassLocked folds one classified notice into
// the current tunnel's diagnostics. A notice naming a different
// diagnostic ID than the current tunnel's is a late notice from
// a previous tunnel and is ignored; one naming none (probe RTT)
// or arriving before the identity is known applies. Caller
// holds p.mu.
func (p *psiphonState) applyPsiphonNoticeClassLocked(c psiphonNoticeClass) {
	if c.kind == "" {
		return
	}
	if c.diagID != "" && p.diag.diagID != "" && c.diagID != p.diag.diagID {
		return
	}
	if c.diagID != "" && p.diag.diagID == "" {
		p.diag.diagID = c.diagID
	}
	switch c.kind {
	case "pf_failures":
		if c.pfFailures > p.diag.pfFailures {
			p.diag.pfFailures = c.pfFailures
		}
	case "probe_rtt":
		p.diag.lastProbeRTTms = c.probeRTTms
	case "operate_error":
		p.diag.operateKind = c.operateKind
	case "tunnel_failed":
		p.diag.tunnelFailed = true
	}
}

// psiphonDiagIdentityLocked records a protocol/diagnostic ID
// pair from an ActiveTunnel (authoritative) or ConnectedServer
// notice. A new diagnostic ID is a new tunnel: its counters
// start fresh. Caller holds p.mu.
func (p *psiphonState) psiphonDiagIdentityLocked(protocol, diagID string) {
	diagID = psiphonDiagIDSafe(diagID)
	if diagID != "" && diagID != p.diag.diagID {
		p.diag = newPsiphonDiag()
		p.diag.diagID = diagID
	}
	if protocol != "" {
		p.diag.protocol = psiphonProtocolSafe(protocol)
	}
}

// psiphonDroppedLogLine is the enriched drop line: safe kinds and
// numbers only (see psiphonDiag).
func psiphonDroppedLogLine(region string, uptime time.Duration, d psiphonDiag) string {
	protocol := d.protocol
	if protocol == "" {
		protocol = "unknown"
	}
	diagID := d.diagID
	if diagID == "" {
		diagID = "unknown"
	}
	operateKind := d.operateKind
	if operateKind == "" {
		operateKind = "none"
	}
	return fmt.Sprintf(
		"event=psiphon_dropped region=%s protocol=%s diag=%s uptime_s=%d sent=%d received=%d pf_failures=%d operate_kind=%s last_probe_rtt_ms=%d tunnel_failed=%v",
		psiphonRegionLabel(region), protocol, diagID, int(uptime.Seconds()),
		d.sent, d.received, d.pfFailures, operateKind, d.lastProbeRTTms, d.tunnelFailed)
}

// psiphonKeepaliveParamsLogLine logs the effective SSH keepalive
// parameters of a config (defaults + config values + applied
// tactics), so a drop log shows the gates actually in force
// rather than the ones the config asked for — tactics can
// override them. source is "stored" (after the stored tactics
// record is applied at run start) or "active" (the tunnel is
// up, so handshake tactics have applied too). "" for no config.
func psiphonKeepaliveParamsLogLine(config *psiphon.Config, source string) string {
	if config == nil {
		return ""
	}
	params := config.GetParameters().Get()
	ms := func(name string) int64 { return params.Duration(name).Milliseconds() }
	return fmt.Sprintf(
		"event=psiphon_keepalive_params source=%s latency_multiplier=%.2f probe_timeout_ms=%d probe_inactive_ms=%d periodic_timeout_ms=%d periodic_inactive_ms=%d period_min_ms=%d period_max_ms=%d resume_probe_timeout_ms=%d channel_window=%d",
		source,
		params.Float(parameters.NetworkLatencyMultiplier),
		ms(parameters.SSHKeepAliveProbeTimeout),
		ms(parameters.SSHKeepAliveProbeInactivePeriod),
		ms(parameters.SSHKeepAlivePeriodicTimeout),
		ms(parameters.SSHKeepAlivePeriodicInactivePeriod),
		ms(parameters.SSHKeepAlivePeriodMin),
		ms(parameters.SSHKeepAlivePeriodMax),
		ms(parameters.SSHKeepAliveResumeProbeTimeout),
		params.Int(parameters.SSHChannelWindowSize))
}

// SetPsiphon records the user's Psiphon choice. Call before Start
// (the app does, from Settings) or while connected: turning it on,
// off, or changing the country while the tunnel is up restarts the
// Psiphon controller to match. region is an ISO country code, or
// empty for Auto/fastest; invalid values fall back to Auto. dataDir is the app-private
// directory Psiphon keeps its server list/datastore in.
func (t *Tunnel) SetPsiphon(enabled bool, region, dataDir string) {
	region = normalizePsiphonRegion(region)
	t.mu.Lock()
	if t.psiphon == nil {
		t.psiphon = &psiphonState{wakeCh: make(chan struct{}), dohEpoch: nextDNSEpoch(), diag: newPsiphonDiag()}
	}
	p := t.psiphon
	clientUp := t.client != nil
	t.mu.Unlock()

	p.mu.Lock()
	changed := p.enabled != enabled || p.region != region || p.dataDir != dataDir
	routeChanged := p.enabled != enabled || p.region != region
	p.enabled = enabled
	p.region = region
	p.dataDir = dataDir
	if changed {
		// Any change drops the old exit at once: a region change
		// must not keep dialling (or showing) the previous
		// country's exit while the new controller connects, and
		// the old error belongs to the old settings.
		p.connected = false
		p.runConnected = false
		p.socksPort = 0
		p.socksUnixPath = ""
		p.exitIP = ""
		p.exitCtry = ""
		p.diag = newPsiphonDiag()
		p.connectedSince = time.Time{}
		p.lastErr = ""
		p.progress = ""
		p.bootstrapping = false
		// Regions belong to the old controller/settings: a
		// stale list must not drive dead-region fallback
		// against the new choice.
		p.regions = nil
		p.regionsRaw = nil
		p.regionsReported = false
		if routeChanged {
			// Attempts count per country choice (the log's
			// "attempts=" read as cumulative across countries,
			// 2026-12-28). The app re-bases its pending count
			// when the number drops.
			p.attempts = 0
		}
		// A switch timer from an earlier change is stale now;
		// restartPsiphon re-arms it when it cancels the running
		// controller for this change.
		p.restartAt = time.Time{}
		// Invalidate the old controller atomically with the
		// settings change, under this same mu hold: until
		// restartPsiphon got around to stopPsiphonController,
		// a late notice from the old controller (generation
		// still current) could set connected/socksPort back
		// and dials would exit through the old settings.
		// stopPsiphonController increments again; the values
		// are only ever compared for equality.
		p.generation++
		p.wantGen++
		// New DoH generation: pooled connections and cached
		// answers belong to the old path (doh.go).
		p.dohEpoch = nextDNSEpoch()
		p.wakeLocked()
	}
	p.mu.Unlock()

	if clientUp && changed {
		t.restartPsiphon()
	}
	if clientUp && routeChanged {
		// Established app streams still exit the old way (Unbar
		// alone, or the old Psiphon country): cut them so apps
		// reconnect on the new path. Geo-bypassed direct streams
		// are left alone (see closeAppTCPSessions).
		t.cutAppStreamsForPsiphonChange()
	}
}

// psiphonRegionLabel is the log form: "auto" for Auto/fastest.
func psiphonRegionLabel(region string) string {
	if region == "" {
		return "auto"
	}
	return region
}

func normalizePsiphonRegion(region string) string {
	region = strings.ToUpper(strings.TrimSpace(region))
	if region == "AUTO" {
		return ""
	}
	if len(region) != 2 {
		return psiphonDefaultRegion
	}
	for _, c := range region {
		if c < 'A' || c > 'Z' {
			return psiphonDefaultRegion
		}
	}
	return region
}

// psiphonEnabled reports whether app traffic must go through Psiphon.
func (t *Tunnel) psiphonEnabled() bool {
	t.mu.Lock()
	p := t.psiphon
	t.mu.Unlock()
	if p == nil {
		return false
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	return p.enabled
}

// wakeLocked wakes a supervisor sleeping in backoff. Caller holds
// p.mu. The channel is recreated so the next sleep waits on a
// fresh one.
func (p *psiphonState) wakeLocked() {
	if p.wakeCh != nil {
		close(p.wakeCh)
	}
	p.wakeCh = make(chan struct{})
}

// psiphonMode is the enabled flag, region and DoH epoch read
// together, for callers that must key behaviour on all three (the
// DNS cache namespace and transport generation in doh.go: an
// answer fetched through one exit must not be served as if it
// came through another).
func (t *Tunnel) psiphonMode() (enabled bool, region string, dohEpoch int64) {
	t.mu.Lock()
	p := t.psiphon
	if p == nil {
		// No Psiphon state: the epoch is this Tunnel's own
		// process-unique session seed, never a shared 0 — the
		// shared DNS cache outlives the Tunnel and a repeated
		// namespace would serve the previous session's answers.
		if t.dnsSession == 0 {
			t.dnsSession = nextDNSEpoch()
		}
		epoch := t.dnsSession
		t.mu.Unlock()
		return false, "", epoch
	}
	t.mu.Unlock()
	p.mu.Lock()
	defer p.mu.Unlock()
	return p.enabled, p.region, p.dohEpoch
}

// cutAppStreamsForPsiphonChange closes established app TCP streams
// that exit the old way after a Psiphon toggle/country change, so
// they reconnect on the new path instead of silently keeping the
// old exit. Direct geo-bypass streams and the DNS (UDP) sessions
// stay up.
func (t *Tunnel) cutAppStreamsForPsiphonChange() {
	t.mu.Lock()
	socks, share, tun := t.socks, t.share, t.tun
	// Windows: VPN-mode app streams arrive through the internal
	// SOCKS bridge (hev), and Proxy-mode ones may use the HTTP
	// proxy — both must be cut too, or established streams would
	// keep the old exit after a Psiphon toggle/country change.
	internal, httpProxy := t.internalSocks, t.httpProxy
	t.mu.Unlock()
	if socks != nil {
		socks.closeAppTCPSessions()
	}
	if internal != nil {
		internal.closeAppTCPSessions()
	}
	if httpProxy != nil {
		httpProxy.closeAppTCPSessions()
	}
	if share != nil {
		share.closeAppTCPSessions()
	}
	if tun != nil {
		tun.resetAppConns()
	}
}

// startPsiphonIfEnabled launches the supervisor after the Unbar
// client exists (called from Start). No-op when Psiphon is off: the
// core does not run at all and Unbar behaves exactly as before.
func (t *Tunnel) startPsiphonIfEnabled() {
	t.ensurePsiphonLoop()
}

// ensurePsiphonLoop starts the single supervisor loop if Psiphon is
// enabled and no loop is running. Every restart path funnels here,
// so loops never accumulate (beta2: each restart spawned another
// loop and they fought over "already running").
func (t *Tunnel) ensurePsiphonLoop() {
	t.mu.Lock()
	p := t.psiphon
	t.mu.Unlock()
	if p == nil {
		return
	}
	p.mu.Lock()
	if !p.enabled || p.loopActive {
		p.mu.Unlock()
		return
	}
	p.loopActive = true
	p.mu.Unlock()
	go t.runPsiphon()
}

// restartPsiphon stops any running controller and lets the
// supervisor start a fresh one at once with the new settings
// (toggle/country change while connected).
func (t *Tunnel) restartPsiphon() {
	t.stopPsiphonController()
	t.ensurePsiphonLoop()
}

// restartPsiphonIfGen restarts only if gen is still current, so a
// stalled-episode watch cannot cancel a fresh controller the user
// just switched to.
func (t *Tunnel) restartPsiphonIfGen(gen int) {
	t.mu.Lock()
	p := t.psiphon
	t.mu.Unlock()
	if p == nil {
		return
	}
	p.mu.Lock()
	current := p.generation == gen && p.running
	p.mu.Unlock()
	if current {
		t.restartPsiphon()
	}
}

// stopPsiphon cancels the controller and closes the internal
// upstream SOCKS (tunnel Stop / Psiphon toggled off). The supervisor
// loop then exits on its own. Safe when nothing is running.
func (t *Tunnel) stopPsiphon() {
	t.stopPsiphonController()
}

func (t *Tunnel) stopPsiphonController() {
	t.mu.Lock()
	p := t.psiphon
	t.mu.Unlock()
	if p == nil {
		return
	}
	p.mu.Lock()
	cancel := p.cancel
	upstream := p.upstream
	p.cancel = nil
	p.upstream = nil
	p.connected = false
	p.socksPort = 0
	p.socksUnixPath = ""
	p.exitIP = ""
	p.exitCtry = ""
	// Invalidate the old controller's notices and mark the current
	// run stale so the supervisor retries immediately.
	p.generation++
	p.wantGen++
	p.wakeLocked()
	if cancel != nil {
		p.restartAt = time.Now()
	}
	p.mu.Unlock()
	if cancel != nil {
		cancel()
	}
	if upstream != nil {
		// Close off the caller's goroutine: close() waits up
		// to socksCloseWaitTimeout for its handlers, and that
		// wait sat in SetPsiphon (the Settings tap) on every
		// country switch. The listener and sessions still
		// close at once in the goroutine, which is what cuts
		// the old controller's server connections; only the
		// handler-drain wait moves.
		upstream.closeAsync()
	}
}

// psiphonErrKind classifies a controller failure for the log/Stats
// without leaking addresses or paths from the raw error.
func psiphonErrKind(err error) string {
	if err == nil {
		return "controller_exit"
	}
	if errors.Is(err, errPsiphonServerList) {
		return "server_list"
	}
	msg := strings.ToLower(err.Error())
	switch {
	case strings.Contains(msg, "notice writer"):
		return "notice_writer"
	case strings.Contains(msg, "datastore"):
		return "datastore"
	case strings.Contains(msg, "mkdir"), strings.Contains(msg, "no such file"), strings.Contains(msg, "data dir"):
		return "data_dir"
	case strings.Contains(msg, "superseded"):
		return "superseded"
	case strings.Contains(msg, "already running"):
		return "already_running"
	case strings.Contains(msg, "config"):
		return "config"
	case strings.Contains(msg, "timeout"), strings.Contains(msg, "deadline"):
		return "timeout"
	case strings.Contains(msg, "refused"):
		return "refused"
	default:
		return "controller_error"
	}
}

// runPsiphon is the single supervisor loop: run one controller,
// and while Psiphon stays enabled restart it — immediately after a
// settings change, with backoff after a failure/exit (the establish
// timeout can halt it on a slow DNS tunnel). App dials fail closed
// in the meantime.
func (t *Tunnel) runPsiphon() {
	t.mu.Lock()
	p := t.psiphon
	t.mu.Unlock()
	if p == nil {
		return
	}
	defer func() {
		p.mu.Lock()
		p.loopActive = false
		p.running = false
		p.connected = false
		p.socksPort = 0
		p.socksUnixPath = ""
		p.exitIP = ""
		p.exitCtry = ""
		// The loop only exits on disable/stop: neither the
		// last error nor a switch timer may outlive it and
		// resurface on a later connect.
		p.lastErr = ""
		p.progress = ""
		p.bootstrapping = false
		// Regions belong to the old controller/settings: a
		// stale list must not drive dead-region fallback
		// against the new choice.
		p.regions = nil
		p.regionsRaw = nil
		p.regionsReported = false
		p.bootstrapping = false
		p.restartAt = time.Time{}
		disabled := !p.enabled
		p.mu.Unlock()
		if disabled {
			// Psiphon turned off: drop the process-lifetime
			// datastore reference so the bolt file and its mmap
			// do not stay open in a long-lived VPN process.
			releaseHeldPsiphonDataStore()
		}
		// A toggle-on that raced this exit must not be lost.
		select {
		case <-t.stopCh:
		default:
			t.ensurePsiphonLoop()
		}
	}()
	backoff := 5 * time.Second
	for {
		if !t.psiphonEnabled() {
			return
		}
		select {
		case <-t.stopCh:
			return
		default:
		}
		p.mu.Lock()
		wantGen := p.wantGen
		p.mu.Unlock()
		err := t.runPsiphonOnce(wantGen)
		stale, wasConnected, enabled := t.afterPsiphonRun(p, wantGen, err)
		if err != nil && !stale {
			log.Printf("event=psiphon_stopped err_kind=%s", psiphonErrKind(err))
		}
		if !enabled {
			return
		}
		select {
		case <-t.stopCh:
			return
		default:
		}
		if stale || wasConnected {
			backoff = 5 * time.Second
		}
		if stale {
			continue
		}
		if retryNow, stop := t.waitPsiphonBackoff(p, wantGen, backoff); stop {
			return
		} else if retryNow {
			// Settings changed: retry now with them, not
			// after the full sleep.
			backoff = 5 * time.Second
			continue
		}
		backoff = nextPsiphonBackoff(backoff)
	}
}

// nextPsiphonBackoff doubles the supervisor backoff, capped at
// 2 minutes: doubling 80s unchecked gave a 160s sleep, past the
// intended cap.
func nextPsiphonBackoff(backoff time.Duration) time.Duration {
	return min(backoff*2, 2*time.Minute)
}

// waitPsiphonBackoff sleeps for backoff unless the settings change
// first (retryNow) or the tunnel stops (stop). wakeCh is captured
// and wantGen rechecked under the same p.mu hold: capturing the
// channel alone raced a settings change that landed between
// afterPsiphonRun and the capture — wakeLocked had already closed
// the old channel and made a fresh one, so the supervisor slept
// the full backoff on the new channel despite the change.
func (t *Tunnel) waitPsiphonBackoff(p *psiphonState, wantGen int, backoff time.Duration) (retryNow, stop bool) {
	p.mu.Lock()
	if p.wantGen != wantGen {
		p.mu.Unlock()
		return true, false
	}
	wake := p.wakeCh
	p.mu.Unlock()
	select {
	case <-t.stopCh:
		return false, true
	case <-wake:
		return true, false
	case <-time.After(backoff):
		return false, false
	}
}

// afterPsiphonRun records how one controller run ended and reports
// whether it was superseded (stale), whether it had connected, and
// whether Psiphon is still enabled. It reads p.enabled under the
// held p.mu: calling t.psiphonEnabled() here instead re-locked
// p.mu and self-deadlocked the supervisor on a clean controller
// exit (the loop then never retried and every later SetPsiphon
// blocked on p.mu).
func (t *Tunnel) afterPsiphonRun(p *psiphonState, wantGen int, err error) (stale, wasConnected, enabled bool) {
	p.mu.Lock()
	defer p.mu.Unlock()
	stale = p.wantGen != wantGen
	wasConnected = p.runConnected
	enabled = p.enabled
	if stale {
		return stale, wasConnected, enabled
	}
	// The run ended: Stats must not keep showing its exit IP /
	// country during the backoff (or after a final exit) as if
	// that exit were still carrying traffic.
	p.connected = false
	p.socksPort = 0
	p.socksUnixPath = ""
	p.exitIP = ""
	p.exitCtry = ""
	// A switch timer that did not end in a connect during this
	// run is stale: a retry connecting after backoff must not
	// log it as the switch latency.
	p.restartAt = time.Time{}
	if err != nil {
		setPsiphonLastErrLocked(p, psiphonErrKind(err))
	} else if enabled {
		// Controller exited on its own while still wanted
		// (e.g. establish timeout): say so, then retry.
		select {
		case <-t.stopCh:
		default:
			setPsiphonLastErrLocked(p, "controller_exit")
		}
	}
	return stale, wasConnected, enabled
}

// psiphonErrSpecific reports whether a lastErr kind names a
// concrete cause (no usable servers, bad data dir, ...) rather
// than a generic controller failure.
func psiphonErrSpecific(kind string) bool {
	switch kind {
	case "no_candidates", "unreachable", "data_dir", "datastore", "notice_writer",
		"config", "timeout", "refused", "server_list":
		return true
	}
	return false
}

// setPsiphonLastErrLocked records a failure kind without letting
// a generic kind (controller_error / controller_exit, e.g. a
// transient Error notice or the establish-timeout exit) overwrite
// a specific one already recorded for this attempt. Caller holds
// p.mu.
func setPsiphonLastErrLocked(p *psiphonState, kind string) {
	if psiphonErrSpecific(p.lastErr) && !psiphonErrSpecific(kind) {
		return
	}
	p.lastErr = kind
}

// psiphonSocksUnixPathMax is tunnel-core's Unix socket path limit
// (the Darwin 104-byte sun_path, applied on every platform).
const psiphonSocksUnixPathMax = 103

// psiphonSocksUnixPath picks this run's local SOCKS Unix socket
// path inside the app-private data dir, or "" to fall back to the
// loopback TCP port. The local SOCKS proxy is unauthenticated, so
// on loopback any app on the phone could find the port and exit
// through the user's Psiphon tunnel; a socket file in the private
// data dir is reachable only by this app (same UID). The name is
// random per run, so nothing can pre-create or squat a predictable
// path. Fallback ("" ) is only for where a Unix socket cannot work
// at all — unsupported platform, a non-absolute data dir, or a path
// past tunnel-core's length limit (a long iOS container path) —
// and is logged by the caller; Psiphon keeps working there exactly
// as before instead of failing closed on a platform limit.
func psiphonSocksUnixPath(dataDir string) string {
	if supported, _ := psiphon.IsUnixDomainSocketsSupported(); !supported {
		return ""
	}
	if !filepath.IsAbs(dataDir) {
		return ""
	}
	path := filepath.Join(dataDir, "socks-"+randomHex(6)+".sock")
	if len(path) > psiphonSocksUnixPathMax {
		return ""
	}
	// Preflight: prove the path can actually be bound (writable
	// dir, no stale file in the way) before handing it to
	// tunnel-core, whose bind failure would otherwise retry the
	// same broken setup forever. The probe listener unlinks on
	// close; the random name makes the gap unguessable.
	ln, err := net.Listen("unix", path)
	if err != nil {
		return ""
	}
	_ = ln.Close()
	_ = os.Remove(path)
	return path
}

// psiphonConfigJSON builds the tunnel-core config for one run.
// socksUnixPath non-empty puts the local SOCKS proxy on that Unix
// socket (no TCP listener at all); empty keeps the loopback port.
func psiphonConfigJSON(dataDir, region, upstreamURL, socksUnixPath string) ([]byte, error) {
	cfg := map[string]interface{}{
		"DataRootDirectory":     dataDir,
		"PropagationChannelId":  psiphonPropagationChannelID,
		"SponsorId":             psiphonSponsorID,
		"ClientPlatform":        psiphonClientPlatform(),
		"EgressRegion":          region,
		"UpstreamProxyURL":      upstreamURL,
		"DisableLocalHTTPProxy": true,
		"LocalSocksProxyPort":   0,
		// CandidateServers/Error are diagnostic notices: without
		// this they are never emitted, so the candidate-count log
		// added for FI/BR/ID vs IT (2026-12-28) could not appear.
		// handlePsiphonNotice reads only counts/kinds and never
		// logs notice text, which can carry addresses.
		"EmitDiagnosticNotices":              true,
		"RemoteServerListUrl":                psiphonRemoteServerListURL,
		"RemoteServerListDownloadFilename":   "remote_server_list",
		"RemoteServerListSignaturePublicKey": psiphonRemoteListSigKey,
		"ServerEntrySignaturePublicKey":      psiphonServerEntrySigKey,
		// The DNS tunnel is slow to establish through; give the
		// controller a long window before it halts (runPsiphon
		// restarts it if it still gives up).
		"EstablishTunnelTimeoutSeconds": 600,
		// Upstream is SOCKS5/TCP only (the DNS tunnel), so
		// UDP-carried protocols (QUIC, Conjure, TapDance,
		// WebRTC/in-proxy) can never establish and only stall
		// candidate selection. TCP-carried only.
		"LimitTunnelProtocols": psiphonTCPProtocols,
		// Default is 10 parallel candidate dials, each a Soar
		// stream plus a TLS/SSH handshake through the slow DNS
		// tunnel, competing with the remote list download: a
		// small pool establishes faster on this path.
		"ConnectionWorkerPoolSize": psiphonConnectionWorkers,
		// Establishment waits this long for a tactics fetch
		// before dialling (default 5s). Tactics are cached in
		// the datastore and our protocol list is fixed above,
		// so a long wait only adds to every country switch;
		// the fetch itself continues in the background.
		// 250ms raw x the latency multiplier below = 1s
		// effective (TacticsWaitPeriod is multiplier-flagged).
		"TacticsWaitPeriodMilliseconds": 250,
		// The DNS tunnel's round trips are seconds, not the
		// direct-link milliseconds tunnel-core's timeouts assume:
		// its own NetworkLatencyMultiplier scales every flagged
		// timeout (tunnel connect, port-forward dial, API/list
		// fetches, meek, ...) by 4. The flagged values we set
		// explicitly below are pre-divided by 4 so their
		// EFFECTIVE values stay exactly the tuned ones (probe
		// 5s raw -> 20s, periodic 15s -> 60s, resume 2.5s ->
		// 10s, tactics wait above) — no double-scaling. The
		// unflagged gates (inactive periods, period min/max)
		// keep their tuned values unscaled. Config pins
		// Min=Max=4, so tactics cannot move the multiplier;
		// the keepalive-params log line prints it with the
		// effective gates.
		"NetworkLatencyMultiplier": 4.0,
		// DSL-fetched entries carry a DSL source, and with an
		// upstream proxy tunnel-core will not dial non-EMBEDDED/
		// REMOTE entries (the anti-enumeration rule that hides
		// FI/BR/ID): the DSL fetcher could only download, through
		// the slow DNS tunnel and competing with establishment,
		// entries this chain can never use. The remote server
		// list (REMOTE, usable) still updates as before.
		"DisableDSLFetcher": true,
		// SSH keepalive timeouts are tuned for a direct link:
		// a probe (sent on a port-forward failure or read
		// inactivity) must be answered within 5s, the periodic
		// keepalive within 30s, or tunnel-core declares the
		// tunnel dead. Through the DNS tunnel a keepalive
		// round trip queues behind app traffic on lossy
		// resolver paths and routinely takes longer — beta16
		// log 2026-12-28: FI dropped ~3min after connecting
		// while the Unbar tunnel stayed fast, 5s after an
		// exit-refused dial (the probe). Scale the timeouts
		// to this path; a genuinely dead tunnel is still
		// detected, just not on one slow round trip.
		//
		// The gates are scaled too (beta17 AT drop: bulk pipe
		// frozen ~80s, exit refused 6 dials, tunnel dropped
		// 9s later). The periodic keepalive fires every
		// PeriodMin..PeriodMax (default 60-120s) whenever the
		// tunnel read has been inactive PeriodicInactivePeriod
		// (default 10s) — on this path a bulk download pausing
		// behind the DNS tunnel trips that constantly, and
		// each periodic/probe keepalive then queues behind
		// the same bulk pipe it is judging. Firing half as
		// often, only after a full minute of read inactivity,
		// and probing port-forward failures only after 30s
		// inactive keeps the judgement for genuinely dead
		// tunnels without adding head-of-line pressure to a
		// merely slow one. Probe timeout 20s and periodic
		// timeout 60s stay as scaled for beta16.
		// Raw values: probe/periodic/resume timeouts are
		// multiplier-flagged, so these are the tuned effective
		// values divided by 4 (see NetworkLatencyMultiplier
		// above); the inactive/period gates are unflagged and
		// stand as tuned.
		"SSHKeepAliveProbeTimeoutMilliseconds":           5000,
		"SSHKeepAliveProbeInactivePeriodMilliseconds":    30000,
		"SSHKeepAlivePeriodicTimeoutMilliseconds":        15000,
		"SSHKeepAlivePeriodicInactivePeriodMilliseconds": 60000,
		"SSHKeepAlivePeriodMinMilliseconds":              120000,
		"SSHKeepAlivePeriodMaxMilliseconds":              180000,
		"SSHKeepAliveResumeProbeTimeoutMilliseconds":     2500,
		// SSH channel window: tunnel-core's default is 4 x 32K
		// packets = 128 KiB per app connection, tuned for a
		// direct link. Through the DNS tunnel the round trip
		// is seconds, so one download was capped near
		// 128 KiB / RTT (beta18 log 2026-12-28: ~7.3 MB pipe
		// down in 12 min with Psiphon vs ~11.5 MB in 2 min
		// without, same tunnel). 32 packets = 1 MiB per
		// channel, matching the Soar StreamWindow; the
		// credit is only buffered as data actually arrives.
		"SSHChannelWindowSize": 32,
	}
	if socksUnixPath != "" {
		// Unix socket in the app-private data dir instead of an
		// unauthenticated loopback port (see
		// psiphonSocksUnixPath). The HTTP proxy stays disabled,
		// so no LocalHttpProxyUnixPath is required.
		cfg["UseUnixDomainSockets"] = true
		cfg["LocalSocksProxyUnixPath"] = socksUnixPath
		delete(cfg, "LocalSocksProxyPort")
	}
	return json.Marshal(cfg)
}

// dialPsiphonUpstream is dialInternal for Psiphon's own server
// connections, marking the tunnel stream uplink-priority: the
// established SSH connection multiplexes every app connection
// through Psiphon, so it must not sit under the uplink scheduler's
// 64 KiB deferred cap / session budget / Telegram part ordering
// that a plain bulk stream gets (beta18 speed: Psiphon upload
// throttled while Unbar alone was fast on the same tunnel).
// Candidate dials get the same mark; they are few (worker pool)
// and short-lived, and the one that establishes is the carrier.
// Nothing else uses this dialer, so non-Psiphon tunnel tuning is
// unchanged.
func (t *Tunnel) dialPsiphonUpstream(ctx context.Context, network, addr string) (net.Conn, error) {
	conn, err := t.dialInternal(ctx, network, addr)
	if err != nil {
		return nil, err
	}
	for c := conn; c != nil; {
		if p, ok := c.(interface{ SetUplinkPriority() }); ok {
			p.SetUplinkPriority()
			break
		}
		u, ok := c.(interface{ Unwrap() net.Conn })
		if !ok {
			break
		}
		c = u.Unwrap()
	}
	return conn, nil
}

func (t *Tunnel) runPsiphonOnce(wantGen int) error {
	t.mu.Lock()
	p := t.psiphon
	t.mu.Unlock()
	if p == nil {
		return errors.New("psiphon not configured")
	}
	// Serialize controller lifecycles across Tunnel objects too:
	// tunnel-core's datastore and notice writer are process-global,
	// so a reconnect's controller must wait for the previous
	// tunnel's controller to fully exit (beta2 phone test). The
	// wait gives up on Stop or a settings change (wakeCh).
	p.mu.Lock()
	wake := p.wakeCh
	stale := p.wantGen != wantGen
	p.mu.Unlock()
	if stale || !t.acquirePsiphonController(wake) {
		return errors.New("psiphon superseded")
	}
	defer releasePsiphonController()
	p.mu.Lock()
	if p.wantGen != wantGen || !p.enabled {
		p.mu.Unlock()
		return errors.New("psiphon superseded")
	}
	region, dataDir := p.region, p.dataDir
	// This run has not connected yet, whatever the previous run
	// did — reset before validation so even an early setup
	// failure counts as a failed run for backoff purposes.
	p.runConnected = false
	// Validate the data dir before any setup: an empty one must
	// never let tunnel-core fall back to the process working
	// directory for its datastore/server list, and failing here
	// avoids creating (and closing) an upstream SOCKS first.
	if dataDir == "" {
		p.mu.Unlock()
		return errors.New("psiphon data dir is empty")
	}
	// A relative dir would resolve against the process working
	// directory inside tunnel-core.
	if !filepath.IsAbs(dataDir) {
		p.mu.Unlock()
		return errors.New("psiphon data dir is not absolute")
	}
	// lastErr is not cleared at run start: it names the last
	// failure until this run connects or fails with its own, and
	// clearing it here would also defeat the specific-over-
	// generic precedence in setPsiphonLastErrLocked. Settings
	// changes and a successful connect clear it.
	p.running = true
	p.connected = false
	p.socksPort = 0
	p.socksUnixPath = ""
	p.exitIP = ""
	p.exitCtry = ""
	p.diag = newPsiphonDiag()
	p.connectedSince = time.Time{}
	p.generation++
	p.attempts++
	gen := p.generation
	p.mu.Unlock()
	// superseded reports whether this run was invalidated (a
	// settings change / stop bumped the generation) while setup
	// was in progress. Setup holds psiphonControllerSem, so a
	// cancelled run must bail between steps instead of running
	// Commit/datastore-open/NewController to completion and
	// delaying the replacement controller.
	superseded := func() bool {
		p.mu.Lock()
		defer p.mu.Unlock()
		return p.generation != gen
	}
	defer func() {
		p.mu.Lock()
		if p.generation == gen {
			p.running = false
			p.connected = false
			p.socksPort = 0
			p.socksUnixPath = ""
			p.exitIP = ""
			p.exitCtry = ""
		}
		p.mu.Unlock()
	}()

	// tunnel-core requires DataRootDirectory to exist and its
	// datastore to be opened by the embedder (Hiddify does both);
	// without either the controller dies at once (beta1 phone
	// test 2026-12-27: Commit "mkdir ... no such file or
	// directory", then "datastore not open"). Create it before
	// the upstream SOCKS so a bad data dir fails with nothing
	// to tear down.
	if err := os.MkdirAll(dataDir, 0o700); err != nil {
		return err
	}
	// MkdirAll leaves an existing dir's mode alone: tighten it so
	// the Unix socket tunnel-core binds inside (with the process
	// umask, before its 0600 chmod) is unreachable by others.
	if err := os.Chmod(dataDir, 0o700); err != nil {
		return fmt.Errorf("data dir: %w", err)
	}
	if superseded() {
		return errors.New("psiphon superseded")
	}
	// Local SOCKS on a Unix socket in the private data dir when
	// possible (unauthenticated loopback otherwise; see
	// psiphonSocksUnixPath). The socket file is this run's alone:
	// remove it when the run ends, whatever tunnel-core left.
	socksUnixPath := psiphonSocksUnixPath(dataDir)
	if socksUnixPath == "" {
		log.Printf("event=psiphon_socks_transport transport=tcp_loopback")
	} else {
		defer os.Remove(socksUnixPath)
	}

	// Internal upstream SOCKS: Psiphon's own connections dial
	// straight into the DNS tunnel. Loopback only, never logged.
	// The credentials and port are kept stable per data dir
	// (0600 file): tunnel-core hashes the whole UpstreamProxyURL
	// into its replay key, so fresh random ones on every run
	// discarded all replay dial parameters and made every
	// switch, retry and restart a cold establishment.
	upCreds := loadPsiphonUpstreamCreds(dataDir)
	user, pass := upCreds.User, upCreds.Pass
	upstream, err := listenPsiphonUpstream(upCreds.Port, user, pass, t, func(s *socksServer) {
		s.dialFn = t.dialPsiphonUpstream
		// Internal upstream: CONNECT only (no UDP ASSOCIATE /
		// FWD_UDP DNS service for whoever finds this port), and
		// its dial failures are Psiphon's server connections,
		// not app dials — never recorded in the app dial-error
		// ring (they would flood it and name Psiphon servers
		// under diagnostic logging).
		s.internal = true
		// Cap sessions: the stable loopback port must not let a
		// local app flood goroutines/fds (auth blocks dialling,
		// not the flood). Psiphon needs only a few workers.
		s.maxSessions = 64
	})
	if err != nil {
		return err
	}
	upstreamPort := upstream.ln.Addr().(*net.TCPAddr).Port
	if upstreamPort != upCreds.Port {
		// Preferred port was taken (or first run): a local app
		// may have bound it to capture the RFC1929 credentials
		// from a late tunnel-core redial. Rotate credentials
		// for the NEXT run so captured ones are useless; this
		// run keeps the ones tunnel-core was configured with.
		// Replay is lost only in this already-abnormal case.
		upCreds = psiphonUpstreamCreds{
			User: randomHex(16), Pass: randomHex(16), Port: upstreamPort,
		}
		savePsiphonUpstreamCreds(dataDir, upCreds)
	}
	ctx, cancel := context.WithCancel(context.Background())
	p.mu.Lock()
	if p.generation != gen {
		p.mu.Unlock()
		cancel()
		upstream.closeAsync()
		return errors.New("psiphon superseded")
	}
	p.cancel = cancel
	p.upstream = upstream
	p.mu.Unlock()
	defer func() {
		cancel()
		// Async: stopPsiphonController may already have started
		// this close, and a synchronous close() here would
		// re-wait its handler drain (closeOnce blocks the
		// second caller) while holding psiphonControllerSem,
		// delaying the next controller inside the fail-closed
		// window.
		upstream.closeAsync()
		p.mu.Lock()
		if p.generation == gen {
			p.cancel = nil
			p.upstream = nil
		}
		p.mu.Unlock()
	}()
	// cancelled is the setup bail-out check from here on: the
	// context is what stopPsiphonController cancels, the
	// generation is what a settings change bumps.
	cancelled := func() bool {
		return ctx.Err() != nil || superseded()
	}

	upstreamURL := fmt.Sprintf("socks5://%s:%s@127.0.0.1:%d",
		url.QueryEscape(user), url.QueryEscape(pass), upstreamPort)
	cfgJSON, err := psiphonConfigJSON(dataDir, region, upstreamURL, socksUnixPath)
	if err != nil {
		return err
	}
	config, err := psiphon.LoadConfig(cfgJSON)
	if err != nil {
		return err
	}
	if cancelled() {
		return errors.New("psiphon superseded")
	}
	// Notices are process-global in tunnel-core and
	// SetNoticeWriter may be called only ONCE per process — a
	// second call errors "notice writer already set" and killed
	// every restart/reconnect in beta2 (region change and fresh
	// connect never came back). Install one dispatcher and point
	// it at this run; only the fields we need are read and notice
	// text is never logged (it can carry addresses). The sink is
	// cleared on exit (only if still ours) so a late notice
	// after this controller exits cannot resurrect its state
	// during the supervisor's backoff.
	sink, err := setPsiphonNoticeHandler(func(notice []byte) {
		t.handlePsiphonNotice(gen, notice)
	})
	if err != nil {
		clearPsiphonNoticeHandler(sink)
		return err
	}
	defer clearPsiphonNoticeHandler(sink)
	if cancelled() {
		return errors.New("psiphon superseded")
	}
	if err := config.Commit(true); err != nil {
		return err
	}
	if cancelled() {
		return errors.New("psiphon superseded")
	}
	releaseDataStore, err := holdPsiphonDataStore(config, dataDir)
	if err != nil {
		return err
	}
	defer releaseDataStore()
	if cancelled() {
		return errors.New("psiphon superseded")
	}
	// Apply the stored tactics now (the controller applies the same
	// record again when it starts): the usable counts below, the
	// regions filter and the establish watch must see the
	// provider restrictions the controller will skip on, or a
	// region whose every entry is restricted (IT, 2026-12-28)
	// reads as "8 usable" and connects forever.
	applyStoredPsiphonTactics(config)
	// Log the keepalive gates now in force: stored tactics can
	// override the scaled config values, and a later drop log
	// is only readable against the gates that actually judged
	// the tunnel. Logged again (source=active) when a tunnel
	// comes up, after handshake tactics have applied too.
	if line := psiphonKeepaliveParamsLogLine(config, "stored"); line != "" {
		log.Print(line)
	}
	psiphonActiveConfig.Store(config)
	defer psiphonActiveConfig.CompareAndSwap(config, nil)
	// Make sure the chosen region has a server this chain can
	// dial before the controller starts (cold/stale datastore:
	// JP first connect, 2026-12-28). App dials stay fail-closed.
	if err := t.bootstrapPsiphonServers(ctx, p, gen, config, region, dataDir); err != nil {
		return err
	}
	if cancelled() {
		return errors.New("psiphon superseded")
	}
	controller, err := psiphon.NewController(config)
	if err != nil {
		return err
	}
	if cancelled() {
		return errors.New("psiphon superseded")
	}
	log.Printf("event=psiphon_start region=%s", psiphonRegionLabel(region))
	go t.watchPsiphonEstablish(ctx, p, gen, config, region, dataDir)
	controller.Run(ctx)
	// End the run's context before the deferred datastore
	// release, so a background list refresh stops with the
	// controller (Run can also return on its own).
	cancel()
	return nil
}

// psiphonComponents implements protocol.ConditionallyEnabled
// Components for GetSupportedProtocols. The limit list below
// contains no QUIC/refraction/in-proxy protocol, so these are
// never consulted for a protocol we would dial; returning false
// keeps any future conditional protocol fail-closed in the
// region filter until it is deliberately enabled here.
type psiphonComponents struct{}

func (psiphonComponents) QUICEnabled() bool                 { return false }
func (psiphonComponents) RefractionNetworkingEnabled() bool { return false }
func (psiphonComponents) InproxyEnabled() bool              { return false }

// psiphonActiveConfig is the running controller's config (nil
// between runs), read for tactics-driven parameters. It is set as
// soon as the run's stored tactics are applied (before the
// bootstrap count), so every usable count of the run sees them.
var psiphonActiveConfig atomic.Pointer[psiphon.Config]

// psiphonAllowAllSources reports tunnel-core's live
// UpstreamProxyAllowAllServerEntrySources parameter: tactics can
// turn it on, and then the controller dials every source, so the
// region filter must not hide those regions.
func psiphonAllowAllSources() bool {
	return psiphonCurrentPolicy().allowAllSources
}

// applyStoredPsiphonTactics applies the datastore's tactics record
// for this network to config, exactly as tunnel-core's GetTactics
// does with a stored record. No record, or a datastore/apply
// error, leaves the parameters as they are (the controller then
// fetches tactics itself and the SkipServerEntry handling catches
// up). Caller holds the datastore open.
var applyStoredPsiphonTactics = func(config *psiphon.Config) {
	record, err := tactics.UseStoredTactics(psiphon.GetTacticsStorer(config), config.GetNetworkID())
	if err != nil || record == nil {
		return
	}
	_ = config.SetParameters(record.Tag, true, record.Tactics.Parameters)
}

// psiphonDialPolicy is the tactics-driven part of tunnel-core's
// candidate skip rules (dialParameters.go MakeDialParameters) that
// the usable count must mirror, read once per scan:
//   - UpstreamProxyAllowAllServerEntrySources (source rule);
//   - RestrictDirectProviderRegions + RestrictDirectProviderIDs
//     ClientProbability: direct protocols (SSH, OSSH, TLS-OSSH,
//     unfronted meek, Shadowsocks) to a restricted provider ID are
//     skipped silently ("restricted provider ID: …") — the IT
//     cause on 2026-12-28: every IT entry in the common list is
//     provider 66FA5AFE5F394DE1, which Psiphon's tactics restrict
//     for direct dials in every region, so IT had 8 "usable"
//     entries and tunnel-core dialled none of them (JP survives
//     on its one FRONTED-MEEK entry);
//   - RestrictFrontingProviderIDs + its client probability for
//     fronted meek.
//
// A restriction counts only at probability >= 1, where
// tunnel-core skips every time (prng.FlipWeightedCoin); below 1
// some dials still go out, so the entry stays usable.
type psiphonDialPolicy struct {
	allowAllSources bool
	// restrictDirect: provider ID -> regions the restriction
	// applies to ("" = every region), only when certain.
	restrictDirect map[string][]string
	// restrictFronting: fronting provider IDs, only when certain.
	restrictFronting map[string]bool
}

// psiphonPolicyFromConfig reads the policy from a config's current
// parameters (defaults plus any applied tactics). nil config =
// tunnel-core defaults: no restrictions.
func psiphonPolicyFromConfig(cfg *psiphon.Config) psiphonDialPolicy {
	var pol psiphonDialPolicy
	if cfg == nil {
		return pol
	}
	p := cfg.GetParameters().Get()
	pol.allowAllSources = p.Bool(parameters.UpstreamProxyAllowAllServerEntrySources)
	if p.Float(parameters.RestrictDirectProviderIDsClientProbability) >= 1.0 {
		if m := p.KeyStringsValue(parameters.RestrictDirectProviderRegions); len(m) > 0 {
			pol.restrictDirect = make(map[string][]string, len(m))
			for k, v := range m {
				pol.restrictDirect[k] = append([]string(nil), v...)
			}
		}
	}
	if p.Float(parameters.RestrictFrontingProviderIDsClientProbability) >= 1.0 {
		if ids := p.Strings(parameters.RestrictFrontingProviderIDs); len(ids) > 0 {
			pol.restrictFronting = make(map[string]bool, len(ids))
			for _, id := range ids {
				pol.restrictFronting[id] = true
			}
		}
	}
	return pol
}

// psiphonCurrentPolicy is the policy of the running controller's
// config (defaults between runs).
func psiphonCurrentPolicy() psiphonDialPolicy {
	return psiphonPolicyFromConfig(psiphonActiveConfig.Load())
}

// protocolRestricted mirrors tunnel-core's provider-ID skips for
// one entry and tunnel protocol (see psiphonDialPolicy).
func (pol psiphonDialPolicy) protocolRestricted(entry *protocol.ServerEntry, proto string) bool {
	if protocol.TunnelProtocolIsDirect(proto) && pol.restrictDirect != nil {
		// tunnel-core: KeyStrings(RestrictDirectProviderRegions,
		// ProviderID) contains "" or the entry's region. A
		// missing key yields nil: not restricted.
		if regions, ok := pol.restrictDirect[entry.ProviderID]; ok {
			for _, r := range regions {
				if r == "" || r == entry.Region {
					return true
				}
			}
		}
	}
	if protocol.TunnelProtocolUsesFrontedMeek(proto) &&
		pol.restrictFronting[entry.FrontingProviderID] {
		return true
	}
	return false
}

// psiphonEntryUsable reports whether a server entry can actually
// be dialled in this chain, mirroring tunnel-core's own candidate
// test (protocolSelectionConstraints.isCandidate: SSH API
// requests plus a supported protocol under the configured
// limits) with the upstream-proxy source rule and the tactics
// provider restrictions on top. With an upstream proxy,
// tunnel-core skips entries whose source is not EMBEDDED/REMOTE
// (unless the entry allows upstream proxy): exchanged/discovered/
// DSL entries are deliberately not exposed to a possibly
// malicious upstream proxy that could enumerate them
// (dialParameters.go). AvailableEgressRegions applies neither
// filter, so regions known only from such entries (FI/BR/ID on
// Hamed's phone, 2026-12-28: the common remote list has none of
// them) were listed but could never connect. Respect Psiphon's
// mitigation and hide them instead of setting
// UpstreamProxyAllowAllServerEntrySources.
func psiphonEntryUsable(entry *protocol.ServerEntry) bool {
	return psiphonEntryUsableUnder(entry, psiphonCurrentPolicy())
}

// psiphonEntryUsableWith is psiphonEntryUsable with only the
// allow-all-sources parameter set (no provider restrictions).
func psiphonEntryUsableWith(entry *protocol.ServerEntry, allowAllSources bool) bool {
	return psiphonEntryUsableUnder(entry, psiphonDialPolicy{allowAllSources: allowAllSources})
}

// psiphonUsableStage is how far an entry gets through the usable
// test, for the per-region breakdown (tests/diagnostics).
type psiphonUsableStage int

const (
	psiphonStageNoRegion   psiphonUsableStage = iota
	psiphonStageSource                        // source not dialable via upstream proxy
	psiphonStageNoSSHAPI                      // no ssh-api-requests capability
	psiphonStageNoProtocol                    // no TCP protocol with a valid port
	psiphonStageRestricted                    // every such protocol restricted by tactics
	psiphonStageUsable
)

// psiphonEntryUsableUnder is psiphonEntryUsable with the policy
// already read (once per scan).
func psiphonEntryUsableUnder(entry *protocol.ServerEntry, pol psiphonDialPolicy) bool {
	return psiphonEntryStage(entry, pol) == psiphonStageUsable
}

func psiphonEntryStage(entry *protocol.ServerEntry, pol psiphonDialPolicy) psiphonUsableStage {
	if entry.Region == "" {
		return psiphonStageNoRegion
	}
	if !protocol.AllowServerEntrySourceWithUpstreamProxy(entry.LocalSource) &&
		!entry.AllowUpstreamProxy && !pol.allowAllSources {
		return psiphonStageSource
	}
	// The controller skips candidates without SSH API support
	// outright, however good their tunnel protocols look.
	if !entry.SupportsSSHAPIRequests() {
		return psiphonStageNoSSHAPI
	}
	// Upstream's own protocol selection: upstream-proxy support,
	// the TCP-only limit list, disabled protocols and dial-port
	// errors all applied exactly as the controller applies them.
	supported := entry.GetSupportedProtocols(
		psiphonComponents{},
		true, // useUpstreamProxy: Psiphon dials through Unbar
		protocol.TunnelProtocols(psiphonTCPProtocols),
		nil,   // no dial-port-number limits configured
		nil,   // no QUIC version limits (no QUIC protocols)
		false, // excludeIntensive: controller tries these too
	)
	stage := psiphonStageNoProtocol
	for _, proto := range supported {
		// GetSupportedProtocols only rejects a dial-port
		// error; a zero/out-of-range port (e.g. an SSH entry
		// with no sshPort) passes it and can never dial.
		port, err := entry.GetDialPortNumber(proto)
		if err != nil || port < 1 || port > 65535 {
			continue
		}
		if pol.protocolRestricted(entry, proto) {
			stage = psiphonStageRestricted
			continue
		}
		return psiphonStageUsable
	}
	return stage
}

// filterPsiphonRegionsFn is filterPsiphonRegions; a var so tests
// can hold the datastore scan open and prove notice handling does
// not wait for it.
var filterPsiphonRegionsFn = filterPsiphonRegions

// scanPsiphonServerEntries is psiphon.ScanServerEntries; a var so
// tests can feed entries without a real datastore.
var scanPsiphonServerEntries = psiphon.ScanServerEntries

// filterPsiphonRegions keeps only regions with at least one usable
// entry in the datastore. On scan failure (datastore not open yet)
// the unfiltered list is kept rather than hiding every country;
// a successful scan that finds nothing usable returns empty —
// those regions are genuinely dead in this chain and must not
// stay listed. The scan exits early once every wanted region has
// a usable entry, instead of walking the whole datastore.
func filterPsiphonRegions(regions []string) []string {
	if len(regions) == 0 {
		return []string{}
	}
	wanted := make(map[string]bool, len(regions))
	for _, r := range regions {
		wanted[r] = true
	}
	usable := make(map[string]bool, len(regions))
	complete := false
	pol := psiphonCurrentPolicy()
	err := scanPsiphonServerEntries(func(entry *protocol.ServerEntry) bool {
		if wanted[entry.Region] && !usable[entry.Region] &&
			psiphonEntryUsableUnder(entry, pol) {
			usable[entry.Region] = true
			if len(usable) == len(wanted) {
				// Every listed region is usable; stop
				// the scan here. ScanServerEntries
				// reports the early stop as an error,
				// which complete distinguishes from a
				// real scan failure.
				complete = true
				return false
			}
		}
		return true
	})
	if err != nil && !complete {
		// Scan failure: nil = no report. Returning the raw
		// unfiltered list marked dead regions usable and
		// suppressed dead-region fallback.
		return nil
	}
	kept := make([]string, 0, len(regions))
	for _, r := range regions {
		if usable[r] {
			kept = append(kept, r)
		}
	}
	return kept
}

// handlePsiphonNotice records regions/port/connected state from
// tunnel-core notices for one controller generation.
func (t *Tunnel) handlePsiphonNotice(gen int, notice []byte) {
	var n struct {
		NoticeType string `json:"noticeType"`
		Data       struct {
			Regions      []string `json:"regions"`
			Port         int      `json:"port"`
			Path         string   `json:"path"`
			Count        int      `json:"count"`
			ServerRegion string   `json:"serverRegion"`
			Region       string   `json:"region"`
			InitialCount int      `json:"initialCount"`
			Reason       string   `json:"reason"`
			// Diagnostic identity/totals (ActiveTunnel,
			// ConnectedServer, TotalBytesTransferred):
			// validated before storing (psiphonDiag).
			Protocol     string `json:"protocol"`
			DiagnosticID string `json:"diagnosticID"`
			Sent         int64  `json:"sent"`
			Received     int64  `json:"received"`
			// Message is Info/Warning/Error text: only ever
			// allowlist-classified into a kind/count
			// (classifyPsiphonInfoWarning), never stored
			// or logged — it can carry addresses/hosts.
			Message string `json:"message"`
		} `json:"data"`
	}
	if err := json.Unmarshal(notice, &n); err != nil {
		return
	}
	t.mu.Lock()
	p := t.psiphon
	t.mu.Unlock()
	if p == nil {
		return
	}
	if n.NoticeType == "AvailableEgressRegions" {
		// The datastore scan can take a while on a slow phone:
		// run it off the notice writer, or every later notice
		// (Tunnels, ListeningSocksProxyPort) queues behind it
		// and the connected state lags the real tunnel. Scans
		// are single-flighted: notices arrive in bursts (one
		// per establishment round, several per country
		// switch) and each used to spawn its own full scan;
		// while one runs, only the newest request is kept
		// pending. The result is applied only if this
		// controller generation is still current and no newer
		// regions notice has superseded the scan — an empty
		// result is applied too (every listed region is dead
		// in this chain; keeping the old list would keep
		// offering them).
		regions := append([]string{}, n.Data.Regions...)
		p.mu.Lock()
		if p.generation != gen || !p.running {
			p.mu.Unlock()
			return
		}
		p.regionsRaw = regions
		start := p.requestRegionsScanLocked(gen, regions)
		p.mu.Unlock()
		if start != nil {
			go runPsiphonRegionsScan(p, start)
		}
		return
	}
	if n.NoticeType == "SkipServerEntry" {
		t.handlePsiphonSkip(gen, n.Data.Reason)
		return
	}
	p.mu.Lock()
	// Gate on running as well as generation: after a controller
	// exits on its own, the generation stays current until the
	// next run claims a new one, so a late queued notice during
	// the supervisor's backoff used to resurrect connected (and
	// the stale SOCKS port) for a controller that no longer
	// exists. The notice sink is also cleared on run exit; this
	// gate covers notices already in flight.
	if p.generation != gen || !p.running {
		p.mu.Unlock()
		return
	}
	// logLine is emitted after p.mu is released: logging can
	// block on its writer, and holding p.mu across it stalls
	// SetPsiphon, dials and Stats behind a log line.
	var logLine string
	switch n.NoticeType {
	case "CandidateServers":
		// Candidate counts only (no addresses): tells a region
		// with no usable servers apart from unreachable ones in
		// the app log (FI/BR/ID vs IT, 2026-12-28). Logged
		// after p.mu is released (see logLine above).
		logLine = fmt.Sprintf("event=psiphon_candidates region=%s candidates=%d initial=%d",
			psiphonRegionLabel(normalizePsiphonRegion(n.Data.Region)),
			n.Data.Count, n.Data.InitialCount)
		if n.Data.Count == 0 && !p.connected {
			// No usable servers for the chosen region at all:
			// name it in Stats instead of leaving the last
			// error blank (or a stale controller_error) while
			// the supervisor retries a region that cannot
			// connect.
			setPsiphonLastErrLocked(p, "no_candidates")
		} else if n.Data.Count > 0 && p.lastErr == "no_candidates" {
			p.lastErr = ""
		}
	case "Error":
		// Kind only, never the message (it can carry
		// addresses). Error notices are transient during
		// establishment (individual dial failures) and can
		// arrive while connected: never let one overwrite a
		// specific cause, and never record one against a
		// live connection, where it would stick in Stats
		// until the next connect.
		if !p.connected {
			setPsiphonLastErrLocked(p, "controller_error")
		}
	case "Info", "Warning":
		// Allowlist-classified into safe counters/kinds only
		// (port-forward failures, probe RTT, operate-error
		// kind, tunnel failed); the message text itself is
		// never stored or logged.
		p.applyPsiphonNoticeClassLocked(classifyPsiphonInfoWarning(n.Data.Message))
	case "ActiveTunnel":
		// The tunnel actually carrying port forwards:
		// authoritative protocol + diagnostic ID for the
		// drop line, both validated. Handshake tactics have
		// applied by now, so log the keepalive gates in
		// force for this tunnel (source=active).
		p.psiphonDiagIdentityLocked(n.Data.Protocol, n.Data.DiagnosticID)
		logLine = psiphonKeepaliveParamsLogLine(psiphonActiveConfig.Load(), "active")
	case "ConnectedServer":
		// A server connection succeeded; activation (and
		// ActiveTunnel) follows, or it is discarded. Record
		// the identity only while no tunnel is up, so a
		// candidate dialled during re-establishment cannot
		// rename the live tunnel in the drop line.
		if !p.connected {
			p.psiphonDiagIdentityLocked(n.Data.Protocol, n.Data.DiagnosticID)
		}
	case "TotalBytesTransferred":
		// Cumulative totals for one tunnel, including the
		// final notice operateTunnel emits as it ends —
		// which precedes Tunnels(0), so the drop line
		// carries the tunnel's full totals. A total naming
		// a different tunnel is a late notice: ignore it.
		diagID := psiphonDiagIDSafe(n.Data.DiagnosticID)
		if diagID == "" || p.diag.diagID == "" || diagID == p.diag.diagID {
			if diagID != "" && p.diag.diagID == "" {
				p.diag.diagID = diagID
			}
			if n.Data.Sent >= 0 {
				p.diag.sent = n.Data.Sent
			}
			if n.Data.Received >= 0 {
				p.diag.received = n.Data.Received
			}
		}
	case "ConnectedServerRegion":
		// The exit country straight from tunnel-core, so the
		// card is right even before (or without) the trace
		// lookup in resolvePsiphonExit.
		if r := normalizePsiphonRegion(n.Data.ServerRegion); r != "" {
			p.exitCtry = r
		}
	case "ListeningSocksProxyPort":
		p.socksPort = n.Data.Port
		p.socksUnixPath = ""
	case "ListeningSocksProxyUnixPath":
		// The path is never logged (it names the private data
		// dir); dialPsiphon dials it directly.
		if n.Data.Path != "" {
			// Owner-only, whatever the umask left: the proxy
			// is unauthenticated, the file mode is part of
			// the access control (the private dir is the rest).
			_ = os.Chmod(n.Data.Path, 0o600)
			p.socksUnixPath = n.Data.Path
			p.socksPort = 0
		}
	case "Tunnels":
		was := p.connected
		p.connected = n.Data.Count > 0
		if p.connected {
			p.runConnected = true
			p.lastErr = ""
			p.progress = ""
		}
		if p.connected && !was {
			p.connectedSince = time.Now()
			// Fresh counters for this tunnel (identity from
			// ConnectedServer is kept; ActiveTunnel, which
			// follows Tunnels(1), confirms or replaces it).
			p.diag.resetCountersLocked()
			// Auto reconnect: the new exit may be another
			// country than the last, with the same "auto"
			// namespace — bump the DoH epoch so cached
			// answers and pooled DoH connections from the
			// previous exit are never reused (doh.go).
			if p.region == "" {
				p.dohEpoch = nextDNSEpoch()
			}
			region := p.region
			restartAt := p.restartAt
			p.restartAt = time.Time{}
			// Pin the exit-IP resolver to this generation
			// and epoch, and coalesce: a resolver already
			// running for the same pin will fetch through
			// the (re)connected tunnel, so spawning
			// another only races it to overwrite the
			// exit IP.
			epoch := p.dohEpoch
			startResolver := false
			if !p.exitResolving || p.exitResolveGen != gen ||
				p.exitResolveEpoch != epoch {
				p.exitResolving = true
				p.exitResolveGen = gen
				p.exitResolveEpoch = epoch
				startResolver = true
			}
			p.mu.Unlock()
			if !restartAt.IsZero() {
				// Country-switch latency, teardown +
				// establish, so a slow switch log shows
				// the number instead of guessing (JP
				// switch 44s vs reconnect 9s,
				// 2026-12-28).
				log.Printf("event=psiphon_connected region=%s switch_ms=%d",
					psiphonRegionLabel(region), time.Since(restartAt).Milliseconds())
			} else {
				log.Printf("event=psiphon_connected region=%s", psiphonRegionLabel(region))
			}
			if startResolver {
				go psiphonExitResolver(t, gen, epoch)
			}
			return
		}
		if !p.connected {
			if was && !p.connectedSince.IsZero() {
				logLine = psiphonDroppedLogLine(p.region,
					time.Since(p.connectedSince), p.diag)
			}
			p.connectedSince = time.Time{}
			p.diag = newPsiphonDiag()
			p.exitIP = ""
			p.exitCtry = ""
		}
	}
	p.mu.Unlock()
	if logLine != "" {
		log.Print(logLine)
	}
}

// requestRegionsScanLocked queues a regions filter scan of regions
// for generation gen (single-flight, see handlePsiphonNotice). It
// returns the request the caller must start with
// runPsiphonRegionsScan, or nil when a scan is already running
// (the request then waits as pending). Caller holds p.mu.
func (p *psiphonState) requestRegionsScanLocked(gen int, regions []string) *psiphonRegionsRequest {
	p.regionsSeq++
	req := &psiphonRegionsRequest{gen: gen, seq: p.regionsSeq, regions: regions}
	if p.regionsScanning {
		p.regionsPending = req
		return nil
	}
	p.regionsScanning = true
	return req
}

// psiphonSkipReasonSafe keeps a SkipServerEntry reason only when it
// is one of tunnel-core's fixed formats that carry no address (a
// provider ID hash, a protocol name or a source name); anything
// else is reduced to "other".
func psiphonSkipReasonSafe(reason string) string {
	for _, prefix := range []string{
		"restricted provider ID: ",
		"restricted in-proxy provider ID: ",
		"restricted fronting provider ID: ",
		"server entry source disallowed with upstream proxy: ",
		"protocol does not support upstream proxy: ",
		"protocol does not support tactics request: ",
	} {
		if strings.HasPrefix(reason, prefix) {
			rest := strings.TrimPrefix(reason, prefix)
			if len(rest) <= 40 && strings.IndexFunc(rest, func(r rune) bool {
				return !(r == '-' || r == '_' || r == '*' ||
					(r >= '0' && r <= '9') || (r >= 'A' && r <= 'Z') || (r >= 'a' && r <= 'z'))
			}) < 0 {
				return reason
			}
			return strings.TrimSuffix(prefix, ": ")
		}
	}
	return "other"
}

// handlePsiphonSkip handles tunnel-core's SkipServerEntry notice
// (emitted once per reason per session). The reason is logged in
// its safe form, and a provider/source skip means the tactics now
// in force may have made the chosen region (or others) undialable:
// recount the chosen region at once, so the status says "no
// reachable servers" instead of connecting forever, and re-filter
// the last regions report so such regions leave the list.
func (t *Tunnel) handlePsiphonSkip(gen int, reason string) {
	safe := psiphonSkipReasonSafe(reason)
	t.mu.Lock()
	p := t.psiphon
	t.mu.Unlock()
	if p == nil {
		return
	}
	p.mu.Lock()
	if p.generation != gen || !p.running {
		p.mu.Unlock()
		return
	}
	region := p.region
	var scan *psiphonRegionsRequest
	if len(p.regionsRaw) > 0 {
		scan = p.requestRegionsScanLocked(gen, p.regionsRaw)
	}
	p.mu.Unlock()
	log.Printf("event=psiphon_skip region=%s reason=%q", psiphonRegionLabel(region), safe)
	if scan != nil {
		go runPsiphonRegionsScan(p, scan)
	}
	go p.recheckUsable(gen, region)
}

// runPsiphonRegionsScan is the single-flight regions scan loop:
// scan, apply if still current, then run the newest pending
// request if one arrived meanwhile (see handlePsiphonNotice).
func runPsiphonRegionsScan(p *psiphonState, req *psiphonRegionsRequest) {
	for {
		filtered := filterPsiphonRegionsFn(req.regions)
		sort.Strings(filtered)
		p.mu.Lock()
		if filtered != nil && p.generation == req.gen && p.regionsSeq == req.seq {
			p.regions = filtered
			p.regionsReported = true
		}
		next := p.regionsPending
		p.regionsPending = nil
		if next == nil || next.gen != p.generation {
			// Nothing pending, or the pending request
			// belongs to a superseded generation and its
			// result would be discarded anyway.
			p.regionsScanning = false
			p.mu.Unlock()
			return
		}
		p.mu.Unlock()
		req = next
	}
}

// psiphonExitResolver runs resolvePsiphonExit; a var so tests can
// stub the trace lookup out of notice handling.
var psiphonExitResolver = func(t *Tunnel, gen int, epoch int64) {
	t.resolvePsiphonExit(gen, epoch)
}

// resolvePsiphonExit finds the Psiphon exit IP + country for the Home
// card via the Cloudflare trace endpoint dialled through Psiphon
// (ip= / loc= lines). Best effort with a few retries. The lookup
// is pinned to one (generation, dohEpoch): generation alone was
// not enough, because an Auto reconnect keeps the generation
// while the exit country changes — a resolver from the previous
// exit could fetch through the old exit, apply after the
// reconnect, and overwrite the new exit's IP (or fetch through
// the new exit and race its resolver). A stale pin aborts
// instead of retrying; the reconnect spawns its own resolver.
func (t *Tunnel) resolvePsiphonExit(gen int, epoch int64) {
	t.mu.Lock()
	p := t.psiphon
	t.mu.Unlock()
	if p == nil {
		return
	}
	// applyPsiphonExit clears the flag itself when it applies; the
	// deferred clear is for the paths that end without applying
	// (a later resolver for the same pin may already own the flag
	// after an apply).
	applied := false
	defer func() {
		if applied {
			return
		}
		p.mu.Lock()
		if p.exitResolveGen == gen && p.exitResolveEpoch == epoch {
			p.exitResolving = false
		}
		p.mu.Unlock()
	}()
	// current reports whether the pin still names the live exit.
	current := func() bool {
		p.mu.Lock()
		defer p.mu.Unlock()
		return p.generation == gen && p.dohEpoch == epoch &&
			p.running && p.connected
	}
	for attempt := 0; attempt < 6; attempt++ {
		if attempt > 0 {
			select {
			case <-t.stopCh:
				return
			case <-time.After(10 * time.Second):
			}
		}
		if !current() {
			return
		}
		ip, ctry, err := t.fetchPsiphonExit()
		if err != nil {
			continue
		}
		applied = true
		t.applyPsiphonExit(gen, epoch, ip, ctry)
		return
	}
}

// applyPsiphonExit records the trace lookup's exit IP for one
// (generation, dohEpoch) pin. The trace loc= only fills the
// country when ConnectedServerRegion has not already named it:
// tunnel-core knows the server it connected to, while the trace
// endpoint's geolocation of the exit IP can disagree
// (anycast/registered country) and must not overwrite the
// authoritative region.
func (t *Tunnel) applyPsiphonExit(gen int, epoch int64, ip, ctry string) {
	t.mu.Lock()
	p := t.psiphon
	t.mu.Unlock()
	if p == nil {
		return
	}
	p.mu.Lock()
	if p.generation == gen && p.dohEpoch == epoch && p.connected {
		p.exitIP = ip
		if p.exitCtry == "" && ctry != "" {
			p.exitCtry = ctry
		}
	}
	// The resolver is done once it applied: clear the coalescing
	// flag in the same hold, so a reconnect notice landing between
	// this apply and the resolver's deferred clear still starts a
	// resolver (the Home card kept a blank exit IP otherwise).
	if p.exitResolveGen == gen && p.exitResolveEpoch == epoch {
		p.exitResolving = false
	}
	p.mu.Unlock()
}

func (t *Tunnel) fetchPsiphonExit() (string, string, error) {
	tr := &http.Transport{
		DialContext: func(ctx context.Context, network, addr string) (net.Conn, error) {
			return t.dialPsiphon(ctx, network, addr)
		},
		TLSHandshakeTimeout: 15 * time.Second,
		DisableKeepAlives:   true,
	}
	client := &http.Client{Transport: tr, Timeout: 30 * time.Second}
	resp, err := client.Get(geoipURL)
	if err != nil {
		return "", "", err
	}
	defer resp.Body.Close()
	body, err := io.ReadAll(io.LimitReader(resp.Body, 4096))
	if err != nil {
		return "", "", err
	}
	return parseTraceExit(string(body))
}

// parseTraceExit extracts ip= and loc= from a Cloudflare trace body.
func parseTraceExit(body string) (string, string, error) {
	var ip, loc string
	for _, line := range strings.Split(body, "\n") {
		k, v, ok := strings.Cut(strings.TrimSpace(line), "=")
		if !ok {
			continue
		}
		switch k {
		case "ip":
			ip = v
		case "loc":
			loc = strings.ToUpper(v)
		}
	}
	if net.ParseIP(ip) == nil {
		return "", "", errors.New("no exit ip in trace")
	}
	if len(loc) != 2 {
		loc = ""
	}
	return ip, loc, nil
}

// errPsiphonNotReady is returned (fail-closed) for app dials while
// Psiphon is enabled but its tunnel is not up.
var errPsiphonNotReady = errors.New("psiphon not connected yet")

// errPsiphonSocksRefused / errPsiphonDial classify the other
// Psiphon dial failures, so dialErrKind can map them to fixed
// strings (no addresses) and the app log coalesces the fail-closed
// flood instead of logging every held dial.
var (
	errPsiphonSocksRefused = errors.New("psiphon socks: connect refused")
	errPsiphonSocksFailed  = errors.New("psiphon socks: connect failed")
	errPsiphonDial         = errors.New("psiphon dial failed")
	// errPsiphonSwitchCut: an app dial that was mid-handshake
	// through Psiphon's local SOCKS when a toggle/country change
	// (or the controller's exit) tore that socket down. Expected
	// on every switch — the app redials on the new path — so it
	// is logged as info, not as a dial ERROR (phone log
	// 2026-12-28: "read unix ...sock: use of closed network
	// connection" twice at the RO switch).
	errPsiphonSwitchCut = errors.New("psiphon switch: in-flight dial cut")
	// errPsiphonLocalDest: an app dial to a private/special IPv4
	// literal (RFC1918, loopback, link-local, CGNAT, multicast,
	// unspecified, reserved) while Psiphon is on. The Psiphon exit
	// is a server abroad that refuses these anyway ("exit refused
	// N app dials"), so they are refused locally at once instead
	// of costing a slow round trip through the DNS tunnel. User
	// bypass rules are applied before this (Dial), so a
	// bypassed LAN range still goes direct.
	errPsiphonLocalDest = errors.New("psiphon: private destination refused locally")
)

// psiphonLocalOnlyAddr reports whether host is a non-global IP
// literal (v4 or v6: private, loopback, ULA, link-local, CGNAT,
// multicast, reserved) or a localhost name. Other hostnames are
// never matched: they resolve at the exit/server. localhost is
// matched by name because it would resolve to the Unbar server's
// or Psiphon exit's own loopback (SSRF), never the phone's.
func psiphonLocalOnlyAddr(host string) bool {
	h := strings.ToLower(strings.TrimSuffix(strings.Trim(host, "[]"), "."))
	if h == "localhost" || strings.HasSuffix(h, ".localhost") {
		return true
	}
	a, err := netip.ParseAddr(h)
	if err != nil {
		return false
	}
	return !isGlobalAddr(a)
}

// psiphonExitError is a SOCKS refusal/failure from the Psiphon exit.
// It carries the SOCKS reply code and a coarse destination port
// class (never the address) so the app's "exit refused" summary can
// say what kind of traffic the exit refuses.
type psiphonExitError struct {
	base error
	code byte
	port int
}

func (e *psiphonExitError) Error() string {
	return fmt.Sprintf("%s (%d) [port=%s]", e.base.Error(), e.code, psiphonPortClass(e.port))
}

func (e *psiphonExitError) Unwrap() error { return e.base }

// psiphonPortClassSuffix is " [port=<class>]" for an exit refusal,
// "" otherwise: the redacted dial-error ring keeps the port class
// (never the address) so the app can summarize what the exit
// refuses.
func psiphonPortClassSuffix(err error) string {
	var pe *psiphonExitError
	if errors.As(err, &pe) {
		return " [port=" + psiphonPortClass(pe.port) + "]"
	}
	return ""
}

// psiphonPortClass buckets a destination port without naming it
// exactly (ports can be as identifying as addresses for odd
// services).
func psiphonPortClass(port int) string {
	switch {
	case port == 443 || port == 8443:
		return "https"
	case port == 80 || port == 8080:
		return "http"
	case port == 53 || port == 853:
		return "dns"
	case port > 0 && port < 1024:
		return "low"
	case port >= 1024 && port <= 65535:
		return "high"
	default:
		return "invalid"
	}
}

// psiphonConn marks a connection that exits through Psiphon, so a
// toggle/country change can tell it from a direct geo-bypass
// connection and cut it (cutAppStreamsForPsiphonChange). dest is
// the address the app asked for and telegram whether it names a
// Telegram data centre: the conn's RemoteAddr is only Psiphon's
// local SOCKS socket, so without recording the destination here
// the pipe reapers could not tell a Telegram stream (exempt, see
// pipeConn) from any other. dest is never logged or reported.
type psiphonConn struct {
	net.Conn
	dest     string
	telegram bool
}

func (c *psiphonConn) Unwrap() net.Conn { return c.Conn }

// CloseWrite/CloseRead half-close the wrapped connection (see
// dialTimingConn): the embedded net.Conn does not promote them,
// so the pipe's half-close used to stop here and Psiphon's SOCKS
// server never saw FIN until the full close.
func (c *psiphonConn) CloseWrite() error { return closeWriteErr(c.Conn) }
func (c *psiphonConn) CloseRead() error  { return closeReadErr(c.Conn) }

// psiphonDialHandshakeCap bounds concurrent dialPsiphon SOCKS
// handshakes. Each handshake is an SSH channel open through the
// exit, queued behind app bulk traffic on the DNS tunnel; an app
// opening hundreds of connections at once (browser restore,
// beta17 AT) otherwise floods the tunnel with channel opens and
// port-forward failures, which trigger keepalive probes against
// the same congested pipe. Excess dials queue on ctx; established
// connections hold no slot, so long-lived streams are unbounded.
const psiphonDialHandshakeCap = 32

// psiphonDNSDialHandshakeCap bounds concurrent DoH handshakes
// through Psiphon. It is separate from the app cap above: with
// Psiphon on, resolving a site first needs a DoH dial through
// the exit, and that dial queued behind a browser burst (and
// behind bulk download in the ordered carrier) with the
// shortest timeout in the chain — DNS died silently while
// Telegram (known IPs) and the established download flowed
// (beta22 field report 2026-12-29). Four matches the DoH
// transport's MaxConnsPerHost, so DNS can always open its
// pooled connections without waiting for app slots.
const psiphonDNSDialHandshakeCap = 4

// acquirePsiphonDialSlot takes one handshake slot, queueing until
// one frees or ctx ends. The returned release must be called
// once the handshake finishes (success or failure). dns=true
// takes from the reserved DNS cap instead of the app cap.
func (p *psiphonState) acquirePsiphonDialSlot(ctx context.Context, dns bool) (func(), error) {
	p.mu.Lock()
	if dns {
		if p.dnsDialSem == nil {
			p.dnsDialSem = make(chan struct{}, psiphonDNSDialHandshakeCap)
		}
	} else if p.dialSem == nil {
		p.dialSem = make(chan struct{}, psiphonDialHandshakeCap)
	}
	sem := p.dialSem
	if dns {
		sem = p.dnsDialSem
	}
	p.mu.Unlock()
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	select {
	case sem <- struct{}{}:
		return func() { <-sem }, nil
	case <-ctx.Done():
		return nil, ctx.Err()
	}
}

// dialPsiphon opens a TCP connection to addr through Psiphon's local
// SOCKS proxy. Fail-closed when Psiphon is not connected.
func (t *Tunnel) dialPsiphon(ctx context.Context, network, addr string) (net.Conn, error) {
	return t.dialPsiphonMode(ctx, network, addr, false)
}

// dialPsiphonDNS is dialPsiphon for the DoH transport: same
// fail-closed checks, but the handshake takes a reserved DNS
// slot (psiphonDNSDialHandshakeCap) instead of queueing behind
// app dials.
func (t *Tunnel) dialPsiphonDNS(ctx context.Context, network, addr string) (net.Conn, error) {
	return t.dialPsiphonMode(ctx, network, addr, true)
}

func (t *Tunnel) dialPsiphonMode(ctx context.Context, network, addr string, dns bool) (net.Conn, error) {
	if network != "tcp" && network != "tcp4" && network != "tcp6" {
		return nil, fmt.Errorf("%w: TCP only", errPsiphonDial)
	}
	// The Psiphon exit is IPv4-only: an IPv6 destination fails at
	// once (errIPv6Unavailable, so SOCKS answers network-unreachable
	// and the app falls back to IPv4) instead of a slow SOCKS
	// refusal through the exit. Hostnames still go through: Psiphon
	// resolves them at the exit. Dial already fast-fails this; the
	// guard here covers the DoH/exit-lookup callers too.
	if host, _, err := net.SplitHostPort(addr); err == nil && isIPv6Literal(host) {
		return nil, errIPv6Unavailable
	}
	t.mu.Lock()
	p := t.psiphon
	t.mu.Unlock()
	if p == nil {
		return nil, errPsiphonNotReady
	}
	p.mu.Lock()
	port, unixPath := p.socksPort, p.socksUnixPath
	connected, gen := p.connected, p.generation
	running, enabled := p.running, p.enabled
	p.mu.Unlock()
	if !enabled || !running || !connected || (port == 0 && unixPath == "") {
		return nil, errPsiphonNotReady
	}
	// Cap concurrent handshakes (see psiphonDialHandshakeCap):
	// queue on ctx for a slot before opening another SSH
	// channel through the exit.
	releaseSlot, err := p.acquirePsiphonDialSlot(ctx, dns)
	if err != nil {
		return nil, err
	}
	// The queue can outlive the settings it queued under: a
	// toggle/country change or a drop while waiting must fail
	// closed here rather than handshake through the old exit.
	p.mu.Lock()
	stillQueued := p.generation == gen && p.socksPort == port &&
		p.socksUnixPath == unixPath &&
		p.enabled && p.running && p.connected
	p.mu.Unlock()
	if !stillQueued {
		releaseSlot()
		return nil, errPsiphonNotReady
	}
	// Unix socket in the private data dir when the run has one;
	// the loopback port only on the fallback path.
	dialNetwork, dialAddr := "tcp", net.JoinHostPort("127.0.0.1", strconv.Itoa(port))
	if unixPath != "" {
		dialNetwork, dialAddr = "unix", unixPath
	}
	conn, err := socks5Dial(ctx, dialNetwork, dialAddr, addr)
	// The handshake is over either way: established connections
	// do not hold a slot.
	releaseSlot()
	if err != nil {
		// A toggle/country change (or controller exit) during
		// the handshake tears the socket down and cuts the
		// app's session (cutAppStreamsForPsiphonChange): that
		// is the expected end of an in-flight dial, not a dial
		// failure. The fail-closed kind (socket already gone at
		// connect) stays as it is.
		if !errors.Is(err, errPsiphonNotReady) {
			p.mu.Lock()
			current := p.generation == gen && p.socksPort == port &&
				p.socksUnixPath == unixPath &&
				p.enabled && p.running && p.connected
			p.mu.Unlock()
			if !current {
				return nil, errPsiphonSwitchCut
			}
		}
		return nil, err
	}
	// Recheck after the dial: a toggle/country change during the
	// SOCKS handshake bumps the generation (SetPsiphon does it
	// atomically with the settings change), and this connection
	// exits through the old settings. Established-stream cutting
	// cannot catch it — it is not a session yet — so fail closed
	// here and let the caller redial on the new path.
	p.mu.Lock()
	stillCurrent := p.generation == gen && p.socksPort == port &&
		p.socksUnixPath == unixPath &&
		p.enabled && p.running && p.connected
	p.mu.Unlock()
	if !stillCurrent {
		conn.Close()
		return nil, errPsiphonNotReady
	}
	return &psiphonConn{Conn: conn, dest: addr, telegram: isTelegramHost(addr)}, nil
}

// socks5Dial is a minimal SOCKS5 CONNECT client (no auth; Psiphon's
// local proxy is reached over its private Unix socket, or loopback
// on the fallback path) for dialling through Psiphon. dialNetwork /
// dialAddr name that local proxy ("unix", path) or ("tcp",
// 127.0.0.1:port); addr is the destination to CONNECT to.
func socks5Dial(ctx context.Context, dialNetwork, dialAddr, addr string) (net.Conn, error) {
	host, portStr, err := net.SplitHostPort(addr)
	if err != nil {
		return nil, fmt.Errorf("%w: bad address", errPsiphonDial)
	}
	dstPort, err := strconv.Atoi(portStr)
	if err != nil || dstPort < 1 || dstPort > 65535 {
		return nil, fmt.Errorf("%w: bad port", errPsiphonDial)
	}
	var d net.Dialer
	conn, err := d.DialContext(ctx, dialNetwork, dialAddr)
	if err != nil {
		// A cancelled/timed-out caller is not "Psiphon not
		// connected": under load that mislabelled live dials
		// as fail-closed holds (beta6 phone log 2026-12-28).
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
		return nil, errPsiphonNotReady
	}
	// Respect ctx cancellation during the handshake, not only
	// its deadline: closing the conn unblocks the reads/writes
	// below at once. stop() after a successful handshake keeps
	// a later cancellation from closing the live connection;
	// its result is checked there (see below), not deferred
	// and ignored.
	stop := context.AfterFunc(ctx, func() { conn.Close() })
	// 45s, above tunnel-core's effective port-forward dial
	// timeout (10s x NetworkLatencyMultiplier 4 = 40s, beta22)
	// and inside the callers' 60s dial ctx: Psiphon's own
	// timeout decides a slow channel open, not this deadline
	// cutting it first and holding a handshake slot to 30s.
	deadline := time.Now().Add(45 * time.Second)
	if dl, ok := ctx.Deadline(); ok && dl.Before(deadline) {
		deadline = dl
	}
	_ = conn.SetDeadline(deadline)
	fail := func(err error) (net.Conn, error) {
		stop()
		conn.Close()
		// A cancelled caller closed the conn under the
		// handshake (context.AfterFunc above): report the
		// cancellation, not the resulting "use of closed
		// network connection" read error.
		if cerr := ctx.Err(); cerr != nil {
			return nil, cerr
		}
		return nil, err
	}
	// Greeting: version 5, one method, no-auth.
	if _, err := conn.Write([]byte{0x05, 0x01, 0x00}); err != nil {
		return fail(err)
	}
	buf := make([]byte, 512)
	if _, err := io.ReadFull(conn, buf[:2]); err != nil {
		return fail(err)
	}
	if buf[0] != 0x05 || buf[1] != 0x00 {
		return fail(fmt.Errorf("%w: no-auth refused", errPsiphonDial))
	}
	// CONNECT request.
	req := []byte{0x05, 0x01, 0x00}
	if ip := net.ParseIP(host); ip != nil {
		if ip4 := ip.To4(); ip4 != nil {
			req = append(req, 0x01)
			req = append(req, ip4...)
		} else {
			req = append(req, 0x04)
			req = append(req, ip.To16()...)
		}
	} else {
		if len(host) > 255 {
			return fail(fmt.Errorf("%w: host too long", errPsiphonDial))
		}
		req = append(req, 0x03, byte(len(host)))
		req = append(req, host...)
	}
	req = append(req, byte(dstPort>>8), byte(dstPort))
	if _, err := conn.Write(req); err != nil {
		return fail(err)
	}
	if _, err := io.ReadFull(conn, buf[:4]); err != nil {
		return fail(err)
	}
	if buf[0] != 0x05 || buf[1] != 0x00 {
		// tunnel-core replies general-failure (1) for most exit
		// dial failures and connection-refused (5) only for an
		// SSH channel rejection. Keep them apart: neither means
		// Psiphon is disconnected (beta6 phone log 2026-12-28:
		// connected PL, traffic flowing, yet the app log said
		// "not connected yet" every 30s).
		if buf[1] == 0x05 {
			return fail(&psiphonExitError{base: errPsiphonSocksRefused, code: buf[1], port: dstPort})
		}
		return fail(&psiphonExitError{base: errPsiphonSocksFailed, code: buf[1], port: dstPort})
	}
	// Skip the bound address.
	var skip int
	switch buf[3] {
	case 0x01:
		skip = 4 + 2
	case 0x04:
		skip = 16 + 2
	case 0x03:
		if _, err := io.ReadFull(conn, buf[:1]); err != nil {
			return fail(err)
		}
		skip = int(buf[0]) + 2
	default:
		return fail(fmt.Errorf("%w: bad reply", errPsiphonDial))
	}
	if _, err := io.ReadFull(conn, buf[:skip]); err != nil {
		return fail(err)
	}
	// Deregister the cancellation closer and check the result:
	// stop() == false means ctx was cancelled and the closer
	// already ran or is running, so the conn is closed or about
	// to close — returning it as a successful dial would hand
	// the caller a dead connection with a nil error. stop()
	// == true means the closer will never run; a cancellation
	// that landed without it firing is caught by ctx.Err().
	if !stop() {
		conn.Close()
		if err := ctx.Err(); err != nil {
			return nil, err
		}
		return nil, errPsiphonDial
	}
	if err := ctx.Err(); err != nil {
		conn.Close()
		return nil, err
	}
	_ = conn.SetDeadline(time.Time{})
	return conn, nil
}

func randomHex(n int) string {
	b := make([]byte, n)
	if _, err := rand.Read(b); err != nil {
		// crypto/rand failure is effectively impossible; fall back
		// to a time-derived value rather than an empty credential.
		return fmt.Sprintf("%x", time.Now().UnixNano())
	}
	return hex.EncodeToString(b)
}

// psiphonStats is the Stats() snapshot of Psiphon state.
type psiphonStats struct {
	Enabled   bool
	Connected bool
	Running   bool
	Attempts  int
	LastErr   string
	Region    string
	Regions   []string
	// RegionsReported: Regions is a completed report (empty
	// means no usable region), not "nothing reported yet".
	RegionsReported bool
	ExitIP          string
	ExitCtry        string
	// Progress is the current progress line (see
	// psiphonState.progress), "" when there is nothing to say.
	Progress string
}

func (t *Tunnel) psiphonSnapshot() psiphonStats {
	t.mu.Lock()
	p := t.psiphon
	t.mu.Unlock()
	if p == nil {
		return psiphonStats{Regions: []string{}}
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	regions := append([]string{}, p.regions...)
	if regions == nil {
		regions = []string{}
	}
	return psiphonStats{
		Enabled:         p.enabled,
		Connected:       p.connected,
		Running:         p.running,
		Attempts:        p.attempts,
		LastErr:         p.lastErr,
		Region:          p.region,
		Regions:         regions,
		RegionsReported: p.regionsReported && !p.bootstrapping,
		ExitIP:          p.exitIP,
		ExitCtry:        p.exitCtry,
		Progress:        p.progress,
	}
}

// psiphonConnectionWorkers is tunnel-core's ConnectionWorkerPoolSize
// (see psiphonConfigJSON).
const psiphonConnectionWorkers = 3

// psiphonUpstreamCredsFile holds the internal upstream SOCKS
// credentials and last port inside the Psiphon data dir (0600).
const psiphonUpstreamCredsFile = "upstream-socks.json"

// psiphonUpstreamCreds is the persisted internal upstream SOCKS
// identity. Never logged.
type psiphonUpstreamCreds struct {
	User string `json:"u"`
	Pass string `json:"p"`
	Port int    `json:"port"`
}

// loadPsiphonUpstreamCreds returns the stored credentials for
// dataDir, or fresh random ones (saved at once) when the file is
// missing, unreadable or malformed. A file readable by others is
// treated as compromised and replaced.
func loadPsiphonUpstreamCreds(dataDir string) psiphonUpstreamCreds {
	path := filepath.Join(dataDir, psiphonUpstreamCredsFile)
	if fi, err := os.Stat(path); err == nil && fi.Mode().IsRegular() && fi.Mode().Perm()&0o077 == 0 {
		if b, err := os.ReadFile(path); err == nil {
			var c psiphonUpstreamCreds
			if json.Unmarshal(b, &c) == nil && psiphonCredValid(c.User) && psiphonCredValid(c.Pass) {
				if c.Port < 0 || c.Port > 65535 {
					c.Port = 0
				}
				return c
			}
		}
	}
	c := psiphonUpstreamCreds{User: randomHex(16), Pass: randomHex(16)}
	savePsiphonUpstreamCreds(dataDir, c)
	return c
}

// psiphonCredValid: 32 lowercase hex chars, as randomHex(16) makes.
func psiphonCredValid(v string) bool {
	if len(v) != 32 {
		return false
	}
	_, err := hex.DecodeString(v)
	return err == nil && strings.ToLower(v) == v
}

// savePsiphonUpstreamCreds writes c atomically with mode 0600. A
// failure only costs replay on the next run, so it is logged (no
// values) and otherwise ignored.
func savePsiphonUpstreamCreds(dataDir string, c psiphonUpstreamCreds) {
	b, err := json.Marshal(c)
	if err != nil {
		return
	}
	path := filepath.Join(dataDir, psiphonUpstreamCredsFile)
	tmp, err := os.CreateTemp(dataDir, ".upstream-*")
	if err != nil {
		log.Printf("event=psiphon_upstream_creds_save_failed")
		return
	}
	tmpName := tmp.Name()
	ok := false
	defer func() {
		if !ok {
			_ = os.Remove(tmpName)
		}
	}()
	if tmp.Chmod(0o600) != nil {
		_ = tmp.Close()
		return
	}
	if _, err := tmp.Write(b); err != nil {
		_ = tmp.Close()
		return
	}
	if tmp.Close() != nil {
		return
	}
	if os.Rename(tmpName, path) != nil {
		log.Printf("event=psiphon_upstream_creds_save_failed")
		return
	}
	ok = true
}

// listenPsiphonUpstream binds the internal upstream SOCKS on the
// last port when it is still free (a stable URL keeps replay),
// else on a fresh one.
func listenPsiphonUpstream(port int, user, pass string, t *Tunnel, setup func(*socksServer)) (*socksServer, error) {
	if port > 0 {
		if s, err := newSocksServerOn("127.0.0.1", port, user, pass, t, true, setup); err == nil {
			return s, nil
		}
	}
	return newSocksServerOn("127.0.0.1", 0, user, pass, t, true, setup)
}
