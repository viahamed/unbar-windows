package core

import (
	"os"
	"path/filepath"
	"testing"
)

func TestSetCrashFileTruncatesAndAccepts(t *testing.T) {
	p := filepath.Join(t.TempDir(), "go_crash.txt")
	if err := os.WriteFile(p, []byte("old report"), 0o600); err != nil {
		t.Fatal(err)
	}
	if msg := SetCrashFile(p); msg != "" {
		t.Fatalf("SetCrashFile: %s", msg)
	}
	b, err := os.ReadFile(p)
	if err != nil {
		t.Fatal(err)
	}
	if len(b) != 0 {
		t.Fatalf("file not truncated: %q", b)
	}
	if msg := SetCrashFile(filepath.Join(t.TempDir(), "missing", "x.txt")); msg == "" {
		t.Fatal("expected an error for a missing directory")
	}
}
