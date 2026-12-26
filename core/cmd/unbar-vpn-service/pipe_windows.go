//go:build windows

package main

import (
	"bytes"
	"encoding/json"
	"fmt"
	"log"
	"path/filepath"
	"strings"
	"unsafe"

	"golang.org/x/sys/windows"
)

var (
	kernel32                       = windows.NewLazySystemDLL("kernel32.dll")
	procQueryFullProcessImageNameW = kernel32.NewProc("QueryFullProcessImageNameW")
	procDisconnectNamedPipe        = kernel32.NewProc("DisconnectNamedPipe")
)

// pipeSDDL: SYSTEM and Administrators full; interactive users
// read/write (the real gate is per-request caller verification:
// image must be UnbarWindows.exe in the install directory, and
// session ops are owner/admin only). Protected DACL.
const pipeSDDL = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;IU)"

// servePipe runs the named-pipe server until stop is closed.
// One instance, sequential requests: ops are serialized anyway,
// and a single instance with FIRST_PIPE_INSTANCE prevents another
// process squatting the pipe name ahead of the service.
func (s *service) servePipe(stop <-chan struct{}) error {
	sd, err := windows.SecurityDescriptorFromString(pipeSDDL)
	if err != nil {
		return err
	}
	sa := &windows.SecurityAttributes{
		Length:             uint32(unsafe.Sizeof(windows.SecurityAttributes{})),
		SecurityDescriptor: sd,
	}
	namePtr, err := windows.UTF16PtrFromString(pipeName)
	if err != nil {
		return err
	}
	for {
		select {
		case <-stop:
			return nil
		default:
		}
		pipe, err := windows.CreateNamedPipe(namePtr,
			windows.PIPE_ACCESS_DUPLEX|windows.FILE_FLAG_FIRST_PIPE_INSTANCE,
			// Byte mode: the contract is newline-delimited JSON,
			// which any pipe client (incl..NET default byte mode)
			// can speak without message-mode setup.
			windows.PIPE_REJECT_REMOTE_CLIENTS,
			1, maxMessage, maxMessage, 0, sa)
		if err != nil {
			return fmt.Errorf("CreateNamedPipe: %w", err)
		}
		err = windows.ConnectNamedPipe(pipe, nil)
		if err != nil && err != windows.ERROR_PIPE_CONNECTED {
			windows.CloseHandle(pipe)
			select {
			case <-stop:
				return nil
			default:
			}
			log.Printf("ConnectNamedPipe: %v", err)
			continue
		}
		s.handlePipeClient(pipe)
		procDisconnectNamedPipe.Call(uintptr(pipe))
		windows.CloseHandle(pipe)
	}
}

// handlePipeClient reads one request, verifies the caller, runs
// the op and writes one response. Every failure still gets a
// contract-shaped response when the pipe is usable.
func (s *service) handlePipeClient(pipe windows.Handle) {
	var data []byte
	chunk := make([]byte, 4096)
	for {
		var read uint32
		err := windows.ReadFile(pipe, chunk, &read, nil)
		if read > 0 {
			data = append(data, chunk[:read]...)
		}
		if err != nil || bytes.IndexByte(data, '\n') >= 0 || len(data) > maxMessage {
			break
		}
	}
	if i := bytes.IndexByte(data, '\n'); i >= 0 {
		data = data[:i]
	}
	data = bytes.TrimSpace(data)
	if len(data) == 0 || len(data) > maxMessage {
		s.writeResponse(pipe, response{OK: false,
			Error: "empty or oversized request", State: s.currentState(), Version: version})
		return
	}
	var req request
	dec := json.NewDecoder(bytes.NewReader(data))
	dec.DisallowUnknownFields()
	if err := dec.Decode(&req); err != nil || dec.More() {
		s.writeResponse(pipe, response{OK: false,
			Error: "malformed request", State: s.currentState(), Version: version})
		return
	}
	if err := req.validate(); err != nil {
		s.writeResponse(pipe, response{OK: false,
			Error: err.Error(), State: s.currentState(), Version: version})
		return
	}
	c, err := s.verifyCaller(pipe)
	if err != nil {
		log.Printf("rejected pipe caller: %v", err)
		s.writeResponse(pipe, response{OK: false,
			Error: "caller verification failed", State: s.currentState(), Version: version})
		return
	}
	resp := s.handle(req, c)
	s.writeResponse(pipe, resp)
}

func (s *service) currentState() string {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.state
}

func (s *service) writeResponse(pipe windows.Handle, resp response) {
	data, err := json.Marshal(resp)
	if err != nil {
		return
	}
	data = append(data, '\n')
	var written uint32
	_ = windows.WriteFile(pipe, data, &written, nil)
	_ = windows.FlushFileBuffers(pipe)
}

// verifyCaller identifies the pipe client and checks it is the
// Unbar UI from our install directory. Returns its SID, session
// and whether its token carries an enabled Administrators group.
func (s *service) verifyCaller(pipe windows.Handle) (caller, error) {
	var pid uint32
	if err := windows.GetNamedPipeClientProcessId(pipe, &pid); err != nil {
		return caller{}, fmt.Errorf("GetNamedPipeClientProcessId: %w", err)
	}
	img, err := processImagePath(pid)
	if err != nil {
		return caller{}, err
	}
	if !strings.EqualFold(filepath.Dir(img), s.installDir) ||
		!strings.EqualFold(filepath.Base(img), "UnbarWindows.exe") {
		return caller{}, fmt.Errorf("client image is not UnbarWindows.exe in the install directory")
	}
	proc, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION, false, pid)
	if err != nil {
		return caller{}, fmt.Errorf("OpenProcess: %w", err)
	}
	defer windows.CloseHandle(proc)
	var token windows.Token
	if err := windows.OpenProcessToken(proc, windows.TOKEN_QUERY, &token); err != nil {
		return caller{}, fmt.Errorf("OpenProcessToken: %w", err)
	}
	defer token.Close()
	user, err := token.GetTokenUser()
	if err != nil {
		return caller{}, fmt.Errorf("GetTokenUser: %w", err)
	}
	c := caller{pid: pid, sid: user.User.Sid.String()}
	if err := windows.ProcessIdToSessionId(pid, &c.session); err != nil {
		return caller{}, fmt.Errorf("ProcessIdToSessionId: %w", err)
	}
	c.admin = tokenHasEnabledAdmin(token)
	return c, nil
}

func tokenHasEnabledAdmin(token windows.Token) bool {
	groups, err := token.GetTokenGroups()
	if err != nil {
		return false
	}
	adminSID, err := windows.CreateWellKnownSid(windows.WinBuiltinAdministratorsSid)
	if err != nil {
		return false
	}
	for _, g := range groups.AllGroups() {
		if g.Sid.Equals(adminSID) &&
			g.Attributes&windows.SE_GROUP_ENABLED != 0 &&
			g.Attributes&windows.SE_GROUP_USE_FOR_DENY_ONLY == 0 {
			return true
		}
	}
	return false
}

// processImagePath returns the full image path of pid via
// QueryFullProcessImageNameW.
func processImagePath(pid uint32) (string, error) {
	proc, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION, false, pid)
	if err != nil {
		return "", fmt.Errorf("OpenProcess(%d): %w", pid, err)
	}
	defer windows.CloseHandle(proc)
	buf := make([]uint16, 1024)
	size := uint32(len(buf))
	rc, _, errno := procQueryFullProcessImageNameW.Call(
		uintptr(proc), 0,
		uintptr(unsafe.Pointer(&buf[0])),
		uintptr(unsafe.Pointer(&size)))
	if rc == 0 {
		return "", fmt.Errorf("QueryFullProcessImageName(%d): %v", pid, errno)
	}
	return windows.UTF16ToString(buf[:size]), nil
}

// isElevated reports whether this process runs elevated (admin
// token). LocalSystem counts as elevated for our purposes.
func isElevated() bool {
	token := windows.GetCurrentProcessToken()
	if token.IsElevated() {
		return true
	}
	user, err := token.GetTokenUser()
	if err != nil {
		return false
	}
	return user.User.Sid.IsWellKnown(windows.WinLocalSystemSid)
}

// processIDsByImageName lists PIDs whose executable file name
// matches name (case-insensitive), via a Toolhelp snapshot.
func processIDsByImageName(name string) []int {
	snap, err := windows.CreateToolhelp32Snapshot(windows.TH32CS_SNAPPROCESS, 0)
	if err != nil {
		return nil
	}
	defer windows.CloseHandle(snap)
	var entry windows.ProcessEntry32
	entry.Size = uint32(unsafe.Sizeof(entry))
	var pids []int
	for err := windows.Process32First(snap, &entry); err == nil; err = windows.Process32Next(snap, &entry) {
		if strings.EqualFold(windows.UTF16ToString(entry.ExeFile[:]), name) {
			pids = append(pids, int(entry.ProcessID))
		}
	}
	return pids
}
