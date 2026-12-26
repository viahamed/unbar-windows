//go:build windows

package main

import (
	"encoding/binary"
	"fmt"
	"log"
	"net/netip"
	"runtime"
	"unsafe"

	"golang.org/x/sys/windows"
)

// WFP constants and the explicit-offset struct builder live in
// wfplayout.go (cross-platform, layout-tested on Linux too).
const rpcCAuthnDefault = 0xffffffff

// GUID strings are defined in filterspec.go (cross-platform) so
// the test suite can parse every one of them off Windows too.
var (
	layerALEAuthConnectV4 = mustGUID(layerALEAuthConnectV4GUID)
	layerALEAuthConnectV6 = mustGUID(layerALEAuthConnectV6GUID)

	condGUIDLocalInterface = mustGUID(condLocalInterfaceGUID)
	condGUIDRemoteAddress  = mustGUID(condRemoteAddressGUID)
	condGUIDProtocol       = mustGUID(condProtocolGUID)
	condGUIDLocalPort      = mustGUID(condLocalPortGUID)
	condGUIDRemotePort     = mustGUID(condRemotePortGUID)
	condGUIDAppID          = mustGUID(condAppIDGUID)
	condGUIDFlags          = mustGUID(condFlagsGUID)
)

// --- FWPM struct layouts (fwpmtypes.h / fwptypes.h) ---

type fwpByteBlob struct {
	size uint32
	data *byte
}

type fwpmDisplayData0 struct {
	name        *uint16
	description *uint16
}

type fwpmSession0 struct {
	sessionKey           windows.GUID
	displayData          fwpmDisplayData0
	flags                uint32
	txnWaitTimeoutInMSec uint32
	processID            uint32
	sid                  *windows.SID
	username             *uint16
	kernelMode           int32 // BOOL
}

type fwpmProvider0 struct {
	providerKey  windows.GUID
	displayData  fwpmDisplayData0
	flags        uint32
	providerData fwpByteBlob
	serviceName  *uint16
}

// FWPM_FILTER0 and FWPM_SUBLAYER0 are built as byte buffers with
// explicit offsets (filter0Bytes / ensureProviderSublayer) instead
// of Go structs: they contain UINT64 / pointer members whose MSVC
// alignment on 386 (uint64 8-aligned) differs from Go's, so a Go
// struct would have the wrong layout there. The structs above
// contain no uint64 and Go padding matches MSVC on all arches.

var (
	fwpuclnt = windows.NewLazySystemDLL("fwpuclnt.dll")

	procFwpmEngineOpen0           = fwpuclnt.NewProc("FwpmEngineOpen0")
	procFwpmEngineClose0          = fwpuclnt.NewProc("FwpmEngineClose0")
	procFwpmTransactionBegin0     = fwpuclnt.NewProc("FwpmTransactionBegin0")
	procFwpmTransactionCommit0    = fwpuclnt.NewProc("FwpmTransactionCommit0")
	procFwpmTransactionAbort0     = fwpuclnt.NewProc("FwpmTransactionAbort0")
	procFwpmProviderAdd0          = fwpuclnt.NewProc("FwpmProviderAdd0")
	procFwpmProviderDeleteByKey0  = fwpuclnt.NewProc("FwpmProviderDeleteByKey0")
	procFwpmProviderGetByKey0     = fwpuclnt.NewProc("FwpmProviderGetByKey0")
	procFwpmSubLayerAdd0          = fwpuclnt.NewProc("FwpmSubLayerAdd0")
	procFwpmSubLayerDeleteByKey0  = fwpuclnt.NewProc("FwpmSubLayerDeleteByKey0")
	procFwpmSubLayerGetByKey0     = fwpuclnt.NewProc("FwpmSubLayerGetByKey0")
	procFwpmFilterAdd0            = fwpuclnt.NewProc("FwpmFilterAdd0")
	procFwpmFilterDeleteByKey0    = fwpuclnt.NewProc("FwpmFilterDeleteByKey0")
	procFwpmFilterGetByKey0       = fwpuclnt.NewProc("FwpmFilterGetByKey0")
	procFwpmGetAppIdFromFileName0 = fwpuclnt.NewProc("FwpmGetAppIdFromFileName0")
	procFwpmFreeMemory0           = fwpuclnt.NewProc("FwpmFreeMemory0")
)

func wfpErr(op string, rc uintptr) error {
	if rc == 0 {
		return nil
	}
	return fmt.Errorf("%s failed: WFP error 0x%08x", op, uint32(rc))
}

func ptrSize() int {
	if unsafe.Sizeof(uintptr(0)) == 8 {
		return 8
	}
	return 4
}

func toWindowsGUID(g guid) windows.GUID {
	return windows.GUID{Data1: g.data1, Data2: g.data2, Data3: g.data3, Data4: g.data4}
}

// wfpEngine is one non-dynamic BFE session. Filters added through
// it carry FWPM_FILTER_FLAG_PERSISTENT, so they survive service
// stop and reboot until explicitly deleted by GUID.
type wfpEngine struct {
	handle uintptr
}

func openWFP() (*wfpEngine, error) {
	name, _ := windows.UTF16PtrFromString("Unbar VPN service")
	session := fwpmSession0{
		displayData: fwpmDisplayData0{name: name},
		flags:       0, // NOT dynamic: persistent objects must outlive us
	}
	var handle uintptr
	rc, _, _ := procFwpmEngineOpen0.Call(
		0, // local engine
		uintptr(rpcCAuthnDefault),
		0, // no auth identity
		uintptr(unsafe.Pointer(&session)),
		uintptr(unsafe.Pointer(&handle)),
	)
	runtime.KeepAlive(name)
	if err := wfpErr("FwpmEngineOpen0", rc); err != nil {
		return nil, err
	}
	return &wfpEngine{handle: handle}, nil
}

func (e *wfpEngine) close() {
	if e.handle != 0 {
		procFwpmEngineClose0.Call(e.handle)
		e.handle = 0
	}
}

func (e *wfpEngine) txnBegin() error {
	rc, _, _ := procFwpmTransactionBegin0.Call(e.handle, 0)
	return wfpErr("FwpmTransactionBegin0", rc)
}
func (e *wfpEngine) txnCommit() error {
	rc, _, _ := procFwpmTransactionCommit0.Call(e.handle)
	return wfpErr("FwpmTransactionCommit0", rc)
}
func (e *wfpEngine) txnAbort() {
	procFwpmTransactionAbort0.Call(e.handle)
}

// existsByKey probes an object with its GetByKey proc, freeing the
// returned allocation. Any error (incl. NOT_FOUND) reads as absent.
func (e *wfpEngine) existsByKey(getProc *windows.LazyProc, key guid) bool {
	wg := toWindowsGUID(key)
	var out unsafe.Pointer
	rc, _, _ := getProc.Call(e.handle, uintptr(unsafe.Pointer(&wg)),
		uintptr(unsafe.Pointer(&out)))
	if rc != 0 {
		return false
	}
	if out != nil {
		procFwpmFreeMemory0.Call(uintptr(unsafe.Pointer(&out)))
	}
	return true
}

func (e *wfpEngine) filterExists(name string) bool {
	return e.existsByKey(procFwpmFilterGetByKey0, filterGUID(name))
}

// appIDBlob resolves an exe path to its WFP appId byte blob.
// Caller frees with FwpmFreeMemory0.
func appIDBlob(path string) (*fwpByteBlob, error) {
	p, err := windows.UTF16PtrFromString(path)
	if err != nil {
		return nil, err
	}
	var blob *fwpByteBlob
	rc, _, _ := procFwpmGetAppIdFromFileName0.Call(
		uintptr(unsafe.Pointer(p)), uintptr(unsafe.Pointer(&blob)))
	if err := wfpErr("FwpmGetAppIdFromFileName0", rc); err != nil {
		return nil, fmt.Errorf("%w (path %s)", err, path)
	}
	return blob, nil
}

func freeAppIDBlob(blob **fwpByteBlob) {
	if *blob != nil {
		procFwpmFreeMemory0.Call(uintptr(unsafe.Pointer(blob)))
		*blob = nil
	}
}

// --- explicit-offset struct building: see wfplayout.go ---

// wfpInstallParams carries the resolved paths/values the pure
// specs reference symbolically.
type wfpInstallParams struct {
	coreExePath    string
	serviceExePath string
	hevExePath     string
	tunLUID        uint64 // 0 when not yet known (prepare)
}

// installFilters transactionally installs the given specs (provider
// and sublayer ensured first). Existing filters with the same GUID
// are deleted inside the same transaction first, so reinstalling a
// changed configuration is atomic. On any error the transaction is
// aborted and nothing changes.
// deleteNames are removed in the same transaction (used when a
// re-prepare narrows the set, e.g. kill switch on -> off, so no
// stale block-all/LAN filters survive and there is no unprotected
// window between delete and install).
func (e *wfpEngine) installFilters(specs []filterSpec, deleteNames []string, p wfpInstallParams) error {
	// Resolve appId blobs up front (outside the transaction).
	blobs := map[condKind]*fwpByteBlob{}
	defer func() {
		for k := range blobs {
			blob := blobs[k]
			freeAppIDBlob(&blob)
		}
	}()
	for _, spec := range specs {
		for _, c := range spec.conditions {
			var path string
			switch c.kind {
			case condAppCore:
				path = p.coreExePath
			case condAppService:
				path = p.serviceExePath
			case condAppHev:
				path = p.hevExePath
			default:
				continue
			}
			if blobs[c.kind] == nil {
				blob, err := appIDBlob(path)
				if err != nil {
					return err
				}
				blobs[c.kind] = blob
			}
		}
	}

	if err := e.txnBegin(); err != nil {
		return err
	}
	committed := false
	defer func() {
		if !committed {
			e.txnAbort()
		}
	}()

	if err := e.ensureProviderSublayer(); err != nil {
		return err
	}
	for _, name := range deleteNames {
		wg := toWindowsGUID(filterGUID(name))
		procFwpmFilterDeleteByKey0.Call(e.handle, uintptr(unsafe.Pointer(&wg)))
	}
	for _, spec := range specs {
		// Replace any previous incarnation atomically.
		wg := toWindowsGUID(filterGUID(spec.name))
		procFwpmFilterDeleteByKey0.Call(e.handle, uintptr(unsafe.Pointer(&wg)))

		conds, keepAlive, err := buildConditions(spec, p, blobs)
		if err != nil {
			return err
		}
		name, _ := windows.UTF16PtrFromString("Unbar VPN: " + spec.name)
		prov := toWindowsGUID(mustGUID(providerGUID))
		var condsPtr uintptr
		if len(conds) > 0 {
			condsPtr = uintptr(unsafe.Pointer(&conds[0]))
		}
		img := filter0Bytes(spec, ptrSize(), uintptr(unsafe.Pointer(name)),
			condsPtr, uintptr(unsafe.Pointer(&prov)), len(spec.conditions))
		var filterID uint64
		rc, _, _ := procFwpmFilterAdd0.Call(e.handle,
			uintptr(unsafe.Pointer(&img[0])), 0,
			uintptr(unsafe.Pointer(&filterID)))
		runtime.KeepAlive(conds)
		runtime.KeepAlive(keepAlive)
		runtime.KeepAlive(name)
		runtime.KeepAlive(prov)
		runtime.KeepAlive(img)
		if err := wfpErr("FwpmFilterAdd0("+spec.name+")", rc); err != nil {
			return err
		}
	}
	if err := e.txnCommit(); err != nil {
		return err
	}
	committed = true
	return nil
}

func (e *wfpEngine) ensureProviderSublayer() error {
	name, _ := windows.UTF16PtrFromString("Unbar")
	desc, _ := windows.UTF16PtrFromString("Unbar VPN kill switch and DNS leak protection")
	defer runtime.KeepAlive(name)
	defer runtime.KeepAlive(desc)

	if !e.existsByKey(procFwpmProviderGetByKey0, mustGUID(providerGUID)) {
		prov := fwpmProvider0{
			providerKey: toWindowsGUID(mustGUID(providerGUID)),
			displayData: fwpmDisplayData0{name: name, description: desc},
			flags:       fwpmProviderFlagPersistent,
		}
		rc, _, _ := procFwpmProviderAdd0.Call(e.handle,
			uintptr(unsafe.Pointer(&prov)), 0)
		if err := wfpErr("FwpmProviderAdd0", rc); err != nil {
			return err
		}
	}
	if !e.existsByKey(procFwpmSubLayerGetByKey0, mustGUID(sublayerGUID)) {
		prov := toWindowsGUID(mustGUID(providerGUID))
		img := sublayer0Bytes(ptrSize(), uintptr(unsafe.Pointer(name)),
			uintptr(unsafe.Pointer(desc)), uintptr(unsafe.Pointer(&prov)))
		rc, _, _ := procFwpmSubLayerAdd0.Call(e.handle,
			uintptr(unsafe.Pointer(&img[0])), 0)
		runtime.KeepAlive(prov)
		runtime.KeepAlive(img)
		if err := wfpErr("FwpmSubLayerAdd0", rc); err != nil {
			return err
		}
	}
	return nil
}

// buildConditions translates pure conditions to FWPM bytes.
// keepAlive holds Go objects referenced by raw pointers in conds.
func buildConditions(spec filterSpec, p wfpInstallParams, blobs map[condKind]*fwpByteBlob) (conds []byte, keepAlive []any, err error) {
	b := &structBuilder{ps: ptrSize()}
	off := 0
	for _, c := range spec.conditions {
		switch c.kind {
		case condLoopback:
			off = b.condition0(off, condGUIDFlags, fwpMatchFlagsAnySet,
				fwpUint32, fwpConditionFlagLoopback)
		case condAppCore, condAppService, condAppHev:
			blob := blobs[c.kind]
			if blob == nil {
				return nil, nil, fmt.Errorf("missing appId for %s", spec.name)
			}
			off = b.condition0(off, condGUIDAppID, fwpMatchEqual,
				fwpByteBlobType, uint64(uintptr(unsafe.Pointer(blob))))
		case condTunLUID:
			if p.tunLUID == 0 {
				return nil, nil, fmt.Errorf("tun LUID unknown for %s", spec.name)
			}
			luid := p.tunLUID
			keepAlive = append(keepAlive, &luid)
			off = b.condition0(off, condGUIDLocalInterface, fwpMatchEqual,
				fwpUint64, uint64(uintptr(unsafe.Pointer(&luid))))
		case condProtocol:
			off = b.condition0(off, condGUIDProtocol, fwpMatchEqual,
				fwpUint8, uint64(c.proto))
		case condLocalPort:
			off = b.condition0(off, condGUIDLocalPort, fwpMatchEqual,
				fwpUint16, uint64(c.port))
		case condRemotePort:
			off = b.condition0(off, condGUIDRemotePort, fwpMatchEqual,
				fwpUint16, uint64(c.port))
		case condRemotePrefix:
			if c.prefix.Addr().Is4() {
				// FWP_V4_ADDR_AND_MASK: host-byte-order addr/mask.
				m := &struct{ addr, mask uint32 }{
					addr: prefixAddr4(c.prefix),
					mask: prefixMask4(c.prefix.Bits()),
				}
				keepAlive = append(keepAlive, m)
				off = b.condition0(off, condGUIDRemoteAddress, fwpMatchEqual,
					fwpV4AddrMask, uint64(uintptr(unsafe.Pointer(m))))
			} else {
				m := &struct {
					addr [16]byte
					bits uint8
				}{addr: c.prefix.Addr().As16(), bits: uint8(c.prefix.Bits())}
				keepAlive = append(keepAlive, m)
				off = b.condition0(off, condGUIDRemoteAddress, fwpMatchEqual,
					fwpV6AddrMask, uint64(uintptr(unsafe.Pointer(m))))
			}
		default:
			return nil, nil, fmt.Errorf("unknown condition kind %d", c.kind)
		}
		// Each condition occupies exactly condition0Size bytes;
		// condition0 already returns that end offset.
	}
	b.ensure(off)
	return b.buf, keepAlive, nil
}

func prefixAddr4(p netip.Prefix) uint32 {
	a := p.Addr().As4()
	return binary.BigEndian.Uint32(a[:])
}

func prefixMask4(bits int) uint32 {
	if bits == 0 {
		return 0
	}
	return ^uint32(0) << (32 - bits)
}

// deleteFilters removes the named filters by GUID in one
// transaction. Missing filters are ignored (idempotent cleanup).
func (e *wfpEngine) deleteFilters(names []string) error {
	if err := e.txnBegin(); err != nil {
		return err
	}
	for _, name := range names {
		wg := toWindowsGUID(filterGUID(name))
		procFwpmFilterDeleteByKey0.Call(e.handle, uintptr(unsafe.Pointer(&wg)))
	}
	return e.txnCommit()
}

// fwpNotFound is FWP_E_NOT_FOUND: deleting an object that is
// already gone is success for idempotent cleanup.
const fwpNotFound = 0x80320008

// deleteOneByKey deletes one WFP object in its own transaction.
// Each object gets a separate transaction, committed before the
// next delete: the provider cannot be deleted while the sublayer
// still references it, and a sublayer/provider pair deleted in
// one transaction left the provider behind on a real machine,
// so cleanup verification failed with exit 1 forever and blocked
// both install and uninstall (user QA 2026-12-26). NOT_FOUND is
// success; any other code is returned for logging.
func (e *wfpEngine) deleteOneByKey(delProc *windows.LazyProc, key guid) error {
	if err := e.txnBegin(); err != nil {
		return err
	}
	wg := toWindowsGUID(key)
	rc, _, _ := delProc.Call(e.handle, uintptr(unsafe.Pointer(&wg)))
	if rc != 0 && uint32(rc) != fwpNotFound {
		e.txnAbort()
		return wfpErr("DeleteByKey", rc)
	}
	return e.txnCommit()
}

// deleteAllWFP removes every filter any configuration may have
// installed, then the sublayer and provider, each in its own
// committed transaction. Idempotent. Only a remaining filter is
// an error: a leftover sublayer/provider pair carries no rules,
// blocks no traffic and is reused by the next install, so it
// must never fail cleanup (and thereby block install/uninstall)
// the way it did on 2026-12-26.
func (e *wfpEngine) deleteAllWFP() error {
	if err := e.deleteFilters(allFilterNames()); err != nil {
		return err
	}
	if err := e.deleteOneByKey(procFwpmSubLayerDeleteByKey0,
		mustGUID(sublayerGUID)); err != nil {
		log.Printf("cleanup: sublayer delete: %v (continuing)", err)
	}
	if err := e.deleteOneByKey(procFwpmProviderDeleteByKey0,
		mustGUID(providerGUID)); err != nil {
		log.Printf("cleanup: provider delete: %v (continuing)", err)
	}
	// The individual DeleteByKey calls above deliberately ignore
	// NOT_FOUND (idempotent cleanup), so verify the end state:
	// cleanup must never report success while a persistent
	// kill-switch filter is still in the BFE store.
	var remaining []string
	for _, name := range allFilterNames() {
		if e.filterExists(name) {
			remaining = append(remaining, "filter "+name)
		}
	}
	if len(remaining) > 0 {
		return fmt.Errorf("WFP filters still present after delete: %v", remaining)
	}
	if e.existsByKey(procFwpmSubLayerGetByKey0, mustGUID(sublayerGUID)) ||
		e.existsByKey(procFwpmProviderGetByKey0, mustGUID(providerGUID)) {
		log.Printf("cleanup: empty WFP sublayer/provider remain; harmless, reused on next install")
	}
	return nil
}
