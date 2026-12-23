package main

import (
	"os"
	"path/filepath"
	"testing"
)

// A non-empty report from the last run moves to core-crash-pending.log
// before SetCrashFile truncates core-crash.log; an empty one stays put.
func TestKeepPreviousCrash(t *testing.T) {
	dir := t.TempDir()
	path := filepath.Join(dir, "core-crash.log")
	pending := filepath.Join(dir, "core-crash-pending.log")

	if err := os.WriteFile(path, nil, 0o600); err != nil {
		t.Fatal(err)
	}
	keepPreviousCrash(path)
	if _, err := os.Stat(pending); !os.IsNotExist(err) {
		t.Fatalf("empty report moved: %v", err)
	}

	if err := os.WriteFile(path, []byte("panic: boom\n"), 0o600); err != nil {
		t.Fatal(err)
	}
	keepPreviousCrash(path)
	got, err := os.ReadFile(pending)
	if err != nil || string(got) != "panic: boom\n" {
		t.Fatalf("pending = %q, %v", got, err)
	}
	if _, err := os.Stat(path); !os.IsNotExist(err) {
		t.Fatalf("report still at path: %v", err)
	}
}
