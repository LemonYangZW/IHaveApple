package cenc

import (
	"crypto/aes"
	"crypto/cipher"
	"encoding/hex"
	"errors"
	"fmt"
	"sort"
)

// ErrViewUnsupported 表示这份 MP4 没法只靠 moov 做「边下边解密」：
// 分段（moof）文件、样本加密信息不在 moov 里的文件等。调用方应退回「整文件下完再 DecryptFile」。
var ErrViewUnsupported = errors.New("cenc: progressive view unsupported for this file")

// View 是加密 MP4 的「解密视图」：只凭 moov 就能把文件任意一段密文变成明文，
// 不依赖文件其余部分是否已经下载。用于首播时边下载边回传，首帧不必等整集落盘。
//
// 视图产出的字节与 DecryptFile 原地解密后的文件逐字节一致（同样是 encv/enca 还原、
// sinf/senc/saio/saiz 改成等长 free、所有偏移不变），所以播放中途可以无缝切到落盘后的文件。
//
// nil *View 是合法的直通视图（未加密内容）。View 构造后只读，可并发调用 Apply。
type View struct {
	block   cipher.Block
	moovOff int64
	moov    []byte       // 改写后的完整 moov box
	samples []viewSample // 按文件偏移升序、互不重叠
}

type viewSample struct {
	off  int64
	size int64
	enc  sampleEnc
}

// NewView 用完整的 moov box 原始字节（含 box 头）构造解密视图。
// moovOff 是 moov 在文件中的偏移；moovBuf 不会被修改。
func NewView(moovBuf []byte, moovOff int64, keyHex string) (v *View, retErr error) {
	defer func() {
		if r := recover(); r != nil {
			v, retErr = nil, fmt.Errorf("cenc view panic recovered: %v", r)
		}
	}()

	key, err := hex.DecodeString(keyHex)
	if err != nil || len(key) != 16 {
		return nil, fmt.Errorf("invalid AES-128 key hex (len=%d): %w", len(key), err)
	}
	block, err := aes.NewCipher(key)
	if err != nil {
		return nil, err
	}

	buf := append([]byte(nil), moovBuf...)
	total := int64(len(buf))
	moov, err := readBoxHeader(buf, 0, total)
	if err != nil {
		return nil, err
	}
	if moov.typ != "moov" || moov.size != total {
		return nil, fmt.Errorf("cenc view: expected a complete moov box, got %q size=%d of %d", moov.typ, moov.size, total)
	}

	// 分段 MP4 的样本表在后续 moof 里，只看 moov 无法解密
	for pos := moov.dataStart(); pos+8 <= moov.end(); {
		bh, err := readBoxHeader(buf, pos, moov.end())
		if err != nil {
			return nil, err
		}
		if bh.typ == "mvex" {
			return nil, ErrViewUnsupported
		}
		pos = bh.end()
	}

	tracks := map[uint32]*trackCrypto{}
	var order []*trackCrypto
	if err := parseMoov(buf, moov, tracks, &order); err != nil {
		return nil, fmt.Errorf("parse moov: %w", err)
	}
	if len(order) == 0 {
		return nil, errors.New("cenc: no tracks found in moov")
	}

	out := &View{block: block, moovOff: moovOff, moov: buf}
	for _, tc := range order {
		if !tc.isEncrypted {
			continue
		}
		if len(tc.sampleOffsets) == 0 {
			return nil, ErrViewUnsupported
		}
		entries := tc.sencEntries
		if len(entries) == 0 && tc.defaultIVSize == 0 && len(tc.defaultConstIV) > 0 {
			entries = make([]sampleEnc, len(tc.sampleOffsets))
			for i := range entries {
				entries[i] = sampleEnc{iv: tc.defaultConstIV}
			}
		}
		if len(entries) == 0 {
			// 加密信息靠 saio 指向文件别处，下载到之前拿不到
			return nil, ErrViewUnsupported
		}

		// 与 DecryptFile 保持同样的截断语义：三张表取最短
		n := len(tc.sampleOffsets)
		if len(tc.sampleSizes) < n {
			n = len(tc.sampleSizes)
		}
		if len(entries) < n {
			n = len(entries)
		}
		for i := 0; i < n; i++ {
			ent := entries[i]
			sz := int64(tc.sampleSizes[i])
			if len(ent.iv) == 0 || sz == 0 {
				continue
			}
			if tc.sampleOffsets[i] < 0 {
				return nil, fmt.Errorf("track %d sample %d has negative offset", tc.trackID, i)
			}
			var cur int64
			for _, sub := range ent.subsamples {
				cur += int64(sub.clear)
				if cur+int64(sub.protected) > sz {
					return nil, fmt.Errorf("track %d sample %d subsample overflow", tc.trackID, i)
				}
				cur += int64(sub.protected)
			}
			out.samples = append(out.samples, viewSample{off: tc.sampleOffsets[i], size: sz, enc: ent})
		}
	}

	sort.Slice(out.samples, func(i, j int) bool { return out.samples[i].off < out.samples[j].off })
	for i := 1; i < len(out.samples); i++ {
		prev := out.samples[i-1]
		if prev.off+prev.size > out.samples[i].off {
			return nil, fmt.Errorf("cenc view: overlapping samples at %d", out.samples[i].off)
		}
	}
	return out, nil
}

// Apply 把「从文件 off 处读出的密文」p 原地变成明文。p 可以是任意位置、任意长度的一段。
func (v *View) Apply(p []byte, off int64) {
	if v == nil || len(p) == 0 {
		return
	}
	end := off + int64(len(p))

	// 1) 与 moov 重叠的部分换成改写后的 moov
	if ms, me := v.moovOff, v.moovOff+int64(len(v.moov)); off < me && end > ms {
		a, b := max(off, ms), min(end, me)
		copy(p[a-off:b-off], v.moov[a-ms:b-ms])
	}

	// 2) 与这一段重叠的样本逐个解密
	i := sort.Search(len(v.samples), func(i int) bool {
		return v.samples[i].off+v.samples[i].size > off
	})
	for ; i < len(v.samples) && v.samples[i].off < end; i++ {
		s := &v.samples[i]
		var iv16 [16]byte
		copy(iv16[:], s.enc.iv)

		if len(s.enc.subsamples) == 0 {
			v.xorSegment(p, off, s.off, s.size, iv16, 0)
			continue
		}
		// CTR 密钥流只在各 subsample 的受保护段上连续推进
		var cur, streamPos int64
		for _, sub := range s.enc.subsamples {
			cur += int64(sub.clear)
			if sub.protected > 0 {
				v.xorSegment(p, off, s.off+cur, int64(sub.protected), iv16, streamPos)
				cur += int64(sub.protected)
				streamPos += int64(sub.protected)
			}
		}
	}
}

// xorSegment 解密受保护段 [segOff, segOff+segLen) 与 p（位于文件 bufOff）重叠的那一截。
// streamPos 是该段起点在本样本 CTR 密钥流中的字节位置。
func (v *View) xorSegment(p []byte, bufOff, segOff, segLen int64, iv [16]byte, streamPos int64) {
	a, b := max(segOff, bufOff), min(segOff+segLen, bufOff+int64(len(p)))
	if a >= b {
		return
	}
	seg := p[a-bufOff : b-bufOff]
	ctrAt(v.block, iv, streamPos+(a-segOff)).XORKeyStream(seg, seg)
}

// ctrAt 返回已定位到密钥流第 pos 字节的 CTR 流（计数器按 128 位大端整体进位，与 cipher.NewCTR 一致）。
func ctrAt(block cipher.Block, iv [16]byte, pos int64) cipher.Stream {
	n := uint64(pos / 16)
	for i := 15; i >= 0 && n > 0; i-- {
		sum := uint64(iv[i]) + (n & 0xff)
		iv[i] = byte(sum)
		n = (n >> 8) + (sum >> 8)
	}
	s := cipher.NewCTR(block, iv[:])
	if r := int(pos % 16); r > 0 {
		var skip [16]byte
		s.XORKeyStream(skip[:r], skip[:r])
	}
	return s
}
