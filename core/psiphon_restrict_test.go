package core

import (
	"context"
	"strings"
	"testing"
	"time"

	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon"
	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon/common/parameters"
	"github.com/Psiphon-Labs/psiphon-tunnel-core/psiphon/common/protocol"
)

// Provider IDs as in the 2026-12-28 common list and tactics: every
// IT entry is provider akamaiID, restricted for direct dials in
// every region; JP keeps one fronted-meek entry.
const (
	akamaiID = "66FA5AFE5F394DE1"
	otherID  = "6F1EC65541D53546"
	frontID  = "FF9FB823A6EDD2F2"
)

func restrictEntry(region, provider string, caps ...string) *protocol.ServerEntry {
	return &protocol.ServerEntry{
		Region: region, LocalSource: protocol.SERVER_ENTRY_SOURCE_REMOTE, ProviderID: provider,
		Capabilities: append([]string{protocol.CAPABILITY_SSH_API_REQUESTS}, caps...),
		SshPort:      22, SshObfuscatedPort: 53, TlsOSSHPort: 443, MeekServerPort: 80,
	}
}

func frontedEntry(region, provider, frontingProvider string) *protocol.ServerEntry {
	e := restrictEntry(region, provider, "FRONTED-MEEK", "FRONTED-MEEK-HTTP")
	e.SshPort, e.SshObfuscatedPort, e.TlsOSSHPort, e.MeekServerPort = 0, 0, 0, 0
	e.FrontingProviderID = frontingProvider
	e.MeekFrontingHosts = []string{"front.example"}
	e.MeekFrontingAddresses = []string{"front.example"}
	return e
}

// The usable test mirrors tunnel-core's provider-ID skips: a direct
// entry of a restricted provider is not usable (IT), a fronted one
// of the same provider is (JP), region-scoped restrictions apply
// only to their regions, and restricted fronting providers drop
// fronted entries.
func TestPsiphonEntryProviderRestrictions(t *testing.T) {
	it := restrictEntry("IT", akamaiID, "SSH", "OSSH", "TLS", "UNFRONTED-MEEK")
	jpFront := frontedEntry("JP", akamaiID, "AAAA")
	in := restrictEntry("IN", otherID, "SSH", "OSSH")
	none := psiphonDialPolicy{}
	all := psiphonDialPolicy{restrictDirect: map[string][]string{akamaiID: {""}}}
	onlyJP := psiphonDialPolicy{restrictDirect: map[string][]string{akamaiID: {"JP"}}}
	front := psiphonDialPolicy{restrictFronting: map[string]bool{frontID: true}}
	cases := []struct {
		name string
		e    *protocol.ServerEntry
		pol  psiphonDialPolicy
		want psiphonUsableStage
	}{
		{"IT no tactics", it, none, psiphonStageUsable},
		{"IT restricted everywhere", it, all, psiphonStageRestricted},
		{"IT restriction scoped to JP", it, onlyJP, psiphonStageUsable},
		{"JP fronted survives direct restriction", jpFront, all, psiphonStageUsable},
		{"IN other provider", in, all, psiphonStageUsable},
		{"fronted provider restricted", frontedEntry("JP", akamaiID, frontID), front, psiphonStageRestricted},
		{"DSL source still hidden first", func() *protocol.ServerEntry {
			e := restrictEntry("FI", otherID, "OSSH")
			e.LocalSource = "DSL-x"
			return e
		}(), none, psiphonStageSource},
	}
	for _, c := range cases {
		if got := psiphonEntryStage(c.e, c.pol); got != c.want {
			t.Errorf("%s: stage %d want %d", c.name, got, c.want)
		}
		if psiphonEntryUsableUnder(c.e, c.pol) != (c.want == psiphonStageUsable) {
			t.Errorf("%s: usable mismatch", c.name)
		}
	}
}

func restrictConfig(t *testing.T, apply map[string]interface{}) *psiphon.Config {
	t.Helper()
	cfgJSON, err := psiphonConfigJSON(t.TempDir(), "", "socks5://u:p@127.0.0.1:1234", "")
	if err != nil {
		t.Fatal(err)
	}
	config, err := psiphon.LoadConfig(cfgJSON)
	if err != nil {
		t.Fatal(err)
	}
	if err := config.Commit(false); err != nil {
		t.Fatal(err)
	}
	if apply != nil {
		if err := config.SetParameters("test", false, apply); err != nil {
			t.Fatal(err)
		}
	}
	return config
}

// The policy is read from the config's live parameters (applied
// tactics); a restriction counts only when tunnel-core skips every
// time (client probability >= 1).
func TestPsiphonPolicyFromConfig(t *testing.T) {
	if pol := psiphonPolicyFromConfig(nil); pol.restrictDirect != nil || pol.allowAllSources {
		t.Fatal("nil config must give the default policy")
	}
	if pol := psiphonPolicyFromConfig(restrictConfig(t, nil)); pol.restrictDirect != nil || pol.restrictFronting != nil {
		t.Fatalf("defaults restrict: %+v", pol)
	}
	full := restrictConfig(t, map[string]interface{}{
		parameters.RestrictDirectProviderRegions:                map[string][]string{akamaiID: {""}},
		parameters.RestrictDirectProviderIDsClientProbability:   1.0,
		parameters.RestrictFrontingProviderIDs:                  []string{frontID},
		parameters.RestrictFrontingProviderIDsClientProbability: 1.0,
	})
	pol := psiphonPolicyFromConfig(full)
	if !pol.protocolRestricted(restrictEntry("IT", akamaiID), protocol.TUNNEL_PROTOCOL_OBFUSCATED_SSH) {
		t.Fatal("direct OSSH to the restricted provider not restricted")
	}
	if pol.protocolRestricted(restrictEntry("IT", akamaiID), protocol.TUNNEL_PROTOCOL_FRONTED_MEEK) {
		t.Fatal("fronted meek wrongly restricted by the direct rule")
	}
	if !pol.protocolRestricted(frontedEntry("JP", otherID, frontID), protocol.TUNNEL_PROTOCOL_FRONTED_MEEK) {
		t.Fatal("restricted fronting provider not restricted")
	}
	half := restrictConfig(t, map[string]interface{}{
		parameters.RestrictDirectProviderRegions:              map[string][]string{akamaiID: {""}},
		parameters.RestrictDirectProviderIDsClientProbability: 0.5,
	})
	if psiphonPolicyFromConfig(half).restrictDirect != nil {
		t.Fatal("probability 0.5 still lets dials out: must not count as restricted")
	}
	// The live accessor follows psiphonActiveConfig.
	psiphonActiveConfig.Store(full)
	defer psiphonActiveConfig.Store(nil)
	if psiphonEntryUsable(restrictEntry("IT", akamaiID, "SSH", "OSSH")) {
		t.Fatal("psiphonEntryUsable ignores the active tactics")
	}
}

func TestPsiphonSkipReasonSafe(t *testing.T) {
	for in, want := range map[string]string{
		"restricted provider ID: " + akamaiID:                        "restricted provider ID: " + akamaiID,
		"server entry source disallowed with upstream proxy: DSL-ab": "server entry source disallowed with upstream proxy: DSL-ab",
		"restricted provider ID: 1.2.3.4":                            "restricted provider ID",
		"dial 203.0.113.5:443 failed":                                "other",
	} {
		if got := psiphonSkipReasonSafe(in); got != want {
			t.Errorf("%q -> %q want %q", in, got, want)
		}
	}
}

// IT, 2026-12-28: once the tactics restricting the region's only
// provider are in force, the SkipServerEntry notice turns "8 usable,
// connecting forever" into the no-reachable status at once, drops
// the region from the regions report, and never touches the chosen
// country (fail-closed, the user decides).
func TestPsiphonSkipNoticeMarksRegionUnreachable(t *testing.T) {
	f := &fakeDatastore{}
	installFakeDatastore(t, f)
	f.set(restrictEntry("IT", akamaiID, "SSH", "OSSH"), restrictEntry("IT", akamaiID, "OSSH"),
		restrictEntry("DE", otherID, "SSH"), frontedEntry("JP", akamaiID, "AAAA"))
	tn, p, gen := bootstrapTunnel(t, "IT")
	p.mu.Lock()
	p.regionsRaw = []string{"DE", "IT", "JP"}
	p.usable = 2
	p.mu.Unlock()
	if n, _ := countUsablePsiphonEntries("IT", 0); n != 2 {
		t.Fatalf("before tactics IT usable=%d", n)
	}
	psiphonActiveConfig.Store(restrictConfig(t, map[string]interface{}{
		parameters.RestrictDirectProviderRegions:              map[string][]string{akamaiID: {""}},
		parameters.RestrictDirectProviderIDsClientProbability: 1.0,
	}))
	defer psiphonActiveConfig.Store(nil)
	tn.handlePsiphonNotice(gen, []byte(`{"noticeType":"SkipServerEntry","data":{"reason":"restricted provider ID: `+akamaiID+`"}}`))
	deadline := time.Now().Add(3 * time.Second)
	for {
		p.mu.Lock()
		lastErr, progress, regions, reported, region := p.lastErr, p.progress, append([]string(nil), p.regions...), p.regionsReported, p.region
		p.mu.Unlock()
		if lastErr == "no_candidates" && reported && strings.Join(regions, ",") == "DE,JP" {
			if !strings.Contains(progress, "no reachable servers in IT") {
				t.Fatalf("progress %q", progress)
			}
			if region != "IT" {
				t.Fatalf("country changed to %q", region)
			}
			break
		}
		if time.Now().After(deadline) {
			t.Fatalf("lastErr=%q regions=%v reported=%v", lastErr, regions, reported)
		}
		time.Sleep(10 * time.Millisecond)
	}
	// A recovered count (tactics lifted) clears the status.
	psiphonActiveConfig.Store(nil)
	if n := p.recheckUsable(gen, "IT"); n != 2 {
		t.Fatalf("recheck usable=%d", n)
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	if p.lastErr != "" {
		t.Fatalf("lastErr still %q", p.lastErr)
	}
}

// A region with usable entries that never answer reads
// "unreachable" once the refresh is done and the window passed —
// still running in the same country, no endless plain connecting.
func TestPsiphonWatchReportsUnreachable(t *testing.T) {
	f := &fakeDatastore{}
	installFakeDatastore(t, f)
	f.set(restrictEntry("IT", otherID, "SSH", "OSSH"))
	oldEvery, oldAfter := psiphonEstablishLogEvery, psiphonUnreachableAfter
	psiphonEstablishLogEvery, psiphonUnreachableAfter = 15*time.Millisecond, 40*time.Millisecond
	defer func() { psiphonEstablishLogEvery, psiphonUnreachableAfter = oldEvery, oldAfter }()
	tn, p, gen := bootstrapTunnel(t, "IT")
	dataDir := t.TempDir()
	psiphonListFetchedMu.Lock()
	psiphonListFetchedAt[dataDir] = time.Now() // fresh: refresh counts as done
	psiphonListFetchedMu.Unlock()
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan struct{})
	go func() { tn.watchPsiphonEstablish(ctx, p, gen, nil, "IT", dataDir); close(done) }()
	defer func() { cancel(); <-done }()
	deadline := time.Now().Add(3 * time.Second)
	for {
		p.mu.Lock()
		lastErr, progress, running := p.lastErr, p.progress, p.running
		p.mu.Unlock()
		if lastErr == "unreachable" {
			if !strings.Contains(progress, "no reachable servers in IT") || !running {
				t.Fatalf("progress %q running %v", progress, running)
			}
			return
		}
		if time.Now().After(deadline) {
			t.Fatalf("no unreachable status: lastErr=%q progress=%q", lastErr, progress)
		}
		time.Sleep(5 * time.Millisecond)
	}
}

// The attempts counter is per country choice (it read as cumulative
// across countries in the log); a data-dir-only change keeps it.
func TestPsiphonAttemptsResetOnRegionChange(t *testing.T) {
	tn := NewTunnel()
	dir := t.TempDir()
	tn.SetPsiphon(true, "IN", dir)
	p := tn.psiphon
	p.mu.Lock()
	p.attempts = 13
	p.mu.Unlock()
	tn.SetPsiphon(true, "IN", t.TempDir())
	p.mu.Lock()
	if p.attempts != 13 {
		t.Fatalf("data dir change reset attempts to %d", p.attempts)
	}
	p.mu.Unlock()
	tn.SetPsiphon(true, "IT", dir)
	p.mu.Lock()
	defer p.mu.Unlock()
	if p.attempts != 0 {
		t.Fatalf("region change kept attempts=%d", p.attempts)
	}
}

// A stalled re-establish (connected once, tunnel dropped, internal
// retry stuck — beta15 CH/DE) restarts sooner than a cold establish,
// and neither fires inside its deadline.
func TestPsiphonRestartDue(t *testing.T) {
	if psiphonRestartDue(true, 39*time.Second) || !psiphonRestartDue(true, 40*time.Second) {
		t.Fatal("re-establish deadline wrong")
	}
	if psiphonRestartDue(false, 119*time.Second) || !psiphonRestartDue(false, 120*time.Second) {
		t.Fatal("cold establish deadline wrong")
	}
}

// The watch restarts a controller whose re-establish stalls past
// the deadline: generation bumps (supervisor retries fresh at
// once) instead of sitting in internal retry forever.
func TestPsiphonWatchRestartsStalledReestablish(t *testing.T) {
	oldTick, oldAfter := psiphonWatchTick, psiphonReestablishRestartAfter
	psiphonWatchTick, psiphonReestablishRestartAfter = 10*time.Millisecond, 30*time.Millisecond
	defer func() { psiphonWatchTick, psiphonReestablishRestartAfter = oldTick, oldAfter }()
	tn, p, gen := bootstrapTunnel(t, "DE")
	p.mu.Lock()
	p.runConnected = true // connected once, then dropped
	p.mu.Unlock()
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	done := make(chan struct{})
	go func() { tn.watchPsiphonEstablish(ctx, p, gen, nil, "DE", t.TempDir()); close(done) }()
	select {
	case <-done:
	case <-time.After(3 * time.Second):
		t.Fatal("watch did not restart the stalled controller")
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	if p.generation == gen {
		t.Fatal("generation unchanged: supervisor would not retry fresh")
	}
}
