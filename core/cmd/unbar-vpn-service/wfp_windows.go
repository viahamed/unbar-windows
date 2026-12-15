//go:build windows

package main

import (
	"encoding/binary"
	"fmt"
	"net/netip"
	"runtime"
	"unsafe"

	"golang.org/x/sys/windows"
)

// WFP constants. Layer/condition GUIDs per the verified contract;
// the rest verified against fwptypes.h/fwpmtypes.h (Microsoft docs
// and header mirrors):
//
//	FWP_ACTION_BLOCK = 0x1001, FWP_ACTION_PERMIT = 0x1002
//	  (0x1/0x2 | FWP_ACTION_FLAG_TERMINATING 0x1000)
//	FWPM_FILTER_FLAG_PERSISTENT = 0x1,
//	FWPM_FILTER_FLAG_CLEAR_ACTION_RIGHT = 0x8
//	FWPM_PROVIDER_FLAG_PERSISTENT = 0x1,
//	FWPM_SUBLAYER_FLAG_PERSISTENT = 0x1 (sublayer flags is UINT16)
//	FWP_DATA_TYPE: UINT8=1 UINT16=2 UINT32=3 UINT64=4
//	  BYTE_BLOB_TYPE=12 V4_ADDR_MASK=0x100 V6_ADDR_MASK=0x101
//	FWP_MATCH_EQUAL=0, FWP_MATCH_FLAGS_ANY_SET=7
//	IP_LOCAL_INTERFACE condition value is FWP_UINT64 (interface LUID)
//	FWP_CONDITION_FLAG_LOOPBACK = 0x1
const (
	fwpActionBlock  = 0x1001
	fwpActionPermit = 0x1002

	fwpmFilterFlagPersistent       = 0x00000001
	fwpmFilterFlagClearActionRight = 0x00000008
	fwpmProviderFlagPersistent     = 0x00000001
	fwpmSublayerFlagPersistent     = 0x0001

	fwpUint8        = 1
	fwpUint16       = 2
	fwpUint32       = 3
	fwpUint64       = 4
	fwpByteBlobType = 12
	fwpV4AddrMask   = 0x100
	fwpV6AddrMask   = 0x101

	fwpMatchEqual       = 0
	fwpMatchFlagsAnySet = 7

	fwpConditionFlagLoopback = 0x00000001

	rpcCAuthnDefault = 0xffffffff
)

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

// --- explicit-offset struct building (exact on 386/amd64/arm64) ---

func ptrSize() int {
	if unsafe.Sizeof(uintptr(0)) == 8 {
		return 8
	}
	return 4
}

// alignUp to the struct member alignment MSVC uses: pointers and
// uint64 align to 8 on 64-bit, pointers to 4 and uint64 to 8 on
// 32-bit x86 (MSVC default /Zp8 struct packing for __int64).
func alignOff(off, align int) int {
	return (off + align - 1) &^ (align - 1)
}

type structBuilder struct {
	buf []byte
}

func (b *structBuilder) ensure(n int) {
	if len(b.buf) < n {
		b.buf = append(b.buf, make([]byte, n-len(b.buf))...)
	}
}
func (b *structBuilder) u16(off int, v uint16) {
	b.ensure(off + 2)
	binary.LittleEndian.PutUint16(b.buf[off:], v)
}
func (b *structBuilder) u32(off int, v uint32) {
	b.ensure(off + 4)
	binary.LittleEndian.PutUint32(b.buf[off:], v)
}
func (b *structBuilder) u64(off int, v uint64) {
	b.ensure(off + 8)
	binary.LittleEndian.PutUint64(b.buf[off:], v)
}
func (b *structBuilder) ptr(off int, p uintptr) {
	if ptrSize() == 8 {
		b.u64(off, uint64(p))
	} else {
		b.u32(off, uint32(p))
	}
}
func (b *structBuilder) guidAt(off int, g guid) {
	b.u32(off, g.data1)
	b.u16(off+4, g.data2)
	b.u16(off+6, g.data3)
	b.ensure(off + 16)
	copy(b.buf[off+8:], g.data4[:])
}

// value0 writes an FWP_VALUE0 at off: UINT32 type, then the union
// slot (pointer-sized, pointer-aligned). Returns end offset.
func (b *structBuilder) value0(off int, typ uint32, scalar uintptr) int {
	b.u32(off, typ)
	slot := alignOff(off+4, ptrSize())
	b.ptr(slot, scalar)
	return slot + ptrSize()
}

// condition0 writes one FWPM_FILTER_CONDITION0 at off:
// GUID fieldKey, UINT32 matchType, FWP_CONDITION_VALUE0.
func (b *structBuilder) condition0(off int, field guid, match, typ uint32, scalar uintptr) int {
	b.guidAt(off, field)
	b.u32(off+16, match)
	return b.value0(off+20, typ, scalar)
}

func condition0Size() int {
	// 16 GUID + 4 match + value0 (4 type + pad + ptr slot)
	return alignOff(20+4, ptrSize()) + ptrSize()
}

// filter0Bytes builds a FWPM_FILTER0 image. Layout (fwpmtypes.h):
// GUID filterKey; FWPM_DISPLAY_DATA0 displayData; UINT32 flags;
// GUID* providerKey; FWP_BYTE_BLOB providerData; GUID layerKey;
// GUID subLayerKey; FWP_VALUE0 weight; UINT32 numFilterConditions;
// FWPM_FILTER_CONDITION0* filterCondition; FWPM_ACTION0 action
// (UINT32 type + GUID union); union {UINT64 rawContext; GUID
// providerContextKey}; GUID* reserved; UINT64 filterId;
// FWP_VALUE0 effectiveWeight.
func filter0Bytes(spec filterSpec, displayName *uint16, conds []byte, numConds int) []byte {
	ps := ptrSize()
	b := &structBuilder{}
	off := 0
	b.guidAt(off, filterGUID(spec.name))
	off += 16
	// displayData: two pointers
	off = alignOff(off, ps)
	b.ptr(off, uintptr(unsafe.Pointer(displayName)))
	off += 2 * ps
	b.u32(off, fwpmFilterFlagPersistent|fwpmFilterFlagClearActionRight)
	off += 4
	off = alignOff(off, ps)
	prov := toWindowsGUID(mustGUID(providerGUID))
	b.ptr(off, uintptr(unsafe.Pointer(&prov)))
	off += ps
	// providerData blob: UINT32 size + pointer
	b.u32(off, 0)
	off = alignOff(off+4, ps) + ps
	layer := layerALEAuthConnectV4
	if spec.v6 {
		layer = layerALEAuthConnectV6
	}
	b.guidAt(off, layer)
	off += 16
	b.guidAt(off, mustGUID(sublayerGUID))
	off += 16
	off = b.value0(off, fwpUint8, uintptr(spec.weight))
	b.u32(off, uint32(numConds))
	off += 4
	off = alignOff(off, ps)
	if numConds > 0 {
		b.ptr(off, uintptr(unsafe.Pointer(&conds[0])))
	}
	off += ps
	// action
	if spec.permit {
		b.u32(off, fwpActionPermit)
	} else {
		b.u32(off, fwpActionBlock)
	}
	off += 4 + 16 // type + GUID union (zero)
	// rawContext/providerContextKey union: GUID-sized, 8-aligned
	off = alignOff(off, 8) + 16
	off = alignOff(off, ps) + ps // reserved
	off = alignOff(off, 8) + 8   // filterId
	off = b.value0(off, 0, 0)    // effectiveWeight: FWP_EMPTY
	b.ensure(off)
	// prov must outlive the FwpmFilterAdd0 call; it is referenced
	// only via the raw pointer in buf. Keep it alive by leaking a
	// reference into a package-level slot replaced per call — the
	// caller adds filters one at a time under the service mutex.
	keepAliveProviderGUID = prov
	return b.buf
}

var keepAliveProviderGUID windows.GUID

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
		img := filter0Bytes(spec, name, conds, len(spec.conditions))
		var filterID uint64
		rc, _, _ := procFwpmFilterAdd0.Call(e.handle,
			uintptr(unsafe.Pointer(&img[0])), 0,
			uintptr(unsafe.Pointer(&filterID)))
		runtime.KeepAlive(conds)
		runtime.KeepAlive(keepAlive)
		runtime.KeepAlive(name)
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
		// Build FWPM_SUBLAYER0 with explicit offsets (flags is
		// UINT16; providerKey pointer follows).
		ps := ptrSize()
		b := &structBuilder{}
		b.guidAt(0, mustGUID(sublayerGUID))
		off := alignOff(16, ps)
		b.ptr(off, uintptr(unsafe.Pointer(name)))
		b.ptr(off+ps, uintptr(unsafe.Pointer(desc)))
		off += 2 * ps
		b.u16(off, fwpmSublayerFlagPersistent)
		off += 2
		off = alignOff(off, ps)
		prov := toWindowsGUID(mustGUID(providerGUID))
		b.ptr(off, uintptr(unsafe.Pointer(&prov)))
		off += ps
		b.u32(off, 0) // providerData.size
		off = alignOff(off+4, ps) + ps
		b.u16(off, sublayerWeight)
		off += 2
		b.ensure(alignOff(off, ps))
		rc, _, _ := procFwpmSubLayerAdd0.Call(e.handle,
			uintptr(unsafe.Pointer(&b.buf[0])), 0)
		runtime.KeepAlive(prov)
		runtime.KeepAlive(b)
		if err := wfpErr("FwpmSubLayerAdd0", rc); err != nil {
			return err
		}
	}
	return nil
}

// buildConditions translates pure conditions to FWPM bytes.
// keepAlive holds Go objects referenced by raw pointers in conds.
func buildConditions(spec filterSpec, p wfpInstallParams, blobs map[condKind]*fwpByteBlob) (conds []byte, keepAlive []any, err error) {
	b := &structBuilder{}
	off := 0
	size := condition0Size()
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
				fwpByteBlobType, uintptr(unsafe.Pointer(blob)))
		case condTunLUID:
			if p.tunLUID == 0 {
				return nil, nil, fmt.Errorf("tun LUID unknown for %s", spec.name)
			}
			luid := p.tunLUID
			keepAlive = append(keepAlive, &luid)
			off = b.condition0(off, condGUIDLocalInterface, fwpMatchEqual,
				fwpUint64, uintptr(unsafe.Pointer(&luid)))
		case condProtocol:
			off = b.condition0(off, condGUIDProtocol, fwpMatchEqual,
				fwpUint8, uintptr(c.proto))
		case condLocalPort:
			off = b.condition0(off, condGUIDLocalPort, fwpMatchEqual,
				fwpUint16, uintptr(c.port))
		case condRemotePort:
			off = b.condition0(off, condGUIDRemotePort, fwpMatchEqual,
				fwpUint16, uintptr(c.port))
		case condRemotePrefix:
			if c.prefix.Addr().Is4() {
				// FWP_V4_ADDR_AND_MASK: host-byte-order addr/mask.
				m := &struct{ addr, mask uint32 }{
					addr: prefixAddr4(c.prefix),
					mask: prefixMask4(c.prefix.Bits()),
				}
				keepAlive = append(keepAlive, m)
				off = b.condition0(off, condGUIDRemoteAddress, fwpMatchEqual,
					fwpV4AddrMask, uintptr(unsafe.Pointer(m)))
			} else {
				m := &struct {
					addr [16]byte
					bits uint8
				}{addr: c.prefix.Addr().As16(), bits: uint8(c.prefix.Bits())}
				keepAlive = append(keepAlive, m)
				off = b.condition0(off, condGUIDRemoteAddress, fwpMatchEqual,
					fwpV6AddrMask, uintptr(unsafe.Pointer(m)))
			}
		default:
			return nil, nil, fmt.Errorf("unknown condition kind %d", c.kind)
		}
		// Each condition occupies exactly condition0Size bytes.
		off = alignOff(off, ptrSize())
		_ = size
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

// deleteAllWFP removes every filter any configuration may have
// installed, then the sublayer and provider. Idempotent.
func (e *wfpEngine) deleteAllWFP() error {
	if err := e.deleteFilters(allFilterNames()); err != nil {
		return err
	}
	if err := e.txnBegin(); err != nil {
		return err
	}
	sub := toWindowsGUID(mustGUID(sublayerGUID))
	procFwpmSubLayerDeleteByKey0.Call(e.handle, uintptr(unsafe.Pointer(&sub)))
	prov := toWindowsGUID(mustGUID(providerGUID))
	procFwpmProviderDeleteByKey0.Call(e.handle, uintptr(unsafe.Pointer(&prov)))
	if err := e.txnCommit(); err != nil {
		return err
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
	if e.existsByKey(procFwpmSubLayerGetByKey0, mustGUID(sublayerGUID)) {
		remaining = append(remaining, "sublayer")
	}
	if e.existsByKey(procFwpmProviderGetByKey0, mustGUID(providerGUID)) {
		remaining = append(remaining, "provider")
	}
	if len(remaining) > 0 {
		return fmt.Errorf("WFP objects still present after delete: %v", remaining)
	}
	return nil
}
