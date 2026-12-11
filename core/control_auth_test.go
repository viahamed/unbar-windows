package core

import (
	"bufio"
	"fmt"
	"net"
	"net/http"
	"strings"
	"testing"
	"time"
)

// Auth-toggle tests: POST /v1/connect takes an explicit "auth"
// boolean. true requires the shared proxy username/password;
// false runs both proxies without authentication (the stored
// credentials are untouched — the UI keeps them for re-enabling).
// An absent field means legacy: auth is on exactly when
// credentials are present. LAN + auth:false is allowed as an
// explicit user choice (the UI must warn strongly that the proxy
// is then open to the whole local network); LAN without
// credentials and without an explicit auth:false is still refused
// (fail closed).

// authConnectBody is fakeConnectBody with explicit proxy
// credentials and an explicit auth flag.
func authConnectBody(socksPort, httpPort int, user, pass string, auth bool) map[string]any {
	body := fakeConnectBody()
	body["socksPort"] = socksPort
	body["httpPort"] = httpPort
	body["proxyUser"] = user
	body["proxyPass"] = pass
	body["auth"] = auth
	return body
}

// assertNoHTTP407 sends a plain HTTP request with no
// Proxy-Authorization and asserts no 407 arrives. With auth on,
// the 407 comes back in milliseconds (before any dial). With auth
// off, the proxy accepts the request and dials through the (fake)
// tunnel, so nothing arrives within the short window — the dial
// hangs until the deadline. A timeout therefore means the request
// passed authentication; any status line that does arrive must
// not be a 407. (The full no-auth request path — empty credentials
// to a completed response — is covered at the unit level by
// TestHTTPProxyCloseReturnsPromptly, which CONNECTs with empty
// credentials and a stub dial and gets 200.)
func assertNoHTTP407(t *testing.T, host string, port int) {
	t.Helper()
	c, err := dialTCP(t, host, port)
	if err != nil {
		t.Fatalf("dial %s:%d: %v", host, port, err)
	}
	defer c.Close()
	_ = c.SetDeadline(time.Now().Add(500 * time.Millisecond))
	if _, err := fmt.Fprintf(c, "GET http://example.com/ HTTP/1.1\r\nHost: example.com\r\nConnection: close\r\n\r\n"); err != nil {
		t.Fatalf("write request: %v", err)
	}
	line, err := bufio.NewReader(c).ReadString('\n')
	if err == nil {
		if strings.Contains(line, "407") {
			t.Errorf("HTTP without auth status = %q, want no 407", strings.TrimSpace(line))
		}
		return
	}
	if ne, ok := err.(net.Error); ok && ne.Timeout() {
		// No 407 arrived: the request was accepted past auth and
		// is stuck on the fake tunnel dial. That is the point.
		return
	}
	t.Fatalf("read status line: unexpected error %v (want a 407-free line or a timeout)", err)
}

func TestControlAuthOffNoAuth(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	socksPort, httpPort := freePort(t), freePort(t)
	body := authConnectBody(socksPort, httpPort, "", "", false)
	if code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body); code != http.StatusOK {
		t.Fatalf("connect auth:false: got %d (%v), want 200", code, out)
	}
	defer func() { _, _ = controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil) }()

	if code, status := controlDo(t, "GET", base+"/v1/status", controlTestToken, nil); code != http.StatusOK {
		t.Fatalf("status: got %d, want 200", code)
	} else if status["auth"] != false {
		t.Errorf("status auth = %v, want false", status["auth"])
	}

	// SOCKS accepts a no-auth greeting …
	if reply := socksNoAuthGreeting(t, "127.0.0.1", socksPort); len(reply) != 2 || reply[0] != 0x05 || reply[1] != 0x00 {
		t.Errorf("SOCKS no-auth greeting reply = %v, want [0x05 0x00]", reply)
	}
	// … and HTTP does not challenge unauthenticated requests.
	assertNoHTTP407(t, "127.0.0.1", httpPort)
}

func TestControlAuthOnRequiresCredentials(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	// auth:true without credentials -> 400.
	body := authConnectBody(0, 0, "", "", true)
	if code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body); code != http.StatusBadRequest {
		t.Fatalf("connect auth:true without credentials: got %d (%v), want 400", code, out)
	} else if errStr, _ := out["error"].(string); !strings.Contains(errStr, "credentials") {
		t.Errorf("auth:true without credentials error = %q, want it to mention credentials", errStr)
	}

	// auth:true with credentials -> 200, and auth is enforced.
	socksPort, httpPort := freePort(t), freePort(t)
	body = authConnectBody(socksPort, httpPort, "u", "p", true)
	if code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body); code != http.StatusOK {
		t.Fatalf("connect auth:true with credentials: got %d (%v), want 200", code, out)
	}
	defer func() { _, _ = controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil) }()

	if code, status := controlDo(t, "GET", base+"/v1/status", controlTestToken, nil); code != http.StatusOK {
		t.Fatalf("status: got %d, want 200", code)
	} else if status["auth"] != true {
		t.Errorf("status auth = %v, want true", status["auth"])
	}
	if reply := socksNoAuthGreeting(t, "127.0.0.1", socksPort); len(reply) != 2 || reply[0] != 0x05 || reply[1] != 0xFF {
		t.Errorf("SOCKS no-auth greeting reply = %v, want [0x05 0xFF]", reply)
	}
	if line := httpStatusLine(t, "127.0.0.1", httpPort); !strings.Contains(line, "407") {
		t.Errorf("HTTP without auth status = %q, want a 407", line)
	}
}

func TestControlAuthOffContradiction(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	// auth:false with credentials set is contradictory -> 400.
	body := authConnectBody(0, 0, "u", "p", false)
	if code, _ := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body); code != http.StatusBadRequest {
		t.Fatalf("connect auth:false with credentials: got %d, want 400", code)
	}
}

func TestControlLanAuthOffAllowed(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	// LAN + explicit auth:false + no credentials -> allowed: the
	// user's explicit choice, not an accident.
	socksPort, httpPort := freePort(t), freePort(t)
	body := authConnectBody(socksPort, httpPort, "", "", false)
	body["lan"] = true
	if code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body); code != http.StatusOK {
		t.Fatalf("connect lan + auth:false: got %d (%v), want 200", code, out)
	}
	defer func() { _, _ = controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil) }()

	if code, status := controlDo(t, "GET", base+"/v1/status", controlTestToken, nil); code != http.StatusOK {
		t.Fatalf("status: got %d, want 200", code)
	} else {
		if status["lan"] != true {
			t.Errorf("status lan = %v, want true", status["lan"])
		}
		if status["auth"] != false {
			t.Errorf("status auth = %v, want false", status["auth"])
		}
		if status["bindHost"] != "0.0.0.0" {
			t.Errorf("status bindHost = %v, want 0.0.0.0", status["bindHost"])
		}
	}
	if got := boundIP(t, socksPort); got != "0.0.0.0" && got != "::" {
		t.Errorf("SOCKS listener bound to %s, want 0.0.0.0 (all interfaces)", got)
	}
	if got := boundIP(t, httpPort); got != "0.0.0.0" && got != "::" {
		t.Errorf("HTTP listener bound to %s, want 0.0.0.0 (all interfaces)", got)
	}
	// And the open LAN proxy really is open: no-auth works.
	if reply := socksNoAuthGreeting(t, "127.0.0.1", socksPort); len(reply) != 2 || reply[0] != 0x05 || reply[1] != 0x00 {
		t.Errorf("SOCKS no-auth greeting reply = %v, want [0x05 0x00]", reply)
	}
	assertNoHTTP407(t, "127.0.0.1", httpPort)
}

func TestControlLanAuthAbsentRefused(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	// LAN + no credentials + NO auth field -> still refused: the
	// fail-closed legacy rule. Only an explicit auth:false opens
	// the LAN proxy.
	body := fakeConnectBody()
	body["lan"] = true
	if code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body); code != http.StatusBadRequest {
		t.Fatalf("connect lan without credentials and without auth flag: got %d (%v), want 400", code, out)
	} else if errStr, _ := out["error"].(string); !strings.Contains(errStr, "credentials") {
		t.Errorf("lan without credentials error = %q, want it to mention credentials", errStr)
	}
}

func TestControlAuthAbsentLegacy(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	// No auth field + no credentials + loopback -> 200, auth off.
	body := fakeConnectBody()
	body["socksPort"] = 0
	body["httpPort"] = 0
	if code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body); code != http.StatusOK {
		t.Fatalf("connect without auth field or credentials: got %d (%v), want 200", code, out)
	}
	if code, status := controlDo(t, "GET", base+"/v1/status", controlTestToken, nil); code != http.StatusOK {
		t.Fatalf("status: got %d, want 200", code)
	} else if status["auth"] != false {
		t.Errorf("status auth = %v, want false", status["auth"])
	}
	if code, _ := controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil); code != http.StatusOK {
		t.Fatalf("disconnect: got %d, want 200", code)
	}

	// No auth field + credentials -> 200, auth on.
	body = fakeConnectBody()
	body["socksPort"] = 0
	body["httpPort"] = 0
	body["proxyUser"] = "u"
	body["proxyPass"] = "p"
	if code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body); code != http.StatusOK {
		t.Fatalf("connect without auth field but with credentials: got %d (%v), want 200", code, out)
	}
	defer func() { _, _ = controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil) }()
	if code, status := controlDo(t, "GET", base+"/v1/status", controlTestToken, nil); code != http.StatusOK {
		t.Fatalf("status: got %d, want 200", code)
	} else if status["auth"] != true {
		t.Errorf("status auth = %v, want true", status["auth"])
	}
}
