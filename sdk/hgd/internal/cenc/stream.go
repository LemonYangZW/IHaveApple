package cenc

import (
	"crypto/aes"
	"crypto/cipher"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"os"
)

// DecryptFile 流式原地解密 MP4 文件（keyHex 为 32 位十六进制 AES-128 密钥）。
// 仅将体积很小的 moov / moof 元数据盒读入内存，逐个样本复用小缓冲区 ReadAt/WriteAt 原地 AES-NI 解密，
// 避免 os.ReadFile 整文件载入内存导致的峰值内存尖峰（大文件也能把 ohgd 内存稳在 ~15-20 MB）。
func DecryptFile(path string, keyHex string) (retErr error) {
	defer func() {
		if r := recover(); r != nil {
			retErr = fmt.Errorf("cenc stream panic recovered: %v", r)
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

	f, err := os.OpenFile(path, os.O_RDWR, 0)
	if err != nil {
		return err
	}
	defer f.Close()

	fi, err := f.Stat()
	if err != nil {
		return err
	}
	total := fi.Size()

	tracks := map[uint32]*trackCrypto{}
	var trackOrder []*trackCrypto
	var moofBoxes []boxHeader

	// 第一遍：仅按 16 字节步进扫描顶层 box，按需读取 moov 元数据
	var pos int64
	for pos+8 <= total {
		bh, err := readBoxHeaderFile(f, pos, total)
		if err != nil {
			return err
		}
		switch bh.typ {
		case "moov":
			if bh.size > 64*1024*1024 {
				return fmt.Errorf("moov box unexpectedly large: %d", bh.size)
			}
			moovBuf := make([]byte, bh.size)
			if _, err := io.ReadFull(io.NewSectionReader(f, bh.start, bh.size), moovBuf); err != nil {
				return fmt.Errorf("read moov: %w", err)
			}
			relMoov := boxHeader{typ: bh.typ, start: 0, headerSize: bh.headerSize, size: bh.size}
			if err := parseMoov(moovBuf, relMoov, tracks, &trackOrder); err != nil {
				return fmt.Errorf("parse moov: %w", err)
			}
			if _, err := f.WriteAt(moovBuf, bh.start); err != nil {
				return fmt.Errorf("write patched moov: %w", err)
			}
		case "moof":
			moofBoxes = append(moofBoxes, bh)
		}
		pos = bh.end()
	}

	if len(trackOrder) == 0 {
		return errors.New("cenc: no tracks found in moov")
	}

	// 复用单帧缓冲区（避免高频 GC）
	var scratch []byte

	// 解密非分段 MP4 样本
	for _, tc := range trackOrder {
		if !tc.isEncrypted || len(tc.sampleOffsets) == 0 {
			continue
		}
		entries := tc.sencEntries
		if len(entries) == 0 && len(tc.saioOffsets) > 0 {
			entries, err = parseAuxInfoFile(f, total, tc.saioOffsets[0], tc.defaultIVSize, len(tc.sampleOffsets), tc.saizDefault, tc.saizSizes)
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
		scratch, err = decryptSamplesFile(f, total, block, tc.sampleOffsets, tc.sampleSizes, entries, scratch)
		if err != nil {
			return fmt.Errorf("track %d decrypt samples: %w", tc.trackID, err)
		}
	}

	// 解密分段 MP4（moof + mdat）
	for _, moof := range moofBoxes {
		if moof.size > 16*1024*1024 {
			return fmt.Errorf("moof box unexpectedly large: %d", moof.size)
		}
		moofBuf := make([]byte, moof.size)
		if _, err := io.ReadFull(io.NewSectionReader(f, moof.start, moof.size), moofBuf); err != nil {
			return fmt.Errorf("read moof @%d: %w", moof.start, err)
		}
		scratch, err = decryptMoofFile(f, total, block, moof.start, moofBuf, moof.headerSize, tracks, scratch)
		if err != nil {
			return fmt.Errorf("decrypt moof @%d: %w", moof.start, err)
		}
		if _, err := f.WriteAt(moofBuf, moof.start); err != nil {
			return fmt.Errorf("write patched moof @%d: %w", moof.start, err)
		}
	}

	return nil
}

func readBoxHeaderFile(r io.ReaderAt, pos, limit int64) (boxHeader, error) {
	var hdr [16]byte
	toRead := int64(16)
	if pos+toRead > limit {
		toRead = limit - pos
	}
	if toRead < 8 {
		return boxHeader{}, fmt.Errorf("truncated box header at %d", pos)
	}
	if _, err := r.ReadAt(hdr[:toRead], pos); err != nil && !errors.Is(err, io.EOF) {
		return boxHeader{}, err
	}
	size32 := binary.BigEndian.Uint32(hdr[0:4])
	typ := string(hdr[4:8])
	headerSize := int64(8)
	size := int64(size32)

	if size == 1 {
		if toRead < 16 {
			return boxHeader{}, fmt.Errorf("truncated 64-bit box header %q at %d", typ, pos)
		}
		size = int64(binary.BigEndian.Uint64(hdr[8:16]))
		headerSize = 16
	} else if size == 0 {
		size = limit - pos
	}

	if size < headerSize || pos+size > limit {
		return boxHeader{}, fmt.Errorf("invalid box %q size=%d at %d (limit=%d)", typ, size, pos, limit)
	}
	return boxHeader{typ: typ, start: pos, headerSize: headerSize, size: size}, nil
}

func parseAuxInfoFile(r io.ReaderAt, fileLimit, startOff int64, ivSize, sampleCount int, defSize byte, sizes []byte) ([]sampleEnc, error) {
	var totalBytes int64
	for i := 0; i < sampleCount; i++ {
		if defSize != 0 {
			totalBytes += int64(defSize)
		} else if i < len(sizes) {
			totalBytes += int64(sizes[i])
		}
	}
	if totalBytes <= 0 {
		return nil, nil
	}
	if startOff < 0 || startOff+totalBytes > fileLimit {
		return nil, fmt.Errorf("aux info region out of bounds (%d+%d > %d)", startOff, totalBytes, fileLimit)
	}
	auxBuf := make([]byte, totalBytes)
	if _, err := io.ReadFull(io.NewSectionReader(r, startOff, totalBytes), auxBuf); err != nil {
		return nil, err
	}
	return parseAuxInfo(auxBuf, 0, ivSize, sampleCount, defSize, sizes)
}

func decryptMoofFile(f *os.File, fileLimit int64, block cipher.Block, moofFileStart int64, moofBuf []byte, moofHeaderSize int64, tracks map[uint32]*trackCrypto, scratch []byte) ([]byte, error) {
	moofLen := int64(len(moofBuf))
	pos := moofHeaderSize
	for pos+8 <= moofLen {
		bh, err := readBoxHeader(moofBuf, pos, moofLen)
		if err != nil {
			return scratch, err
		}
		if bh.typ == "traf" {
			scratch, err = decryptTrafFile(f, fileLimit, block, moofFileStart, moofBuf, bh, tracks, scratch)
			if err != nil {
				return scratch, err
			}
		}
		pos = bh.end()
	}
	return scratch, nil
}

func decryptTrafFile(f *os.File, fileLimit int64, block cipher.Block, moofFileStart int64, moofBuf []byte, traf boxHeader, tracks map[uint32]*trackCrypto, scratch []byte) ([]byte, error) {
	var trackID uint32
	baseDataOffset := moofFileStart
	var defSampleSize uint32
	var sampleOffsets []int64
	var sampleSizes []uint32
	var sencBox *boxHeader
	var saioOffs []int64
	var saizDef byte
	var saizSizes []byte

	pos := traf.dataStart()
	for pos+8 <= traf.end() {
		bh, err := readBoxHeader(moofBuf, pos, traf.end())
		if err != nil {
			return scratch, err
		}
		switch bh.typ {
		case "tfhd":
			d := bh.dataStart()
			if d+8 <= bh.end() {
				flags := uint32(moofBuf[d+1])<<16 | uint32(moofBuf[d+2])<<8 | uint32(moofBuf[d+3])
				trackID = binary.BigEndian.Uint32(moofBuf[d+4 : d+8])
				off := d + 8
				if (flags & 0x01) != 0 && off+8 <= bh.end() {
					baseDataOffset = int64(binary.BigEndian.Uint64(moofBuf[off : off+8]))
					off += 8
				}
				if (flags & 0x02) != 0 {
					off += 4
				}
				if (flags & 0x08) != 0 {
					off += 4
				}
				if (flags & 0x10) != 0 && off+4 <= bh.end() {
					defSampleSize = binary.BigEndian.Uint32(moofBuf[off : off+4])
				}
			}
		case "trun":
			offs, szs := parseTrun(moofBuf, bh, baseDataOffset, defSampleSize)
			sampleOffsets = append(sampleOffsets, offs...)
			sampleSizes = append(sampleSizes, szs...)
		case "senc":
			cp := bh
			sencBox = &cp
		case "saio":
			if offs, ok := parseSaio(moofBuf, bh); ok {
				saioOffs = offs
				neutralizeBox(moofBuf, bh)
			}
		case "saiz":
			if defSz, szs, ok := parseSaiz(moofBuf, bh); ok {
				saizDef = defSz
				saizSizes = szs
				neutralizeBox(moofBuf, bh)
			}
		}
		pos = bh.end()
	}

	tc := tracks[trackID]
	if tc == nil || !tc.isEncrypted {
		return scratch, nil
	}

	var entries []sampleEnc
	var err error
	if sencBox != nil {
		entries, err = parseSenc(moofBuf, *sencBox, tc.defaultIVSize)
		if err != nil {
			return scratch, err
		}
		neutralizeBox(moofBuf, *sencBox)
	} else if len(saioOffs) > 0 {
		entries, err = parseAuxInfoFile(f, fileLimit, baseDataOffset+saioOffs[0], tc.defaultIVSize, len(sampleOffsets), saizDef, saizSizes)
		if err != nil {
			return scratch, err
		}
	}

	return decryptSamplesFile(f, fileLimit, block, sampleOffsets, sampleSizes, entries, scratch)
}

func decryptSamplesFile(f *os.File, fileLimit int64, block cipher.Block, offsets []int64, sizes []uint32, entries []sampleEnc, scratch []byte) ([]byte, error) {
	n := len(offsets)
	if len(sizes) < n {
		n = len(sizes)
	}
	if len(entries) < n {
		n = len(entries)
	}

	for i := 0; i < n; i++ {
		ent := entries[i]
		if len(ent.iv) == 0 {
			continue
		}
		start := offsets[i]
		sz := int64(sizes[i])
		if sz == 0 {
			continue
		}
		if start < 0 || start+sz > fileLimit {
			return scratch, fmt.Errorf("sample %d out of bounds (%d+%d > %d)", i, start, sz, fileLimit)
		}

		if int64(cap(scratch)) < sz {
			scratch = make([]byte, sz)
		}
		sample := scratch[:sz]
		if _, err := io.ReadFull(io.NewSectionReader(f, start, sz), sample); err != nil {
			return scratch, fmt.Errorf("read sample %d: %w", i, err)
		}

		var iv16 [16]byte
		copy(iv16[:], ent.iv)
		stream := cipher.NewCTR(block, iv16[:])

		if len(ent.subsamples) == 0 {
			stream.XORKeyStream(sample, sample)
		} else {
			var cur int64
			for _, sub := range ent.subsamples {
				cur += int64(sub.clear)
				if cur+int64(sub.protected) > sz {
					return scratch, fmt.Errorf("sample %d subsample overflow", i)
				}
				if sub.protected > 0 {
					seg := sample[cur : cur+int64(sub.protected)]
					stream.XORKeyStream(seg, seg)
					cur += int64(sub.protected)
				}
			}
		}

		if _, err := f.WriteAt(sample, start); err != nil {
			return scratch, fmt.Errorf("write sample %d: %w", i, err)
		}
	}
	return scratch, nil
}
