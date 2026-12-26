package core

import (
	"encoding/json"
	"net/http"
	"testing"
)

// /v1/status carries the session's verified, probe and network resolver
// lists (always arrays), for the Windows session-pool saver.
func TestControlStatusResolverListsIdle(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	code, st := controlDo(t, "GET", base+"/v1/status", controlTestToken, nil)
	if code != http.StatusOK {
		t.Fatalf("status: got %d, want 200", code)
	}
	for _, k := range []string{"verifiedResolvers", "probeResolvers", "networkResolvers"} {
		v, ok := st[k].([]any)
		if !ok {
			t.Fatalf("status %s = %#v, want a JSON array", k, st[k])
		}
		if len(v) != 0 {
			t.Fatalf("idle status %s = %v, want empty", k, v)
		}
	}
}

func TestStatusResolverListsFromStats(t *testing.T) {
	snap, err := parseStats(`{"verifiedResolvers":[` +
		`{"addr":"1.1.1.1:53","rttMs":40,"loss":0,"transport":"udp"},` +
		`{"addr":"9.9.9.9:53","rttMs":70,"transport":"udp+tcp"}],` +
		`"probeResolvers":["1.1.1.1:53","2.2.2.2:53"],` +
		`"networkResolvers":["192.168.1.1:53"]}`)
	if err != nil {
		t.Fatal(err)
	}
	var resp statusResponse
	resp.setResolverLists(snap)
	b, err := json.Marshal(resp)
	if err != nil {
		t.Fatal(err)
	}
	var out struct {
		Verified []map[string]any `json:"verifiedResolvers"`
		Probe    []string         `json:"probeResolvers"`
		Network  []string         `json:"networkResolvers"`
	}
	if err := json.Unmarshal(b, &out); err != nil {
		t.Fatal(err)
	}
	if len(out.Verified) != 2 || out.Verified[0]["addr"] != "1.1.1.1:53" ||
		out.Verified[1]["transport"] != "udp+tcp" || out.Verified[1]["rttMs"] != float64(70) {
		t.Fatalf("verifiedResolvers = %+v", out.Verified)
	}
	// A measured clean 0 is emitted; an unknown loss is omitted.
	if l, ok := out.Verified[0]["loss"]; !ok || l != float64(0) {
		t.Fatalf("measured loss = %#v, want 0", out.Verified[0]["loss"])
	}
	if _, ok := out.Verified[1]["loss"]; ok {
		t.Fatalf("unknown loss emitted: %#v", out.Verified[1])
	}
	if len(out.Probe) != 2 || out.Probe[1] != "2.2.2.2:53" {
		t.Fatalf("probeResolvers = %v", out.Probe)
	}
	if len(out.Network) != 1 || out.Network[0] != "192.168.1.1:53" {
		t.Fatalf("networkResolvers = %v", out.Network)
	}

	// No lists in Stats: still arrays, never null.
	var empty statusResponse
	empty.setResolverLists(statsSnapshot{})
	b, _ = json.Marshal(empty)
	var raw map[string]any
	_ = json.Unmarshal(b, &raw)
	for _, k := range []string{"verifiedResolvers", "probeResolvers", "networkResolvers"} {
		if _, ok := raw[k].([]any); !ok {
			t.Fatalf("%s = %#v, want []", k, raw[k])
		}
	}
}
