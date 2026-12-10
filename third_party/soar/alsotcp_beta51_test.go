package soar

import (
	"crypto/ed25519"
	"crypto/rand"
	"strings"
	"testing"
)

// (unbar 1.0.5-beta51) AlsoTCP gives the named resolvers a TCP path
// next to their UDP one with TCP "auto"; the others stay UDP only.
func TestAlsoTCPAddsSibling(t *testing.T) {
	pub, _, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	c, err := NewClient(Config{
		Zone:      "t.example.org",
		ServerKey: pub,
		Resolvers: []string{"127.0.0.1:1", "127.0.0.1:2"},
		TCP:       "auto",
		AlsoTCP:   func(r string) bool { return r == "127.0.0.1:2" },
	})
	if err != nil {
		t.Fatal(err)
	}
	st := c.PathStats()
	c.Close()
	var got []string
	for _, s := range st {
		got = append(got, s.Resolver+"/"+s.Transport)
	}
	want := "127.0.0.1:1/udp 127.0.0.1:2/udp 127.0.0.1:2/tcp"
	if g := strings.Join(got, " "); g != want {
		t.Fatalf("paths %q, want %q", g, want)
	}
}
