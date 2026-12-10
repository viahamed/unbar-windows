package core

import (
	"bufio"
	"fmt"
	"net"
	"net/http"
	"os"
	"runtime"
	"strconv"
	"strings"
	"testing"
	"time"
)

// LAN tests: POST /v1/connect with "lan" binds the SOCKS + HTTP
// proxies to all interfaces (0.0.0.0) instead of 127.0.0.1, so other
// devices on the local network can use them. The proxy password
// still gates every connection, and the control API itself stays
// loopback-only (see TestControlLoopbackOnly).

// freePort returns a free loopback TCP port. Best effort: the port is
// released before use, so a test that binds it immediately after
// normally wins the race; the suite runs serially in one process.
func freePort(t *testing.T) int {
	t.Helper()
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatalf("free port: %v", err)
	}
	port := ln.Addr().(*net.TCPAddr).Port
	_ = ln.Close()
	return port
}

// lanIP returns a non-loopback IPv4 address of this machine, or ""
// when there is none (then the LAN-reachability parts are skipped).
func lanIP(t *testing.T) string {
	t.Helper()
	addrs, err := net.InterfaceAddrs()
	if err != nil {
		t.Fatalf("interface addrs: %v", err)
	}
	for _, a := range addrs {
		if ipnet, ok := a.(*net.IPNet); ok && ipnet.IP.To4() != nil && !ipnet.IP.IsLoopback() {
			return ipnet.IP.String()
		}
	}
	return ""
}

// boundIP returns the local address a LISTEN socket for port is
// bound to ("127.0.0.1", "0.0.0.0", "::"), read from
// /proc/net/tcp{,6}. This is the authoritative bind check: dialing
// the machine's own IP cannot distinguish loopback-only from
// all-interfaces in a sandbox that hairpins local dials. Linux-only;
// the test is skipped elsewhere.
func boundIP(t *testing.T, port int) string {
	t.Helper()
	if runtime.GOOS != "linux" {
		t.Skip("bind-address check needs /proc/net/tcp (Linux only)")
	}
	wantPort := fmt.Sprintf("%04X", port)
	for _, path := range []string{"/proc/net/tcp", "/proc/net/tcp6"} {
		data, err := os.ReadFile(path)
		if err != nil {
			continue
		}
		for _, line := range strings.Split(string(data), "\n") {
			f := strings.Fields(line)
			if len(f) < 4 || f[3] != "0A" {
				continue
			}
			parts := strings.Split(f[1], ":")
			if len(parts) != 2 || !strings.EqualFold(parts[1], wantPort) {
				continue
			}
			return procHexIP(parts[0])
		}
	}
	t.Fatalf("no LISTEN socket found for port %d", port)
	return ""
}

// procHexIP decodes a /proc/net/tcp{,6} local-address IP: IPv4 is
// little-endian hex ("0100007F" = 127.0.0.1); an all-zero address is
// the wildcard bind.
func procHexIP(hexIP string) string {
	hexIP = strings.ToUpper(hexIP)
	if strings.Trim(hexIP, "0") == "" {
		return "0.0.0.0"
	}
	if len(hexIP) == 8 {
		var b [4]byte
		for i := 0; i < 4; i++ {
			v, err := strconv.ParseUint(hexIP[i*2:i*2+2], 16, 8)
			if err != nil {
				return hexIP
			}
			b[3-i] = byte(v)
		}
		return net.IP(b[:]).String()
	}
	return hexIP
}
func lanConnectBody(socksPort, httpPort int, lan bool) map[string]any {
	body := fakeConnectBody()
	body["socksPort"] = socksPort
	body["httpPort"] = httpPort
	body["proxyUser"] = "lanuser"
	body["proxyPass"] = "lanpass"
	body["lan"] = lan
	return body
}

// dialTCP dials host:port with a short timeout and returns the error
// (nil on success). The caller closes the connection.
func dialTCP(t *testing.T, host string, port int) (net.Conn, error) {
	t.Helper()
	d := net.Dialer{Timeout: 2 * time.Second}
	return d.Dial("tcp", net.JoinHostPort(host, strconv.Itoa(port)))
}

// socksNoAuthGreeting sends a no-auth-only SOCKS5 greeting and reads
// the 2-byte method reply. With credentials configured the server
// must answer 0x05 0xFF (no acceptable method).
func socksNoAuthGreeting(t *testing.T, host string, port int) []byte {
	t.Helper()
	c, err := dialTCP(t, host, port)
	if err != nil {
		t.Fatalf("dial %s:%d: %v", host, port, err)
	}
	defer c.Close()
	_ = c.SetDeadline(time.Now().Add(2 * time.Second))
	if _, err := c.Write([]byte{0x05, 0x01, 0x00}); err != nil {
		t.Fatalf("write greeting: %v", err)
	}
	reply := make([]byte, 2)
	if _, err := readFullBytes(c, reply); err != nil {
		t.Fatalf("read method reply: %v", err)
	}
	return reply
}

func readFullBytes(c net.Conn, buf []byte) (int, error) {
	n := 0
	for n < len(buf) {
		m, err := c.Read(buf[n:])
		n += m
		if err != nil {
			return n, err
		}
	}
	return n, nil
}

// httpStatusLine sends a plain HTTP request with no
// Proxy-Authorization to the HTTP proxy port and returns the status
// line (e.g. "HTTP/1.1 407 ...").
func httpStatusLine(t *testing.T, host string, port int) string {
	t.Helper()
	c, err := dialTCP(t, host, port)
	if err != nil {
		t.Fatalf("dial %s:%d: %v", host, port, err)
	}
	defer c.Close()
	_ = c.SetDeadline(time.Now().Add(2 * time.Second))
	if _, err := fmt.Fprintf(c, "GET http://example.com/ HTTP/1.1\r\nHost: example.com\r\nConnection: close\r\n\r\n"); err != nil {
		t.Fatalf("write request: %v", err)
	}
	line, err := bufio.NewReader(c).ReadString('\n')
	if err != nil {
		t.Fatalf("read status line: %v", err)
	}
	return strings.TrimSpace(line)
}

func TestControlLanRequiresCredentials(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	// LAN with no credentials at all -> 400.
	body := fakeConnectBody()
	body["lan"] = true
	if code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body); code != http.StatusBadRequest {
		t.Fatalf("lan without credentials: got %d (%v), want 400", code, out)
	} else if errStr, _ := out["error"].(string); !strings.Contains(errStr, "credentials") {
		t.Errorf("lan without credentials error = %q, want it to mention credentials", errStr)
	}

	// LAN with a username but no password -> 400 (pair rule).
	body = fakeConnectBody()
	body["lan"] = true
	body["proxyUser"] = "u"
	if code, _ := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body); code != http.StatusBadRequest {
		t.Fatalf("lan with user only: got %d, want 400", code)
	}

	// LAN with both credentials and no proxy ports -> connects fine
	// (validation passes; no listeners are bound).
	body = fakeConnectBody()
	body["lan"] = true
	body["proxyUser"] = "u"
	body["proxyPass"] = "p"
	if code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body); code != http.StatusOK {
		t.Fatalf("lan with credentials: got %d (%v), want 200", code, out)
	}
	if code, status := controlDo(t, "GET", base+"/v1/status", controlTestToken, nil); code != http.StatusOK {
		t.Fatalf("status: got %d, want 200", code)
	} else {
		if status["lan"] != true {
			t.Errorf("status lan = %v, want true", status["lan"])
		}
		if status["bindHost"] != "0.0.0.0" {
			t.Errorf("status bindHost = %v, want 0.0.0.0", status["bindHost"])
		}
	}
	if code, _ := controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil); code != http.StatusOK {
		t.Fatalf("disconnect: got %d, want 200", code)
	}
}

func TestControlLanBind(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	socksPort, httpPort := freePort(t), freePort(t)
	if code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, lanConnectBody(socksPort, httpPort, true)); code != http.StatusOK {
		t.Fatalf("connect lan: got %d (%v), want 200", code, out)
	}
	defer func() { _, _ = controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil) }()

	if code, status := controlDo(t, "GET", base+"/v1/status", controlTestToken, nil); code != http.StatusOK {
		t.Fatalf("status: got %d, want 200", code)
	} else {
		if status["lan"] != true {
			t.Errorf("status lan = %v, want true", status["lan"])
		}
		if status["bindHost"] != "0.0.0.0" {
			t.Errorf("status bindHost = %v, want 0.0.0.0", status["bindHost"])
		}
		if status["socksOn"] != true || status["httpOn"] != true {
			t.Errorf("status socksOn=%v httpOn=%v, want both true", status["socksOn"], status["httpOn"])
		}
	}

	// The proxies are reachable on the LAN address, not just
	// loopback: a TCP dial to the machine's own non-loopback IP
	// must succeed, and the listeners must be bound to the
	// wildcard address.
	if ip := lanIP(t); ip != "" {
		if c, err := dialTCP(t, ip, socksPort); err != nil {
			t.Errorf("dial LAN IP %s:%d (SOCKS): %v — want the LAN bind to accept it", ip, socksPort, err)
		} else {
			_ = c.Close()
		}
		if c, err := dialTCP(t, ip, httpPort); err != nil {
			t.Errorf("dial LAN IP %s:%d (HTTP): %v — want the LAN bind to accept it", ip, httpPort, err)
		} else {
			_ = c.Close()
		}
	} else {
		t.Log("no non-loopback IPv4 address; skipping LAN-reachability dials")
	}
	if got := boundIP(t, socksPort); got != "0.0.0.0" && got != "::" {
		t.Errorf("SOCKS listener bound to %s, want 0.0.0.0 (all interfaces)", got)
	}
	if got := boundIP(t, httpPort); got != "0.0.0.0" && got != "::" {
		t.Errorf("HTTP listener bound to %s, want 0.0.0.0 (all interfaces)", got)
	}

	// Auth is still enforced in LAN mode: a no-auth SOCKS greeting
	// is refused, and an unauthenticated HTTP request gets a 407.
	if reply := socksNoAuthGreeting(t, "127.0.0.1", socksPort); len(reply) != 2 || reply[0] != 0x05 || reply[1] != 0xFF {
		t.Errorf("SOCKS no-auth greeting reply = %v, want [0x05 0xFF]", reply)
	}
	if line := httpStatusLine(t, "127.0.0.1", httpPort); !strings.Contains(line, "407") {
		t.Errorf("HTTP without auth status = %q, want a 407", line)
	}
}

func TestControlLoopbackBind(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	socksPort, httpPort := freePort(t), freePort(t)
	if code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, lanConnectBody(socksPort, httpPort, false)); code != http.StatusOK {
		t.Fatalf("connect loopback: got %d (%v), want 200", code, out)
	}
	defer func() { _, _ = controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil) }()

	if code, status := controlDo(t, "GET", base+"/v1/status", controlTestToken, nil); code != http.StatusOK {
		t.Fatalf("status: got %d, want 200", code)
	} else {
		if status["lan"] != false {
			t.Errorf("status lan = %v, want false", status["lan"])
		}
		if status["bindHost"] != "127.0.0.1" {
			t.Errorf("status bindHost = %v, want 127.0.0.1", status["bindHost"])
		}
	}

	// Default is loopback-only: the listeners must be bound to
	// 127.0.0.1, and a loopback dial works. (A dial to the
	// machine's own non-loopback IP is NOT asserted here: some
	// sandboxes hairpin local dials to loopback, so refusal is not
	// a reliable signal — the bind address above is.)
	if got := boundIP(t, socksPort); got != "127.0.0.1" {
		t.Errorf("SOCKS listener bound to %s, want 127.0.0.1 (loopback only)", got)
	}
	if got := boundIP(t, httpPort); got != "127.0.0.1" {
		t.Errorf("HTTP listener bound to %s, want 127.0.0.1 (loopback only)", got)
	}
	if c, err := dialTCP(t, "127.0.0.1", socksPort); err != nil {
		t.Errorf("dial loopback SOCKS: %v, want success", err)
	} else {
		_ = c.Close()
	}

	// Auth is enforced on loopback too.
	if reply := socksNoAuthGreeting(t, "127.0.0.1", socksPort); len(reply) != 2 || reply[0] != 0x05 || reply[1] != 0xFF {
		t.Errorf("SOCKS no-auth greeting reply = %v, want [0x05 0xFF]", reply)
	}
	if line := httpStatusLine(t, "127.0.0.1", httpPort); !strings.Contains(line, "407") {
		t.Errorf("HTTP without auth status = %q, want a 407", line)
	}
}

func TestControlLanStatusDisconnected(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	if code, status := controlDo(t, "GET", base+"/v1/status", controlTestToken, nil); code != http.StatusOK {
		t.Fatalf("status: got %d, want 200", code)
	} else {
		if status["lan"] != false {
			t.Errorf("status lan = %v, want false", status["lan"])
		}
		if status["bindHost"] != "" {
			t.Errorf("status bindHost = %v, want empty before any connect", status["bindHost"])
		}
	}
}
