// ControlServer is the local HTTP/JSON control API for the Windows
// sidecar (unbar-core.exe). See windows/control-api.md (v1).
//
// The API listens on 127.0.0.1 only, on an ephemeral port chosen by the
// sidecar main, and every request must carry
// "Authorization: Bearer <token>" where the token is the random
// per-run secret the UI generated and passed to the core over stdin.
// Possession of the token IS the authorization in v1: there are no
// roles or scopes, and only the spawning UI knows the token.
//
// Error strings never contain a destination, the token, or a proxy
// password: validation failures use fixed messages, and opaque core
// errors are checked for the request's secrets before being returned.
package core

import (
	"crypto/subtle"
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/netip"
	"os"
	"runtime"
	"strings"
	"sync"
	"time"
)

const (
	controlAPIVersion  = 1
	controlCoreVersion = "1.1.0"
	controlSoarVersion = "v0.2.7"
	// controlToolchain is the Go toolchain the sidecar is built with.
	// It is a fixed string (not runtime.Version) because the UI shows
	// the toolchain the release was built with, matching the review
	// doc's version table.
	controlToolchain = "go-legacy-win7 1.27.4-1"

	// maxConnectBody is the largest /v1/connect request body accepted.
	// 1 MiB: a connect may carry the saved resolver pool, the
	// user's own list and up to 5000 bypass domains.
	maxConnectBody = 1 << 20
)

// connectConfig is the stored configuration of the current (or most
// recent) connection, used to fill in /v1/status alongside Stats().
// It is kept after disconnect so the UI still shows which server was
// last used; ConnectedAt is zero once disconnected.
type connectConfig struct {
	Name      string
	Zone      string
	Country   string
	SocksPort int
	HTTPPort  int
	SocksOn   bool
	HTTPOn    bool
	// Lan is whether the proxies of this connection listen on all
	// interfaces instead of loopback only; BindHost is the
	// display form ("0.0.0.0" when Lan, "127.0.0.1" otherwise).
	// Auth is whether this connection requires the shared proxy
	// username/password; false means the proxies run without
	// authentication (the stored credentials are untouched).
	Lan      bool
	BindHost string
	Auth     bool
	// Mode is "proxy" or "vpn". GeoBypass/BypassCount/
	// BwDownKBps/BwUpKBps echo what was actually applied to the
	// Tunnel, so the UI can prove the settings reached the core.
	// VpnSocksPort is the internal bridge SOCKS port (VPN only).
	Mode string
	// PsiphonEnabled/PsiphonRegion echo the Psiphon choice applied
	// to this connection (region "" = Auto/fastest);
	// PsiphonShowOnHome is the Home-row display choice (default
	// on, Android parity) — plumbing only, no core behaviour.
	PsiphonEnabled    bool
	PsiphonRegion     string
	PsiphonShowOnHome bool
	GeoBypass         bool
	BypassCount       int
	BwDownKBps        int
	BwUpKBps          int
	VpnSocksPort      int
	ConnectedAt       time.Time
}

// ControlServer wraps a *Tunnel behind the v1 control API.
type ControlServer struct {
	token []byte
	// failover is the shared server-failover policy (failover.go,
	// the same one Android and iOS use) behind /v1/failover: the UI
	// feeds it connect events and asks it for verdicts. It lives
	// for the whole sidecar run: a manual connect resets it, so its
	// history never outlives the user's own choice.
	failover         *FailoverPolicy
	defaultSocksPort int
	defaultHTTPPort  int

	// geoDir is the folder for the downloaded geo lists, set once
	// by main (SetGeoDir); every new Tunnel gets it at connect, and
	// the geo endpoints use it for the dedicated geo tunnel.
	geoDir string
	// psiphonDir is Psiphon's data folder (server list/datastore),
	// set once by main (SetPsiphonDir); every connect hands it to
	// Tunnel.SetPsiphon. Empty + Psiphon requested = connect
	// refused (fail closed, never a silent Unbar-only session).
	psiphonDir string
	// psiphonShowOnHome is the stored Home-row display choice,
	// default true; connect/live-settings update it and status
	// echoes it even while disconnected.
	psiphonShowOnHome bool
	// geoTun is the dedicated Tunnel the geo endpoints use while
	// disconnected (never started, so its downloads go direct).
	// Kept so /v1/geo/refresh and /v1/geo read the same state.
	geoTun *Tunnel
	// netTestTun is the dedicated throwaway Tunnel for network
	// tests that do not run on the live tunnel (no live tunnel, or
	// zone/pubkey given). It is never started; a test only reads its
	// zone/key (via SetVetCredentials) and probes resolvers.
	// Kept so a second start while its test runs is a 409, and so
	// /v1/nettest can keep reading its result.
	netTestTun *Tunnel
	// lastNetTest is the Tunnel the most recent network test ran on
	// (the live tunnel or netTestTun); /v1/nettest reads its result.
	lastNetTest *Tunnel
	// scanTun is the dedicated Tunnel a resolver scan runs on while
	// disconnected (never started; the scan only reads its vet
	// credentials and probe list, like Android's bridge tunnel
	// object). Kept so /v1/scan keeps reading its result and a
	// second start can see the running scan.
	scanTun *Tunnel
	// lastScan is the Tunnel the most recent resolver scan ran on
	// (the live tunnel or scanTun); /v1/scan and stop/pause/resume
	// act on it, so they keep working after a disconnect mid-scan.
	lastScan *Tunnel

	mu  sync.RWMutex
	tun *Tunnel
	cfg connectConfig

	// done is closed when /v1/shutdown is requested (after the
	// response is flushed). The sidecar main waits on it.
	done     chan struct{}
	doneOnce sync.Once

	// shutdownOnce guards the stop-everything-and-exit path so a
	// concurrent watchdog/signal shutdown cannot run it twice.
	shutdownOnce sync.Once
}

// NewControlServer creates a ControlServer. The token must be
// non-empty; an empty token panics (fail closed: a control server
// with no token would accept nothing, so refusing to build one is
// the only safe behaviour, and it is a programming error to try).
func NewControlServer(token string) *ControlServer {
	if token == "" {
		panic("control: token must not be empty")
	}
	return &ControlServer{token: []byte(token), done: make(chan struct{}), failover: NewFailoverPolicy(), psiphonShowOnHome: true}
}

// SetDefaultProxyPorts stores the fallback SOCKS/HTTP ports for this
// run (from the sidecar's stdin config). A /v1/connect request that
// leaves a port at 0 uses the default; a default of 0 means that
// proxy is disabled for the run.
func (s *ControlServer) SetDefaultProxyPorts(socksPort, httpPort int) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.defaultSocksPort = socksPort
	s.defaultHTTPPort = httpPort
}

// SetGeoDir stores the folder for the downloaded geo lists (set once
// by main; see core/cmd/unbar-core). Every Tunnel created by
// /v1/connect gets it, and the geo endpoints use it for the dedicated
// geo tunnel while disconnected.
func (s *ControlServer) SetGeoDir(dir string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.geoDir = dir
}

func (s *ControlServer) getGeoDir() string {
	s.mu.RLock()
	defer s.mu.RUnlock()
	return s.geoDir
}

// SetPsiphonDir stores Psiphon's data folder (set once by main;
// see core/cmd/unbar-core). It must be an absolute path in the
// app-private data area: Psiphon's local SOCKS Unix socket (where
// supported) and its datastore live there.
func (s *ControlServer) SetPsiphonDir(dir string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.psiphonDir = dir
}

func (s *ControlServer) getPsiphonDir() string {
	s.mu.RLock()
	defer s.mu.RUnlock()
	return s.psiphonDir
}

// geoTunnel returns the Tunnel the geo endpoints use: the live tunnel
// when connected, else the lazily-created dedicated geo tunnel (with
// the geo dir set, so it reads the lists on disk). Kept on the
// server so /v1/geo/refresh and /v1/geo read the same state. The dir
// is (re-)applied on every call: SetGeoDir reloads the lists from
// disk, so the info stays true when the files changed under a
// different tunnel — e.g. a refresh that ran on the live tunnel
// before disconnect, or on the dedicated tunnel while disconnected.
// (Re-applying never touches Updating/Error: those live only in the
// tunnel that ran the update.)
func (s *ControlServer) geoTunnel() *Tunnel {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.tun != nil {
		if s.geoDir != "" {
			s.tun.SetGeoDir(s.geoDir)
		}
		return s.tun
	}
	if s.geoTun == nil {
		s.geoTun = NewTunnel()
	}
	if s.geoDir != "" {
		s.geoTun.SetGeoDir(s.geoDir)
	}
	return s.geoTun
}

// netTestThrowaway returns the dedicated throwaway Tunnel for network
// tests that do not run on the live tunnel. It is never started.
func (s *ControlServer) netTestThrowaway() *Tunnel {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.netTestTun == nil {
		s.netTestTun = NewTunnel()
	}
	return s.netTestTun
}

// scanThrowaway returns the dedicated Tunnel for resolver scans
// that run while disconnected. It is never started.
func (s *ControlServer) scanThrowaway() *Tunnel {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.scanTun == nil {
		s.scanTun = NewTunnel()
	}
	return s.scanTun
}

// scanRunningOn reports whether a resolver scan is currently
// running on tun (nil-safe).
func scanRunningOn(tun *Tunnel) bool {
	if tun == nil {
		return false
	}
	snap, err := parseStats(tun.Stats())
	return err == nil && snap.ScanRunning
}

// scanTarget returns the Tunnel scan stop/pause/resume/get act on:
// the one the most recent scan ran on, else the live tunnel.
func (s *ControlServer) scanTarget() *Tunnel {
	s.mu.RLock()
	last := s.lastScan
	s.mu.RUnlock()
	if last != nil {
		return last
	}
	tun, _ := s.snapshot()
	return tun
}

// netTestRunning reports whether a network test is currently running
// on tun (nil-safe).
func netTestRunning(tun *Tunnel) bool {
	if tun == nil {
		return false
	}
	var r struct {
		Running bool `json:"running"`
	}
	_ = json.Unmarshal([]byte(tun.NetworkTestResult()), &r)
	return r.Running
}

// Done returns a channel closed when /v1/shutdown is requested.
func (s *ControlServer) Done() <-chan struct{} { return s.done }

// Start listens on addr (which must be a 127.0.0.1 loopback address)
// and serves the API in the background. It returns the bound address.
func (s *ControlServer) Start(addr string) (net.Addr, error) {
	if err := checkLoopbackAddr(addr); err != nil {
		return nil, err
	}
	ln, err := net.Listen("tcp", addr)
	if err != nil {
		return nil, err
	}
	go s.Serve(ln)
	return ln.Addr(), nil
}

// Serve serves the API on ln. The listener must already be bound to
// a loopback address; anything else is refused.
func (s *ControlServer) Serve(ln net.Listener) error {
	if err := checkLoopbackListener(ln); err != nil {
		return err
	}
	mux := http.NewServeMux()
	mux.HandleFunc("/v1/version", s.withAuth(s.handleVersion))
	mux.HandleFunc("/v1/status", s.withAuth(s.handleStatus))
	mux.HandleFunc("/v1/stats", s.withAuth(s.handleStats))
	mux.HandleFunc("/v1/connect", s.withAuth(s.handleConnect))
	mux.HandleFunc("/v1/disconnect", s.withAuth(s.handleDisconnect))
	mux.HandleFunc("/v1/scan/start", s.withAuth(s.handleScanStart))
	mux.HandleFunc("/v1/scan/stop", s.withAuth(s.handleScanStop))
	mux.HandleFunc("/v1/scan/pause", s.withAuth(s.handleScanPause))
	mux.HandleFunc("/v1/scan/resume", s.withAuth(s.handleScanResume))
	mux.HandleFunc("/v1/scan", s.withAuth(s.handleScan))
	mux.HandleFunc("/v1/test-server", s.withAuth(s.handleTestServer))
	mux.HandleFunc("/v1/nettest/start", s.withAuth(s.handleNetTestStart))
	mux.HandleFunc("/v1/nettest/stop", s.withAuth(s.handleNetTestStop))
	mux.HandleFunc("/v1/nettest", s.withAuth(s.handleNetTest))
	mux.HandleFunc("/v1/fetch-https", s.withAuth(s.handleFetchHTTPS))
	mux.HandleFunc("/v1/geo/refresh", s.withAuth(s.handleGeoRefresh))
	mux.HandleFunc("/v1/geo", s.withAuth(s.handleGeo))
	mux.HandleFunc("/v1/live-settings", s.withAuth(s.handleLiveSettings))
	mux.HandleFunc("/v1/failover", s.withAuth(s.handleFailover))
	mux.HandleFunc("/v1/shutdown", s.withAuth(s.handleShutdown))
	srv := &http.Server{Handler: mux, ReadHeaderTimeout: 5 * time.Second}
	return srv.Serve(ln)
}

// checkLoopbackAddr rejects any address whose IP is not loopback.
// An empty host (":8080") would bind all interfaces, and a hostname
// such as "localhost" is not an IP at all, so both are rejected; the
// caller must pass an explicit 127.0.0.1 (or::1) address.
func checkLoopbackAddr(addr string) error {
	host, _, err := net.SplitHostPort(addr)
	if err != nil {
		return fmt.Errorf("control: bad listen address: %w", err)
	}
	ip := net.ParseIP(host)
	if ip == nil || !ip.IsLoopback() {
		return errors.New("control: listen address must be 127.0.0.1 (loopback only)")
	}
	return nil
}

func checkLoopbackListener(ln net.Listener) error {
	addr, ok := ln.Addr().(*net.TCPAddr)
	if !ok || addr == nil || !addr.IP.IsLoopback() {
		return errors.New("control: listener must be bound to 127.0.0.1 (loopback only)")
	}
	return nil
}

// withAuth is the auth middleware: every endpoint requires
// "Authorization: Bearer <token>", compared in constant time.
// Missing or wrong token -> 401 JSON. No exceptions, not even
// /v1/version.
func (s *ControlServer) withAuth(next http.HandlerFunc) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		if !s.authorized(r) {
			writeError(w, http.StatusUnauthorized, "unauthorized")
			return
		}
		next(w, r)
	}
}

func (s *ControlServer) authorized(r *http.Request) bool {
	const prefix = "Bearer "
	h := r.Header.Get("Authorization")
	if !strings.HasPrefix(h, prefix) {
		return false
	}
	got := []byte(strings.TrimPrefix(h, prefix))
	if len(got) != len(s.token) {
		return false
	}
	return subtle.ConstantTimeCompare(got, s.token) == 1
}

func writeJSON(w http.ResponseWriter, status int, v any) {
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(v)
}

func writeOK(w http.ResponseWriter) {
	writeJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func writeError(w http.ResponseWriter, status int, msg string) {
	writeJSON(w, status, map[string]any{"ok": false, "error": msg})
}

// requireMethod writes the 405 and reports false when the request
// method is not the endpoint's one allowed method.
func requireMethod(w http.ResponseWriter, r *http.Request, method string) bool {
	if r.Method != method {
		writeError(w, http.StatusMethodNotAllowed, "method not allowed")
		return false
	}
	return true
}

// decodeBody decodes one bounded JSON request body; on failure it
// writes the 400 and reports false. The body is never echoed.
func decodeBody(w http.ResponseWriter, r *http.Request, dst any) bool {
	dec := json.NewDecoder(http.MaxBytesReader(w, r.Body, maxConnectBody))
	if err := dec.Decode(dst); err != nil {
		writeError(w, http.StatusBadRequest, "invalid request body")
		return false
	}
	return true
}

// sanitizeError returns err's message unless it contains one of the
// request's secrets (zone, pubkey, token, proxy credentials), in
// which case it returns a generic message instead. Error strings
// must never carry a destination, token, or proxy password.
func (s *ControlServer) sanitizeError(err error, secrets ...string) string {
	if err == nil {
		return ""
	}
	msg := err.Error()
	for _, secret := range secrets {
		if secret != "" && strings.Contains(msg, secret) {
			return "operation failed"
		}
	}
	return msg
}

// --- version ---

type versionResponse struct {
	API       int    `json:"api"`
	Core      string `json:"core"`
	Soar      string `json:"soar"`
	Go        string `json:"go"`
	Toolchain string `json:"toolchain"`
	OS        string `json:"os"`
	Arch      string `json:"arch"`
}

func (s *ControlServer) handleVersion(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodGet) {
		return
	}
	writeJSON(w, http.StatusOK, versionResponse{
		API:       controlAPIVersion,
		Core:      controlCoreVersion,
		Soar:      controlSoarVersion,
		Go:        runtime.Version(),
		Toolchain: controlToolchain,
		OS:        runtime.GOOS,
		Arch:      runtime.GOARCH,
	})
}

// --- stats helpers ---

// statsSnapshot is the subset of Stats() fields /v1/status and
// /v1/scan need. Numbers are decoded as json.Number so large
// counters survive without float rounding.
type statsSnapshot struct {
	State               string `json:"state"`
	ServerIP            string `json:"serverIP"`
	ServerCountry       string `json:"serverCountry"`
	Established         bool   `json:"established"`
	ServerSilentMs      int64  `json:"serverSilentMs"`
	ResolverErrAgoMs    int64  `json:"resolverErrAgoMs"`
	ServerEverAuth      bool   `json:"serverEverAuth"`
	RTTMs               int64  `json:"rttMs"`
	HealthyResolvers    int    `json:"healthyResolvers"`
	TotalResolvers      int    `json:"totalResolvers"`
	ActiveStreams       int    `json:"activeStreams"`
	Up                  uint64 `json:"up"`
	Down                uint64 `json:"down"`
	WireUp              uint64 `json:"wireUp"`
	WireDown            uint64 `json:"wireDown"`
	RawUp               uint64 `json:"rawUp"`
	RawDown             uint64 `json:"rawDown"`
	ScanRunning         bool   `json:"scanRunning"`
	ScanPaused          bool   `json:"scanPaused"`
	RespondingResolvers int    `json:"respondingResolvers"`
	ScanVerifiedCount   int    `json:"scanVerifiedCount"`
	// ScanVerified is the stage-2 (Soar-verified) list of the last
	// full scan, the one Android saves as the scanned list's pool.
	ScanVerified       []verifiedResolver `json:"scanVerified"`
	ScanStage          int                `json:"scanStage"`
	ScanTotal          int                `json:"scanTotal"`
	TestedResolvers    int                `json:"testedResolvers"`
	ScanDone           bool               `json:"scanDone"`
	EffectiveMaxAnswer int                `json:"effectiveMaxAnswer"`
	EffectiveMtu       int                `json:"effectiveMtu"`
	// VerifiedResolvers is the live session's Soar-verified paths,
	// ProbeResolvers the 30 s background loop's current list (a
	// handed resolver missing from it was evicted) and
	// NetworkResolvers the session's network DNS (never stored in a
	// pool). The UI's session-pool saver reads them from /v1/status,
	// like Android's stats loop (TunnelManager.syncVerifiedResolvers).
	VerifiedResolvers []verifiedResolver `json:"verifiedResolvers"`
	ProbeResolvers    []string           `json:"probeResolvers"`
	NetworkResolvers  []string           `json:"networkResolvers"`
	// Psiphon-in-Unbar state (Stats() psiphon* fields, 1.1.0).
	PsiphonEnabled         bool     `json:"psiphonEnabled"`
	PsiphonConnected       bool     `json:"psiphonConnected"`
	PsiphonRunning         bool     `json:"psiphonRunning"`
	PsiphonAttempts        int      `json:"psiphonAttempts"`
	PsiphonLastErr         string   `json:"psiphonLastErr"`
	PsiphonRegion          string   `json:"psiphonRegion"`
	PsiphonRegions         []string `json:"psiphonRegions"`
	PsiphonRegionsReported bool     `json:"psiphonRegionsReported"`
	PsiphonExitIP          string   `json:"psiphonExitIP"`
	PsiphonExitCountry     string   `json:"psiphonExitCountry"`
	PsiphonProgress        string   `json:"psiphonProgress"`
}

func parseStats(jsonStr string) (statsSnapshot, error) {
	var snap statsSnapshot
	dec := json.NewDecoder(strings.NewReader(jsonStr))
	dec.UseNumber()
	if err := dec.Decode(&snap); err != nil {
		return snap, err
	}
	return snap, nil
}

// snapshot returns the live Tunnel (or nil) plus a copy of the
// connect config. The caller must not hold s.mu while using the
// Tunnel: Stats() and the proxy methods are thread-safe on their own.
func (s *ControlServer) snapshot() (*Tunnel, connectConfig) {
	s.mu.RLock()
	defer s.mu.RUnlock()
	return s.tun, s.cfg
}

// --- status ---

type statusResponse struct {
	Connected     bool   `json:"connected"`
	State         string `json:"state"`
	ServerName    string `json:"serverName"`
	Zone          string `json:"zone"`
	Country       string `json:"country"`
	ServerIP      string `json:"serverIP"`
	ServerCountry string `json:"serverCountry"`
	SocksOn       bool   `json:"socksOn"`
	HTTPOn        bool   `json:"httpOn"`
	SocksPort     int    `json:"socksPort"`
	HTTPPort      int    `json:"httpPort"`
	// Lan reports whether the proxies listen on all interfaces
	// instead of loopback only; BindHost is the display
	// form ("0.0.0.0" when Lan, "127.0.0.1" otherwise, "" when no
	// connection has ever been made in this run). Auth reports
	// whether the live connection requires the shared proxy
	// username/password (false: the proxies run without
	// authentication; also false before any connect).
	Lan              bool   `json:"lan"`
	BindHost         string `json:"bindHost"`
	Auth             bool   `json:"auth"`
	Mode             string `json:"mode"`
	GeoBypass        bool   `json:"geoBypass"`
	BypassCount      int    `json:"bypassCount"`
	BwDownKBps       int    `json:"bwDownKBps"`
	BwUpKBps         int    `json:"bwUpKBps"`
	VpnSocksPort     int    `json:"vpnSocksPort"`
	UptimeMs         int64  `json:"uptimeMs"`
	Established      bool   `json:"established"`
	ServerSilentMs   int64  `json:"serverSilentMs"`
	ResolverErrAgoMs int64  `json:"resolverErrAgoMs"`
	ServerEverAuth   bool   `json:"serverEverAuth"`
	RTTMs            int64  `json:"rttMs"`
	HealthyResolvers int    `json:"healthyResolvers"`
	TotalResolvers   int    `json:"totalResolvers"`
	ActiveStreams    int    `json:"activeStreams"`
	Up               uint64 `json:"up"`
	Down             uint64 `json:"down"`
	WireUp           uint64 `json:"wireUp"`
	WireDown         uint64 `json:"wireDown"`
	// RawUp / RawDown count every DNS byte the network carried
	// (queries, answers, empty polls, resends, headers): what the
	// data plan pays. Android counts usage with these; 0 when
	// the core has no raw counters.
	RawUp   uint64 `json:"rawUp"`
	RawDown uint64 `json:"rawDown"`
	// EffectiveMaxAnswer is the largest DNS answer size (bytes) a
	// healthy/verified path has accepted in Auto, 0 before any
	// measurement. EffectiveMtu is the tunnel MTU in effect; while
	// disconnected it is the measured Auto value for the next
	// connect. Both let Settings show what Auto measured/set.
	EffectiveMaxAnswer int `json:"effectiveMaxAnswer"`
	EffectiveMtu       int `json:"effectiveMtu"`
	// VerifiedResolvers / ProbeResolvers / NetworkResolvers: the
	// session's resolver lists from Stats() (see statsSnapshot), for
	// the UI's session-pool saver. Always JSON arrays, empty while
	// disconnected or when the core has none.
	VerifiedResolvers []verifiedResolver `json:"verifiedResolvers"`
	ProbeResolvers    []string           `json:"probeResolvers"`
	NetworkResolvers  []string           `json:"networkResolvers"`
	// Psiphon (1.1.0): Enabled/Region/ShowOnHome echo the applied
	// choice (Region "" = Auto/fastest; ShowOnHome default true);
	// the rest is live state from Stats() while connected, zeroed
	// while disconnected. Regions is the usable-country list
	// Psiphon reported (no-usable countries already hidden by the
	// core); RegionsReported false means "not reported yet", so
	// the UI keeps its last known list. LastErr/Progress are fixed
	// kinds, never addresses. ExitIP/ExitCountry are the Psiphon
	// exit when connected.
	PsiphonEnabled         bool     `json:"psiphonEnabled"`
	PsiphonRegion          string   `json:"psiphonRegion"`
	PsiphonShowOnHome      bool     `json:"psiphonShowOnHome"`
	PsiphonConnected       bool     `json:"psiphonConnected"`
	PsiphonRunning         bool     `json:"psiphonRunning"`
	PsiphonAttempts        int      `json:"psiphonAttempts"`
	PsiphonLastErr         string   `json:"psiphonLastErr"`
	PsiphonRegions         []string `json:"psiphonRegions"`
	PsiphonRegionsReported bool     `json:"psiphonRegionsReported"`
	PsiphonExitIP          string   `json:"psiphonExitIP"`
	PsiphonExitCountry     string   `json:"psiphonExitCountry"`
	PsiphonProgress        string   `json:"psiphonProgress"`
}

// setResolverLists copies the session's resolver lists into resp,
// never leaving a nil slice (which would encode as null).
func (resp *statusResponse) setResolverLists(snap statsSnapshot) {
	resp.VerifiedResolvers = append([]verifiedResolver{}, snap.VerifiedResolvers...)
	resp.ProbeResolvers = append([]string{}, snap.ProbeResolvers...)
	resp.NetworkResolvers = append([]string{}, snap.NetworkResolvers...)
}

func (s *ControlServer) handleStatus(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodGet) {
		return
	}
	tun, cfg := s.snapshot()
	resp := statusResponse{
		Connected:        tun != nil,
		State:            "disconnected",
		ServerName:       cfg.Name,
		Zone:             cfg.Zone,
		Country:          cfg.Country,
		SocksOn:          cfg.SocksOn,
		HTTPOn:           cfg.HTTPOn,
		SocksPort:        cfg.SocksPort,
		HTTPPort:         cfg.HTTPPort,
		Lan:              cfg.Lan,
		BindHost:         cfg.BindHost,
		Auth:             cfg.Auth,
		Mode:             cfg.Mode,
		GeoBypass:        cfg.GeoBypass,
		BypassCount:      cfg.BypassCount,
		BwDownKBps:       cfg.BwDownKBps,
		BwUpKBps:         cfg.BwUpKBps,
		VpnSocksPort:     cfg.VpnSocksPort,
		ServerSilentMs:   -1,
		ResolverErrAgoMs: -1,
		EffectiveMtu:     measuredAutoMTU(),
		PsiphonEnabled:   cfg.PsiphonEnabled,
		PsiphonRegion:    cfg.PsiphonRegion,
		PsiphonRegions:   []string{},
	}
	s.mu.RLock()
	resp.PsiphonShowOnHome = s.psiphonShowOnHome
	s.mu.RUnlock()
	resp.setResolverLists(statsSnapshot{})
	if tun == nil {
		writeJSON(w, http.StatusOK, resp)
		return
	}
	snap, err := parseStats(tun.Stats())
	if err != nil {
		writeError(w, http.StatusInternalServerError, "could not read tunnel stats")
		return
	}
	resp.State = snap.State
	resp.ServerIP = snap.ServerIP
	resp.ServerCountry = snap.ServerCountry
	resp.Established = snap.Established
	resp.ServerSilentMs = snap.ServerSilentMs
	resp.ResolverErrAgoMs = snap.ResolverErrAgoMs
	resp.ServerEverAuth = snap.ServerEverAuth
	resp.RTTMs = snap.RTTMs
	resp.HealthyResolvers = snap.HealthyResolvers
	resp.TotalResolvers = snap.TotalResolvers
	resp.ActiveStreams = snap.ActiveStreams
	resp.Up = snap.Up
	resp.Down = snap.Down
	resp.WireUp = snap.WireUp
	resp.WireDown = snap.WireDown
	resp.RawUp = snap.RawUp
	resp.RawDown = snap.RawDown
	resp.EffectiveMaxAnswer = snap.EffectiveMaxAnswer
	resp.PsiphonEnabled = snap.PsiphonEnabled
	resp.PsiphonRegion = snap.PsiphonRegion
	resp.PsiphonConnected = snap.PsiphonConnected
	resp.PsiphonRunning = snap.PsiphonRunning
	resp.PsiphonAttempts = snap.PsiphonAttempts
	resp.PsiphonLastErr = snap.PsiphonLastErr
	resp.PsiphonRegions = append([]string{}, snap.PsiphonRegions...)
	resp.PsiphonRegionsReported = snap.PsiphonRegionsReported
	resp.PsiphonExitIP = snap.PsiphonExitIP
	resp.PsiphonExitCountry = snap.PsiphonExitCountry
	resp.PsiphonProgress = snap.PsiphonProgress
	resp.setResolverLists(snap)
	if snap.EffectiveMtu > 0 {
		resp.EffectiveMtu = snap.EffectiveMtu
	}
	if !cfg.ConnectedAt.IsZero() {
		resp.UptimeMs = time.Since(cfg.ConnectedAt).Milliseconds()
	}
	writeJSON(w, http.StatusOK, resp)
}

// --- failover (Auto-switch) ---

// failoverRequest drives the shared FailoverPolicy. The UI owns the
// connection itself; this endpoint only records events and returns
// verdicts, exactly like the Android/iOS bridges. Candidate entries
// carry no zone or key: only the id and the last test result.
//
// evaluate takes the liveness signals from the request (the UI's
// /v1/status poll, 1.0.6) or, when serverSilentMs is absent, reads
// them from the live tunnel itself; with neither the
// verdict is ok. networkUp defaults to true when absent. "next" asks
// for the policy's pick from candidates without an event.
type failoverRequest struct {
	Action           string              `json:"action"`
	ServerID         int64               `json:"serverId"`
	ServerSilentMs   *int64              `json:"serverSilentMs"`
	ResolverErrAgoMs *int64              `json:"resolverErrAgoMs"`
	NetworkUp        *bool               `json:"networkUp"`
	Candidates       []failoverCandidate `json:"candidates"`
}

// failoverResponse: nextId is the policy's pick (-1 = none); next
// carries the same value for parity clients; serverSilentMs
// echoes the signal evaluate judged.
type failoverResponse struct {
	OK             bool   `json:"ok"`
	Verdict        string `json:"verdict"`
	NextID         int64  `json:"nextId"`
	Next           int64  `json:"next"`
	ServerSilentMs int64  `json:"serverSilentMs"`
}

// maxFailoverCandidates bounds the candidate list; a subscription
// with more saved servers than this is not a real configuration.
const maxFailoverCandidates = 1000

func (s *ControlServer) handleFailover(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodPost) {
		return
	}
	var req failoverRequest
	dec := json.NewDecoder(io.LimitReader(r.Body, maxConnectBody))
	if err := dec.Decode(&req); err != nil {
		writeError(w, http.StatusBadRequest, "bad request")
		return
	}
	if len(req.Candidates) > maxFailoverCandidates {
		writeError(w, http.StatusBadRequest, "too many candidates")
		return
	}
	seen := make(map[int64]bool, len(req.Candidates))
	for _, c := range req.Candidates {
		if c.ID <= 0 || seen[c.ID] {
			writeError(w, http.StatusBadRequest, "bad candidate")
			return
		}
		seen[c.ID] = true
	}
	now := time.Now().UnixMilli()
	resp := failoverResponse{OK: true, Verdict: FailoverOK, NextID: -1}
	switch req.Action {
	case "reset":
		s.failover.Reset(req.ServerID)
	case "preferred":
		s.failover.SetPreferred(req.ServerID)
	case "connected":
		s.failover.OnConnected(req.ServerID, now)
	case "networkChanged":
		s.failover.OnNetworkChanged(now)
	case "evaluate":
		up := req.NetworkUp == nil || *req.NetworkUp
		var silent, resErr int64
		if req.ServerSilentMs != nil {
			silent = *req.ServerSilentMs
			if req.ResolverErrAgoMs != nil {
				resErr = *req.ResolverErrAgoMs
			}
		} else {
			tun, _ := s.snapshot()
			if tun == nil {
				break
			}
			var st struct {
				ServerSilentMs   int64 `json:"serverSilentMs"`
				ResolverErrAgoMs int64 `json:"resolverErrAgoMs"`
			}
			if err := json.Unmarshal([]byte(tun.Stats()), &st); err != nil {
				writeError(w, http.StatusInternalServerError, "could not read tunnel stats")
				return
			}
			silent, resErr = st.ServerSilentMs, st.ResolverErrAgoMs
		}
		resp.ServerSilentMs = silent
		resp.Verdict = s.failover.Evaluate(now, silent, resErr, up)
		if resp.Verdict == FailoverSwitch {
			resp.NextID = s.failover.NextCandidates(req.Candidates, now)
		}
	case "connectFailed":
		resp.Verdict = s.failover.OnConnectFailed(req.ServerID, now)
		resp.NextID = s.failover.NextCandidates(req.Candidates, now)
	case "next":
		resp.NextID = s.failover.NextCandidates(req.Candidates, now)
	default:
		writeError(w, http.StatusBadRequest, "unknown action")
		return
	}
	resp.Next = resp.NextID
	writeJSON(w, http.StatusOK, resp)
}

// --- stats ---

func (s *ControlServer) handleStats(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodGet) {
		return
	}
	tun, _ := s.snapshot()
	if tun == nil {
		// No tunnel: report the full Stats() schema from a fresh
		// (never started) Tunnel, with the state normalised to
		// "disconnected" so the UI sees the same fields as when
		// connected, all zeroed.
		raw := NewTunnel().Stats()
		var m map[string]any
		if err := json.Unmarshal([]byte(raw), &m); err != nil {
			writeError(w, http.StatusInternalServerError, "could not read tunnel stats")
			return
		}
		m["state"] = "disconnected"
		writeJSON(w, http.StatusOK, m)
		return
	}
	// Verbatim: the core's full Stats() JSON, as-is.
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(http.StatusOK)
	_, _ = io.WriteString(w, tun.Stats())
}

// --- connect ---

type connectRequest struct {
	Name         string `json:"name"`
	Zone         string `json:"zone"`
	Pubkey       string `json:"pubkey"`
	ResolverMode string `json:"resolverMode"`
	Resolvers    string `json:"resolvers"`
	Country      string `json:"country"`
	TCPMode      string `json:"tcpMode"`
	// MaxAnswer is the optional DNS answer-size cap in bytes:
	// 0/absent = Auto (paths probe up to 1232), otherwise a manual
	// cap. It is normalized before the Tunnel starts (see
	// normalizeConnectMaxAnswer), so legacy/invalid values cannot
	// reach Soar.
	MaxAnswer int `json:"maxAnswer"`
	// MTU is the optional tunnel MTU: 0/absent = Auto (measured
	// interface MTU minus overhead, like Android), otherwise one
	// of the UI's manual values (1280/1400/1500). Invalid values
	// fall back to Auto.
	MTU       int    `json:"mtu"`
	SocksPort int    `json:"socksPort"`
	HTTPPort  int    `json:"httpPort"`
	ProxyUser string `json:"proxyUser"`
	ProxyPass string `json:"proxyPass"`
	// Lan, when true, binds the SOCKS + HTTP proxies to all
	// interfaces so other devices on the local network
	// can use them; false (default) binds 127.0.0.1 only. The
	// control API itself always stays loopback-only.
	Lan bool `json:"lan"`
	// Auth turns the shared proxy username/password on or off.
	// It is a pointer so an absent field means "legacy": auth is
	// on exactly when credentials are present (both set or both
	// empty, as before). true requires both credentials;
	// false requires both empty, and allows the proxy to run
	// without authentication — including in LAN mode, where the
	// proxy is then open to the whole local network (an explicit
	// user choice; the UI must warn strongly). The stored
	// credentials are never touched by this flag: turning auth
	// off only lifts the requirement, and turning it back on
	// restores the stored username/password.
	Auth *bool `json:"auth"`

	// Session options. Every field is
	// optional; an older UI that omits them gets exactly the old
	// behaviour (no geo bypass, no extra bypass domains, no
	// bandwidth cap, diagnostic logging off, no candidate lists).
	//
	// GeoBypass turns the Iran geo bypass on for this connection
	// (Tunnel.SetGeoBypass). BypassDomains is the user's own bypass
	// list, comma- or newline-separated (Tunnel.SetBypassDomains).
	GeoBypass     *bool  `json:"geoBypass"`
	BypassDomains string `json:"bypassDomains"`
	// UploadLimitBps / DownloadLimitBps cap the tunnel in bytes per
	// second (0 = unlimited, negative = 0).
	UploadLimitBps   int64 `json:"uploadLimitBps"`
	DownloadLimitBps int64 `json:"downloadLimitBps"`
	// DiagnosticLogs mirrors the app's Diagnostic logs switch
	// (Tunnel.SetDiagnosticLogging): off keeps dial destinations out
	// of Stats(). Absent = off, like Android's default.
	DiagnosticLogs *bool `json:"diagnosticLogs"`
	// Psiphon (1.1.0): PsiphonEnabled absent/false = off (the
	// default); traffic then exits through Unbar alone, exactly
	// as before. True chains app traffic through Psiphon, which
	// itself reaches its servers only through the Unbar tunnel
	// (fail-closed while Psiphon is not up; geo-bypass stays
	// direct). PsiphonRegion is an ISO country code, "" or
	// "AUTO" = Auto/fastest (the default). PsiphonShowOnHome is
	// the Home-row display choice, absent = on (Android default);
	// plumbing only.
	PsiphonEnabled    *bool  `json:"psiphonEnabled"`
	PsiphonRegion     string `json:"psiphonRegion"`
	PsiphonShowOnHome *bool  `json:"psiphonShowOnHome"`
	// DiscoveryCandidates (Built-in: the saved pool minus the seed),
	// UserCandidates (Custom / Import / Network: the rest of the pool
	// plus the user's own list) and ProbeResolvers (the list the
	// core's 30 s background loop re-probes) are CSV lists, exactly
	// what Android hands the core before / after Start.
	DiscoveryCandidates string `json:"discoveryCandidates"`
	UserCandidates      string `json:"userCandidates"`
	ProbeResolvers      string `json:"probeResolvers"`
	// ScanOver is the scan transport the background pool probe uses
	// ("udp" | "udptcp"), like Android's setScanTransport at connect.
	ScanOver string `json:"scanOver"`

	// Mode is "proxy" (default/absent) or "vpn". In VPN
	// mode the user SOCKS/HTTP proxies and LAN stay off; instead
	// the core starts a dedicated internal SOCKS5 server on an
	// ephemeral loopback port for the VPN service's hev bridge,
	// authenticated with VpnSocksUser/VpnSocksPass (fresh random
	// per-session credentials generated by the UI, never stored),
	// and pins its own physical sockets to
	// PhysicalInterfaceIndex so resolver/direct traffic cannot
	// loop into Wintun. The connect response carries the internal
	// port as vpnSocksPort.
	Mode                   string `json:"mode"`
	VpnSocksUser           string `json:"vpnSocksUser"`
	VpnSocksPass           string `json:"vpnSocksPass"`
	PhysicalInterfaceIndex int    `json:"physicalInterfaceIndex"`
	// GeoBypass (above) turns on Iran geo bypass
	// (destination-based split; identical in VPN and Proxy
	// modes). BypassList is the custom direct list (one entry
	// per line, or comma separated; domains, IPs and CIDRs).
	// BwDownKBps/BwUpKBps
	// cap tunnel speed in KB/s (0 = unlimited; direct bypass
	// traffic is not capped, like Android). These are the 1.0.6
	// field names; the parity names above (bypassDomains,
	// uploadLimitBps/downloadLimitBps) are accepted too and win
	// when both are set (see effectiveBypassList/effectiveBandwidth).
	BypassList string `json:"bypassList"`
	BwDownKBps int    `json:"bwDownKBps"`
	BwUpKBps   int    `json:"bwUpKBps"`
}

// liveSettingsRequest is the /v1/live-settings body: the options a
// running connection can change without a reconnect (Android applies
// the same ones live). Absent fields are left as they are.
type liveSettingsRequest struct {
	// Psiphon toggle/country apply live (the controller restarts
	// and established app streams are cut to the new path, like
	// Android). PsiphonShowOnHome alone also applies while
	// disconnected (display plumbing, stored for status).
	PsiphonEnabled    *bool   `json:"psiphonEnabled"`
	PsiphonRegion     *string `json:"psiphonRegion"`
	PsiphonShowOnHome *bool   `json:"psiphonShowOnHome"`
	GeoBypass         *bool   `json:"geoBypass"`
	BypassDomains     *string `json:"bypassDomains"`
	UploadLimitBps    *int64  `json:"uploadLimitBps"`
	DownloadLimitBps  *int64  `json:"downloadLimitBps"`
	DiagnosticLogs    *bool   `json:"diagnosticLogs"`
	// ScreenOn is the Windows display-state equivalent of
	// Android's screen on/off: false (display off / idle) paces
	// the core's idle polls slower (Tunnel.SetScreenOn).
	ScreenOn *bool `json:"screenOn"`
}

// normalizeBypassDomains turns a comma- or newline-separated list into
// the CSV Tunnel.SetBypassDomains takes: trimmed, empty entries and
// entries longer than a DNS name dropped, at most 5000 (the limits
// Android's backup restore applies).
func normalizeBypassDomains(raw string) string {
	raw = strings.NewReplacer("\r\n", ",", "\n", ",", "\r", ",", ";", ",").Replace(raw)
	var out []string
	for _, d := range strings.Split(raw, ",") {
		d = strings.TrimSpace(d)
		if d == "" || len(d) > 253 {
			continue
		}
		out = append(out, d)
		if len(out) >= 5000 {
			break
		}
	}
	return strings.Join(out, ",")
}

func nonNegative(n int64) int64 {
	if n < 0 {
		return 0
	}
	return n
}

// effectiveBypassList merges the 1.0.6 bypassList (validated:
// domains, IPs, CIDRs) and the parity bypassDomains (normalized)
// into the CSV Tunnel.SetBypassDomains takes. Both may be set; the
// union is applied, duplicates dropped.
func effectiveBypassList(req *connectRequest) string {
	seen := map[string]bool{}
	var out []string
	add := func(e string) {
		e = strings.TrimSpace(e)
		k := strings.ToLower(e)
		if e == "" || seen[k] {
			return
		}
		seen[k] = true
		out = append(out, e)
	}
	for _, e := range splitBypassList(req.BypassList) {
		add(e)
	}
	if req.BypassDomains != "" {
		for _, e := range strings.Split(normalizeBypassDomains(req.BypassDomains), ",") {
			add(e)
		}
	}
	return strings.Join(out, ",")
}

// effectiveBandwidth returns the (up, down) caps in bytes/second: the
// parity byte fields win when non-zero, otherwise the 1.0.6 KB/s
// fields (x1024).
func effectiveBandwidth(req *connectRequest) (up, down int64) {
	up = nonNegative(req.UploadLimitBps)
	if up == 0 {
		up = int64(req.BwUpKBps) * 1024
	}
	down = nonNegative(req.DownloadLimitBps)
	if down == 0 {
		down = int64(req.BwDownKBps) * 1024
	}
	return up, down
}

// validateConnect checks the request body. It returns a fixed error
// message (never echoing a secret) on failure.
// validatePsiphonRegion checks a Psiphon country choice: "" or
// "AUTO" (Auto/fastest) or a 2-letter ISO code. Anything else is a
// UI bug and is refused rather than silently becoming Auto.
func validatePsiphonRegion(region string) error {
	r := strings.ToUpper(strings.TrimSpace(region))
	if r == "" || r == "AUTO" {
		return nil
	}
	if len(r) != 2 {
		return errors.New("psiphonRegion must be an ISO country code or AUTO")
	}
	for _, c := range r {
		if c < 'A' || c > 'Z' {
			return errors.New("psiphonRegion must be an ISO country code or AUTO")
		}
	}
	return nil
}

func validateConnect(req *connectRequest) error {
	if err := validatePsiphonRegion(req.PsiphonRegion); err != nil {
		return err
	}
	if strings.TrimSpace(req.Zone) == "" {
		return errors.New("zone is empty")
	}
	keyBytes, err := base64.StdEncoding.DecodeString(strings.TrimSpace(req.Pubkey))
	if err != nil || len(keyBytes) != 32 {
		return errors.New("server public key must be base64 of 32 bytes")
	}
	switch strings.ToUpper(strings.TrimSpace(req.ResolverMode)) {
	case "", "DISCOVERY", "BUILTIN", "CUSTOM":
	default:
		return errors.New("resolverMode must be DISCOVERY, BUILTIN, or CUSTOM")
	}
	switch strings.ToLower(strings.TrimSpace(req.TCPMode)) {
	case "", "auto", "on", "only", "off":
	default:
		return errors.New("tcpMode must be auto, on, only, or off")
	}
	if (req.ProxyUser == "") != (req.ProxyPass == "") {
		return errors.New("proxy username and password must both be set or both empty")
	}
	// An explicit auth flag must agree with the credentials:
	// auth:true needs both set, auth:false needs both empty.
	// Absent (nil) means legacy: the credentials decide.
	if req.Auth != nil {
		if *req.Auth && req.ProxyUser == "" {
			return errors.New("proxy credentials are required when auth is enabled")
		}
		if !*req.Auth && req.ProxyUser != "" {
			return errors.New("proxy credentials must be empty when auth is disabled")
		}
	}
	// LAN mode binds the proxies to all interfaces. Without
	// credentials the proxy is open to the whole local network,
	// so that is only allowed when the client explicitly
	// disables auth (auth:false) — an explicit user choice, and
	// the UI must warn strongly about it. A request that omits
	// the flag (or enables auth) without credentials is refused
	// (fail closed): an open LAN proxy must never start by
	// accident, only by an explicit decision.
	if req.Lan && req.ProxyUser == "" && (req.Auth == nil || *req.Auth) {
		return errors.New("LAN mode requires proxy credentials")
	}
	switch strings.ToLower(strings.TrimSpace(req.Mode)) {
	case "", "proxy":
	case "vpn":
		if req.VpnSocksUser == "" || req.VpnSocksPass == "" {
			return errors.New("VPN mode requires internal SOCKS credentials")
		}
		if len(req.VpnSocksUser) > 255 || len(req.VpnSocksPass) > 255 {
			return errors.New("internal SOCKS credentials are too long")
		}
		if req.PhysicalInterfaceIndex <= 0 {
			return errors.New("VPN mode requires the physical interface index")
		}
	default:
		return errors.New("mode must be proxy or vpn")
	}
	if req.BwDownKBps < 0 || req.BwUpKBps < 0 || req.BwDownKBps > 10000000 || req.BwUpKBps > 10000000 {
		return errors.New("bandwidth limit out of range")
	}
	if err := validateBypassList(req.BypassList); err != nil {
		return err
	}
	for _, p := range []int{req.SocksPort, req.HTTPPort} {
		if p < 0 || p > 65535 {
			return errors.New("port out of range")
		}
	}
	return nil
}

// validateBypassList checks the custom bypass list at the connect
// boundary: at most 512 entries, each a domain (with a dot), an IP,
// or a CIDR. The error never echoes an entry (destinations are
// private).
func validateBypassList(list string) error {
	entries := splitBypassList(list)
	if len(entries) > 512 {
		return errors.New("bypass list has too many entries")
	}
	for _, e := range entries {
		if len(e) > 253 {
			return errors.New("bypass list entry is too long")
		}
		if _, err := netip.ParsePrefix(e); err == nil {
			continue
		}
		if _, err := netip.ParseAddr(e); err == nil {
			continue
		}
		if !isPlainHostname(e) {
			return errors.New("bypass list entries must be domains, IPs or CIDRs")
		}
	}
	return nil
}

// normalizeConnectMaxAnswer applies the connect-boundary rule on
// top of the Tunnel's own normalization: 1232 and above mean Auto
// (0), exactly as Android stores them, because Auto already probes
// up to 1232. Below that, normalizeMaxAnswer keeps Soar class
// boundaries (512+48k), snaps the legacy 768/1024 values to
// 752/992, and coerces anything else to Auto.
func normalizeConnectMaxAnswer(n int) int {
	// Manual 1232 is a real choice again: it starts
	// at the top size and only steps down when large answers drop,
	// while Auto (0) probes up from 512. Anything above 1232 is Auto.
	return normalizeMaxAnswer(n)
}

// normalizeConnectMTU accepts only the manual MTU values the UI
// offers. Absent/0 (Auto) and anything invalid resolve like
// Android's MTU Auto: measure the active interface MTU, subtract
// the tunnel overhead, clamp to [1280, 1500].
func normalizeConnectMTU(n int) int {
	switch n {
	case 1280, 1400, 1500:
		return n
	default:
		return measuredAutoMTU()
	}
}

const mtuAutoOverhead = 200

// resolveAutoMTU is Android's resolveMtu arithmetic: interface MTU
// minus overhead, clamped to [1280, 1500]; no measurement (0)
// falls back to the previous Windows default, 1400.
func resolveAutoMTU(ifaceMTU int) int {
	if ifaceMTU <= 0 {
		return 1400
	}
	effective := ifaceMTU - mtuAutoOverhead
	if effective < 1280 {
		effective = 1280
	}
	if effective > 1500 {
		effective = 1500
	}
	return effective
}

// measureInterfaceMTU is a var so tests can stub the machine's
// interfaces. It returns the MTU of the likeliest physical
// interface carrying traffic: up, non-loopback, addressed, and
// not a known virtual adapter. The largest such MTU wins (Wi-Fi
// and Ethernet normally agree at 1500).
var measureInterfaceMTU = func() int {
	ifaces, err := net.Interfaces()
	if err != nil {
		return 0
	}
	best := 0
	for _, iface := range ifaces {
		if iface.Flags&net.FlagUp == 0 || iface.Flags&net.FlagLoopback != 0 || iface.MTU <= 0 {
			continue
		}
		name := strings.ToLower(iface.Name)
		virtual := false
		for _, hint := range []string{"vmware", "hyper-v", "virtual", "docker", "wsl", "tap", "tun", "loopback", "vethernet"} {
			if strings.Contains(name, hint) {
				virtual = true
				break
			}
		}
		if virtual {
			continue
		}
		addrs, err := iface.Addrs()
		if err != nil || len(addrs) == 0 {
			continue
		}
		if iface.MTU > best {
			best = iface.MTU
		}
	}
	return best
}

func measuredAutoMTU() int {
	return resolveAutoMTU(measureInterfaceMTU())
}

func (s *ControlServer) handleConnect(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodPost) {
		return
	}
	var req connectRequest
	if !decodeBody(w, r, &req) {
		return
	}
	if err := validateConnect(&req); err != nil {
		writeError(w, http.StatusBadRequest, err.Error())
		return
	}

	// Claim the connection slot: a second connect while one is live
	// (or in progress) is a 409. The slot is held for the whole
	// start sequence so two concurrent connects cannot both build a
	// Tunnel; status/disconnect stay responsive because they only
	// take s.mu, not this lock.
	s.mu.Lock()
	if s.tun != nil {
		s.mu.Unlock()
		writeError(w, http.StatusConflict, "already connected")
		return
	}
	s.mu.Unlock()

	// Resolve the effective ports: the request wins, the run's
	// defaults fill in a 0, and a 0 that survives means that proxy
	// is disabled for this connect.
	s.mu.RLock()
	defSocks, defHTTP := s.defaultSocksPort, s.defaultHTTPPort
	s.mu.RUnlock()
	socksPort := req.SocksPort
	if socksPort == 0 {
		socksPort = defSocks
	}
	httpPort := req.HTTPPort
	if httpPort == 0 {
		httpPort = defHTTP
	}

	mode := strings.ToUpper(strings.TrimSpace(req.ResolverMode))
	if mode == "" {
		mode = "DISCOVERY"
	}
	discovery := mode == "DISCOVERY"
	// DISCOVERY may carry a seed list (Android Built-in with a saved
	// pool: the best remembered resolvers start the session and
	// Discovery adds the rest); empty means the bundled list, as
	// before. CUSTOM uses exactly its list.
	resolversCSV := req.Resolvers
	tcpMode := strings.ToLower(strings.TrimSpace(req.TCPMode))
	if tcpMode == "" {
		tcpMode = "auto"
	}
	name := req.Name
	if name == "" {
		name = req.Zone
	}
	connMode := strings.ToLower(strings.TrimSpace(req.Mode))
	if connMode == "" {
		connMode = "proxy"
	}
	vpn := connMode == "vpn"
	// Routing + bandwidth, merged from the 1.0.6 and parity
	// field names (identical in VPN and Proxy modes).
	geoOn := req.GeoBypass != nil && *req.GeoBypass
	psiphonOn := req.PsiphonEnabled != nil && *req.PsiphonEnabled
	psiphonRegion := normalizePsiphonRegion(req.PsiphonRegion)
	psiphonDir := s.getPsiphonDir()
	if psiphonOn && psiphonDir == "" {
		// Fail closed: never start a session the user asked to
		// chain through Psiphon without Psiphon able to run.
		writeError(w, http.StatusInternalServerError, "psiphon data dir is not configured")
		return
	}
	s.mu.Lock()
	if req.PsiphonShowOnHome != nil {
		s.psiphonShowOnHome = *req.PsiphonShowOnHome
	}
	psiphonShowOnHome := s.psiphonShowOnHome
	s.mu.Unlock()
	bypassCSV := effectiveBypassList(&req)
	upBps, downBps := effectiveBandwidth(&req)

	tun := NewTunnel()
	// The geo lists live in the run's geo folder (SetGeoDir, from
	// main); every new Tunnel gets it so /v1/geo and UpdateGeoFiles
	// work on the live tunnel.
	if dir := s.getGeoDir(); dir != "" {
		tun.SetGeoDir(dir)
	}
	// DNS answer size and MTU are connect-time settings: both
	// setters must run before Start, which reads maxAnswer into
	// the Soar client config and fixes the tunnel MTU for this
	// connection. Changing either chip therefore applies on the
	// next connect, as the UI note says.
	tun.SetMaxAnswer(normalizeConnectMaxAnswer(req.MaxAnswer))
	tun.SetMTU(normalizeConnectMTU(req.MTU))
	// Android's pre-start setters, in its order: scan transport for
	// the background probe, the pool's Discovery candidates, the
	// Custom / Import / Network user candidates, diagnostic logging.
	if so := strings.ToLower(strings.TrimSpace(req.ScanOver)); so == "udp" || so == "udptcp" {
		tun.SetScanTransport(so)
	}
	tun.SetDiscoveryCandidates(req.DiscoveryCandidates)
	tun.SetUserCandidates(req.UserCandidates)
	tun.SetDiagnosticLogging(req.DiagnosticLogs != nil && *req.DiagnosticLogs)
	// Psiphon choice before Start, like Android: Start launches
	// the supervisor when enabled, and dials fail closed until
	// its tunnel is up. Off (the default) leaves the core inert.
	tun.SetPsiphon(psiphonOn, psiphonRegion, psiphonDir)
	// Routing settings: geo bypass, the custom bypass list
	// and the bandwidth caps are connect-time settings, applied
	// before Start so the limiter and bypass state are in place
	// for the first dial. Identical in VPN and Proxy modes.
	// Bandwidth is bytes/s (uploadLimitBps/downloadLimitBps) or
	// KB/s (bwUpKBps/bwDownKBps, x1024); see effectiveBandwidth.
	tun.SetGeoBypass(geoOn)
	tun.SetBypassDomains(bypassCSV)
	tun.SetBandwidthLimit(upBps, downBps)
	if vpn {
		// Pin the core's own physical sockets to the real uplink
		// before Start, so resolver traffic can never loop into
		// Wintun once the service installs the default routes.
		tun.SetPhysicalInterfaceIndex(req.PhysicalInterfaceIndex)
	}
	if err := tun.Start(req.Zone, req.Pubkey, resolversCSV, discovery, req.Country, tcpMode); err != nil {
		_ = tun.Stop()
		writeError(w, http.StatusInternalServerError, s.sanitizeError(err, req.Zone, req.Pubkey, req.ProxyUser, req.ProxyPass))
		return
	}
	// After Start, like Android: hand the probe list to the 30 s
	// loop, then routing and bandwidth (before the proxies accept).
	if strings.TrimSpace(req.ProbeResolvers) != "" {
		tun.SetHealthyProbeResolvers(req.ProbeResolvers)
	}
	// (Re-applied after Start, as Android does, so the limiter is
	// wired to the started tunnel's stop signal.)
	tun.SetGeoBypass(geoOn)
	tun.SetBypassDomains(bypassCSV)
	tun.SetBandwidthLimit(upBps, downBps)
	// Tunnel is up; now the proxies, in order. Any failure discards
	// everything already started. LAN mode binds all interfaces
	// (host "") so other devices on the local network can use the
	// proxies; loopback mode binds 127.0.0.1 only. The bind host
	// shown in /v1/status is the display form ("0.0.0.0" for LAN).
	// auth is the explicit toggle (absent in the request means
	// legacy: on exactly when credentials are present); it is
	// threaded through so the proxies enforce it at every layer.
	auth := req.ProxyUser != ""
	if req.Auth != nil {
		auth = *req.Auth
	}
	bindHost := "127.0.0.1"
	bindDisplay := "127.0.0.1"
	if req.Lan {
		bindHost = ""
		bindDisplay = "0.0.0.0"
	}
	vpnSocksPort := 0
	// The user SOCKS/HTTP listeners run in Proxy mode (loopback, or
	// all interfaces when LAN sharing is on) and alongside the VPN
	// bridge only when LAN sharing is explicitly on. VPN + LAN off
	// therefore has no user listener at all: this computer's traffic
	// is already captured by Wintun, and no LAN device can reach a
	// proxy the user did not ask to share. The system proxy stays
	// off in VPN mode either way (the UI owns that).
	userProxy := !vpn || req.Lan
	if vpn {
		port, err := tun.StartInternalSocks(req.VpnSocksUser, req.VpnSocksPass)
		if err != nil {
			_ = tun.Stop()
			writeError(w, http.StatusInternalServerError, s.sanitizeError(err, req.Zone, req.Pubkey, req.ProxyUser, req.ProxyPass, req.VpnSocksUser, req.VpnSocksPass))
			return
		}
		vpnSocksPort = port
		if !userProxy {
			socksPort, httpPort = 0, 0
		}
	}
	if userProxy && socksPort != 0 {
		if err := tun.StartSocksOn(bindHost, socksPort, req.ProxyUser, req.ProxyPass, req.Lan, auth); err != nil {
			_ = tun.Stop()
			writeError(w, http.StatusInternalServerError, s.sanitizeError(err, req.Zone, req.Pubkey, req.ProxyUser, req.ProxyPass))
			return
		}
	}
	if userProxy && httpPort != 0 {
		if err := tun.StartHTTPProxyOn(bindHost, httpPort, req.ProxyUser, req.ProxyPass, req.Lan, auth); err != nil {
			_ = tun.Stop()
			writeError(w, http.StatusInternalServerError, s.sanitizeError(err, req.Zone, req.Pubkey, req.ProxyUser, req.ProxyPass))
			return
		}
	}

	s.mu.Lock()
	// A disconnect may have raced in while we were starting (it
	// cannot: disconnect takes the same path below and clears the
	// slot only if it owns it — but re-check anyway: if a Tunnel
	// appeared meanwhile, this one is a duplicate and must go).
	if s.tun != nil {
		s.mu.Unlock()
		_ = tun.Stop()
		writeError(w, http.StatusConflict, "already connected")
		return
	}
	s.tun = tun
	s.cfg = connectConfig{
		Name:              name,
		Zone:              req.Zone,
		Country:           req.Country,
		SocksPort:         socksPort,
		HTTPPort:          httpPort,
		SocksOn:           socksPort != 0,
		HTTPOn:            httpPort != 0,
		Lan:               req.Lan && userProxy,
		BindHost:          bindDisplay,
		Auth:              auth && userProxy,
		Mode:              connMode,
		PsiphonEnabled:    psiphonOn,
		PsiphonRegion:     psiphonRegion,
		PsiphonShowOnHome: psiphonShowOnHome,
		GeoBypass:         geoOn,
		BypassCount:       len(splitBypassList(bypassCSV)),
		BwDownKBps:        int(downBps / 1024),
		BwUpKBps:          int(upBps / 1024),
		VpnSocksPort:      vpnSocksPort,
		ConnectedAt:       time.Now(),
	}
	s.mu.Unlock()
	writeJSON(w, http.StatusOK, map[string]any{
		"ok": true, "mode": connMode, "vpnSocksPort": vpnSocksPort,
	})
}

// --- live settings ---

// handleLiveSettings applies routing, bandwidth and logging changes to
// the live connection without a reconnect (Android applies them live
// too). 409 when not connected: the UI sends the same values with the
// next /v1/connect.
func (s *ControlServer) handleLiveSettings(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodPost) {
		return
	}
	var req liveSettingsRequest
	if !decodeBody(w, r, &req) {
		return
	}
	if req.PsiphonRegion != nil {
		if err := validatePsiphonRegion(*req.PsiphonRegion); err != nil {
			writeError(w, http.StatusBadRequest, err.Error())
			return
		}
	}
	if req.PsiphonShowOnHome != nil {
		s.mu.Lock()
		s.psiphonShowOnHome = *req.PsiphonShowOnHome
		if s.tun != nil {
			s.cfg.PsiphonShowOnHome = *req.PsiphonShowOnHome
		}
		s.mu.Unlock()
	}
	tun, cfg := s.snapshot()
	if tun == nil {
		// ShowOnHome alone is display plumbing and applies
		// disconnected; everything else needs the live tunnel
		// (the UI sends it with the next /v1/connect).
		if req.PsiphonShowOnHome != nil && req.PsiphonEnabled == nil &&
			req.PsiphonRegion == nil && req.GeoBypass == nil &&
			req.BypassDomains == nil && req.UploadLimitBps == nil &&
			req.DownloadLimitBps == nil && req.DiagnosticLogs == nil &&
			req.ScreenOn == nil {
			writeOK(w)
			return
		}
		writeError(w, http.StatusConflict, "not connected")
		return
	}
	if req.PsiphonEnabled != nil || req.PsiphonRegion != nil {
		enabled := cfg.PsiphonEnabled
		if req.PsiphonEnabled != nil {
			enabled = *req.PsiphonEnabled
		}
		region := cfg.PsiphonRegion
		if req.PsiphonRegion != nil {
			region = normalizePsiphonRegion(*req.PsiphonRegion)
		}
		dir := s.getPsiphonDir()
		if enabled && dir == "" {
			writeError(w, http.StatusInternalServerError, "psiphon data dir is not configured")
			return
		}
		tun.SetPsiphon(enabled, region, dir)
		s.mu.Lock()
		s.cfg.PsiphonEnabled = enabled
		s.cfg.PsiphonRegion = region
		s.mu.Unlock()
	}
	if req.DiagnosticLogs != nil {
		tun.SetDiagnosticLogging(*req.DiagnosticLogs)
	}
	if req.ScreenOn != nil {
		tun.SetScreenOn(*req.ScreenOn)
	}
	if req.GeoBypass != nil {
		tun.SetGeoBypass(*req.GeoBypass)
	}
	if req.BypassDomains != nil {
		tun.SetBypassDomains(normalizeBypassDomains(*req.BypassDomains))
	}
	if req.UploadLimitBps != nil || req.DownloadLimitBps != nil {
		tun.mu.Lock()
		var up, down int64
		lim := tun.limiter
		tun.mu.Unlock()
		if lim != nil {
			lim.mu.Lock()
			up, down = lim.upRate, lim.downRate
			lim.mu.Unlock()
		}
		if req.UploadLimitBps != nil {
			up = nonNegative(*req.UploadLimitBps)
		}
		if req.DownloadLimitBps != nil {
			down = nonNegative(*req.DownloadLimitBps)
		}
		tun.SetBandwidthLimit(up, down)
	}
	writeOK(w)
}

// --- disconnect ---

// disconnectLocked stops everything and clears the slot. The caller
// must not hold s.mu: Tunnel.Stop* take the Tunnel's own locks and
// may block briefly.
func (s *ControlServer) disconnectLocked() {
	s.mu.Lock()
	tun := s.tun
	s.tun = nil
	s.cfg = connectConfig{}
	s.mu.Unlock()
	if tun == nil {
		return
	}
	// Stop in the documented order: HTTP proxy, SOCKS, tunnel.
	// Tunnel.Stop also stops the proxies, so a failure above still
	// leaves nothing running.
	_ = tun.StopHTTPProxy()
	_ = tun.StopSocks()
	_ = tun.Stop()
}

// Disconnect stops the tunnel and both proxies and discards the
// Tunnel. Idempotent: disconnecting while already disconnected is a
// no-op. Safe to call from the watchdog and signal handlers.
func (s *ControlServer) Disconnect() {
	s.disconnectLocked()
}

func (s *ControlServer) handleDisconnect(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodPost) {
		return
	}
	s.disconnectLocked()
	writeOK(w)
}

// --- scan ---

type scanResponse struct {
	Running             bool   `json:"running"`
	Paused              bool   `json:"paused"`
	LastResult          string `json:"lastResult"`
	RespondingResolvers int    `json:"respondingResolvers"`
	ScanVerifiedCount   int    `json:"scanVerifiedCount"`
	// Android 3-stage stepper: stage 0=none, 1=screening,
	// 2=vetting, 3=ranking/saving; tested/total = stage-1
	// progress; done = completed (not stopped).
	Stage  int  `json:"stage"`
	Total  int  `json:"total"`
	Tested int  `json:"tested"`
	Done   bool `json:"done"`
	// Verified is the scan's own stage-2
	// list: the resolvers Soar verified against the server. The UI
	// saves exactly these as the scanned list's pool; a scan that
	// verified nothing saves nothing (Android refreshStatsAfterScan).
	Verified []verifiedResolver `json:"verified"`
}

// scanStartRequest is the optional /v1/scan/start body. With a live
// tunnel every field is optional and the scan runs on that tunnel:
// ScanOver is applied, and a non-empty ResolverMode (with Resolvers
// for CUSTOM) replaces the list the scan probes, like Android's
// setProbeResolvers before every scan; the credentials are ignored
// (vetting uses the connected server). While disconnected
// the selected server's config is required — zone + pubkey for the
// stage-2 Soar vetting, country/TCP mode as on Android — plus the
// resolver list to scan: ResolverMode DISCOVERY/BUILTIN (or empty)
// scans the bundled list, CUSTOM scans Resolvers (CSV). ScanOver is
// the stage-1 transport: "udp" (default) or "udptcp".
type scanStartRequest struct {
	Zone         string `json:"zone"`
	Pubkey       string `json:"pubkey"`
	Country      string `json:"country"`
	TCPMode      string `json:"tcpMode"`
	ResolverMode string `json:"resolverMode"`
	Resolvers    string `json:"resolvers"`
	ScanOver     string `json:"scanOver"`
}

// validateScanStart checks the request body. It returns a fixed
// error message (never echoing the zone or key) on failure. A
// config counts as present when either credential field is set;
// then both are required, exactly as Android hands the selected
// server's credentials to the scan.
func validateScanStart(req *scanStartRequest) error {
	zone := strings.TrimSpace(req.Zone)
	pubkey := strings.TrimSpace(req.Pubkey)
	if (zone == "") != (pubkey == "") {
		return errors.New("zone and pubkey must both be set or both empty")
	}
	if pubkey != "" {
		keyBytes, err := base64.StdEncoding.DecodeString(pubkey)
		if err != nil || len(keyBytes) != 32 {
			return errors.New("server public key must be base64 of 32 bytes")
		}
	}
	switch strings.ToUpper(strings.TrimSpace(req.ResolverMode)) {
	case "", "DISCOVERY", "BUILTIN", "CUSTOM":
	default:
		return errors.New("resolverMode must be DISCOVERY, BUILTIN, or CUSTOM")
	}
	switch strings.ToLower(strings.TrimSpace(req.TCPMode)) {
	case "", "auto", "on", "only", "off":
	default:
		return errors.New("tcpMode must be auto, on, only, or off")
	}
	switch strings.ToLower(strings.TrimSpace(req.ScanOver)) {
	case "", "udp", "udptcp", "udp+tcp":
	default:
		return errors.New("scanOver must be udp or udptcp")
	}
	return nil
}

func (s *ControlServer) handleScanStart(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodPost) {
		return
	}
	// The body is optional (the pre-standalone UI sent {}): an empty
	// body means "no config", which is only valid while connected.
	var req scanStartRequest
	if r.Body != nil {
		dec := json.NewDecoder(http.MaxBytesReader(w, r.Body, maxConnectBody))
		if err := dec.Decode(&req); err != nil && err != io.EOF {
			writeError(w, http.StatusBadRequest, "invalid request body")
			return
		}
	}
	if err := validateScanStart(&req); err != nil {
		writeError(w, http.StatusBadRequest, err.Error())
		return
	}
	scanOver := strings.ToLower(strings.TrimSpace(req.ScanOver))

	live, _ := s.snapshot()
	s.mu.RLock()
	standalone := s.scanTun
	s.mu.RUnlock()

	if live != nil {
		// Connected: the scan runs on the live tunnel, unchanged.
		// A standalone scan still running from before the connect
		// owns the scan slot — never run two scans at once.
		if standalone != nil && scanRunningOn(standalone) {
			writeError(w, http.StatusConflict, "resolver scan is running")
			return
		}
		// (Android launchFullScan) A request that names the list
		// to scan is applied to the live tunnel before the scan,
		// exactly as Android calls setProbeResolvers on its one
		// tunnel before every scan, connected or not. Before, the
		// live tunnel always rescanned the session's list while
		// the UI saved the result under the list it asked for. The
		// probe list only feeds full scans (and the reported list
		// size); the live session's resolvers, its 30 s probe loop
		// and its vetting credentials are untouched, so the stage-2
		// vetting runs against the connected server. An empty
		// resolverMode (legacy {} body) keeps the session's list.
		if mode := strings.ToUpper(strings.TrimSpace(req.ResolverMode)); mode != "" {
			if scanRunningOn(live) {
				writeError(w, http.StatusConflict, "resolver scan is running")
				return
			}
			discovery := mode != "CUSTOM"
			if !discovery && strings.TrimSpace(req.Resolvers) == "" {
				writeError(w, http.StatusBadRequest, "no resolvers to scan")
				return
			}
			resolversCSV := ""
			if !discovery {
				resolversCSV = req.Resolvers
			}
			live.SetProbeResolvers(resolversCSV, discovery)
		}
		if scanOver != "" {
			live.SetScanTransport(scanOver)
		}
		live.TestResolvers()
		s.mu.Lock()
		s.lastScan = live
		s.mu.Unlock()
		writeOK(w)
		return
	}

	// Disconnected: like Android, the scan runs standalone on the
	// selected server's config — the vetting credentials and probe
	// list are set on a dedicated, never-started Tunnel and the
	// same 3-stage scan runs on it. Without a config there is
	// nothing to vet against, so refuse clearly instead of
	// silently doing nothing.
	if strings.TrimSpace(req.Zone) == "" {
		writeError(w, http.StatusConflict, "not connected and no server config given")
		return
	}
	mode := strings.ToUpper(strings.TrimSpace(req.ResolverMode))
	discovery := mode != "CUSTOM"
	if !discovery && strings.TrimSpace(req.Resolvers) == "" {
		writeError(w, http.StatusBadRequest, "no resolvers to scan")
		return
	}
	target := s.scanThrowaway()
	if scanRunningOn(target) {
		// One scan at a time; the running one keeps its config.
		writeError(w, http.StatusConflict, "resolver scan is running")
		return
	}
	tcpMode := strings.ToLower(strings.TrimSpace(req.TCPMode))
	if tcpMode == "" {
		tcpMode = "auto"
	}
	target.SetVetCredentials(req.Zone, req.Pubkey, req.Country, tcpMode)
	resolversCSV := ""
	if !discovery {
		resolversCSV = req.Resolvers
	}
	target.SetProbeResolvers(resolversCSV, discovery)
	if scanOver != "" {
		target.SetScanTransport(scanOver)
	}
	target.TestResolvers()
	s.mu.Lock()
	s.lastScan = target
	s.mu.Unlock()
	writeOK(w)
}

func (s *ControlServer) handleScanStop(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodPost) {
		return
	}
	if tun := s.scanTarget(); tun != nil {
		tun.StopScan()
	}
	writeOK(w)
}

// Pause / resume a running full scan (Pause / Resume buttons). Both are
// idempotent no-ops when no scan is running, mirroring StopScan's
// idempotence — the UI shows/hides the buttons from /v1/scan. They act
// on the tunnel the scan ran on, so they work while disconnected too.
func (s *ControlServer) handleScanPause(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodPost) {
		return
	}
	if tun := s.scanTarget(); tun != nil {
		tun.PauseScan()
	}
	writeOK(w)
}

func (s *ControlServer) handleScanResume(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodPost) {
		return
	}
	if tun := s.scanTarget(); tun != nil {
		tun.ResumeScan()
	}
	writeOK(w)
}

func (s *ControlServer) handleScan(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodGet) {
		return
	}
	resp := scanResponse{LastResult: `{"responding":[],"total":0}`, Verified: []verifiedResolver{}}
	tun := s.scanTarget()
	if tun == nil {
		writeJSON(w, http.StatusOK, resp)
		return
	}
	snap, err := parseStats(tun.Stats())
	if err != nil {
		writeError(w, http.StatusInternalServerError, "could not read tunnel stats")
		return
	}
	resp.Running = snap.ScanRunning
	resp.Paused = snap.ScanPaused
	resp.RespondingResolvers = snap.RespondingResolvers
	resp.ScanVerifiedCount = snap.ScanVerifiedCount
	resp.Stage = snap.ScanStage
	resp.Total = snap.ScanTotal
	resp.Tested = snap.TestedResolvers
	resp.Done = snap.ScanDone
	resp.Verified = snap.ScanVerified
	if resp.Verified == nil {
		resp.Verified = []verifiedResolver{}
	}
	resp.LastResult = tun.LastScanResult()
	writeJSON(w, http.StatusOK, resp)
}

// --- server test (Android testServer parity) ---

// testServerResponse: ok=false + latencyMs=-1 means unreachable
// (a result, not an HTTP error). probe is "204" (generate_204
// latency) or "dial" (fallback dial RTT), as on Android.
type testServerResponse struct {
	OK        bool   `json:"ok"`
	LatencyMs int64  `json:"latencyMs"`
	Probe     string `json:"probe,omitempty"`
	Error     string `json:"error,omitempty"`
}

// testServerProbe runs the real tunnel probe; a var so tests can
// fake it without network. It must NOT probe the zone directly:
// the zone publishes no A/NS records (only SOA), so resolving it
// and dialling zone:443 — the old UI probe — reports every working
// server unreachable. Like Android, a fresh probe Tunnel is
// started with the server's config and the configured resolvers,
// health is a dial through that tunnel, and latency is the
// generate_204 round trip (dial RTT fallback).
var testServerProbe = func(req *scanStartRequest) (int64, string, error) {
	mode := strings.ToUpper(strings.TrimSpace(req.ResolverMode))
	discovery := mode != "CUSTOM"
	resolversCSV := ""
	if !discovery {
		resolversCSV = req.Resolvers
	}
	tcpMode := strings.ToLower(strings.TrimSpace(req.TCPMode))
	if tcpMode == "" {
		tcpMode = "auto"
	}
	tun := NewTunnel()
	if err := tun.Start(req.Zone, req.Pubkey, resolversCSV, discovery, req.Country, tcpMode); err != nil {
		_ = tun.Stop()
		return -1, "", err
	}
	defer tun.Stop()
	start := time.Now()
	if msg := tun.Test(); msg != "" {
		return -1, "", errors.New(msg)
	}
	dialMs := time.Since(start).Milliseconds()
	if ms := tun.TestLatency(); ms > 0 {
		return ms, "204", nil
	}
	if dialMs <= 0 {
		dialMs = 1
	}
	return dialMs, "dial", nil
}

func (s *ControlServer) handleTestServer(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodPost) {
		return
	}
	var req scanStartRequest
	if !decodeBody(w, r, &req) {
		return
	}
	if strings.TrimSpace(req.Zone) == "" || strings.TrimSpace(req.Pubkey) == "" {
		writeError(w, http.StatusBadRequest, "zone and pubkey are required")
		return
	}
	if err := validateScanStart(&req); err != nil {
		writeError(w, http.StatusBadRequest, err.Error())
		return
	}
	ms, probe, err := testServerProbe(&req)
	if err != nil {
		writeJSON(w, http.StatusOK, testServerResponse{
			OK: false, LatencyMs: -1,
			Error: s.sanitizeError(err, req.Zone, req.Pubkey),
		})
		return
	}
	writeJSON(w, http.StatusOK, testServerResponse{OK: true, LatencyMs: ms, Probe: probe})
}

// --- nettest ---

type netTestStartRequest struct {
	SystemResolvers string `json:"systemResolvers"`
	Resolvers       string `json:"resolvers"`
	Zone            string `json:"zone"`
	Pubkey          string `json:"pubkey"`
}

// handleNetTestStart starts a network test (POST /v1/nettest/start).
// With a live tunnel and no zone/pubkey, the test runs ON the live
// tunnel (its own zone/key). Otherwise it runs on the dedicated
// throwaway tunnel, which never touches the live tunnel: with
// zone/pubkey it uses those (set via SetVetCredentials, never
// Start); with neither it runs in no-server mode (stage 1 only).
// 400 on a bad pubkey / no resolvers; 409 when a test is already
// running or a resolver scan is running on the live tunnel. Errors
// never echo the zone or pubkey.
func (s *ControlServer) handleNetTestStart(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodPost) {
		return
	}
	var req netTestStartRequest
	if !decodeBody(w, r, &req) {
		return
	}
	zone := strings.TrimSpace(req.Zone)
	pubkey := strings.TrimSpace(req.Pubkey)
	if (zone == "") != (pubkey == "") {
		writeError(w, http.StatusBadRequest, "zone and pubkey must both be set or both empty")
		return
	}
	if pubkey != "" {
		keyBytes, err := base64.StdEncoding.DecodeString(pubkey)
		if err != nil || len(keyBytes) != 32 {
			writeError(w, http.StatusBadRequest, "server public key must be base64 of 32 bytes")
			return
		}
	}
	if len(splitResolverCsv(req.SystemResolvers)) == 0 && len(splitResolverCsv(req.Resolvers)) == 0 {
		writeError(w, http.StatusBadRequest, "no resolvers given")
		return
	}

	live, _ := s.snapshot()
	s.mu.RLock()
	throwaway := s.netTestTun
	s.mu.RUnlock()
	// A test already running anywhere, or a resolver scan on the
	// live tunnel, is a 409.
	if netTestRunning(live) || netTestRunning(throwaway) {
		writeError(w, http.StatusConflict, "network test already running")
		return
	}
	if live != nil {
		if snap, err := parseStats(live.Stats()); err == nil && snap.ScanRunning {
			writeError(w, http.StatusConflict, "resolver scan is running")
			return
		}
	}
	s.mu.RLock()
	scanTun := s.scanTun
	s.mu.RUnlock()
	if scanRunningOn(scanTun) {
		writeError(w, http.StatusConflict, "resolver scan is running")
		return
	}

	var target *Tunnel
	if live != nil && zone == "" {
		target = live
	} else {
		target = s.netTestThrowaway()
		if zone != "" {
			target.SetVetCredentials(zone, pubkey, "", "")
		} else {
			// No server: clear any credentials an earlier start
			// left on the shared throwaway, so this test runs
			// stage 1 only.
			target.SetVetCredentials("", "", "", "")
		}
	}
	if !target.StartNetworkTest(req.SystemResolvers, req.Resolvers) {
		// Raced with a test or a scan starting just now.
		writeError(w, http.StatusConflict, "network test already running")
		return
	}
	s.mu.Lock()
	s.lastNetTest = target
	s.mu.Unlock()
	writeOK(w)
}

// handleNetTest returns the current or last network test as JSON
// (GET /v1/nettest), verbatim from NetworkTestResult(): the full
// result while running or finished, or the idle result
// (running=false, stage=0, rows=[]) when no test ever ran.
func (s *ControlServer) handleNetTest(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodGet) {
		return
	}
	s.mu.RLock()
	last := s.lastNetTest
	s.mu.RUnlock()
	raw := NewTunnel().NetworkTestResult()
	if last != nil {
		raw = last.NetworkTestResult()
	}
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(http.StatusOK)
	_, _ = io.WriteString(w, raw)
}

// handleNetTestStop cancels the running network test
// (POST /v1/nettest/stop). Idempotent: stopping when nothing is
// running is still {ok:true}.
func (s *ControlServer) handleNetTestStop(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodPost) {
		return
	}
	live, _ := s.snapshot()
	s.mu.RLock()
	throwaway := s.netTestTun
	s.mu.RUnlock()
	if live != nil {
		live.StopNetworkTest()
	}
	if throwaway != nil {
		throwaway.StopNetworkTest()
	}
	writeOK(w)
}

// --- fetch through tunnel ---

type fetchHTTPSRequest struct {
	URL      string `json:"url"`
	Accept   string `json:"accept"`
	MaxBytes int64  `json:"maxBytes"`
}

// handleFetchHTTPS fetches one HTTPS URL through the live tunnel
// (POST /v1/fetch-https). Windows needs it for subscription
// refresh in VPN mode with Share LAN off: no user HTTP proxy is
// running then, and a direct UI fetch is blocked by the kill
// switch (and would leak the subscription host). The URL may
// carry a bearer token, so it is never logged and errors return
// only FetchHTTPS's fixed kind prefixes, never the raw error
// (url.Error embeds the full URL).
func (s *ControlServer) handleFetchHTTPS(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodPost) {
		return
	}
	var req fetchHTTPSRequest
	if !decodeBody(w, r, &req) {
		return
	}
	if req.MaxBytes <= 0 || req.MaxBytes > 1<<20 {
		req.MaxBytes = 1 << 20
	}
	tun, _ := s.snapshot()
	if tun == nil {
		writeError(w, http.StatusConflict, "not connected")
		return
	}
	body, err := tun.FetchHTTPS(req.URL, req.Accept, req.MaxBytes)
	if err != nil {
		msg := err.Error()
		for _, prefix := range []string{FetchErrScheme, FetchErrStatus, FetchErrTooLarge, FetchErrNetwork} {
			if strings.HasPrefix(msg, prefix) {
				rest := strings.TrimPrefix(msg, prefix)
				if prefix == FetchErrNetwork {
					rest = "tunnel fetch failed"
				}
				writeError(w, http.StatusBadGateway, prefix+rest)
				return
			}
		}
		writeError(w, http.StatusBadGateway, FetchErrNetwork+"tunnel fetch failed")
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true, "body": body})
}

// --- geo ---

// handleGeoRefresh triggers a real geo-list update
// (POST /v1/geo/refresh): on the live tunnel when connected, else
// on the dedicated geo tunnel (direct download while disconnected).
// The outcome is reported by /v1/geo afterwards — never invented
// here. 400 when no geo folder is configured; 409 when an update
// is already running.
func (s *ControlServer) handleGeoRefresh(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodPost) {
		return
	}
	if s.getGeoDir() == "" {
		writeError(w, http.StatusBadRequest, "no geo folder configured")
		return
	}
	tun := s.geoTunnel()
	if !tun.UpdateGeoFiles() {
		// The dir is set (checked above), so false means an update
		// is already running.
		writeError(w, http.StatusConflict, "geo update already running")
		return
	}
	writeOK(w)
}

// handleGeo returns the geo files state as JSON (GET /v1/geo),
// verbatim from GeoFilesInfo(): loaded, version, updatedAt, ranges,
// domains, updating, error, errorCode, viaTunnel. With no live
// tunnel it reads the dedicated geo tunnel, which loads the on-disk
// state when the dir is set; with no dir at all it reports
// loaded=false.
func (s *ControlServer) handleGeo(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodGet) {
		return
	}
	tun := s.geoTunnel()
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(http.StatusOK)
	_, _ = io.WriteString(w, tun.GeoFilesInfo())
}

// --- shutdown ---

// requestShutdown stops everything and exits the process with code
// 0. It runs in its own goroutine so the /v1/shutdown response can
// be flushed first. Safe to call more than once.
func (s *ControlServer) requestShutdown() {
	s.shutdownOnce.Do(func() {
		s.doneOnce.Do(func() { close(s.done) })
		s.Disconnect()
	})
}

// handleShutdown responds {ok:true} first, then stops everything
// and exits the process from a goroutine after the response is
// flushed.
func (s *ControlServer) handleShutdown(w http.ResponseWriter, r *http.Request) {
	if !requireMethod(w, r, http.MethodPost) {
		return
	}
	writeOK(w)
	if f, ok := w.(http.Flusher); ok {
		f.Flush()
	}
	go func() {
		// Give the response a moment to leave before tearing the
		// process down.
		time.Sleep(100 * time.Millisecond)
		s.requestShutdown()
		// requestShutdown stopped everything; exiting is the
		// sidecar main's job when it sees Done() close, but the
		// process must go away even if this server is used without
		// that main loop, so exit here as the backstop. Code 0: a
		// UI-requested shutdown is not an error.
		os.Exit(0)
	}()
}
