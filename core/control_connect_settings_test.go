package core

import (
	"encoding/json"
	"net/http"
	"testing"
)

// The DNS answer-size and MTU chips are connect-time settings. These
// tests cover the JSON boundary (including absent fields from an
// older UI) and prove the normalized values reach the Tunnel that
// /v1/connect starts.
// stubMeasuredMTU pins the measured interface MTU (1500, so Auto
// resolves to 1300) so Auto expectations do not depend on the
// machine running the tests.
func stubMeasuredMTU(t *testing.T) {
	t.Helper()
	old := measureInterfaceMTU
	measureInterfaceMTU = func() int { return 1500 }
	t.Cleanup(func() { measureInterfaceMTU = old })
}

func TestResolveAutoMTU(t *testing.T) {
	cases := []struct{ iface, want int }{
		{0, 1400},    // no measurement: previous default
		{1500, 1300}, // Ethernet/Wi-Fi minus overhead
		{1492, 1292}, // PPPoE
		{1400, 1280}, // clamped low
		{9000, 1500}, // jumbo clamped high
	}
	for _, tc := range cases {
		if got := resolveAutoMTU(tc.iface); got != tc.want {
			t.Fatalf("resolveAutoMTU(%d) = %d, want %d", tc.iface, got, tc.want)
		}
	}
}

func TestNormalizeConnectSettings(t *testing.T) {
	stubMeasuredMTU(t)
	maxAnswerCases := []struct {
		name string
		in   int
		want int
	}{
		{"auto", 0, 0},
		{"manual 512", 512, 512},
		{"manual 752", 752, 752},
		{"manual 992", 992, 992},
		{"network-test class", 800, 800},
		{"legacy 768", 768, 752},
		{"legacy 1024", 1024, 992},
		{"manual 1232", 1232, 1232},
		{"above 1232 is auto", 1280, 0},
		{"invalid below range", 100, 0},
		{"invalid off class", 1000, 0},
		{"negative", -1, 0},
	}
	for _, tc := range maxAnswerCases {
		t.Run("maxAnswer/"+tc.name, func(t *testing.T) {
			if got := normalizeConnectMaxAnswer(tc.in); got != tc.want {
				t.Fatalf("normalizeConnectMaxAnswer(%d) = %d, want %d", tc.in, got, tc.want)
			}
		})
	}

	mtuCases := []struct {
		name string
		in   int
		want int
	}{
		{"auto measured", 0, 1300},
		{"manual 1280", 1280, 1280},
		{"manual 1400", 1400, 1400},
		{"manual 1500", 1500, 1500},
		{"invalid below range", 1279, 1300},
		{"invalid between chips", 1450, 1300},
		{"invalid above range", 9000, 1300},
		{"negative", -1, 1300},
	}
	for _, tc := range mtuCases {
		t.Run("mtu/"+tc.name, func(t *testing.T) {
			if got := normalizeConnectMTU(tc.in); got != tc.want {
				t.Fatalf("normalizeConnectMTU(%d) = %d, want %d", tc.in, got, tc.want)
			}
		})
	}
}

func TestControlConnectSettingsParsing(t *testing.T) {
	stubMeasuredMTU(t)
	var absent connectRequest
	if err := json.Unmarshal([]byte(`{"zone":"r.example.com"}`), &absent); err != nil {
		t.Fatalf("unmarshal absent settings: %v", err)
	}
	if absent.MaxAnswer != 0 || absent.MTU != 0 {
		t.Fatalf("absent settings = maxAnswer %d, mtu %d; want both 0", absent.MaxAnswer, absent.MTU)
	}
	if got := normalizeConnectMaxAnswer(absent.MaxAnswer); got != 0 {
		t.Fatalf("absent maxAnswer normalized to %d, want Auto (0)", got)
	}
	if got := normalizeConnectMTU(absent.MTU); got != 1300 {
		t.Fatalf("absent mtu normalized to %d, want measured Auto 1300", got)
	}

	var manual connectRequest
	if err := json.Unmarshal([]byte(`{"maxAnswer":752,"mtu":1280}`), &manual); err != nil {
		t.Fatalf("unmarshal manual settings: %v", err)
	}
	if manual.MaxAnswer != 752 || manual.MTU != 1280 {
		t.Fatalf("manual settings = maxAnswer %d, mtu %d; want 752/1280", manual.MaxAnswer, manual.MTU)
	}
}

func TestControlConnectAppliesDNSSizeAndMTU(t *testing.T) {
	stubMeasuredMTU(t)
	cases := []struct {
		name          string
		maxAnswer     any
		mtu           any
		wantMaxAnswer int
		wantMTU       int
	}{
		{name: "absent is auto/default", wantMaxAnswer: 0, wantMTU: 1300},
		{name: "explicit auto", maxAnswer: 0, mtu: 0, wantMaxAnswer: 0, wantMTU: 1300},
		{name: "manual chips", maxAnswer: 992, mtu: 1500, wantMaxAnswer: 992, wantMTU: 1500},
		{name: "legacy and invalid mtu", maxAnswer: 768, mtu: 1450, wantMaxAnswer: 752, wantMTU: 1300},
		{name: "manual 1232", maxAnswer: 1232, mtu: 1280, wantMaxAnswer: 1232, wantMTU: 1280},
		{name: "invalid values", maxAnswer: 1000, mtu: 9000, wantMaxAnswer: 0, wantMTU: 1300},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			cs, base, ln := startTestControlServer(t)
			defer ln.Close()

			body := fakeConnectBody()
			if tc.maxAnswer != nil {
				body["maxAnswer"] = tc.maxAnswer
			}
			if tc.mtu != nil {
				body["mtu"] = tc.mtu
			}
			code, out := controlDo(t, "POST", base+"/v1/connect", controlTestToken, body)
			if code != http.StatusOK || out["ok"] != true {
				t.Fatalf("connect: got %d (%v), want 200 ok:true", code, out)
			}
			defer controlDo(t, "POST", base+"/v1/disconnect", controlTestToken, nil)

			tun, _ := cs.snapshot()
			if tun == nil {
				t.Fatal("no live tunnel after connect")
			}
			tun.mu.Lock()
			gotMaxAnswer, gotMTU := tun.maxAnswer, tun.mtu
			tun.mu.Unlock()
			if gotMaxAnswer != tc.wantMaxAnswer || gotMTU != tc.wantMTU {
				t.Fatalf("tunnel settings = maxAnswer %d, mtu %d; want %d/%d",
					gotMaxAnswer, gotMTU, tc.wantMaxAnswer, tc.wantMTU)
			}
		})
	}
}
