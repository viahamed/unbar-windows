package core

import (
	"net/http"
	"testing"
)

// Android 1.0.8 parity: /v1/scan carries the scan's own Soar-verified
// list, which the UI saves as the scanned list's pool.
func TestControlScanReportsVerifiedList(t *testing.T) {
	_, base, ln := startTestControlServer(t)
	defer ln.Close()

	code, scan := controlDo(t, "GET", base+"/v1/scan", controlTestToken, nil)
	if code != http.StatusOK {
		t.Fatalf("scan: got %d, want 200", code)
	}
	v, ok := scan["verified"].([]any)
	if !ok {
		t.Fatalf("scan verified = %#v, want a JSON array", scan["verified"])
	}
	if len(v) != 0 {
		t.Fatalf("idle scan verified = %v, want empty", v)
	}
}

func TestStatsSnapshotDecodesScanVerified(t *testing.T) {
	snap, err := parseStats(`{"scanVerifiedCount":2,"scanVerified":[` +
		`{"addr":"1.1.1.1:53","rttMs":40,"transport":"udp"},` +
		`{"addr":"8.8.8.8:53","rttMs":55,"loss":0.1,"transport":"udp+tcp"}]}`)
	if err != nil {
		t.Fatal(err)
	}
	if len(snap.ScanVerified) != 2 || snap.ScanVerified[0].Addr != "1.1.1.1:53" ||
		snap.ScanVerified[1].Transport != "udp+tcp" || snap.ScanVerified[1].RTTMs != 55 {
		t.Fatalf("ScanVerified = %+v", snap.ScanVerified)
	}
}
