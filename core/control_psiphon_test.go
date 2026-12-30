package core

import (
	"net/http"
	"testing"
)

// Android 1.1.0 parity: Psiphon settings plumbing in the control
// API. Default off, Auto/fastest region, Show on Home default on;
// connect and live-settings apply the choice to the Tunnel, and
// /v1/status echoes choice + live state for the UI.

func TestValidatePsiphonRegion(t *testing.T) {
	for _, ok := range []string{"", "AUTO", "auto", "NL", "nl", " de "} {
		if err := validatePsiphonRegion(ok); err != nil {
			t.Errorf("validatePsiphonRegion(%q) = %v, want nil", ok, err)
		}
	}
	for _, bad := range []string{"N", "NLD", "N1", "12", "netherlands"} {
		if err := validatePsiphonRegion(bad); err == nil {
			t.Errorf("validatePsiphonRegion(%q) = nil, want error", bad)
		}
	}
}

func TestControlPsiphonDefaultsDisconnected(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()
	code, out := controlDo(t, "GET", base+"/v1/status", controlTestToken, nil)
	if code != http.StatusOK {
		t.Fatalf("status: got %d (%v)", code, out)
	}
	if out["psiphonEnabled"] != false || out["psiphonRegion"] != "" ||
		out["psiphonShowOnHome"] != true || out["psiphonConnected"] != false ||
		out["psiphonRegionsReported"] != false {
		t.Fatalf("psiphon defaults = %v/%v/%v/%v/%v, want off/Auto/on/false/false",
			out["psiphonEnabled"], out["psiphonRegion"], out["psiphonShowOnHome"],
			out["psiphonConnected"], out["psiphonRegionsReported"])
	}
	if regions, ok := out["psiphonRegions"].([]any); !ok || len(regions) != 0 {
		t.Fatalf("psiphonRegions = %v, want empty array", out["psiphonRegions"])
	}
	// ShowOnHome alone applies while disconnected and sticks.
	code, out = controlDo(t, "POST", base+"/v1/live-settings", controlTestToken,
		map[string]any{"psiphonShowOnHome": false})
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("live-settings showOnHome disconnected: got %d (%v)", code, out)
	}
	_, out = controlDo(t, "GET", base+"/v1/status", controlTestToken, nil)
	if out["psiphonShowOnHome"] != false {
		t.Fatalf("psiphonShowOnHome = %v, want false", out["psiphonShowOnHome"])
	}
	// Enabling Psiphon with no live tunnel is a 409: the UI sends
	// it with the next connect.
	code, _ = controlDo(t, "POST", base+"/v1/live-settings", controlTestToken,
		map[string]any{"psiphonEnabled": true})
	if code != http.StatusConflict {
		t.Fatalf("live-settings psiphonEnabled disconnected: got %d, want 409", code)
	}
}

func TestControlConnectPsiphonAndLiveToggle(t *testing.T) {
	stubMeasuredMTU(t)
	cs, base, ln := startTestControlServer(t)
	defer ln.Close()
	cs.SetPsiphonDir(t.TempDir())

	body := fakeConnectBody()
	body["psiphonEnabled"] = true
	body["psiphonRegion"] = "nl"
	code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body)
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("connect: got %d (%v), want 200 ok:true", code, out)
	}
	defer controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)

	tun, _ := cs.snapshot()
	if tun == nil || !tun.psiphonEnabled() {
		t.Fatal("psiphon not enabled on live tunnel")
	}
	_, out = controlDo(t, "GET", base+"/v1/status", controlTestToken, nil)
	if out["psiphonEnabled"] != true || out["psiphonRegion"] != "NL" ||
		out["psiphonShowOnHome"] != true {
		t.Fatalf("status psiphon = %v/%v/%v, want true/NL/true",
			out["psiphonEnabled"], out["psiphonRegion"], out["psiphonShowOnHome"])
	}

	// Live country change + toggle off/on reach the Tunnel.
	code, out = controlDo(t, "POST", base+"/v1/live-settings", controlTestToken,
		map[string]any{"psiphonRegion": "DE", "psiphonShowOnHome": false})
	if code != http.StatusOK || out["ok"] != true {
		t.Fatalf("live-settings region: got %d (%v)", code, out)
	}
	_, out = controlDo(t, "GET", base+"/v1/status", controlTestToken, nil)
	if out["psiphonRegion"] != "DE" || out["psiphonShowOnHome"] != false {
		t.Fatalf("status after live region = %v/%v, want DE/false",
			out["psiphonRegion"], out["psiphonShowOnHome"])
	}
	code, _ = controlDo(t, "POST", base+"/v1/live-settings", controlTestToken,
		map[string]any{"psiphonEnabled": false})
	if code != http.StatusOK || tun.psiphonEnabled() {
		t.Fatalf("live toggle off: code %d enabled %v", code, tun.psiphonEnabled())
	}
	// Invalid region is refused, choice unchanged.
	code, _ = controlDo(t, "POST", base+"/v1/live-settings", controlTestToken,
		map[string]any{"psiphonRegion": "NLD"})
	if code != http.StatusBadRequest {
		t.Fatalf("live-settings bad region: got %d, want 400", code)
	}
}

func TestControlConnectPsiphonNoDirFailsClosed(t *testing.T) {
	stubMeasuredMTU(t)
	_, base, ln := startTestControlServer(t)
	defer ln.Close()
	// No SetPsiphonDir: a Psiphon connect must be refused, never
	// silently start Unbar-only.
	body := fakeConnectBody()
	body["psiphonEnabled"] = true
	code, _ := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body)
	if code != http.StatusInternalServerError {
		t.Fatalf("connect psiphon without dir: got %d, want 500", code)
	}
	// Bad region is a 400 before anything starts.
	body["psiphonRegion"] = "nowhere"
	code, _ = controlDo(t, "POST", base+"/v1/connect", controlTestToken, body)
	if code != http.StatusBadRequest {
		t.Fatalf("connect bad region: got %d, want 400", code)
	}
}
