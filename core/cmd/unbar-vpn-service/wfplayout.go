package main

import "encoding/binary"

// WFP constants and explicit-offset struct building. This file is
// deliberately cross-platform (no build tag): the layouts below are
// byte images of fwpmtypes.h/fwptypes.h structures, and a wrong
// offset only shows up on a real Windows device as a WFP error.
// Keeping the builder here lets the Linux test suite assert every
// offset and size for both pointer widths, the same reason the
// fixed GUID strings live in filterspec.go.
//
// Constants verified against fwptypes.h/fwpmtypes.h:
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
)

// alignOff aligns off up to the struct member alignment MSVC uses:
// pointers align to the pointer size, UINT64 members align to 8 on
// every architecture (including 32-bit x86, /Zp8 packing).
func alignOff(off, align int) int {
	return (off + align - 1) &^ (align - 1)
}

// structBuilder builds a native struct image with explicit offsets.
// ps is the target pointer size (8 on amd64/arm64, 4 on 386); it is
// a parameter, not unsafe.Sizeof, so tests can build both images on
// any platform.
type structBuilder struct {
	buf []byte
	ps  int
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
	if b.ps == 8 {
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

// value0 writes an FWP_VALUE0 at or after off and returns the end
// offset. FWP_VALUE0 is { FWP_DATA_TYPE type; union { ...; UINT64
// uint64; double double64; pointers... }; } — the union holds a
// UINT64 by value, so the struct is 8-aligned and 16 bytes on every
// architecture: type at +0, padding, union slot at +8. Writing the
// slot right after the type (the old code) shifted numFilterConditions
// and everything after it on 386.
func (b *structBuilder) value0(off int, typ uint32, scalar uint64) int {
	off = alignOff(off, 8)
	b.u32(off, typ)
	b.u64(off+8, scalar)
	return off + 16
}

// conditionValue0 writes an FWP_CONDITION_VALUE0 at or after off and
// returns the end offset. Unlike FWP_VALUE0, its union holds only
// scalars up to UINT32 and pointers (UINT64/INT64/double are
// pointers here), so the struct is pointer-aligned and 2*ps bytes:
// type at +0, padding to pointer alignment, union slot at +ps.
func (b *structBuilder) conditionValue0(off int, typ uint32, scalar uint64) int {
	off = alignOff(off, b.ps)
	b.u32(off, typ)
	b.ptr(off+b.ps, uintptr(scalar))
	return off + 2*b.ps
}

// condition0 writes one FWPM_FILTER_CONDITION0 at off:
// GUID fieldKey, UINT32 matchType, FWP_CONDITION_VALUE0. On 64-bit
// the condition value starts at +24 (pointer alignment), not +20;
// writing it at +20 made BFE read pointer bytes as the data type
// and reject the first filter with FWP_E_INVALID_ENUMERATOR
// (0x8032001d) on a real device.
func (b *structBuilder) condition0(off int, field guid, match, typ uint32, scalar uint64) int {
	b.guidAt(off, field)
	b.u32(off+16, match)
	return b.conditionValue0(off+20, typ, scalar)
}

// condition0Size is sizeof(FWPM_FILTER_CONDITION0) for pointer size
// ps: 40 on 64-bit, 28 on 32-bit.
func condition0Size(ps int) int {
	b := &structBuilder{ps: ps}
	return b.condition0(0, guid{}, 0, 0, 0)
}

// filter0Bytes builds a FWPM_FILTER0 image. Layout (fwpmtypes.h):
// GUID filterKey; FWPM_DISPLAY_DATA0 displayData; UINT32 flags;
// GUID* providerKey; FWP_BYTE_BLOB providerData; GUID layerKey;
// GUID subLayerKey; FWP_VALUE0 weight; UINT32 numFilterConditions;
// FWPM_FILTER_CONDITION0* filterCondition; FWPM_ACTION0 action
// (UINT32 type + GUID union); union {UINT64 rawContext; GUID
// providerContextKey}; GUID* reserved; UINT64 filterId;
// FWP_VALUE0 effectiveWeight. Size 200 (64-bit) / 168 (32-bit).
// displayName, condsPtr and providerKeyPtr are raw target pointers;
// the caller keeps the objects they point at alive across the
// FwpmFilterAdd0 call.
func filter0Bytes(spec filterSpec, ps int, displayName, condsPtr, providerKeyPtr uintptr, numConds int) []byte {
	b := &structBuilder{ps: ps}
	off := 0
	b.guidAt(off, filterGUID(spec.name))
	off += 16
	// displayData: two pointers
	off = alignOff(off, ps)
	b.ptr(off, displayName)
	off += 2 * ps
	b.u32(off, fwpmFilterFlagPersistent|fwpmFilterFlagClearActionRight)
	off += 4
	off = alignOff(off, ps)
	b.ptr(off, providerKeyPtr)
	off += ps
	// providerData blob: UINT32 size + pointer
	b.u32(off, 0)
	off = alignOff(off+4, ps) + ps
	layer := layerALEAuthConnectV4GUID
	if spec.v6 {
		layer = layerALEAuthConnectV6GUID
	}
	b.guidAt(off, mustGUID(layer))
	off += 16
	b.guidAt(off, mustGUID(sublayerGUID))
	off += 16
	off = b.value0(off, fwpUint8, uint64(spec.weight))
	b.u32(off, uint32(numConds))
	off += 4
	off = alignOff(off, ps)
	if numConds > 0 {
		b.ptr(off, condsPtr)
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
	return b.buf
}

// sublayer0Bytes builds a FWPM_SUBLAYER0 image: GUID subLayerKey;
// FWPM_DISPLAY_DATA0 displayData; UINT16 flags; GUID* providerKey;
// FWP_BYTE_BLOB providerData; UINT16 weight. Size 72 (64-bit) /
// 44 (32-bit). Name/desc/provider pointers are kept alive by the
// caller across FwpmSubLayerAdd0.
func sublayer0Bytes(ps int, name, desc, providerKeyPtr uintptr) []byte {
	b := &structBuilder{ps: ps}
	b.guidAt(0, mustGUID(sublayerGUID))
	off := alignOff(16, ps)
	b.ptr(off, name)
	b.ptr(off+ps, desc)
	off += 2 * ps
	b.u16(off, fwpmSublayerFlagPersistent)
	off += 2
	off = alignOff(off, ps)
	b.ptr(off, providerKeyPtr)
	off += ps
	b.u32(off, 0) // providerData.size
	off = alignOff(off+4, ps) + ps
	b.u16(off, sublayerWeight)
	off += 2
	b.ensure(alignOff(off, ps))
	return b.buf
}
