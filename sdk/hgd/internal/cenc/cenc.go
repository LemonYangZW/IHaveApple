// Package cenc 实现纯 Go ISO-BMFF (MP4/fMP4) CENC-AES-CTR 原地解密器（ISO/IEC 23001-7）。
//
// 设计原理：
//   - 解析 moov/trak/mdia/minf/stbl 中的 stsd(encv/enca -> sinf/frma/tenc)、stsz/stsc/stco/co64 及 senc 或 saio+saiz；
//   - 同时支持分段 MP4（moof/traf 中的 tfhd/trun/senc/saio/saiz）；
//   - 使用 Go 标准库 crypto/aes + crypto/cipher（x64 自动启用硬件 AES-NI）就地解密 mdat 样本；
//   - 将 encv/enca 还原为 frma 里的原始 4CC（如 hvc1/mp4a），并将 sinf/senc/saio/saiz 原地改写为等长 free box，
//     保持文件内所有偏移量（stco/co64/trun）完全不变，零重封装、零外部进程依赖。
package cenc

import (
	"crypto/aes"
	"crypto/cipher"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"fmt"
	"os"
)

type boxHeader struct {
	typ        string
	start      int64 // box 起始偏移
	headerSize int64 // 8 或 16
	size       int64 // 含 header 的总长度
}

func (b boxHeader) dataStart() int64 { return b.start + b.headerSize }
func (b boxHeader) end() int64       { return b.start + b.size }

type trackCrypto struct {
	trackID       uint32
	isEncrypted   bool
	origFormat    string
	defaultIVSize int
	defaultConstIV []byte
	sampleSizes   []uint32
	sampleOffsets []int64
	sencEntries   []sampleEnc
	saioOffsets   []int64
	saizDefault   byte
	saizSizes     []byte
}

type subsample struct {
	clear     uint32
	protected uint32
}

type sampleEnc struct {
	iv         []byte
	subsamples []subsample
}

// DecryptFile 就地解密 MP4 文件（keyHex 为 32 位十六进制 AES-128 密钥）。
func DecryptFile(path string, keyHex string) error {
	data, err := os.ReadFile(path)
	if err != nil {
		return err
	}
	if err := DecryptBytes(data, keyHex); err != nil {
		return err
	}
	return os.WriteFile(path, data, 0o644)
}

// DecryptBytes 就地解密 MP4 字节切片（带 panic 隔离，损坏流绝不导致守护进程崩溃）。
func DecryptBytes(buf []byte, keyHex string) (retErr error) {
	defer func() {
		if r := recover(); r != nil {
			retErr = fmt.Errorf("cenc panic recovered: %v", r)
		}
	}()
	key, err := hex.DecodeString(keyHex)
	if err != nil || len(key) != 16 {
		return fmt.Errorf("invalid AES-128 key hex (len=%d): %w", len(key), err)
	}
	block, err := aes.NewCipher(key)
	if err != nil {
		return err
	}

	tracks := map[uint32]*trackCrypto{}
	var trackOrder []*trackCrypto
	var moofBoxes []boxHeader

	// 第一遍：扫描顶层 box，解析 moov，收集 moof
	var pos int64
	total := int64(len(buf))
	for pos+8 <= total {
		bh, err := readBoxHeader(buf, pos, total)
		if err != nil {
			return err
		}
		switch bh.typ {
		case "moov":
			if err := parseMoov(buf, bh, tracks, &trackOrder); err != nil {
				return fmt.Errorf("parse moov: %w", err)
			}
		case "moof":
			moofBoxes = append(moofBoxes, bh)
		}
		pos = bh.end()
	}

	if len(trackOrder) == 0 {
		return errors.New("cenc: no tracks found in moov")
	}

	// 解密非分段 MP4（moov 中直接包含 stbl 样本与加密表）
	for _, tc := range trackOrder {
		if !tc.isEncrypted {
			continue
		}
		if len(tc.sampleOffsets) == 0 {
			continue
		}
		entries := tc.sencEntries
		if len(entries) == 0 && len(tc.saioOffsets) > 0 {
			entries, err = parseAuxInfo(buf, tc.saioOffsets[0], tc.defaultIVSize, len(tc.sampleOffsets), tc.saizDefault, tc.saizSizes)
			if err != nil {
				return fmt.Errorf("track %d parse saio/saiz: %w", tc.trackID, err)
			}
		}
		if len(entries) == 0 && tc.defaultIVSize == 0 && len(tc.defaultConstIV) > 0 {
			entries = make([]sampleEnc, len(tc.sampleOffsets))
			for i := range entries {
				entries[i] = sampleEnc{iv: tc.defaultConstIV}
			}
		}
		if err := decryptSamples(buf, block, tc.sampleOffsets, tc.sampleSizes, entries); err != nil {
			return fmt.Errorf("track %d decrypt samples: %w", tc.trackID, err)
		}
	}

	// 解密分段 MP4（moof + mdat）
	for _, moof := range moofBoxes {
		if err := decryptMoof(buf, block, moof, tracks); err != nil {
			return fmt.Errorf("decrypt moof @%d: %w", moof.start, err)
		}
	}

	return nil
}

func readBoxHeader(buf []byte, pos, limit int64) (boxHeader, error) {
	if pos+8 > limit {
		return boxHeader{}, fmt.Errorf("truncated box header at %d", pos)
	}
	size32 := binary.BigEndian.Uint32(buf[pos : pos+4])
	typ := string(buf[pos+4 : pos+8])
	headerSize := int64(8)
	size := int64(size32)

	if size == 1 {
		if pos+16 > limit {
			return boxHeader{}, fmt.Errorf("truncated 64-bit box header %q at %d", typ, pos)
		}
		size = int64(binary.BigEndian.Uint64(buf[pos+8 : pos+16]))
		headerSize = 16
	} else if size == 0 {
		size = limit - pos
	}

	if size < headerSize || pos+size > limit {
		return boxHeader{}, fmt.Errorf("invalid box %q size=%d at %d (limit=%d)", typ, size, pos, limit)
	}
	return boxHeader{typ: typ, start: pos, headerSize: headerSize, size: size}, nil
}

func parseMoov(buf []byte, moov boxHeader, tracks map[uint32]*trackCrypto, order *[]*trackCrypto) error {
	pos := moov.dataStart()
	for pos+8 <= moov.end() {
		bh, err := readBoxHeader(buf, pos, moov.end())
		if err != nil {
			return err
		}
		if bh.typ == "trak" {
			tc := &trackCrypto{defaultIVSize: 8}
			if err := parseTrak(buf, bh, tc); err != nil {
				return err
			}
			if tc.trackID != 0 {
				tracks[tc.trackID] = tc
			}
			*order = append(*order, tc)
		} else if bh.typ == "pssh" {
			neutralizeBox(buf, bh)
		}
		pos = bh.end()
	}
	return nil
}

func parseTrak(buf []byte, trak boxHeader, tc *trackCrypto) error {
	pos := trak.dataStart()
	for pos+8 <= trak.end() {
		bh, err := readBoxHeader(buf, pos, trak.end())
		if err != nil {
			return err
		}
		switch bh.typ {
		case "tkhd":
			tc.trackID = parseTkhdTrackID(buf, bh)
		case "mdia":
			if err := parseMdia(buf, bh, tc); err != nil {
				return err
			}
		}
		pos = bh.end()
	}
	return nil
}

func parseTkhdTrackID(buf []byte, tkhd boxHeader) uint32 {
	d := tkhd.dataStart()
	if d+4 > tkhd.end() {
		return 0
	}
	ver := buf[d]
	if ver == 1 {
		if d+24 <= tkhd.end() {
			return binary.BigEndian.Uint32(buf[d+20 : d+24])
		}
	} else {
		if d+16 <= tkhd.end() {
			return binary.BigEndian.Uint32(buf[d+12 : d+16])
		}
	}
	return 0
}

func parseMdia(buf []byte, mdia boxHeader, tc *trackCrypto) error {
	pos := mdia.dataStart()
	for pos+8 <= mdia.end() {
		bh, err := readBoxHeader(buf, pos, mdia.end())
		if err != nil {
			return err
		}
		if bh.typ == "minf" {
			if err := parseMinf(buf, bh, tc); err != nil {
				return err
			}
		}
		pos = bh.end()
	}
	return nil
}

func parseMinf(buf []byte, minf boxHeader, tc *trackCrypto) error {
	pos := minf.dataStart()
	for pos+8 <= minf.end() {
		bh, err := readBoxHeader(buf, pos, minf.end())
		if err != nil {
			return err
		}
		if bh.typ == "stbl" {
			if err := parseStbl(buf, bh, tc); err != nil {
				return err
			}
		}
		pos = bh.end()
	}
	return nil
}

type stscEntry struct {
	firstChunk      uint32
	samplesPerChunk uint32
}

func parseStbl(buf []byte, stbl boxHeader, tc *trackCrypto) error {
	var stsc []stscEntry
	var chunkOffsets []int64
	var sencBox *boxHeader

	pos := stbl.dataStart()
	for pos+8 <= stbl.end() {
		bh, err := readBoxHeader(buf, pos, stbl.end())
		if err != nil {
			return err
		}
		switch bh.typ {
		case "stsd":
			if err := parseAndPatchStsd(buf, bh, tc); err != nil {
				return err
			}
		case "stsz":
			tc.sampleSizes = parseStsz(buf, bh)
		case "stsc":
			stsc = parseStsc(buf, bh)
		case "stco":
			chunkOffsets = parseStco(buf, bh)
		case "co64":
			chunkOffsets = parseCo64(buf, bh)
		case "senc":
			cp := bh
			sencBox = &cp
		case "saio":
			if offs, ok := parseSaio(buf, bh); ok {
				tc.saioOffsets = offs
				neutralizeBox(buf, bh)
			}
		case "saiz":
			if defSz, sizes, ok := parseSaiz(buf, bh); ok {
				tc.saizDefault = defSz
				tc.saizSizes = sizes
				neutralizeBox(buf, bh)
			}
		}
		pos = bh.end()
	}

	if sencBox != nil {
		entries, err := parseSenc(buf, *sencBox, tc.defaultIVSize)
		if err != nil {
			return err
		}
		tc.sencEntries = entries
		neutralizeBox(buf, *sencBox)
	}

	if len(tc.sampleSizes) > 0 && len(chunkOffsets) > 0 && len(stsc) > 0 {
		tc.sampleOffsets = computeSampleOffsets(tc.sampleSizes, stsc, chunkOffsets)
	}
	return nil
}

func parseAndPatchStsd(buf []byte, stsd boxHeader, tc *trackCrypto) error {
	d := stsd.dataStart()
	if d+8 > stsd.end() {
		return nil
	}
	entryCount := binary.BigEndian.Uint32(buf[d+4 : d+8])
	pos := d + 8
	for i := uint32(0); i < entryCount && pos+8 <= stsd.end(); i++ {
		entry, err := readBoxHeader(buf, pos, stsd.end())
		if err != nil {
			return err
		}
		var childOffset int64
		switch entry.typ {
		case "encv":
			childOffset = 78 // VisualSampleEntry 固定负载
		case "enca":
			childOffset = 28 // AudioSampleEntry 固定负载
		}
		if childOffset > 0 && entry.dataStart()+childOffset <= entry.end() {
			cpos := entry.dataStart() + childOffset
			for cpos+8 <= entry.end() {
				cb, err := readBoxHeader(buf, cpos, entry.end())
				if err != nil {
					break
				}
				if cb.typ == "sinf" {
					origFmt, ivSize, constIV := parseSinf(buf, cb)
					if origFmt != "" {
						tc.isEncrypted = true
						tc.origFormat = origFmt
						if ivSize >= 0 {
							tc.defaultIVSize = ivSize
						}
						tc.defaultConstIV = constIV
						// 原地把 encv/enca 改回原始 4CC，并把 sinf 变为等长 free box
						copy(buf[entry.start+4:entry.start+8], origFmt)
						neutralizeBox(buf, cb)
					}
				}
				cpos = cb.end()
			}
		}
		pos = entry.end()
	}
	return nil
}

func parseSinf(buf []byte, sinf boxHeader) (origFmt string, ivSize int, constIV []byte) {
	ivSize = -1
	pos := sinf.dataStart()
	for pos+8 <= sinf.end() {
		bh, err := readBoxHeader(buf, pos, sinf.end())
		if err != nil {
			break
		}
		switch bh.typ {
		case "frma":
			if bh.dataStart()+4 <= bh.end() {
				origFmt = string(buf[bh.dataStart() : bh.dataStart()+4])
			}
		case "schi":
			spos := bh.dataStart()
			for spos+8 <= bh.end() {
				sb, err := readBoxHeader(buf, spos, bh.end())
				if err != nil {
					break
				}
				if sb.typ == "tenc" {
					d := sb.dataStart()
					if d+24 <= sb.end() {
						ivSize = int(buf[d+7])
						if ivSize == 0 && d+25 <= sb.end() {
							civLen := int(buf[d+24])
							if d+25+int64(civLen) <= sb.end() {
								constIV = append([]byte(nil), buf[d+25:d+25+int64(civLen)]...)
							}
						}
					}
				}
				spos = sb.end()
			}
		}
		pos = bh.end()
	}
	return
}

func parseStsz(buf []byte, stsz boxHeader) []uint32 {
	d := stsz.dataStart()
	if d+12 > stsz.end() {
		return nil
	}
	uniform := binary.BigEndian.Uint32(buf[d+4 : d+8])
	count := binary.BigEndian.Uint32(buf[d+8 : d+12])
	sizes := make([]uint32, count)
	if uniform > 0 {
		for i := range sizes {
			sizes[i] = uniform
		}
		return sizes
	}
	off := d + 12
	for i := uint32(0); i < count && off+4 <= stsz.end(); i++ {
		sizes[i] = binary.BigEndian.Uint32(buf[off : off+4])
		off += 4
	}
	return sizes
}

func parseStsc(buf []byte, stsc boxHeader) []stscEntry {
	d := stsc.dataStart()
	if d+8 > stsc.end() {
		return nil
	}
	count := binary.BigEndian.Uint32(buf[d+4 : d+8])
	out := make([]stscEntry, 0, count)
	off := d + 8
	for i := uint32(0); i < count && off+12 <= stsc.end(); i++ {
		out = append(out, stscEntry{
			firstChunk:      binary.BigEndian.Uint32(buf[off : off+4]),
			samplesPerChunk: binary.BigEndian.Uint32(buf[off+4 : off+8]),
		})
		off += 12
	}
	return out
}

func parseStco(buf []byte, stco boxHeader) []int64 {
	d := stco.dataStart()
	if d+8 > stco.end() {
		return nil
	}
	count := binary.BigEndian.Uint32(buf[d+4 : d+8])
	out := make([]int64, 0, count)
	off := d + 8
	for i := uint32(0); i < count && off+4 <= stco.end(); i++ {
		out = append(out, int64(binary.BigEndian.Uint32(buf[off:off+4])))
		off += 4
	}
	return out
}

func parseCo64(buf []byte, co64 boxHeader) []int64 {
	d := co64.dataStart()
	if d+8 > co64.end() {
		return nil
	}
	count := binary.BigEndian.Uint32(buf[d+4 : d+8])
	out := make([]int64, 0, count)
	off := d + 8
	for i := uint32(0); i < count && off+8 <= co64.end(); i++ {
		out = append(out, int64(binary.BigEndian.Uint64(buf[off:off+8])))
		off += 8
	}
	return out
}

func computeSampleOffsets(sizes []uint32, stsc []stscEntry, chunkOffsets []int64) []int64 {
	offsets := make([]int64, 0, len(sizes))
	sampleIdx := 0
	for chunkIdx := 0; chunkIdx < len(chunkOffsets) && sampleIdx < len(sizes); chunkIdx++ {
		chunkNum := uint32(chunkIdx + 1)
		spc := stsc[0].samplesPerChunk
		for i := len(stsc) - 1; i >= 0; i-- {
			if chunkNum >= stsc[i].firstChunk {
				spc = stsc[i].samplesPerChunk
				break
			}
		}
		curOff := chunkOffsets[chunkIdx]
		for k := uint32(0); k < spc && sampleIdx < len(sizes); k++ {
			offsets = append(offsets, curOff)
			curOff += int64(sizes[sampleIdx])
			sampleIdx++
		}
	}
	return offsets
}

func parseSenc(buf []byte, senc boxHeader, ivSize int) ([]sampleEnc, error) {
	d := senc.dataStart()
	if d+8 > senc.end() {
		return nil, errors.New("truncated senc")
	}
	flags := uint32(buf[d+1])<<16 | uint32(buf[d+2])<<8 | uint32(buf[d+3])
	hasSubsamples := (flags & 0x02) != 0
	count := int(binary.BigEndian.Uint32(buf[d+4 : d+8]))
	entries := make([]sampleEnc, 0, count)

	off := d + 8
	for i := 0; i < count; i++ {
		if off+int64(ivSize) > senc.end() {
			return nil, fmt.Errorf("senc truncated at sample %d", i)
		}
		iv := append([]byte(nil), buf[off:off+int64(ivSize)]...)
		off += int64(ivSize)

		var subs []subsample
		if hasSubsamples {
			if off+2 > senc.end() {
				return nil, fmt.Errorf("senc subsample_count truncated at sample %d", i)
			}
			sc := int(binary.BigEndian.Uint16(buf[off : off+2]))
			off += 2
			subs = make([]subsample, 0, sc)
			for j := 0; j < sc; j++ {
				if off+6 > senc.end() {
					return nil, fmt.Errorf("senc subsample entry truncated at sample %d", i)
				}
				cl := uint32(binary.BigEndian.Uint16(buf[off : off+2]))
				pr := binary.BigEndian.Uint32(buf[off+2 : off+6])
				off += 6
				subs = append(subs, subsample{clear: cl, protected: pr})
			}
		}
		entries = append(entries, sampleEnc{iv: iv, subsamples: subs})
	}
	return entries, nil
}

func parseSaio(buf []byte, saio boxHeader) ([]int64, bool) {
	d := saio.dataStart()
	if d+8 > saio.end() {
		return nil, false
	}
	ver := buf[d]
	flags := uint32(buf[d+1])<<16 | uint32(buf[d+2])<<8 | uint32(buf[d+3])
	off := d + 4
	if (flags & 1) != 0 {
		if off+8 > saio.end() {
			return nil, false
		}
		auxType := string(buf[off : off+4])
		if auxType != "cenc" && auxType != "\x00\x00\x00\x00" {
			return nil, false
		}
		off += 8
	}
	if off+4 > saio.end() {
		return nil, false
	}
	count := int(binary.BigEndian.Uint32(buf[off : off+4]))
	off += 4
	out := make([]int64, 0, count)
	for i := 0; i < count; i++ {
		if ver == 0 {
			if off+4 > saio.end() {
				break
			}
			out = append(out, int64(binary.BigEndian.Uint32(buf[off:off+4])))
			off += 4
		} else {
			if off+8 > saio.end() {
				break
			}
			out = append(out, int64(binary.BigEndian.Uint64(buf[off:off+8])))
			off += 8
		}
	}
	return out, len(out) > 0
}

func parseSaiz(buf []byte, saiz boxHeader) (byte, []byte, bool) {
	d := saiz.dataStart()
	if d+9 > saiz.end() {
		return 0, nil, false
	}
	flags := uint32(buf[d+1])<<16 | uint32(buf[d+2])<<8 | uint32(buf[d+3])
	off := d + 4
	if (flags & 1) != 0 {
		if off+8 > saiz.end() {
			return 0, nil, false
		}
		auxType := string(buf[off : off+4])
		if auxType != "cenc" && auxType != "\x00\x00\x00\x00" {
			return 0, nil, false
		}
		off += 8
	}
	if off+5 > saiz.end() {
		return 0, nil, false
	}
	defSize := buf[off]
	count := int(binary.BigEndian.Uint32(buf[off+1 : off+5]))
	off += 5
	if defSize != 0 {
		return defSize, nil, true
	}
	if off+int64(count) > saiz.end() {
		return 0, nil, false
	}
	sizes := append([]byte(nil), buf[off:off+int64(count)]...)
	return 0, sizes, true
}

func parseAuxInfo(buf []byte, startOff int64, ivSize int, sampleCount int, defSize byte, sizes []byte) ([]sampleEnc, error) {
	off := startOff
	limit := int64(len(buf))
	out := make([]sampleEnc, 0, sampleCount)
	for i := 0; i < sampleCount; i++ {
		sz := int(defSize)
		if defSize == 0 && i < len(sizes) {
			sz = int(sizes[i])
		}
		if sz == 0 {
			out = append(out, sampleEnc{})
			continue
		}
		if off+int64(sz) > limit || sz < ivSize {
			return nil, fmt.Errorf("aux info out of bounds at sample %d (off=%d sz=%d)", i, off, sz)
		}
		entryEnd := off + int64(sz)
		iv := append([]byte(nil), buf[off:off+int64(ivSize)]...)
		cur := off + int64(ivSize)
		var subs []subsample
		if cur+2 <= entryEnd {
			sc := int(binary.BigEndian.Uint16(buf[cur : cur+2]))
			cur += 2
			subs = make([]subsample, 0, sc)
			for j := 0; j < sc && cur+6 <= entryEnd; j++ {
				cl := uint32(binary.BigEndian.Uint16(buf[cur : cur+2]))
				pr := binary.BigEndian.Uint32(buf[cur+2 : cur+6])
				cur += 6
				subs = append(subs, subsample{clear: cl, protected: pr})
			}
		}
		out = append(out, sampleEnc{iv: iv, subsamples: subs})
		off = entryEnd
	}
	return out, nil
}

func decryptMoof(buf []byte, block cipher.Block, moof boxHeader, tracks map[uint32]*trackCrypto) error {
	pos := moof.dataStart()
	for pos+8 <= moof.end() {
		bh, err := readBoxHeader(buf, pos, moof.end())
		if err != nil {
			return err
		}
		if bh.typ == "traf" {
			if err := decryptTraf(buf, block, moof.start, bh, tracks); err != nil {
				return err
			}
		}
		pos = bh.end()
	}
	return nil
}

func decryptTraf(buf []byte, block cipher.Block, moofStart int64, traf boxHeader, tracks map[uint32]*trackCrypto) error {
	var trackID uint32
	baseDataOffset := moofStart
	var defSampleSize uint32
	var sampleOffsets []int64
	var sampleSizes []uint32
	var sencBox *boxHeader
	var saioOffs []int64
	var saizDef byte
	var saizSizes []byte

	pos := traf.dataStart()
	for pos+8 <= traf.end() {
		bh, err := readBoxHeader(buf, pos, traf.end())
		if err != nil {
			return err
		}
		switch bh.typ {
		case "tfhd":
			d := bh.dataStart()
			if d+8 <= bh.end() {
				flags := uint32(buf[d+1])<<16 | uint32(buf[d+2])<<8 | uint32(buf[d+3])
				trackID = binary.BigEndian.Uint32(buf[d+4 : d+8])
				off := d + 8
				if (flags & 0x01) != 0 && off+8 <= bh.end() {
					baseDataOffset = int64(binary.BigEndian.Uint64(buf[off : off+8]))
					off += 8
				}
				if (flags & 0x02) != 0 {
					off += 4
				}
				if (flags & 0x08) != 0 {
					off += 4
				}
				if (flags & 0x10) != 0 && off+4 <= bh.end() {
					defSampleSize = binary.BigEndian.Uint32(buf[off : off+4])
				}
			}
		case "trun":
			offs, szs := parseTrun(buf, bh, baseDataOffset, defSampleSize)
			sampleOffsets = append(sampleOffsets, offs...)
			sampleSizes = append(sampleSizes, szs...)
		case "senc":
			cp := bh
			sencBox = &cp
		case "saio":
			if offs, ok := parseSaio(buf, bh); ok {
				saioOffs = offs
				neutralizeBox(buf, bh)
			}
		case "saiz":
			if defSz, szs, ok := parseSaiz(buf, bh); ok {
				saizDef = defSz
				saizSizes = szs
				neutralizeBox(buf, bh)
			}
		}
		pos = bh.end()
	}

	tc := tracks[trackID]
	if tc == nil || !tc.isEncrypted {
		return nil
	}

	var entries []sampleEnc
	var err error
	if sencBox != nil {
		entries, err = parseSenc(buf, *sencBox, tc.defaultIVSize)
		if err != nil {
			return err
		}
		neutralizeBox(buf, *sencBox)
	} else if len(saioOffs) > 0 {
		entries, err = parseAuxInfo(buf, baseDataOffset+saioOffs[0], tc.defaultIVSize, len(sampleOffsets), saizDef, saizSizes)
		if err != nil {
			return err
		}
	}

	return decryptSamples(buf, block, sampleOffsets, sampleSizes, entries)
}

func parseTrun(buf []byte, trun boxHeader, baseOffset int64, defSize uint32) ([]int64, []uint32) {
	d := trun.dataStart()
	if d+8 > trun.end() {
		return nil, nil
	}
	flags := uint32(buf[d+1])<<16 | uint32(buf[d+2])<<8 | uint32(buf[d+3])
	count := int(binary.BigEndian.Uint32(buf[d+4 : d+8]))
	off := d + 8
	curData := baseOffset
	if (flags & 0x01) != 0 && off+4 <= trun.end() {
		curData = baseOffset + int64(int32(binary.BigEndian.Uint32(buf[off:off+4])))
		off += 4
	}
	if (flags & 0x04) != 0 {
		off += 4
	}

	offsets := make([]int64, 0, count)
	sizes := make([]uint32, 0, count)
	for i := 0; i < count; i++ {
		if (flags & 0x100) != 0 {
			off += 4
		}
		sz := defSize
		if (flags & 0x200) != 0 && off+4 <= trun.end() {
			sz = binary.BigEndian.Uint32(buf[off : off+4])
			off += 4
		}
		if (flags & 0x400) != 0 {
			off += 4
		}
		if (flags & 0x800) != 0 {
			off += 4
		}
		offsets = append(offsets, curData)
		sizes = append(sizes, sz)
		curData += int64(sz)
	}
	return offsets, sizes
}

func decryptSamples(buf []byte, block cipher.Block, offsets []int64, sizes []uint32, entries []sampleEnc) error {
	n := len(offsets)
	if len(sizes) < n {
		n = len(sizes)
	}
	if len(entries) < n {
		n = len(entries)
	}
	total := int64(len(buf))

	for i := 0; i < n; i++ {
		ent := entries[i]
		if len(ent.iv) == 0 {
			continue
		}
		start := offsets[i]
		sz := int64(sizes[i])
		if start < 0 || start+sz > total {
			return fmt.Errorf("sample %d out of bounds (%d+%d > %d)", i, start, sz, total)
		}

		var iv16 [16]byte
		copy(iv16[:], ent.iv)
		stream := cipher.NewCTR(block, iv16[:])
		sample := buf[start : start+sz]

		if len(ent.subsamples) == 0 {
			stream.XORKeyStream(sample, sample)
			continue
		}

		var cur int64
		for _, sub := range ent.subsamples {
			cur += int64(sub.clear)
			if cur+int64(sub.protected) > sz {
				return fmt.Errorf("sample %d subsample overflow", i)
			}
			if sub.protected > 0 {
				seg := sample[cur : cur+int64(sub.protected)]
				stream.XORKeyStream(seg, seg)
				cur += int64(sub.protected)
			}
		}
	}
	return nil
}

// neutralizeBox 将加密元数据 box 原地改为等长 free box，保持所有下游偏移量不变。
func neutralizeBox(buf []byte, bh boxHeader) {
	copy(buf[bh.start+4:bh.start+8], "free")
	for i := bh.dataStart(); i < bh.end(); i++ {
		buf[i] = 0
	}
}
