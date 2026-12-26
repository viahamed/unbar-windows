//go:build windows

package main

import (
	"bytes"
	"errors"
	"fmt"
	"log"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"sync"
	"syscall"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

// caller is a verified pipe client: UnbarWindows.exe from the
// install directory, with its user SID, session and admin flag.
type caller struct {
	pid     uint32
	sid     string
	session uint32
	admin   bool
}

// service holds the VPN session state machine. All ops are
// serialized by mu; the hev monitor goroutine takes mu too.
type service struct {
	mu         sync.Mutex
	installDir string
	dataDir    string // %ProgramData%\Unbar\vpn
	state      string // idle|prepared|running|held
	journal    *journal
	hevCmd     *exec.Cmd
	hevDone    chan struct{} // closed when the hev monitor exits
	hevExitErr error         // cmd.Wait result, set before hevDone closes
	hevOutput  *boundedScrubBuffer
	stopping   bool // stop in progress; monitor must not treat exit as crash
	lastError  string
}

// boundedScrubBuffer keeps the tail of hev stdout/stderr for
// diagnosis. The field log showed hev dying ~1 s after start
// returned running, with its output discarded, so the cause was
// invisible. Credentials are scrubbed before anything is stored
// in lastError or logged.
type boundedScrubBuffer struct {
	mu      sync.Mutex
	buf     bytes.Buffer
	secrets []string
}

func (b *boundedScrubBuffer) Write(p []byte) (int, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	b.buf.Write(p)
	if b.buf.Len() > 8192 {
		data := b.buf.Bytes()
		b.buf.Reset()
		b.buf.Write(data[len(data)-8192:])
	}
	return len(p), nil
}

// tail returns the last non-empty output line, scrubbed.
func (b *boundedScrubBuffer) tail() string {
	if b == nil {
		return ""
	}
	b.mu.Lock()
	text := b.buf.String()
	secrets := append([]string(nil), b.secrets...)
	b.mu.Unlock()
	for _, secret := range secrets {
		if secret != "" {
			text = strings.ReplaceAll(text, secret, "***")
		}
	}
	lines := strings.Split(strings.TrimSpace(text), "\n")
	for i := len(lines) - 1; i >= 0; i-- {
		line := strings.TrimSpace(lines[i])
		if line != "" {
			if len(line) > 300 {
				line = line[:300]
			}
			return line
		}
	}
	return ""
}

func (b *boundedScrubBuffer) clearSecrets() {
	if b == nil {
		return
	}
	b.mu.Lock()
	b.secrets = nil
	b.mu.Unlock()
}

func newService() (*service, error) {
	exe, err := os.Executable()
	if err != nil {
		return nil, err
	}
	pd := os.Getenv("ProgramData")
	if pd == "" || !filepath.IsAbs(pd) {
		pd = `C:\ProgramData`
	}
	return &service{
		installDir: filepath.Dir(exe),
		dataDir:    filepath.Join(pd, "Unbar", "vpn"),
		state:      "idle",
	}, nil
}

func (s *service) coreExePath(arch string) (string, error) {
	name, err := coreExeName(arch)
	if err != nil {
		return "", err
	}
	return filepath.Join(s.installDir, name), nil
}

func (s *service) serviceExePath() string {
	exe, _ := os.Executable()
	return exe
}

// hevExePath is fixed by the service's own architecture (the
// installer registers the native service exe): <install>\vpn\<arch>\.
func (s *service) hevExePath() string {
	return filepath.Join(s.installDir, "vpn", runtime.GOARCH, "hev-socks5-tunnel.exe")
}

func (s *service) journalPath() string { return filepath.Join(s.dataDir, "journal.json") }
func (s *service) hevConfigPath() string {
	return filepath.Join(s.dataDir, "hev-socks5-tunnel.yml")
}

// protectedSD is SYSTEM + Administrators full control, protected
// DACL (no inheritance), inheritable to children.
const protectedSDDL = "D:P(A;OICI;GA;;;SY)(A;OICI;GA;;;BA)"

// ensureDataDir creates %ProgramData%\Unbar\vpn with a SYSTEM/Admin
// ACL, and re-asserts the ACL if the directory already exists (a
// pre-created directory with a loose ACL must not be trusted with
// the credential-bearing hev config).
func (s *service) ensureDataDir() error {
	sd, err := windows.SecurityDescriptorFromString(protectedSDDL)
	if err != nil {
		return err
	}
	parent := filepath.Dir(s.dataDir)
	if err := os.MkdirAll(parent, 0700); err != nil {
		return err
	}
	sa := &windows.SecurityAttributes{
		Length:             uint32(unsafe.Sizeof(windows.SecurityAttributes{})),
		SecurityDescriptor: sd,
	}
	p, err := windows.UTF16PtrFromString(s.dataDir)
	if err != nil {
		return err
	}
	err = windows.CreateDirectory(p, sa)
	if err == windows.ERROR_ALREADY_EXISTS {
		dacl, _, derr := sd.DACL()
		if derr != nil {
			return derr
		}
		return windows.SetNamedSecurityInfo(s.dataDir, windows.SE_FILE_OBJECT,
			windows.DACL_SECURITY_INFORMATION|windows.PROTECTED_DACL_SECURITY_INFORMATION,
			nil, nil, dacl, nil)
	}
	return err
}

// writeProtectedFile writes data inside the protected data dir and
// re-asserts the file ACL (SYSTEM/Admin only).
func (s *service) writeProtectedFile(path string, data []byte) error {
	if err := s.ensureDataDir(); err != nil {
		return err
	}
	tmp := path + ".tmp"
	if err := os.WriteFile(tmp, data, 0600); err != nil {
		return err
	}
	sd, err := windows.SecurityDescriptorFromString(protectedSDDL)
	if err != nil {
		return err
	}
	dacl, _, err := sd.DACL()
	if err != nil {
		return err
	}
	if err := windows.SetNamedSecurityInfo(tmp, windows.SE_FILE_OBJECT,
		windows.DACL_SECURITY_INFORMATION|windows.PROTECTED_DACL_SECURITY_INFORMATION,
		nil, nil, dacl, nil); err != nil {
		return err
	}
	return os.Rename(tmp, path)
}

func (s *service) saveJournal() error {
	if s.journal == nil {
		_ = os.Remove(s.journalPath())
		return nil
	}
	data, err := marshalJournal(s.journal)
	if err != nil {
		return err
	}
	return s.writeProtectedFile(s.journalPath(), data)
}

func (s *service) loadJournal() (*journal, error) {
	data, err := os.ReadFile(s.journalPath())
	if err != nil {
		return nil, err
	}
	return unmarshalJournal(data)
}

// response builds the contract response from current state.
func (s *service) response(ok bool, errMsg string) response {
	r := response{OK: ok, Error: errMsg, LastError: s.lastError, State: s.state, Version: version}
	if s.journal != nil {
		r.PhysicalInterfaceIndex = s.journal.PhysicalInterfaceIndex
		r.AdapterInterfaceIndex = s.journal.AdapterInterfaceIndex
		r.KillSwitchActive = s.journal.KillSwitch && s.state != "idle"
		r.LanDirect = s.journal.LanDirect
	}
	return r
}

func (s *service) fail(err error) response {
	s.lastError = err.Error()
	log.Printf("op failed (state=%s): %v", s.state, err)
	return s.response(false, err.Error())
}

// ownerOrAdmin enforces that only the session owner (same SID) or
// an administrator may drive an existing session.
func (s *service) ownerOrAdmin(c caller) error {
	if s.journal == nil || c.admin || sameSID(c.sid, s.journal.OwnerSID) {
		return nil
	}
	return fmt.Errorf("VPN session is owned by another user")
}

// handle executes one validated request from a verified caller.
func (s *service) handle(req request, c caller) response {
	s.mu.Lock()
	defer s.mu.Unlock()
	switch req.Op {
	case "status":
		s.reconcileLocked()
		return s.response(true, "")
	case "prepare":
		return s.prepareLocked(req, c)
	case "start":
		return s.startLocked(req, c)
	case "stop":
		return s.stopLocked(req, c)
	case "release":
		return s.releaseLocked(req, c)
	}
	return s.fail(fmt.Errorf("unknown op"))
}

// prepareLocked installs WFP (kill switch or DNS block) before any
// route exists, and reports the physical interface for core pinning.
func (s *service) prepareLocked(req request, c caller) response {
	s.reconcileLocked()
	if s.state == "running" {
		return s.fail(fmt.Errorf("VPN is already running"))
	}
	if err := s.ownerOrAdmin(c); err != nil {
		return s.fail(err)
	}
	physical, err := findPhysicalInterface()
	if err != nil {
		return s.fail(err)
	}
	corePath, err := s.coreExePath(req.CoreArch)
	if err != nil {
		return s.fail(err)
	}
	if _, err := os.Stat(corePath); err != nil {
		return s.fail(fmt.Errorf("core executable not found in install directory"))
	}
	if _, err := os.Stat(s.hevExePath()); err != nil {
		return s.fail(fmt.Errorf("hev-socks5-tunnel not found in install directory"))
	}
	specs := nonTunSpecs(buildFilterSpecs(req.KillSwitch, req.LanDirect))
	if err := s.installWFP(specs, staleFilterNames(specs), req.CoreArch, 0); err != nil {
		return s.fail(err)
	}
	s.journal = &journal{
		State: "prepared", OwnerSID: c.sid, OwnerSession: c.session,
		KillSwitch: req.KillSwitch, LanDirect: req.LanDirect,
		CoreArch: req.CoreArch, PhysicalInterfaceIndex: physical,
		Version: version,
	}
	s.state = "prepared"
	if err := s.saveJournal(); err != nil {
		// WFP is on but unjournaled: fail closed, keep the filters
		// and report the error; release/cleanup can still remove
		// them by GUID.
		return s.fail(fmt.Errorf("journal write failed: %w", err))
	}
	log.Printf("prepared: killSwitch=%v lanDirect=%v physical=%d", req.KillSwitch, req.LanDirect, physical)
	return s.response(true, "")
}

func nonTunSpecs(specs []filterSpec) []filterSpec {
	var out []filterSpec
	for _, sp := range specs {
		if !sp.tunOnly {
			out = append(out, sp)
		}
	}
	return out
}

func tunSpecs(specs []filterSpec) []filterSpec {
	var out []filterSpec
	for _, sp := range specs {
		if sp.tunOnly {
			out = append(out, sp)
		}
	}
	return out
}

// staleFilterNames lists every non-tun filter name not in specs,
// for atomic removal during re-prepare.
func staleFilterNames(specs []filterSpec) []string {
	keep := map[string]bool{}
	for _, sp := range specs {
		keep[sp.name] = true
	}
	var stale []string
	for _, name := range allFilterNames() {
		if !keep[name] {
			stale = append(stale, name)
		}
	}
	return stale
}

func (s *service) installWFP(specs []filterSpec, deleteNames []string, coreArch string, tunLUID uint64) error {
	corePath, err := s.coreExePath(coreArch)
	if err != nil {
		return err
	}
	eng, err := openWFP()
	if err != nil {
		return err
	}
	defer eng.close()
	return eng.installFilters(specs, deleteNames, wfpInstallParams{
		coreExePath:    corePath,
		serviceExePath: s.serviceExePath(),
		hevExePath:     s.hevExePath(),
		tunLUID:        tunLUID,
	})
}

func (s *service) deleteWFP(names []string) error {
	eng, err := openWFP()
	if err != nil {
		return err
	}
	defer eng.close()
	return eng.deleteFilters(names)
}

func (s *service) deleteAllWFP() error {
	eng, err := openWFP()
	if err != nil {
		return err
	}
	defer eng.close()
	return eng.deleteAllWFP()
}

// startLocked launches hev, waits for the Wintun adapter, installs
// the tun-LUID permit, then DNS + split-default routes. Any failure
// rolls back hev/routes/config and returns to prepared (WFP stays:
// fail closed).
func (s *service) startLocked(req request, c caller) response {
	s.reconcileLocked()
	if s.state != "prepared" {
		return s.fail(fmt.Errorf("start requires prepared state (now %s)", s.state))
	}
	if err := s.ownerOrAdmin(c); err != nil {
		return s.fail(err)
	}
	if req.CoreArch != s.journal.CoreArch {
		return s.fail(fmt.Errorf("coreArch does not match prepare"))
	}
	hevPath := s.hevExePath()
	if _, err := os.Stat(filepath.Join(filepath.Dir(hevPath), "wintun.dll")); err != nil {
		return s.fail(fmt.Errorf("wintun.dll not found beside hev-socks5-tunnel"))
	}
	// A hev orphaned by an earlier session/install still owns
	// the fixed-name Wintun adapter. Starting a second hev then
	// adopted the stale adapter, reported running, and the new
	// hev exited ~1 s later into held (field log 2026-12-26).
	// Kill stale hev from this install and refuse a still-up
	// adapter instead of adopting it.
	s.killStaleHevLocked()
	// Wait for the stale adapter to disappear in ANY state, not
	// only while operational: a tearing-down adapter still owns
	// the fixed name/GUID, and hev launched over it exits before
	// its adapter appears. That made the first connect fail and
	// only the second succeed (beta6 log 2026-12-26).
	if !waitOurTunAdapterGone(10 * time.Second) {
		return s.fail(fmt.Errorf("stale Unbar adapter still present after stopping old hev; restart the computer or remove the adapter"))
	}
	s.lastError = ""
	cfg, err := buildHevConfig(req.SocksPort, req.SocksUser, req.SocksPass, req.mtuOrDefault())
	if err != nil {
		return s.fail(err)
	}
	// One transparent retry inside the same connect: if hev
	// still loses the race with the previous adapter's teardown
	// and exits before its adapter appears, relaunch it once
	// instead of surfacing a failed first connect that only a
	// second manual connect fixes (beta6 log 2026-12-26: first
	// attempt hev exited, retry connected in ~1 s).
	var cmd *exec.Cmd
	var done chan struct{}
	var adapter adapterInfo
	for attempt := 1; ; attempt++ {
		var launchErr error
		cmd, done, launchErr = s.launchHevLocked(hevPath, cfg, req)
		if launchErr != nil {
			return s.fail(launchErr)
		}
		var waitErr error
		adapter, waitErr = s.waitTunAdapter(20 * time.Second)
		if waitErr == nil {
			break
		}
		// hev may exit silently (beta6 log 2026-12-26: no
		// output at all), so the exit status is the only
		// cause available; never drop it.
		if s.hevExitErr != nil {
			waitErr = fmt.Errorf("%w (%s)", waitErr, s.hevExitErr)
		}
		if tail := s.hevOutput.tail(); tail != "" {
			waitErr = fmt.Errorf("%w: %s", waitErr, tail)
		}
		s.killHevLocked()
		_ = os.Remove(s.hevConfigPath())
		if attempt >= 2 {
			return s.fail(waitErr)
		}
		log.Printf("hev start attempt %d failed (%v); retrying once", attempt, waitErr)
		waitOurTunAdapterGone(10 * time.Second)
		time.Sleep(500 * time.Millisecond)
	}
	// Tun permit before routes, so tunnel traffic is never caught
	// by our own block-all.
	if err := s.installWFP(tunSpecs(buildFilterSpecs(s.journal.KillSwitch, s.journal.LanDirect)),
		nil, s.journal.CoreArch, adapter.luid); err != nil {
		s.killHevLocked()
		_ = os.Remove(s.hevConfigPath())
		return s.fail(fmt.Errorf("install tun permit: %w", err))
	}
	rollback := func(err error) response {
		_ = deleteTunRoutes(int(adapter.index))
		clearTunDNS(adapter.friendlyName)
		_ = s.deleteWFP(tunFilterNames())
		s.killHevLocked()
		_ = os.Remove(s.hevConfigPath())
		return s.fail(err)
	}
	if err := setTunDNS(adapter.friendlyName); err != nil {
		return rollback(fmt.Errorf("set adapter DNS: %w", err))
	}
	if err := addTunRoutes(int(adapter.index)); err != nil {
		return rollback(fmt.Errorf("add routes: %w", err))
	}
	if !verifyTunRoutes() {
		return rollback(fmt.Errorf("route verification failed"))
	}
	// Never report running for a hev that already exited during
	// setup; the monitor would only tear it down a second later
	// into held with no cause in the UI log.
	select {
	case <-done:
		err := fmt.Errorf("hev exited during VPN start")
		if s.hevExitErr != nil {
			err = fmt.Errorf("%w (%s)", err, s.hevExitErr)
		}
		if tail := s.hevOutput.tail(); tail != "" {
			err = fmt.Errorf("%w: %s", err, tail)
		}
		return rollback(err)
	default:
	}
	s.journal.State = "running"
	s.journal.AdapterInterfaceIndex = int(adapter.index)
	s.journal.AdapterLUID = adapter.luid
	s.journal.HevPID = cmd.Process.Pid
	s.state = "running"
	if err := s.saveJournal(); err != nil {
		return rollback(fmt.Errorf("journal write failed: %w", err))
	}
	log.Printf("running: adapter=%d (%s) physical=%d", adapter.index, adapter.friendlyName, s.journal.PhysicalInterfaceIndex)
	return s.response(true, "")
}

func tunFilterNames() []string {
	var names []string
	for _, sp := range buildFilterSpecs(true, true) {
		if sp.tunOnly {
			names = append(names, sp.name)
		}
	}
	return names
}

// waitOurTunAdapterGone polls until our adapter is gone in any
// state (operational or tearing down), or the timeout passes.
func waitOurTunAdapterGone(timeout time.Duration) bool {
	deadline := time.Now().Add(timeout)
	for {
		if !ourTunAdapterPresent() {
			return true
		}
		if time.Now().After(deadline) {
			return false
		}
		time.Sleep(100 * time.Millisecond)
	}
}

// launchHevLocked writes the hev config and starts hev with its
// monitor. On failure the config file is removed again.
func (s *service) launchHevLocked(hevPath, cfg string, req request) (*exec.Cmd, chan struct{}, error) {
	if err := s.writeProtectedFile(s.hevConfigPath(), []byte(cfg)); err != nil {
		return nil, nil, fmt.Errorf("write hev config: %w", err)
	}
	cmd := exec.Command(hevPath, s.hevConfigPath())
	cmd.Dir = filepath.Dir(hevPath) // wintun.dll loads from beside the exe
	cmd.SysProcAttr = &syscall.SysProcAttr{HideWindow: true}
	// Keep only a bounded, credential-scrubbed tail of hev
	// output: discarding it made an immediate hev exit
	// undiagnosable from the exported log.
	output := &boundedScrubBuffer{secrets: []string{req.SocksUser, req.SocksPass}}
	cmd.Stdout = output
	cmd.Stderr = output
	s.hevOutput = output
	if err := cmd.Start(); err != nil {
		_ = os.Remove(s.hevConfigPath())
		return nil, nil, fmt.Errorf("start hev: %w", err)
	}
	s.hevCmd = cmd
	s.hevExitErr = nil
	s.stopping = false
	done := make(chan struct{})
	s.hevDone = done
	go s.monitorHev(cmd, done)
	return cmd, done, nil
}

func (s *service) waitTunAdapter(timeout time.Duration) (adapterInfo, error) {
	deadline := time.Now().Add(timeout)
	for time.Now().Before(deadline) {
		if a, ok := findTunAdapter(); ok && a.luid != 0 {
			return a, nil
		}
		// Bail early if hev died.
		select {
		case <-s.hevDone:
			return adapterInfo{}, fmt.Errorf("hev exited before the Wintun adapter appeared")
		default:
		}
		time.Sleep(250 * time.Millisecond)
	}
	return adapterInfo{}, fmt.Errorf("Wintun adapter did not appear within %s", timeout)
}

// monitorHev watches for unexpected hev exit and fails closed:
// routes/DNS/config removed, WFP held (kill switch) or removed.
func (s *service) monitorHev(cmd *exec.Cmd, done chan struct{}) {
	waitErr := cmd.Wait()
	// Publish before closing: readers that observe the closed
	// channel (waitTunAdapter, startLocked) can then read the
	// exit status without the mutex. Discarding it left a
	// silent hev exit with no cause in the log (beta6).
	s.hevExitErr = waitErr
	close(done)
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.hevCmd != cmd || s.stopping || s.state != "running" {
		return
	}
	s.lastError = "hev exited unexpectedly"
	if waitErr != nil {
		s.lastError += " (" + waitErr.Error() + ")"
	}
	if tail := s.hevOutput.tail(); tail != "" {
		s.lastError += ": " + tail
	}
	s.hevOutput.clearSecrets()
	log.Printf("%s; failing closed", s.lastError)
	s.teardownRunningLocked()
	s.afterTeardownLocked(true /* hold if kill switch */)
}

func (s *service) killHevLocked() {
	if s.hevCmd != nil && s.hevCmd.Process != nil {
		s.stopping = true
		_ = s.hevCmd.Process.Kill()
		if s.hevDone != nil {
			select {
			case <-s.hevDone:
			case <-time.After(5 * time.Second):
			}
		}
	} else if s.journal != nil && s.journal.HevPID > 0 {
		// Adopted session after a service restart: hev is not
		// our child, so hevCmd is nil. Killing only hevCmd
		// orphaned it -- it kept the exe locked and the
		// installer failed with DeleteFile code 5 (user QA
		// 2026-12-26). Kill the journaled PID, image-checked.
		killProcessWithImage(s.journal.HevPID, s.hevExePath())
	}
	s.hevOutput.clearSecrets()
	s.hevCmd = nil
	s.hevDone = nil
	s.stopping = false
}

// killStaleHevLocked kills every hev running from this install
// directory. Called only from prepared state, where no hev of
// this session exists yet, so any match is an orphan.
func (s *service) killStaleHevLocked() {
	for _, pid := range processIDsByImageName("hev-socks5-tunnel.exe") {
		if pid != os.Getpid() {
			killProcessWithImage(pid, s.hevExePath())
		}
	}
}

// killProcessWithImage kills pid only when its image is exactly
// path, then waits briefly for it to exit. Returns true when no
// such process remains.
func killProcessWithImage(pid int, path string) bool {
	if pid <= 0 || !processAliveWithImage(pid, path) {
		return true
	}
	if proc, err := os.FindProcess(pid); err == nil {
		_ = proc.Kill()
	}
	for i := 0; i < 50 && processAliveWithImage(pid, path); i++ {
		time.Sleep(100 * time.Millisecond)
	}
	return !processAliveWithImage(pid, path)
}

// killOrphanInstallProcesses kills every Unbar process running
// from this install directory, journaled or not: the hev bridge
// (which also holds wintun.dll open), the core, the UI from
// another session and a service process that outlived its stop.
// The installer cleanup path uses it before any file is replaced
// so nothing can lock an exe or DLL being overwritten
// (DeleteFile code 5, user QA 2026-12-26). Image paths are
// verified under the install directory; the cleanup tool itself
// runs from the temp folder and is never matched. Returns the
// PIDs that could not be stopped.
func (s *service) killOrphanInstallProcesses() []int {
	names := []string{
		"hev-socks5-tunnel.exe",
		"unbar-core.exe", "unbar-core-386.exe", "unbar-core-arm64.exe",
		"UnbarWindows.exe",
		"unbar-vpn-service.exe", "unbar-vpn-service-386.exe",
		"unbar-vpn-service-arm64.exe",
	}
	var stuck []int
	for _, name := range names {
		for _, pid := range processIDsByImageName(name) {
			if pid == os.Getpid() {
				continue
			}
			img, err := processImagePath(uint32(pid))
			if err != nil {
				continue
			}
			rel, err := filepath.Rel(s.installDir, img)
			if err != nil || strings.HasPrefix(rel, "..") {
				continue
			}
			if !killProcessWithImage(pid, img) {
				stuck = append(stuck, pid)
			}
		}
	}
	return stuck
}

// teardownRunningLocked removes routes, DNS, tun permit, hev and
// its config. WFP base set is handled by afterTeardownLocked.
func (s *service) teardownRunningLocked() {
	adapterName := tunName
	if a, ok := findTunAdapter(); ok {
		adapterName = a.friendlyName
	}
	if s.journal != nil && s.journal.AdapterInterfaceIndex > 0 {
		_ = deleteTunRoutes(s.journal.AdapterInterfaceIndex)
	}
	clearTunDNS(adapterName)
	_ = s.deleteWFP(tunFilterNames())
	s.killHevLocked()
	_ = os.Remove(s.hevConfigPath())
	if s.journal != nil {
		s.journal.AdapterInterfaceIndex = 0
		s.journal.AdapterLUID = 0
		s.journal.HevPID = 0
	}
}

// afterTeardownLocked decides the post-stop state: held (WFP kept)
// only when hold is requested AND the kill switch is on; otherwise
// the whole WFP set is removed and the service returns to idle.
// (Holding a DNS-only block after disconnect would break DNS with
// no tunnel to carry it, so it is never held.)
func (s *service) afterTeardownLocked(hold bool) {
	if hold && s.journal != nil && s.journal.KillSwitch {
		s.journal.State = "held"
		s.state = "held"
		_ = s.saveJournal()
		log.Printf("held: kill-switch WFP remains until release")
		return
	}
	if err := s.deleteAllWFP(); err != nil {
		log.Printf("WFP removal failed (filters may remain): %v", err)
	}
	s.journal = nil
	s.state = "idle"
	_ = s.saveJournal()
}

// stopLocked stops a running session. From prepared/held it acts
// as release (nothing is running to stop).
func (s *service) stopLocked(req request, c caller) response {
	s.reconcileLocked()
	if err := s.ownerOrAdmin(c); err != nil {
		return s.fail(err)
	}
	switch s.state {
	case "running":
		s.teardownRunningLocked()
		s.afterTeardownLocked(req.Hold)
		return s.response(true, "")
	case "prepared", "held":
		if req.Hold && s.journal != nil && s.journal.KillSwitch {
			s.journal.State = "held"
			s.state = "held"
			_ = s.saveJournal()
			return s.response(true, "")
		}
		return s.releaseLocked(req, c)
	default:
		return s.response(true, "") // idle: idempotent
	}
}

// releaseLocked removes held/prepared WFP. Refused while running
// (stop first) so the kill switch cannot be dropped under a live
// tunnel by mistake.
func (s *service) releaseLocked(req request, c caller) response {
	s.reconcileLocked()
	if err := s.ownerOrAdmin(c); err != nil {
		return s.fail(err)
	}
	if s.state == "running" {
		return s.fail(fmt.Errorf("VPN is running; stop before release"))
	}
	if err := s.deleteAllWFP(); err != nil {
		return s.fail(fmt.Errorf("remove WFP: %w", err))
	}
	_ = os.Remove(s.hevConfigPath())
	s.journal = nil
	s.state = "idle"
	_ = s.saveJournal()
	log.Printf("released: WFP removed")
	return s.response(true, "")
}

// reconcileLocked makes status honest: if we believe we are
// running but hev is gone (adopted session, missed monitor), tear
// down fail-closed. Cheap enough per op.
func (s *service) reconcileLocked() {
	if s.state != "running" {
		return
	}
	if s.hevCmd != nil {
		select {
		case <-s.hevDone:
			// Monitor will handle it, but do it now for honesty.
			s.teardownRunningLocked()
			s.afterTeardownLocked(true)
		default:
		}
		return
	}
	// Adopted after restart: check the journaled hev PID.
	if s.journal == nil || !processAliveWithImage(s.journal.HevPID, s.hevExePath()) {
		s.lastError = "hev process gone (adopted session)"
		log.Printf("adopted hev process gone; failing closed")
		s.teardownRunningLocked()
		s.afterTeardownLocked(true)
	}
}

// processAliveWithImage verifies pid exists and its image is path.
func processAliveWithImage(pid int, path string) bool {
	if pid <= 0 {
		return false
	}
	img, err := processImagePath(uint32(pid))
	if err != nil {
		return false
	}
	return strings.EqualFold(img, path)
}

// recoverOnStartup reconciles the journal with reality after a
// service (re)start. Persistent WFP survives us; the journal says
// what it should represent. Fail closed throughout:
// - running + hev alive + adapter present: adopt as running.
// - running + hev gone: routes/DNS/tun-permit cleanup; held if
// kill switch (reinstall WFP if the block-all filter vanished),
// else remove WFP and go idle.
// - prepared/held: keep state; if kill-switch filters vanished,
// reinstall them; if DNS-only filters vanished, go idle
// (nothing to protect, no tunnel was up).
func (s *service) recoverOnStartup() {
	s.mu.Lock()
	defer s.mu.Unlock()
	j, err := s.loadJournal()
	if err != nil {
		if !os.IsNotExist(err) {
			log.Printf("journal unreadable (%v); leaving WFP as-is, state idle", err)
		}
		return
	}
	s.journal = j
	s.state = j.State
	eng, err := openWFP()
	if err != nil {
		log.Printf("recovery: cannot open WFP engine: %v", err)
		return
	}
	killPresent := eng.filterExists("block-all-v4") && eng.filterExists("block-all-v6")
	dnsPresent := eng.filterExists("block-dns-udp-v4")
	eng.close()

	switch j.State {
	case "running":
		if processAliveWithImage(j.HevPID, s.hevExePath()) {
			if _, ok := findTunAdapter(); ok {
				log.Printf("recovery: adopted running session (hev pid %d)", j.HevPID)
				return
			}
		}
		log.Printf("recovery: running journal but hev/adapter gone; failing closed")
		s.teardownRunningLocked()
		if j.KillSwitch && !killPresent {
			s.reinstallBaseWFP(j)
		}
		s.afterTeardownLocked(true)
	case "prepared", "held":
		if j.KillSwitch && !killPresent {
			log.Printf("recovery: kill-switch filters missing; reinstalling")
			s.reinstallBaseWFP(j)
		} else if !j.KillSwitch && !dnsPresent {
			log.Printf("recovery: DNS-block filters missing and no tunnel; going idle")
			s.journal = nil
			s.state = "idle"
			_ = s.saveJournal()
		} else {
			log.Printf("recovery: restored state %s", j.State)
		}
	}
}

func (s *service) reinstallBaseWFP(j *journal) {
	specs := nonTunSpecs(buildFilterSpecs(j.KillSwitch, j.LanDirect))
	if err := s.installWFP(specs, staleFilterNames(specs), j.CoreArch, 0); err != nil {
		log.Printf("recovery: WFP reinstall failed: %v", err)
	}
}

// shutdown is called on service stop: stop the tunnel; hold the
// kill switch (fail closed) or remove DNS-only filters.
func (s *service) shutdown() {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.state == "running" {
		s.teardownRunningLocked()
		s.afterTeardownLocked(true)
	} else if s.state == "prepared" && s.journal != nil && !s.journal.KillSwitch {
		// Prepared DNS-only with the service going away: the UI
		// cannot proceed, and a lingering DNS block breaks DNS.
		_ = s.deleteAllWFP()
		s.journal = nil
		s.state = "idle"
		_ = s.saveJournal()
	}
	// held / prepared-with-kill-switch: leave WFP + journal; the
	// next service start recovers them.
}

// cleanupAll is the uninstaller path: remove WFP, routes, DNS,
// hev config and journal regardless of state. Caller must be
// elevated (checked in main).
func (s *service) cleanupAll() error {
	s.mu.Lock()
	defer s.mu.Unlock()
	var errs []error
	j, jerr := s.loadJournal()
	if jerr != nil && !os.IsNotExist(jerr) {
		// An unreadable journal must not block removing the
		// persistent WFP rules; it is deleted below either way.
		log.Printf("cleanup: journal unreadable (%v); continuing", jerr)
	}
	if j != nil && j.AdapterInterfaceIndex > 0 {
		_ = deleteTunRoutes(j.AdapterInterfaceIndex)
	}
	if a, ok := findTunAdapter(); ok {
		_ = deleteTunRoutes(int(a.index))
		clearTunDNS(a.friendlyName)
	}
	// Kill every hev running from this install directory,
	// journaled or orphaned, and wait for it to exit so the
	// installer can replace the exe (DeleteFile code 5 when
	// an orphan survived, user QA 2026-12-26). A process that
	// refuses to die is logged, not fatal: failing cleanup
	// here blocked install AND uninstall outright (exit 1,
	// user QA 2026-12-26), while the installer still has its
	// own locked-file retry and the uninstaller deletes the
	// folders afterwards. Only remaining WFP filters below
	// are a cleanup failure.
	if j != nil && !killProcessWithImage(j.HevPID, s.hevExePath()) {
		log.Printf("cleanup: hev process %d did not exit; continuing", j.HevPID)
	}
	for _, pid := range s.killOrphanInstallProcesses() {
		log.Printf("cleanup: Unbar process %d did not exit; continuing", pid)
	}
	// WFP removal is the step that must not silently fail: retry
	// a few times (BFE can be briefly busy while the service is
	// stopping) and verify the objects are gone (deleteAllWFP).
	var wfpErr error
	for attempt := 0; attempt < 3; attempt++ {
		if attempt > 0 {
			time.Sleep(500 * time.Millisecond)
		}
		if wfpErr = s.deleteAllWFP(); wfpErr == nil {
			break
		}
		log.Printf("cleanup: WFP delete attempt %d failed: %v", attempt+1, wfpErr)
	}
	if wfpErr != nil {
		errs = append(errs, wfpErr)
	}
	for _, path := range []string{s.hevConfigPath(), s.journalPath()} {
		if err := os.Remove(path); err != nil && !os.IsNotExist(err) {
			// Not fatal for the same reason as above: the
			// uninstaller deletes %ProgramData%\Unbar right
			// after, and a fresh install overwrites both.
			log.Printf("cleanup: remove %s: %v; continuing",
				filepath.Base(path), err)
		}
	}
	s.journal = nil
	s.state = "idle"
	return errors.Join(errs...)
}

// statusSnapshot is for the CLI status mode (journal only; the
// service may not be running).
func (s *service) statusSnapshot() response {
	j, err := s.loadJournal()
	if err != nil {
		return response{OK: true, State: "idle", Version: version}
	}
	s.journal = j
	s.state = j.State
	return s.response(true, "")
}
