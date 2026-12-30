package core

// Regression tests for the beta22 "sites don't open, Telegram and
// download fine" report: DoH through Psiphon starved behind the
// app handshake cap with a 10s budget and one endpoint.

import (
	"context"
	"testing"
	"time"
)

func TestDoHURLsFallbackOrder(t *testing.T) {
	if got := dohURLsForResolver("8.8.8.8:53"); len(got) != 2 ||
		got[0] != dohGoogleURL || got[1] != dohCloudflareURL {
		t.Fatalf("google resolver urls=%v", got)
	}
	if got := dohURLsForResolver("1.1.1.1:53"); len(got) != 2 ||
		got[0] != dohCloudflareURL || got[1] != dohGoogleURL {
		t.Fatalf("cloudflare resolver urls=%v", got)
	}
	if got := dohURLsForResolver("9.9.9.9:53"); len(got) != 2 ||
		got[0] != dohCloudflareURL || got[1] != dohGoogleURL {
		t.Fatalf("unknown resolver urls=%v", got)
	}
}

func TestDoHTryEndpointsFallsBack(t *testing.T) {
	var tried []string
	resp := dohTryEndpoints([]string{"a", "b"}, func(url string) []byte {
		tried = append(tried, url)
		if url == "b" {
			return []byte{1}
		}
		return nil
	})
	if len(resp) != 1 || len(tried) != 2 {
		t.Fatalf("resp=%v tried=%v, want fallback answer after both", resp, tried)
	}
	// Primary success never touches the fallback.
	tried = nil
	resp = dohTryEndpoints([]string{"a", "b"}, func(url string) []byte {
		tried = append(tried, url)
		return []byte{2}
	})
	if len(resp) != 1 || len(tried) != 1 {
		t.Fatalf("resp=%v tried=%v, want primary only", resp, tried)
	}
}

// The reserved DNS cap is independent: a full app cap must not
// block a DoH handshake slot.
func TestPsiphonDNSDialSlotReserved(t *testing.T) {
	p := &psiphonState{}
	ctx := context.Background()
	releases := make([]func(), 0, psiphonDialHandshakeCap)
	for i := 0; i < psiphonDialHandshakeCap; i++ {
		rel, err := p.acquirePsiphonDialSlot(ctx, false)
		if err != nil {
			t.Fatal(err)
		}
		releases = append(releases, rel)
	}
	defer func() {
		for _, rel := range releases {
			rel()
		}
	}()
	// App cap full: another app slot queues (ctx expires).
	short, cancel := context.WithTimeout(ctx, 50*time.Millisecond)
	defer cancel()
	if _, err := p.acquirePsiphonDialSlot(short, false); err == nil {
		t.Fatal("app slot granted past the cap")
	}
	// DNS slot still granted at once (fresh ctx: short expired
	// queueing for the app slot above).
	dnsCtx, dnsCancel := context.WithTimeout(ctx, 50*time.Millisecond)
	defer dnsCancel()
	rel, err := p.acquirePsiphonDialSlot(dnsCtx, true)
	if err != nil {
		t.Fatalf("dns slot blocked by full app cap: %v", err)
	}
	rel()
}

// A Psiphon DoH generation carries the longer per-endpoint
// budget; Psiphon-off keeps the proven 10s.
func TestDoHSnapshotTimeoutByMode(t *testing.T) {
	tun := NewTunnel()
	if snap := tun.dohSnapshotFor(); snap.timeout != 10*time.Second {
		t.Fatalf("off timeout=%v, want 10s", snap.timeout)
	}
	tun.SetPsiphon(true, "DE", t.TempDir())
	if snap := tun.dohSnapshotFor(); snap.timeout != 15*time.Second {
		t.Fatalf("psiphon timeout=%v, want 15s", snap.timeout)
	}
	if snap := tun.dohBypassSnapshot(); snap.timeout != 10*time.Second {
		t.Fatalf("bypass timeout=%v, want 10s", snap.timeout)
	}
}
