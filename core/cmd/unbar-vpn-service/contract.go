// Command unbar-vpn-service is the privileged Windows helper for
// Unbar 1.0.6 VPN mode. It runs as LocalSystem (auto-start service
// "UnbarVpnService", registered by the installer for all-users
// installs only) and does the three things the unelevated UI cannot:
// install WFP kill-switch / DNS-leak filters, launch the bundled
// hev-socks5-tunnel on a Wintun adapter, and set the adapter's
// routes and DNS.
//
// The UI talks to it over the named pipe \\.\pipe\UnbarVpnService-v1:
// one newline-terminated JSON request, one newline-terminated JSON
// response, at most 16 KiB each way. The pipe ACL admits interactive
// users, but every request is additionally verified: the client
// process image must be UnbarWindows.exe in the same install
// directory as this service executable. No path, command, route or
// other free-form string is accepted from the UI; the only strings
// are the op name, a coreArch enum, and the ephemeral internal
// SOCKS credentials (never logged, never journaled).
//
// Sequence: prepare (WFP on, physical interface index returned) ->
// UI connects the core in VPN mode pinned to that interface ->
// start (hev + adapter DNS/routes) -> stop (routes/DNS/hev off;
// WFP held when hold=true and the kill switch is on) -> release
// (held/prepared WFP off). status reports the honest state.
//
// CLI modes: no arguments runs as a Windows service when started by
// the SCM, otherwise prints status + usage and exits 2; "run" serves
// the pipe in the console (elevated test); "cleanup" (elevated,
// used by the uninstaller) removes WFP objects, routes, DNS and the
// journal; "status" prints the journaled state as JSON.
package main

import (
	"errors"
	"fmt"
	"strings"
)

const (
	version     = "1.0.8"
	serviceName = "UnbarVpnService"
	pipeName    = `\\.\pipe\UnbarVpnService-v1`
	maxMessage  = 16 * 1024

	// Fixed Wintun addressing. The adapter is identified by these
	// addresses (and the "Unbar" friendly name hev is told to use).
	tunName    = "Unbar"
	tunIPv4    = "10.0.0.2"
	tunIPv6    = "fd00::1"
	tunDNSv4   = "8.8.8.8"
	tunDNSv6   = "2001:4860:4860::8888"
	defaultMTU = 1400
	minMTU     = 1280
	maxMTU     = 1500
)

// request is the pipe request contract with the C# UI. Unknown
// fields are rejected by the decoder (DisallowUnknownFields).
type request struct {
	Op         string `json:"op"` // prepare|start|stop|release|status
	KillSwitch bool   `json:"killSwitch"`
	LanDirect  bool   `json:"lanDirect"`
	CoreArch   string `json:"coreArch"` // amd64|386|arm64
	SocksPort  int    `json:"socksPort"`
	SocksUser  string `json:"socksUser"`
	SocksPass  string `json:"socksPass"`
	MTU        int    `json:"mtu"`
	Hold       bool   `json:"hold"`
}

// response is the pipe response contract. Error is a fixed,
// credential-free message; State is always the state after the op
// (or the unchanged state on error). LastError carries the most
// recent asynchronous failure (hev exiting after start returned
// running), scrubbed of credentials, so the UI log can name the
// cause instead of only reporting the held state.
type response struct {
	OK                     bool   `json:"ok"`
	Error                  string `json:"error"`
	LastError              string `json:"lastError"`
	State                  string `json:"state"` // idle|prepared|running|held
	PhysicalInterfaceIndex int    `json:"physicalInterfaceIndex"`
	AdapterInterfaceIndex  int    `json:"adapterInterfaceIndex"`
	KillSwitchActive       bool   `json:"killSwitchActive"`
	LanDirect              bool   `json:"lanDirect"`
	Version                string `json:"version"`
}

// coreExeName maps the coreArch enum to the fixed core executable
// name in the install directory (as laid out by the installer). It
// is used only to build the WFP appId permit for the core; the UI
// never supplies a path.
func coreExeName(arch string) (string, error) {
	switch arch {
	case "amd64":
		return "unbar-core.exe", nil
	case "386":
		return "unbar-core-386.exe", nil
	case "arm64":
		return "unbar-core-arm64.exe", nil
	}
	return "", fmt.Errorf("coreArch must be amd64, 386 or arm64")
}

// validate checks a request's shape. It never echoes credential
// values in errors.
func (r *request) validate() error {
	switch r.Op {
	case "prepare", "start", "stop", "release", "status":
	default:
		return errors.New("op must be prepare, start, stop, release or status")
	}
	if r.CoreArch != "" {
		if _, err := coreExeName(r.CoreArch); err != nil {
			return err
		}
	}
	switch r.Op {
	case "prepare":
		if r.CoreArch == "" {
			return errors.New("prepare requires coreArch")
		}
	case "start":
		if r.CoreArch == "" {
			return errors.New("start requires coreArch")
		}
		if r.SocksPort < 1 || r.SocksPort > 65535 {
			return errors.New("socksPort out of range")
		}
		if err := validateSocksCreds(r.SocksUser, r.SocksPass); err != nil {
			return err
		}
		if r.MTU != 0 && (r.MTU < minMTU || r.MTU > maxMTU) {
			return fmt.Errorf("mtu must be %d..%d", minMTU, maxMTU)
		}
	}
	// Credentials are only meaningful for start; refuse them
	// elsewhere so they are never carried around needlessly.
	if r.Op != "start" && (r.SocksUser != "" || r.SocksPass != "") {
		return errors.New("socks credentials are only accepted for start")
	}
	return nil
}

// validateSocksCreds enforces the SOCKS5 username/password limits
// (1..255 bytes each, RFC 1929) and rejects control characters,
// which cannot be represented safely in the hev YAML config.
func validateSocksCreds(user, pass string) error {
	for _, s := range []string{user, pass} {
		if len(s) == 0 || len(s) > 255 {
			return errors.New("socks credentials must be 1..255 bytes")
		}
		for _, c := range s {
			if c < 0x20 || c == 0x7f {
				return errors.New("socks credentials contain control characters")
			}
		}
	}
	return nil
}

// mtuOrDefault resolves the start MTU (0 means the default).
func (r *request) mtuOrDefault() int {
	if r.MTU == 0 {
		return defaultMTU
	}
	return r.MTU
}

// sameSID compares two SID strings (case-insensitive; SIDs are
// numeric but be liberal).
func sameSID(a, b string) bool {
	return a != "" && strings.EqualFold(a, b)
}
