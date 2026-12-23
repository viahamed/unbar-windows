package core

import (
	"net"
	"net/http"
	"testing"
)

// 1.0.6: geo bypass, the custom bypass list and the bandwidth caps
// must actually reach the Tunnel (they were stored by the UI but
// never sent), and VPN mode must start only the internal bridge
// SOCKS, never the user proxies.
func TestControlConnectAppliesGeoBypassAndBandwidth(t *testing.T) {
	cs, base, ln := startTestControlServer(t)
	defer ln.Close()
	body := fakeConnectBody()
	body["geoBypass"] = true
	body["bypassList"] = "Example.COM\n*.sub.example.org, 203.0.113.0/24; 198.51.100.7"
	body["bwDownKBps"] = 100
	body["bwUpKBps"] = 50
	code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body)
	if code != http.StatusOK || out["ok"] != true || out["mode"] != "proxy" {
		t.Fatalf("connect: got %d (%v), want 200 ok proxy", code, out)
	}
	defer controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)

	tun, cfg := cs.snapshot()
	if tun == nil {
		t.Fatal("no live tunnel after connect")
	}
	tun.mu.Lock()
	geoOn, bypass, limiter := tun.geoOn, append([]string(nil), tun.bypass...), tun.limiter
	tun.mu.Unlock()
	if !geoOn {
		t.Error("geoOn = false, want true")
	}
	if len(bypass) != 4 {
		t.Errorf("bypass = %v, want 4 normalized entries", bypass)
	}
	if limiter == nil || limiter.downRate != 100*1024 || limiter.upRate != 50*1024 {
		t.Errorf("limiter = %+v, want down %d up %d", limiter, 100*1024, 50*1024)
	}
	if cfg.Mode != "proxy" || !cfg.GeoBypass || cfg.BypassCount != 4 || cfg.BwDownKBps != 100 || cfg.BwUpKBps != 50 {
		t.Errorf("cfg echo = %+v", cfg)
	}
	if !tun.shouldBypass("www.example.com", geoOn, bypass) ||
		!tun.shouldBypass("a.sub.example.org", geoOn, bypass) ||
		!tun.shouldBypass("203.0.113.9", geoOn, bypass) ||
		!tun.shouldBypass("198.51.100.7", geoOn, bypass) ||
		!tun.shouldBypass("foo.ir", geoOn, bypass) {
		t.Error("expected bypass matches missing")
	}
	if tun.shouldBypass("example.net", geoOn, bypass) {
		t.Error("example.net must not bypass")
	}
	// Custom entries apply even with geo bypass off.
	if !tun.shouldBypass("www.example.com", false, bypass) {
		t.Error("custom bypass must apply with geo off")
	}
}

func TestControlConnectRejectsBadRoutingSettings(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()
	for name, mutate := range map[string]func(map[string]any){
		"negative bandwidth": func(b map[string]any) { b["bwDownKBps"] = -1 },
		"huge bandwidth":     func(b map[string]any) { b["bwUpKBps"] = 10000001 },
		"bad bypass entry":   func(b map[string]any) { b["bypassList"] = "https://example.com" },
		"single label":       func(b map[string]any) { b["bypassList"] = "com" },
		"bad mode":           func(b map[string]any) { b["mode"] = "per-app" },
		"vpn no creds":       func(b map[string]any) { b["mode"] = "vpn"; b["physicalInterfaceIndex"] = 3 },
		"vpn no iface": func(b map[string]any) {
			b["mode"] = "vpn"
			b["vpnSocksUser"] = "u"
			b["vpnSocksPass"] = "p"
		},
	} {
		t.Run(name, func(t *testing.T) {
			body := fakeConnectBody()
			mutate(body)
			code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body)
			if code != http.StatusBadRequest || out["ok"] != false {
				t.Fatalf("got %d (%v), want 400", code, out)
			}
		})
	}
}

func TestControlConnectVPNInternalSocksOnly(t *testing.T) {
	cs, base, ln := startTestControlServer(t)
	defer ln.Close()
	body := fakeConnectBody()
	body["mode"] = "vpn"
	body["vpnSocksUser"] = "bridge-user"
	body["vpnSocksPass"] = "bridge-pass"
	body["physicalInterfaceIndex"] = 7
	body["socksPort"] = 18080
	body["httpPort"] = 18081
	body["lan"] = true
	code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body)
	if code != http.StatusOK || out["ok"] != true || out["mode"] != "vpn" {
		t.Fatalf("connect: got %d (%v), want 200 ok vpn", code, out)
	}
	port, _ := out["vpnSocksPort"].(float64)
	if port <= 0 {
		t.Fatalf("vpnSocksPort = %v, want ephemeral port", out["vpnSocksPort"])
	}
	tun, cfg := cs.snapshot()
	if tun == nil || cfg.Mode != "vpn" || cfg.VpnSocksPort != int(port) {
		t.Fatalf("cfg = %+v", cfg)
	}
	tun.mu.Lock()
	internal, userSocks, httpOn, iface := tun.internalSocks, tun.socks, tun.httpProxyOn, tun.physicalInterfaceIndex
	tun.mu.Unlock()
	if internal == nil || userSocks != nil || httpOn {
		t.Error("VPN mode must run only the internal SOCKS")
	}
	if iface != 7 || getPhysicalInterfaceIndex() != 7 {
		t.Errorf("physical index = %d/%d, want 7", iface, getPhysicalInterfaceIndex())
	}
	if cfg.SocksOn || cfg.HTTPOn || cfg.Lan {
		t.Errorf("user proxies must be off in VPN mode: %+v", cfg)
	}
	code, _ = controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)
	if code != http.StatusOK {
		t.Fatalf("disconnect: %d", code)
	}
	if getPhysicalInterfaceIndex() != 0 {
		t.Error("physical pin must clear on disconnect")
	}
}

// A bypassed domain's resolved IP must bypass in VPN mode, where the
// connect itself carries only the IP.
func TestLearnDNSBypassCustomDomain(t *testing.T) {
	tun := NewTunnel()
	tun.SetBypassDomains("example.com")
	query := buildDNSQuery(0x1234, "www.example.com")
	resp := buildDNSResponseForTest(query, "203.0.113.55")
	tun.learnDNSBypass(query, resp)
	if !tun.shouldBypass("203.0.113.55", false, tun.bypass) {
		t.Fatal("learned IP for custom bypass domain must bypass")
	}
	other := buildDNSQuery(0x1235, "other.example.net")
	tun.learnDNSBypass(other, buildDNSResponseForTest(other, "203.0.113.56"))
	if tun.shouldBypass("203.0.113.56", false, tun.bypass) {
		t.Fatal("non-bypassed domain IP must not bypass")
	}
}

func buildDNSResponseForTest(query []byte, ip string) []byte {
	// Header + question copied from the query, one A answer via
	// compression pointer to the question name.
	resp := append([]byte(nil), query...)
	resp[2] = 0x81
	resp[3] = 0x80
	resp[6], resp[7] = 0, 1 // ANCOUNT
	resp = append(resp, 0xC0, 0x0C, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4)
	ip4 := net.ParseIP(ip).To4()
	return append(resp, ip4[0], ip4[1], ip4[2], ip4[3])
}
