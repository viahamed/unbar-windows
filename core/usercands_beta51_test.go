package core

import "testing"

func TestUserCandidateListDropsSeedsAndDups(t *testing.T) {
	seeds := []string{"1.1.1.1:53"}
	list, _, _ := expandResolverEntriesWarn("1.1.1.1, 9.9.9.9, 9.9.9.9:53, 10.0.0.0/30")
	got := userCandidateList(seeds, list, false)
	for _, a := range got {
		if a == "1.1.1.1:53" {
			t.Fatalf("seed kept: %v", got)
		}
	}
	if len(got) != 4 { // 9.9.9.9 + 3 usable hosts of the /30
		t.Fatalf("got %d %v, want 4", len(got), got)
	}
}

func TestSetUserCandidatesTrims(t *testing.T) {
	tun := &Tunnel{}
	tun.SetUserCandidates(" 1.1.1.1 , ,10.0.0.0/30,")
	if len(tun.userCandidates) != 2 {
		t.Fatalf("userCandidates = %v", tun.userCandidates)
	}
	tun.SetUserCandidates("")
	if len(tun.userCandidates) != 0 {
		t.Fatalf("not cleared: %v", tun.userCandidates)
	}
}
