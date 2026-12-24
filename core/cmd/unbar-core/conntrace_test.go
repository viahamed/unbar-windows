package main

import "testing"

func TestConnTraceFromEnv(t *testing.T) {
	for v, want := range map[string]bool{
		"": false, "0": false, "false": false, "off": false, "no": false, "2": false,
		"1": true, "true": true, "TRUE": true, " on ": true, "Yes": true,
	} {
		if got := connTraceFromEnv(v); got != want {
			t.Errorf("connTraceFromEnv(%q) = %v, want %v", v, got, want)
		}
	}
}
