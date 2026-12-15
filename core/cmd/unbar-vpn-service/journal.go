package main

import (
	"encoding/json"
	"errors"
	"fmt"
)

// journal is the crash/restart recovery record, stored in
// %ProgramData%\Unbar\vpn\journal.json (SYSTEM/Admin ACL). It holds
// no credentials. WFP objects are persistent, so after a service
// restart (or reboot) the journal tells the service what state the
// persistent filters are supposed to represent; recovery then
// verifies reality (hev alive? block-all filter present?) and
// fails closed.
type journal struct {
	State                  string `json:"state"` // prepared|running|held
	OwnerSID               string `json:"ownerSid"`
	OwnerSession           uint32 `json:"ownerSession"`
	KillSwitch             bool   `json:"killSwitch"`
	LanDirect              bool   `json:"lanDirect"`
	CoreArch               string `json:"coreArch"`
	PhysicalInterfaceIndex int    `json:"physicalInterfaceIndex"`
	AdapterInterfaceIndex  int    `json:"adapterInterfaceIndex"`
	AdapterLUID            uint64 `json:"adapterLuid"`
	HevPID                 int    `json:"hevPid"`
	Version                string `json:"version"`
}

func (j *journal) validate() error {
	switch j.State {
	case "prepared", "running", "held":
	default:
		return fmt.Errorf("journal state %q invalid", j.State)
	}
	if j.OwnerSID == "" {
		return errors.New("journal owner SID empty")
	}
	if _, err := coreExeName(j.CoreArch); err != nil {
		return err
	}
	if j.PhysicalInterfaceIndex < 0 || j.AdapterInterfaceIndex < 0 || j.HevPID < 0 {
		return errors.New("journal has negative index/pid")
	}
	return nil
}

func marshalJournal(j *journal) ([]byte, error) {
	if err := j.validate(); err != nil {
		return nil, err
	}
	return json.MarshalIndent(j, "", "  ")
}

func unmarshalJournal(data []byte) (*journal, error) {
	var j journal
	if err := json.Unmarshal(data, &j); err != nil {
		return nil, err
	}
	if err := j.validate(); err != nil {
		return nil, err
	}
	return &j, nil
}
