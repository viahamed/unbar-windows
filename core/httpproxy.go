package core

import (
	"bufio"
	"context"
	"crypto/subtle"
	"encoding/base64"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

// httpProxyServer is a minimal HTTP proxy (RFC 9110/9112) that dials
// through the tunnel — the Windows phase-1 feature the SOCKS proxy
// cannot cover: the system-proxy button (WinINet) takes an HTTP proxy,
// not SOCKS. It handles CONNECT (HTTPS tunnelling) and plain HTTP
// requests (absolute-form), with Proxy-Authorization (Basic) on the
// LOCAL proxy using the SAME credentials as SOCKS (decision 13: one
// user-chosen persistent username + password, never empty, shared by
// SOCKS 1080 + HTTP 8080).
//
// Transport is exactly the SOCKS path: every dial goes through
// Tunnel.Dial, so the geo-bypass (.ir default off) and the custom
// bypass list apply here exactly as on the SOCKS path (Dial applies
// shouldBypass internally). No destination is ever logged.
type httpProxyServer struct {
	ln       net.Listener
	username string
	// password is the proxy password as bytes (not a string) so
	// close() can zero it in place when the server stops (1.0.4,
	// M1) — mirroring socksServer.
	password []byte
	tunnel   *Tunnel
	// dial dials through the tunnel; nil means tunnel.Dial. Tests
	// set it to a stub so the proxy mechanics can be exercised
	// without a live tunnel (mirrors socksServer.dohResolve).
	dial func(ctx context.Context, network, addr string) (net.Conn, error)
	wg   sync.WaitGroup
	// closed is closed by close(); acceptDone is closed when the
	// accept loop exits, so close() can wait for it before
	// wg.Wait() (same race fix as socksServer, 1.0.13 B1).
	closed     chan struct{}
	acceptDone chan struct{}
	// sessions tracks live connections by id so close() can shut
	// down BOTH sides of each one (reuses socksSession).
	connsMu  sync.Mutex
	sessions map[uint64]*socksSession
	nextID   atomic.Uint64
	// lan, when true, means the listener is reachable from the LAN
	// (bound to all interfaces): the loopback-only peer check in
	// accept() is skipped. Authentication follows the auth flag:
	// when it is on, a username and password are required for
	// every request (checkAuth); when it is off the proxy runs
	// without authentication — including in LAN mode, where it is
	// then open to the whole local network (only ever by an
	// explicit client choice).
	lan bool
}

func newHTTPProxyServer(port int, username, password string, t *Tunnel) (*httpProxyServer, error) {
	return newHTTPProxyServerOn("127.0.0.1", port, username, password, t, false, username != "")
}

// newHTTPProxyServerOn is newHTTPProxyServer on any host; lan=true
// binds all interfaces and allows non-loopback peers; auth says
// whether the shared proxy username/password is required (true
// means the credentials must be present, false runs without
// authentication — including in LAN mode, where the proxy is then
// open to the whole local network, only ever by an explicit client
// choice).
func newHTTPProxyServerOn(host string, port int, username, password string, t *Tunnel, lan bool, auth bool) (*httpProxyServer, error) {
	// (1.0.4, M1): a password without a username is rejected here
	// too (StartHTTPProxy rejects it as well) — with no username
	// there is nothing to check the password against, so the
	// proxy would be open while looking protected.
	if password != "" && username == "" {
		return nil, errors.New("HTTP proxy password requires a username")
	}
	if auth && (username == "" || password == "") {
		return nil, errors.New("proxy authentication requires credentials")
	}
	ln, err := net.Listen("tcp", net.JoinHostPort(host, strconv.Itoa(port)))
	if err != nil {
		return nil, err
	}
	s := &httpProxyServer{ln: ln, username: username, password: []byte(password), tunnel: t, closed: make(chan struct{}), acceptDone: make(chan struct{}), sessions: make(map[uint64]*socksSession), lan: lan}
	go s.accept()
	return s, nil
}

// httpProxyCloseWaitTimeout bounds how long close() waits for handler
// goroutines to exit after shutting down every session (same value
// and purpose as socksCloseWaitTimeout). A var, not a const, so tests
// can shorten it.
var httpProxyCloseWaitTimeout = 2 * time.Second

// maxConsecutiveAuthFails bounds unauthenticated attempts on one
// HTTP proxy connection: after this many auth failures in a row the
// connection is closed, so a client that never authenticates cannot
// spin the 407/retry loop forever.
const maxConsecutiveAuthFails = 3

// isTimeoutError reports whether err is a deadline timeout — an idle
// keep-alive connection waiting for its next request.
func isTimeoutError(err error) bool {
	var ne net.Error
	return errors.As(err, &ne) && ne.Timeout()
}

func (s *httpProxyServer) close() error {
	select {
	case <-s.closed:
		return nil
	default:
		close(s.closed)
	}
	err := s.ln.Close()
	// Wait for the accept loop to exit: after this point no new
	// session can be added, so the snapshot below is complete and
	// wg.Wait() can never race with a late wg.Add(1).
	<-s.acceptDone
	// Shut down every live session (both sides) so the pipe
	// goroutines unblock and the WaitGroup can drain.
	s.connsMu.Lock()
	sessions := make([]*socksSession, 0, len(s.sessions))
	for _, sess := range s.sessions {
		sessions = append(sessions, sess)
	}
	s.connsMu.Unlock()
	for _, sess := range sessions {
		sess.close()
	}
	done := make(chan struct{})
	go func() {
		s.wg.Wait()
		close(done)
	}()
	select {
	case <-done:
	case <-time.After(httpProxyCloseWaitTimeout):
		s.connsMu.Lock()
		ids := make([]uint64, 0, len(s.sessions))
		for id := range s.sessions {
			ids = append(ids, id)
		}
		s.connsMu.Unlock()
		log.Printf("http proxy close timed out after %s; sessions still open: %v", httpProxyCloseWaitTimeout, ids)
	}
	// (1.0.4, M1): zero the password bytes now that no handler can
	// still be authenticating against them.
	for i := range s.password {
		s.password[i] = 0
	}
	return err
}

// activeConns returns how many HTTP proxy client connections are
// currently open. Each established connection holds one tunnel stream
// (via Tunnel.Dial), like a SOCKS connection, so Stats() adds this to
// the live stream count.
func (s *httpProxyServer) activeConns() int {
	s.connsMu.Lock()
	defer s.connsMu.Unlock()
	return len(s.sessions)
}

// closeAppTCPSessions is the HTTP-proxy half of the Psiphon-change
// cut (socks.go): sessions exiting through the tunnel/Psiphon (or
// still dialling) close so they reconnect on the new path; direct
// geo-bypass sessions stay up.
func (s *httpProxyServer) closeAppTCPSessions() {
	s.connsMu.Lock()
	sessions := make([]*socksSession, 0, len(s.sessions))
	for _, sess := range s.sessions {
		sessions = append(sessions, sess)
	}
	s.connsMu.Unlock()
	closeAppTCPSessionsIn(sessions)
}

func (s *httpProxyServer) accept() {
	defer close(s.acceptDone)
	for {
		c, err := s.ln.Accept()
		if err != nil {
			return
		}
		// Loopback-only, belt and braces: the listener is bound to
		// 127.0.0.1, but a non-loopback peer must never be served
		// even if the bind were ever widened by mistake. LAN mode
		// (lan=true) is the deliberate exception: the listener is
		// bound to all interfaces on purpose, and the proxy
		// password gates every request instead (checkAuth).
		if !s.lan {
			if addr, ok := c.RemoteAddr().(*net.TCPAddr); !ok || !addr.IP.IsLoopback() {
				_ = c.Close()
				continue
			}
		}
		// Drop connections accepted after close() started: they
		// would outlive the server (nothing would ever close them).
		select {
		case <-s.closed:
			_ = c.Close()
			continue
		default:
		}
		sess := &socksSession{id: s.nextID.Add(1), local: c}
		socksLog(sess.id, "http_accept", "")
		s.connsMu.Lock()
		s.sessions[sess.id] = sess
		s.connsMu.Unlock()
		// Add BEFORE spawning the goroutine, and never after the
		// accept loop has exited: close() waits for acceptDone
		// before wg.Wait(), so Add can never race with Wait.
		s.wg.Add(1)
		go func() {
			defer s.wg.Done()
			s.handle(sess, c)
		}()
	}
}

// dialTarget dials through the tunnel (or the test stub, when set).
// The geo-bypass and custom bypass list apply inside Tunnel.Dial,
// exactly as on the SOCKS path.
func (s *httpProxyServer) dialTarget(ctx context.Context, network, addr string) (net.Conn, error) {
	if s.dial != nil {
		return s.dial(ctx, network, addr)
	}
	return s.tunnel.Dial(ctx, network, addr)
}

func (s *httpProxyServer) handle(sess *socksSession, c net.Conn) {
	start := time.Now()
	reason := "done"
	// Log the session close last: this defer was registered first,
	// so it runs after the cleanup defers below (DIAGNOSTIC D2).
	defer func() {
		socksLog(sess.id, "http_close", fmt.Sprintf("reason=%s duration_ms=%d", reason, time.Since(start).Milliseconds()))
	}()
	// On exit, drop the session from the map and close both sides
	// so a stuck pipe is torn down with the handler.
	defer func() {
		s.connsMu.Lock()
		delete(s.sessions, sess.id)
		s.connsMu.Unlock()
		sess.close()
	}()
	defer c.Close()
	br := bufio.NewReader(c)
	// authFails counts CONSECUTIVE auth failures on this
	// connection; served is true once a request was handled
	// (CONNECT or plain). They tell the close reason apart when
	// the client goes quiet: a client that never got past auth
	// ends as auth_fail, a client that finished a request and
	// then closed ends as that request's outcome.
	authFails := 0
	served := false
	for {
		// Fresh 30s deadline before EVERY ReadRequest: an idle
		// keep-alive connection is reaped instead of holding a
		// handler (and a stream slot) forever, and a slow
		// client cannot stretch one request across the whole
		// session. handlePlain clears the deadline before
		// streaming a response body; the loop top re-sets it.
		_ = c.SetDeadline(time.Now().Add(30 * time.Second))
		req, err := http.ReadRequest(br)
		if err != nil {
			switch {
			case isTimeoutError(err):
				// Idle keep-alive (or a client that connected
				// and never spoke): close quietly.
				reason = "idle_timeout"
			case errors.Is(err, io.EOF) || errors.Is(err, io.ErrUnexpectedEOF):
				// Client closed the connection. If it never
				// got past auth, that is the story; otherwise
				// the last request's outcome stands.
				if authFails > 0 && !served {
					reason = "auth_fail"
				} else if !served {
					reason = "request_error"
				}
			default:
				// Malformed request (or torn down by close()).
				reason = "request_error"
			}
			return
		}
		if ok, why := s.checkAuthReason(req); !ok {
			// Missing vs wrong matters in the field: 48 fails
			// in one log with no reason could not tell a client
			// that never sent credentials from a wrong password.
			socksLog(sess.id, "http_auth_fail", "reason="+why)
			authFails++
			writeHTTP407(c)
			if authFails >= maxConsecutiveAuthFails {
				// Hammer guard: three bad attempts in a row
				// and the connection is closed, so a client
				// that never authenticates cannot spin the
				// handler forever.
				reason = "auth_fail"
				return
			}
			reason = "auth_fail"
			// Drain the request body before reading the next
			// request: a client retrying after the 407 sends
			// its next request on this same connection, and
			// leftover body bytes would be parsed as that
			// request (Telegram's unauthenticated first attempt
			// is a POST with a body). Bounded by the deadline
			// above; if the body never arrives the drain fails
			// and the connection ends as auth_fail.
			if req.Body != nil {
				if _, err := io.Copy(io.Discard, req.Body); err != nil {
					return
				}
			}
			continue
		}
		authFails = 0
		// Only the method is logged — never the URL or destination.
		socksLog(sess.id, "http_request", fmt.Sprintf("method=%s", req.Method))
		if req.Method == http.MethodConnect {
			// CONNECT turns the connection into a raw pipe:
			// no loop after it, whatever handleConnect returns.
			reason = s.handleConnect(sess, c, br, req)
			return
		}
		// req.Close is set by http.ReadRequest: true when the
		// client asked for "Connection: close", or for
		// HTTP/1.0 without keep-alive. Keep the connection
		// open otherwise, so the next request reuses it
		// instead of opening a new connection (and a new
		// tunnel stream) for every request.
		keepAlive := !req.Close
		reason = s.handlePlain(sess, c, br, req, keepAlive)
		served = true
		if reason != "done" || !keepAlive {
			return
		}
	}
}

// checkAuthReason verifies Proxy-Authorization (Basic) against the
// shared SOCKS/HTTP credentials and names the failure shape for the
// diagnostic log (never the supplied value). No username configured
// means no auth (same as SOCKS no-auth mode); the loopback-only
// listener is the only protection then.
func (s *httpProxyServer) checkAuthReason(r *http.Request) (bool, string) {
	if s.username == "" {
		return true, ""
	}
	h := r.Header.Get("Proxy-Authorization")
	if h == "" {
		return false, "missing"
	}
	if !strings.HasPrefix(h, "Basic ") {
		return false, "malformed"
	}
	decoded, err := base64.StdEncoding.DecodeString(strings.TrimPrefix(h, "Basic "))
	if err != nil {
		return false, "malformed"
	}
	user, pass, ok := strings.Cut(string(decoded), ":")
	if !ok {
		return false, "malformed"
	}
	// (1.0.4, M1): constant-time credential comparison, so a
	// timing side channel cannot leak how much of a guessed
	// username/password is right.
	if subtle.ConstantTimeCompare([]byte(user), []byte(s.username)) == 1 &&
		subtle.ConstantTimeCompare([]byte(pass), s.password) == 1 {
		return true, ""
	}
	return false, "wrong"
}

// handleConnect serves one CONNECT request: dial the authority
// through the tunnel, answer 200, then pipe bytes both ways until
// either side closes. The returned reason is logged by handle().
func (s *httpProxyServer) handleConnect(sess *socksSession, c net.Conn, br *bufio.Reader, req *http.Request) string {
	authority := req.URL.Host
	if _, _, err := splitHTTPAuthority(authority); err != nil {
		writeHTTPError(c, http.StatusBadRequest, "Bad Request")
		return "bad_authority"
	}
	ctx, cancel := context.WithTimeout(context.Background(), 60*time.Second)
	defer cancel()
	// Register the Dial cancel with the session so close() can
	// cancel a Dial in progress instead of waiting up to 60s for it.
	sess.setCancel(cancel)
	remote, err := s.dialTarget(ctx, "tcp", authority)
	if err != nil {
		// Same diagnostic rule as SOCKS: recordDialError keeps
		// only the error text unless diagnostic logging is on.
		s.tunnel.recordDialError(authority, err)
		writeHTTPError(c, http.StatusBadGateway, "Bad Gateway")
		return "dial_error"
	}
	// Register the remote stream with the session so close() can
	// close it (setRemote closes it immediately if the session was
	// already shut down).
	sess.setRemote(remote)
	defer remote.Close()
	if _, err := c.Write([]byte("HTTP/1.1 200 Connection Established\r\n\r\n")); err != nil {
		return "client_left"
	}
	_ = c.SetDeadline(time.Time{})
	// Pipe both directions. The upstream reader drains the
	// bufio.Reader first: a client may pipeline the TLS
	// ClientHello right after the CONNECT line, and those bytes
	// must reach the remote instead of being stuck in the buffer.
	pipeHTTP(io.MultiReader(br, c), c, remote)
	return "pipe_done"
}

// handlePlain serves one plain HTTP request (absolute-form): dial
// the target through the tunnel, forward the request in
// origin-form, and write the response back. The returned reason is
// logged by handle(). When keepAlive is true the connection stays
// open for the next request (the response carries no
// "Connection: close"); otherwise the response asks the client to
// close. The tunnel stream itself is always single-use (req.Close
// on the forwarded request).
func (s *httpProxyServer) handlePlain(sess *socksSession, c net.Conn, br *bufio.Reader, req *http.Request, keepAlive bool) string {
	// Absolute-form only: a proxy receives http://host/path.
	// Origin-form ("/path") and https URLs without CONNECT are
	// rejected — the former is not a proxy request, the latter
	// cannot be served as plain HTTP.
	if req.URL.Scheme != "http" || req.URL.Host == "" {
		writeHTTPError(c, http.StatusBadRequest, "Bad Request")
		return "bad_url"
	}
	target := req.URL.Host
	if _, _, err := net.SplitHostPort(target); err != nil {
		// No port in the authority — the normal browser case
		// ("GET http://example.com/path"): default to 80. An
		// unparseable authority still fails in splitAuthority
		// below. (IPv6 "[::1]" is handled by JoinHostPort.)
		if strings.Contains(err.Error(), "missing port") {
			target = net.JoinHostPort(target, "80")
		}
	}
	if _, _, err := splitHTTPAuthority(target); err != nil {
		writeHTTPError(c, http.StatusBadRequest, "Bad Request")
		return "bad_authority"
	}
	ctx, cancel := context.WithTimeout(context.Background(), 60*time.Second)
	defer cancel()
	sess.setCancel(cancel)
	remote, err := s.dialTarget(ctx, "tcp", target)
	if err != nil {
		s.tunnel.recordDialError(target, err)
		writeHTTPError(c, http.StatusBadGateway, "Bad Gateway")
		return "dial_error"
	}
	sess.setRemote(remote)
	defer remote.Close()
	// Expect: 100-continue — answer it here so the client sends
	// the body; otherwise the forwarded request would deadlock
	// (client waits for 100, origin waits for the body).
	if strings.EqualFold(req.Header.Get("Expect"), "100-continue") {
		if _, err := c.Write([]byte("HTTP/1.1 100 Continue\r\n\r\n")); err != nil {
			return "client_left"
		}
	}
	// Forward in origin-form, without the proxy-only and
	// hop-by-hop headers. RequestURI="" makes Write use
	// URL.RequestURI() (path?query); Close=true adds
	// "Connection: close" to the forwarded request.
	req.RequestURI = ""
	for _, h := range []string{"Proxy-Authorization", "Proxy-Connection", "Connection", "Keep-Alive", "TE", "Trailer"} {
		req.Header.Del(h)
	}
	req.Close = true
	if err := req.Write(remote); err != nil {
		return "forward_error"
	}
	resp, err := http.ReadResponse(bufio.NewReader(remote), req)
	if err != nil {
		writeHTTPError(c, http.StatusBadGateway, "Bad Gateway")
		return "response_error"
	}
	defer resp.Body.Close()
	if keepAlive {
		// The origin was asked to close (req.Close above), so
		// its response may carry "Connection: close" — strip
		// it, or the client would close a connection we want
		// to keep. Clearing the header alone is not enough:
		// ReadResponse already copied it into resp.Close,
		// and Write consults that field, not the header.
		resp.Close = false
		resp.Header.Del("Connection")
	} else {
		resp.Close = true
		resp.Header.Set("Connection", "close")
	}
	// Clear the deadline before streaming the body: the headers
	// are already in memory, only a slow download follows.
	_ = c.SetDeadline(time.Time{})
	if err := resp.Write(c); err != nil {
		return "client_left"
	}
	return "done"
}

// splitHTTPAuthority validates an authority ("host:port") and returns
// its host and port. The port must be present and in 1..65535.
// (Named splitHTTPAuthority, not splitAuthority: share.go has its own
// splitAuthority(target, defaultPort) with a different signature.)
func splitHTTPAuthority(authority string) (string, int, error) {
	host, portStr, err := net.SplitHostPort(authority)
	if err != nil || host == "" {
		return "", 0, errors.New("invalid authority")
	}
	port, err := strconv.Atoi(portStr)
	if err != nil || port < 1 || port > 65535 {
		return "", 0, errors.New("invalid port")
	}
	return host, port, nil
}

// pipeHTTP proxies both directions between the local client and the
// tunnel stream using standard TCP half-close semantics: when one
// direction finishes, half-close the other side (closeWrite) so the
// peer sees EOF promptly, and wait for BOTH directions before
// returning. local is the upstream reader (usually a MultiReader
// draining a bufio buffer first); localConn is the underlying
// connection, closed by the session on exit.
//
// NOTE (vs socks pipeConn): this pipe has no stall watchdog or
// rate-based reaper. SOCKS needs those because the VPN bridge holds
// connections open indefinitely; HTTP proxy connections are
// browser-initiated and short-lived (browsers close idle CONNECT
// tunnels), and close() tears every session down on shutdown. If
// long-lived tunnels are ever observed holding stream slots, the
// reaper should be shared here too.
func pipeHTTP(local io.Reader, localConn, remote net.Conn) {
	done := make(chan struct{}, 2)
	go func() {
		_, _ = io.Copy(remote, local)
		closeWrite(remote)
		done <- struct{}{}
	}()
	go func() {
		_, _ = io.Copy(localConn, remote)
		closeWrite(localConn)
		done <- struct{}{}
	}()
	<-done
	<-done
}

// writeHTTPError writes a minimal HTTP error response (no body) and
// leaves the connection to be closed by the caller.
func writeHTTPError(c net.Conn, code int, status string) {
	fmt.Fprintf(c, "HTTP/1.1 %d %s\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", code, status)
}

// writeHTTP407 answers a missing or wrong Proxy-Authorization with
// 407 and the Basic challenge, so the client knows to prompt for
// credentials. It does NOT close the connection: the client is
// expected to retry with credentials on this same connection (the
// handler loops), and the connection is only closed after three
// consecutive failures or 30s idle — so no "Connection: close"
// here.
func writeHTTP407(c net.Conn) {
	_, _ = c.Write([]byte("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"Unbar\"\r\nContent-Length: 0\r\n\r\n"))
}
