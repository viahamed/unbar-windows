package core

import "testing"

func TestIsTelegramHostBeta47(t *testing.T) {
	yes := []string{"149.154.167.92:443", "91.108.56.130:443", "[2001:67c:4e8:f004::a]:443", "2001:b28:f23d:f001::a"}
	no := []string{"142.251.173.188:443", "example.com:443", "[2a00:1450:4001:c21::bc]:5228", ""}
	for _, h := range yes {
		if !isTelegramHost(h) {
			t.Errorf("%s: want telegram", h)
		}
	}
	for _, h := range no {
		if isTelegramHost(h) {
			t.Errorf("%s: want not telegram", h)
		}
	}
}
