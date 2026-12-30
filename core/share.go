package core

// Connection sharing over a hotspot or LAN.
//
// The phone runs one proxy port that other devices on its hotspot (or the
// same Wi-Fi) can use: SOCKS5 and HTTP on the same port, both going out
// through the tunnel. No root is needed: it is an ordinary listener, and
// each device sets the proxy itself (or scans the app's QR code).
//
// Lessons from Every Proxy's public bug reports, built in from the start:
// - "Only the first SOCKS request works": every connection is its own
// session on the same tested SOCKS server the app already uses, and
// the HTTP side serves CONNECT and plain HTTP with no shared state.
// - "Stops when the screen is off / gets killed": the listener lives
// inside the VPN's foreground service, never in a separate process,
// and the app holds a partial wake lock only while a device is using it.
// - "Shows the wrong IP after a network change": the app re-reads the
// LAN addresses every few seconds and on every network change and
// hands them here; the listener itself never moves.
// - "With a VPN on, the device connects but no data flows": there is no
// second VPN to route through; the proxy dials the tunnel directly.
// - "Port binding broke / address in use": the listener binds the
// wildcard address once, and a busy port is reported, never retried
// in a loop.
// - Exposure: the wildcard bind is safe because every connection is
// checked before a single byte is read: it must arrive on one of the
// LAN addresses the app allowed (never the mobile-data or VPN side)
// and come from a private address. A password is required by default
//; since 1.0.5-beta9 the user may turn it off, for a hotspot
// or Wi-Fi they trust — Android's and iOS's own Wi-Fi proxy settings
// have no username/password field, so a password-protected share can
// never work through the system proxy, only through apps with their
// own proxy settings (Telegram, v2rayNG). With the password off, any
// device on that hotspot or Wi-Fi can use the connection, and the
// app warns about it wherever the switch lives. Concurrent sessions
// are capped so shared devices can't starve the phone's own traffic
// of tunnel streams.

import (
	"bufio"
	"context"
	"crypto/subtle"
	"encoding/base64"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"strings"
	"sync"
	"time"
)

// shareMaxSessions caps concurrent shared TCP connections, the ones that
// can hold a tunnel stream: the tunnel's own stream cap is soarMaxStreams
// (256) and the phone needs room too.
// 128 -> 64, and counted over TCP sessions only (see
// socksServer.maxSessions): at 128 shared devices alone could take every
// one of the (then 128) tunnel streams and starve the phone's own
// traffic. soarMaxStreams is 256 now; 64 still leaves the
// phone most of the streams.
const shareMaxSessions = 64

// shareMaxAllSessions is a hard cap on all shared sessions,
// UDP ASSOCIATE included: those hold no tunnel stream, so the TCP cap
// above leaves them out, but each still holds a UDP socket and goroutines,
// so the share port must not accept them without bound. 128 is the old
// all-sessions cap, so UDP use keeps the room it had.
const shareMaxAllSessions = 128

// shareMaxHTTPHeader bounds the HTTP proxy request (request
// line plus headers) read before the Proxy-Authorization check: without
// it a LAN client could stream an endless header pre-auth (the 30 s
// deadline only bounds time, not memory).
const shareMaxHTTPHeader = 16 << 10

// shareHTTPIdleTimeout bounds each read/write step of a plain-HTTP
// share response (and the request forward): a client that stops
// reading, or an origin that stops sending, must not hold the
// session and its tunnel stream forever. It is an idle bound, not
// a total one — a slow download that keeps moving is untouched.
// A var so tests can shorten it.
var shareHTTPIdleTimeout = 60 * time.Second

// copyShareHTTP copies src to dst with an idle deadline on every
// step: each read and each write must complete within
// shareHTTPIdleTimeout of the previous progress.
func copyShareHTTP(dst, src net.Conn) {
	buf := make([]byte, 32<<10)
	for {
		_ = src.SetReadDeadline(time.Now().Add(shareHTTPIdleTimeout))
		n, err := src.Read(buf)
		if n > 0 {
			_ = dst.SetWriteDeadline(time.Now().Add(shareHTTPIdleTimeout))
			if _, werr := dst.Write(buf[:n]); werr != nil {
				return
			}
		}
		if err != nil {
			return
		}
	}
}

// peekConn is a net.Conn whose first bytes can be peeked: the share port
// tells SOCKS5 from HTTP by the first byte.
type peekConn struct {
	net.Conn
	r *bufio.Reader
}

func newPeekConn(c net.Conn) *peekConn { return &peekConn{Conn: c, r: bufio.NewReader(c)} }

func (p *peekConn) Read(b []byte) (int, error) { return p.r.Read(b) }

// Unwrap returns the wrapped connection, so the pipe's half-close
// and watchdog helpers can reach it.
func (p *peekConn) Unwrap() net.Conn { return p.Conn }

// isLANIP reports a private, link-local or unique-local address: what a
// device on the phone's hotspot or Wi-Fi has. Carrier-grade NAT space
// (100.64.0.0/10) is not LAN.
func isLANIP(ip net.IP) bool {
	if ip == nil || ip.IsLoopback() || ip.IsUnspecified() {
		return false
	}
	return ip.IsPrivate() || ip.IsLinkLocalUnicast()
}

type shareAllowList struct {
	mu    sync.RWMutex
	local map[string]bool
}

func (a *shareAllowList) set(csv string) {
	m := map[string]bool{}
	for _, f := range strings.Split(csv, ",") {
		if ip := net.ParseIP(strings.TrimSpace(f)); ip != nil && isLANIP(ip) {
			m[ip.String()] = true
		}
	}
	a.mu.Lock()
	a.local = m
	a.mu.Unlock()
}

// allows: the connection reached one of the allowed LAN addresses and
// comes from a LAN address.
func (a *shareAllowList) allows(local, remote net.Addr) bool {
	la, ok1 := local.(*net.TCPAddr)
	ra, ok2 := remote.(*net.TCPAddr)
	if !ok1 || !ok2 || !isLANIP(ra.IP) {
		return false
	}
	ip := la.IP
	if v4 := ip.To4(); v4 != nil {
		ip = v4
	}
	a.mu.RLock()
	defer a.mu.RUnlock()
	return a.local[ip.String()]
}

// StartShare starts the shared proxy on all interfaces at port.
// allowedLocalCSV lists the phone's own LAN addresses (hotspot, Wi-Fi)
// that may be used to reach it; the app refreshes it with
// SetShareAllowedLocal. The proxy requires the username and password by
// default (SOCKS5 RFC 1929, HTTP Basic); an empty pair means no password
// at all — only for a hotspot or Wi-Fi the user trusts, because then any
// device on it can use the connection. A password without a username (or
// the reverse) is refused: the proxy would look protected while accepting
// everyone, the same trap newSocksServer guards against (1.0.4, M1).
func (t *Tunnel) StartShare(port int, username, password, allowedLocalCSV string) error {
	// No password: both empty together. One without the
	// other is refused — with no username the handshake offers no-auth
	// (socks.go) and HTTP Basic accepts anything (checkBasic), so the
	// proxy would be open while looking protected.
	if (username == "") != (password == "") {
		return errors.New("share needs both a username and a password, or neither")
	}
	if port <= 0 || port > 65535 {
		return errors.New("bad share port")
	}
	// User-chosen credentials: RFC 1929 carries each in one
	// length byte, and HTTP Basic splits user:pass on the first colon.
	if len(username) > 255 || len(password) > 255 {
		return errors.New("share username or password too long")
	}
	if strings.ContainsRune(username, ':') {
		return errors.New("share username cannot contain ':'")
	}
	t.mu.Lock()
	defer t.mu.Unlock()
	if t.client == nil {
		return errors.New("tunnel not started")
	}
	if t.share != nil {
		return errors.New("sharing already running")
	}
	allow := &shareAllowList{}
	allow.set(allowedLocalCSV)
	s, err := newSocksServerOn("", port, username, password, t, username != "", func(s *socksServer) {
		s.lan = true
		s.allow = allow.allows
		s.maxSessions = shareMaxSessions
		s.maxAllSessions = shareMaxAllSessions // (1.0.5-beta48) see shareMaxAllSessions
	})
	if err != nil {
		if strings.Contains(err.Error(), "address already in use") {
			return fmt.Errorf("port %d is already in use", port)
		}
		return err
	}
	t.share, t.shareAllow = s, allow
	return nil
}

// SetShareAllowedLocal replaces the LAN addresses the shared proxy may be
// reached on (comma-separated). Connections already open are kept.
func (t *Tunnel) SetShareAllowedLocal(allowedLocalCSV string) {
	t.mu.Lock()
	a := t.shareAllow
	t.mu.Unlock()
	if a != nil {
		a.set(allowedLocalCSV)
	}
}

// StopShare stops the shared proxy and closes its connections.
func (t *Tunnel) StopShare() error {
	t.mu.Lock()
	s := t.share
	t.share, t.shareAllow = nil, nil
	t.mu.Unlock()
	if s == nil {
		return nil
	}
	return s.close()
}

// ShareClients returns how many distinct devices have a connection open
// through the shared proxy right now (-1 when sharing is off).
func (t *Tunnel) ShareClients() int {
	t.mu.Lock()
	s := t.share
	t.mu.Unlock()
	if s == nil {
		return -1
	}
	seen := map[string]bool{}
	s.connsMu.Lock()
	for _, sess := range s.sessions {
		if ra, ok := sess.local.RemoteAddr().(*net.TCPAddr); ok {
			seen[ra.IP.String()] = true
		}
	}
	s.connsMu.Unlock()
	return len(seen)
}

// hopHeaders are dropped from a forwarded plain-HTTP request.
var hopHeaders = []string{"Connection", "Proxy-Connection", "Keep-Alive", "Proxy-Authorization",
	"Proxy-Authenticate", "Te", "Trailer", "Transfer-Encoding", "Upgrade"}

func (s *socksServer) checkBasic(h string) bool {
	if s.username == "" {
		return true
	}
	const prefix = "Basic "
	if len(h) < len(prefix) || !strings.EqualFold(h[:len(prefix)], prefix) {
		return false
	}
	raw, err := base64.StdEncoding.DecodeString(strings.TrimSpace(h[len(prefix):]))
	if err != nil {
		return false
	}
	user, pass, ok := strings.Cut(string(raw), ":")
	return ok && subtle.ConstantTimeCompare([]byte(user), []byte(s.username)) == 1 &&
		subtle.ConstantTimeCompare([]byte(pass), s.password) == 1
}

func httpError(c net.Conn, code int, extra string) {
	msg := http.StatusText(code)
	_, _ = fmt.Fprintf(c, "HTTP/1.1 %d %s\r\n%sContent-Type: text/plain\r\nContent-Length: %d\r\nConnection: close\r\n\r\n%s",
		code, msg, extra, len(msg), msg)
}

// handleHTTP serves one HTTP proxy connection: CONNECT (HTTPS and any
// TCP) is tunnelled for the life of the connection; a plain-HTTP request
// is forwarded once with Connection: close (the client opens a new
// connection for the next one, which keeps the proxy stateless).
// It returns the session-close reason for the log.
func (s *socksServer) handleHTTP(sess *socksSession, c *peekConn) string {
	// The request line and headers are read through a
	// budget of shareMaxHTTPHeader bytes, so a client cannot send an
	// unbounded header before auth. A plain io.LimitReader would also cut
	// the body and the bytes pipelined behind a CONNECT, so the budget is
	// lifted once the headers are in, and the new reader replaces c.r: it
	// already holds whatever the client sent behind the headers.
	lim := &headerLimitReader{r: c.r, n: shareMaxHTTPHeader}
	br := bufio.NewReader(lim)
	req, err := http.ReadRequest(br)
	if err != nil {
		if lim.hit {
			httpError(c, http.StatusRequestHeaderFieldsTooLarge, "")
			return "http_header_too_large"
		}
		return "http_request_error"
	}
	lim.lift()
	c.r = br
	_ = c.SetDeadline(time.Time{})
	if !s.checkBasic(req.Header.Get("Proxy-Authorization")) {
		httpError(c, http.StatusProxyAuthRequired, "Proxy-Authenticate: Basic realm=\"Unbar\"\r\n")
		return "http_auth_error"
	}
	var target string
	if req.Method == http.MethodConnect {
		target = req.Host
		var ok bool
		if target, ok = splitAuthority(target, "443"); !ok {
			httpError(c, http.StatusBadRequest, "")
			return "http_bad_request"
		}
	} else {
		if req.URL == nil || !strings.EqualFold(req.URL.Scheme, "http") || req.URL.Host == "" {
			httpError(c, http.StatusBadRequest, "")
			return "http_bad_request"
		}
		var ok bool
		if target, ok = splitAuthority(req.URL.Host, "80"); !ok {
			httpError(c, http.StatusBadRequest, "")
			return "http_bad_request"
		}
	}
	ctx, cancel := context.WithTimeout(context.Background(), 60*time.Second)
	defer cancel()
	sess.setCancel(cancel)
	remote, err := s.dial(ctx, "tcp", target)
	if err != nil {
		s.noteIPv6DialError(target, err)
		s.tunnel.recordDialError(target, err)
		httpError(c, http.StatusBadGateway, "")
		return "dial_error"
	}
	sess.setRemote(remote)
	defer remote.Close()
	if req.Method == http.MethodConnect {
		if _, err := io.WriteString(c, "HTTP/1.1 200 Connection Established\r\n\r\n"); err != nil {
			return "reply_error"
		}
		// Bytes the client sent right after CONNECT (a TLS hello
		// pipelined behind it) are already in the reader: the pipe
		// reads from c, which drains the reader first.
		s.pipeConnDest(sess.id, c, remote, target, sess.isClosed)
		return "pipe_done"
	}
	for _, h := range hopHeaders {
		req.Header.Del(h)
	}
	req.Header.Set("Connection", "close")
	req.RequestURI = ""
	req.Close = true
	// (1.0.5-beta5, H9): a client that sent "Expect: 100-continue"
	// waits for "100 Continue" before sending the body, while
	// req.Write waits for the body — without the interim response
	// both sides wait forever (and the deadline was cleared above).
	// Answer it here, after the dial succeeded, and bound the body
	// upload with a deadline so a client that never sends the body
	// cannot hang the session. The Expect header is dropped before
	// forwarding: the origin gets the body at once with the headers.
	expectContinue := strings.EqualFold(req.Header.Get("Expect"), "100-continue")
	req.Header.Del("Expect")
	if expectContinue {
		if _, err := io.WriteString(c, "HTTP/1.1 100 Continue\r\n\r\n"); err != nil {
			httpError(c, http.StatusBadGateway, "")
			return "http_forward_error"
		}
	}
	// Both directions of the forward are deadline-bound: the
	// client body read (c) and the origin write (remote) — a
	// stalled origin must not hang the session either.
	_ = c.SetDeadline(time.Now().Add(shareHTTPIdleTimeout))
	_ = remote.SetWriteDeadline(time.Now().Add(shareHTTPIdleTimeout))
	if err := req.Write(remote); err != nil {
		_ = c.SetDeadline(time.Time{})
		_ = remote.SetWriteDeadline(time.Time{})
		httpError(c, http.StatusBadGateway, "")
		return "http_forward_error"
	}
	_ = c.SetDeadline(time.Time{})
	_ = remote.SetWriteDeadline(time.Time{})
	copyShareHTTP(c, remote)
	return "http_done"
}

// splitAuthority validates a proxy target authority (host[:port])
// and fills in defaultPort when no port is present. It returns
// ok=false for a malformed authority instead of letting
// net.JoinHostPort build a broken "[[::1]]:443" (1.0.5-beta4, H11):
// a bracketed IPv6 without a port gets its brackets stripped first,
// a bare host or IP gets the default port, and anything else — a
// stray bracket, a colon that is neither a port nor IPv6, or
// characters no hostname carries — is rejected before any dial, so
// it can never produce a destination-bearing dial error.
func splitAuthority(target, defaultPort string) (string, bool) {
	if _, p, err := net.SplitHostPort(target); err == nil {
		// Host and port are present, but SplitHostPort does not
		// check the port: an empty port ("1.2.3.4:") or one with
		// spaces ("example.com:bad port") would only fail at dial
		// time. A service name ("http") still passes — dial
		// resolves it — and any failure there is redacted by
		// recordDialError, so the port only needs to be plausible.
		if p == "" {
			return "", false
		}
		for _, r := range p {
			if !(r >= 'a' && r <= 'z' || r >= 'A' && r <= 'Z' || r >= '0' && r <= '9' || r == '-') {
				return "", false
			}
		}
		return target, true
	}
	if strings.HasPrefix(target, "[") {
		// Bracketed IPv6 without a port, or garbage in brackets.
		if strings.HasSuffix(target, "]") {
			if ip := net.ParseIP(target[1 : len(target)-1]); ip != nil {
				return net.JoinHostPort(ip.String(), defaultPort), true
			}
		}
		return "", false
	}
	if target == "" || strings.ContainsAny(target, ":[]/\\ \t\r\n") {
		return "", false
	}
	if ip := net.ParseIP(target); ip != nil {
		return net.JoinHostPort(ip.String(), defaultPort), true
	}
	// Plain hostname: labels of letters, digits and hyphens.
	for _, r := range target {
		if !(r >= 'a' && r <= 'z' || r >= 'A' && r <= 'Z' || r >= '0' && r <= '9' || r == '-' || r == '.') {
			return "", false
		}
	}
	return net.JoinHostPort(target, defaultPort), true
}

// CloseWrite/CloseRead half-close the underlying connection (the
// pipe uses them; see dialTimingConn).
func (p *peekConn) CloseWrite() error { return closeWriteErr(p.Conn) }
func (p *peekConn) CloseRead() error  { return closeReadErr(p.Conn) }

// headerLimitReader reads at most n bytes from r until
// lift() is called, then reads without limit. hit records that the
// budget ran out, so the caller can answer 431 instead of a generic
// request error. Used by handleHTTP only, from the session goroutine.
type headerLimitReader struct {
	r      io.Reader
	n      int64
	lifted bool
	hit    bool
}

func (l *headerLimitReader) Read(b []byte) (int, error) {
	if l.lifted {
		return l.r.Read(b)
	}
	if l.n <= 0 {
		l.hit = true
		return 0, errors.New("http header too large")
	}
	if int64(len(b)) > l.n {
		b = b[:l.n]
	}
	n, err := l.r.Read(b)
	l.n -= int64(n)
	return n, err
}

func (l *headerLimitReader) lift() { l.lifted = true }
