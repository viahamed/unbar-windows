// Command unbar-core is the Windows sidecar for Unbar: a thin main
// around the core's ControlServer (see core/control.go and
// windows/control-api.md).
//
// The UI (WPF) spawns it with stdin/stdout/stderr redirected and no
// arguments, then writes ONE JSON line to stdin and closes it:
//
//	{"token":"...","parentPid":1234,"controlPort":0,"socksPort":1080,"httpPort":8080}
//
// The token is the random per-run control secret (never on the
// command line); parentPid is the UI's PID, watched so the core exits
// when the UI dies; controlPort 0 means an ephemeral loopback port;
// socksPort/httpPort are the default proxy ports for the run (0 =
// disabled — the actual ports used are the ones in each /v1/connect
// request, which fall back to these when left at 0).
//
// The core prints exactly one line on stdout:
//
//	READY control=127.0.0.1:PORT
//
// and nothing else on stdout. All logs go to stderr and never carry
// a destination, token, or proxy password.
//
// Exit codes: 1 on a bad or missing stdin config (fail closed: no
// token = no start); 0 on a clean shutdown (UI-requested, parent
// gone, SIGINT, or SIGTERM).
package main

import (
	"encoding/json"
	"fmt"
	"log"
	"net"
	"os"
	"os/signal"
	"path/filepath"
	"strings"
	"syscall"

	"github.com/viahamed/unbar-windows/core"
)

// stdinConfig is the single JSON line the UI writes to stdin.
type stdinConfig struct {
	Token       string `json:"token"`
	ParentPid   int    `json:"parentPid"`
	ControlPort int    `json:"controlPort"`
	SocksPort   int    `json:"socksPort"`
	HTTPPort    int    `json:"httpPort"`
}

func fatalf(format string, args ...any) {
	fmt.Fprintf(os.Stderr, "unbar-core: "+format+"\n", args...)
	os.Exit(1)
}

// crashFile is %APPDATA%\Unbar\core-crash.log (os.UserConfigDir), or ""
// when there is no config dir. Like geoDir, the core owns the location,
// so the stdin contract is unchanged.
func crashFile() string {
	cfg, err := os.UserConfigDir()
	if err != nil || cfg == "" {
		return ""
	}
	dir := filepath.Join(cfg, "Unbar")
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return ""
	}
	return filepath.Join(dir, "core-crash.log")
}

// keepPreviousCrash moves a non-empty report from the last run to
// core-crash-pending.log before SetCrashFile truncates path, so a core
// restarted by the UI after a crash never loses the report. The UI reads
// the pending file on its next start, shows it once, and moves it aside.
func keepPreviousCrash(path string) {
	st, err := os.Stat(path)
	if err != nil || st.Size() == 0 {
		return
	}
	pending := filepath.Join(filepath.Dir(path), "core-crash-pending.log")
	_ = os.Remove(pending)
	_ = os.Rename(path, pending)
}

// geoDir derives the folder for the downloaded geo lists
// (FDeghy/Iran-v2ray-rules): %APPDATA%\Unbar\geo on Windows
// (os.UserConfigDir), falling back to a "geo" folder next to the
// exe. The core owns the location — the UI never sends it, so the
// stdin contract is unchanged.
func geoDir() string {
	if cfg, err := os.UserConfigDir(); err == nil && cfg != "" {
		return filepath.Join(cfg, "Unbar", "geo")
	}
	if exe, err := os.Executable(); err == nil {
		return filepath.Join(filepath.Dir(exe), "geo")
	}
	return "geo"
}

// psiphonDir derives Psiphon's data folder: %APPDATA%\Unbar\psiphon
// on Windows (os.UserConfigDir), falling back to a "psiphon" folder
// next to the exe. Like geoDir the core owns the location — the UI
// never sends it, so the stdin contract is unchanged. The path is
// kept short: Psiphon's local SOCKS Unix socket lives inside it
// where supported (103-byte path limit), else a random loopback
// port is used.
func psiphonDir() string {
	if cfg, err := os.UserConfigDir(); err == nil && cfg != "" {
		return filepath.Join(cfg, "Unbar", "psiphon")
	}
	if exe, err := os.Executable(); err == nil {
		return filepath.Join(filepath.Dir(exe), "psiphon")
	}
	return ""
}

func main() {
	log.SetOutput(os.Stderr)
	log.SetFlags(log.LstdFlags)
	// The per-connection trace (one line per SOCKS event and slow tunnel
	// read) is a developer switch, never the app's Diagnostic logs: the
	// app forwards stderr into its in-app log.
	core.SetConnTrace(connTraceFromEnv(os.Getenv("UNBAR_CONN_TRACE")))

	var cfg stdinConfig
	dec := json.NewDecoder(os.Stdin)
	if err := dec.Decode(&cfg); err != nil {
		fatalf("cannot read stdin config: %v", err)
	}
	if cfg.Token == "" {
		fatalf("stdin config has an empty token")
	}
	if cfg.ParentPid <= 0 {
		fatalf("stdin config has an invalid parentPid %d", cfg.ParentPid)
	}
	for name, port := range map[string]int{
		"controlPort": cfg.ControlPort,
		"socksPort":   cfg.SocksPort,
		"httpPort":    cfg.HTTPPort,
	} {
		if port < 0 || port > 65535 {
			fatalf("stdin config has an out-of-range %s %d", name, port)
		}
	}

	// (Android SetCrashFile) A fatal Go error (unrecovered panic,
	// runtime fatal error) is also written to a crash file the UI shows
	// once on its next start; nothing is sent anywhere.
	if path := crashFile(); path != "" {
		keepPreviousCrash(path)
		if msg := core.SetCrashFile(path); msg != "" {
			log.Printf("unbar-core: crash file not set: %s", msg)
		}
	}

	srv := core.NewControlServer(cfg.Token)
	srv.SetDefaultProxyPorts(cfg.SocksPort, cfg.HTTPPort)
	srv.SetGeoDir(geoDir())
	srv.SetPsiphonDir(psiphonDir())

	addr, err := srv.Start(fmt.Sprintf("127.0.0.1:%d", cfg.ControlPort))
	if err != nil {
		fatalf("cannot start control server: %v", err)
	}
	tcpAddr, ok := addr.(*net.TCPAddr)
	if !ok {
		fatalf("control server bound a non-TCP address: %v", addr)
	}
	// The single stdout line the UI waits for. Nothing else may
	// ever be printed to stdout.
	fmt.Printf("READY control=127.0.0.1:%d\n", tcpAddr.Port)

	// Second layer of orphan protection (the UI's Job Object is the
	// first): exit when the parent PID is gone.
	go watchParent(cfg.ParentPid, func() {
		log.Printf("unbar-core: parent %d is gone, stopping", cfg.ParentPid)
		srv.Disconnect()
		os.Exit(0)
	})

	// Wait until shutdown: UI-requested (/v1/shutdown), SIGINT, or
	// SIGTERM. On shutdown, stop everything and exit 0.
	sig := make(chan os.Signal, 2)
	signal.Notify(sig, syscall.SIGINT, syscall.SIGTERM)
	select {
	case <-srv.Done():
		log.Printf("unbar-core: shutdown requested")
	case s := <-sig:
		log.Printf("unbar-core: caught signal %v", s)
	}
	srv.Disconnect()
	os.Exit(0)
}

// connTraceFromEnv reads UNBAR_CONN_TRACE: "1", "true", "on" or "yes"
// (any case) turn the per-connection trace on; anything else is off.
func connTraceFromEnv(v string) bool {
	switch strings.ToLower(strings.TrimSpace(v)) {
	case "1", "true", "on", "yes":
		return true
	}
	return false
}
