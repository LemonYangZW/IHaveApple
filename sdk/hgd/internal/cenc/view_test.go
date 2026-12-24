package cenc

import (
	"bytes"
	"crypto/aes"
	"crypto/cipher"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"testing"
)

type viewTestSample struct {
	plain []byte
	iv    []byte
	subs  []subsample // 空 = 整样本加密
}

func (s viewTestSample) encrypted(t *testing.T, key []byte) []byte {
	t.Helper()
	out := append([]byte(nil), s.plain...)
	var iv16 [16]byte
	copy(iv16[:], s.iv)
	blk, err := aes.NewCipher(key)
	if err != nil {
		t.Fatal(err)
	}
	stream := cipher.NewCTR(blk, iv16[:])
	if len(s.subs) == 0 {
		stream.XORKeyStream(out, out)
		return out
	}
	cur := 0
	for _, sub := range s.subs {
		cur += int(sub.clear)
		stream.XORKeyStream(out[cur:cur+int(sub.protected)], out[cur:cur+int(sub.protected)])
		cur += int(sub.protected)
	}
	return out
}

// buildViewTestTrak 构造一条「每个 chunk 一个样本」的加密轨道；stco 先填 0，由调用方回填。
func buildViewTestTrak(trackID uint32, entryType, origFmt string, childOffset int, samples []viewTestSample) []byte {
	frma := makeBox("frma", []byte(origFmt))
	tencBody := make([]byte, 20)
	tencBody[3] = 8
	sinf := makeBox("sinf", append(frma, makeBox("schi", makeFullBox("tenc", 0, 0, tencBody))...))
	entry := makeBox(entryType, append(make([]byte, childOffset), sinf...))
	stsdPayload := make([]byte, 4+len(entry))
	binary.BigEndian.PutUint32(stsdPayload[0:4], 1)
	copy(stsdPayload[4:], entry)
	stsd := makeFullBox("stsd", 0, 0, stsdPayload)

	stszPayload := make([]byte, 8+4*len(samples))
	binary.BigEndian.PutUint32(stszPayload[4:8], uint32(len(samples)))
	for i, s := range samples {
		binary.BigEndian.PutUint32(stszPayload[8+4*i:], uint32(len(s.plain)))
	}
	stsz := makeFullBox("stsz", 0, 0, stszPayload)

	stscPayload := make([]byte, 4+12)
	binary.BigEndian.PutUint32(stscPayload[0:4], 1)
	binary.BigEndian.PutUint32(stscPayload[4:8], 1)
	binary.BigEndian.PutUint32(stscPayload[8:12], 1)
	binary.BigEndian.PutUint32(stscPayload[12:16], 1)
	stsc := makeFullBox("stsc", 0, 0, stscPayload)

	stcoPayload := make([]byte, 4+4*len(samples))
	binary.BigEndian.PutUint32(stcoPayload[0:4], uint32(len(samples)))
	stco := makeFullBox("stco", 0, 0, stcoPayload)

	hasSubs := false
	for _, s := range samples {
		hasSubs = hasSubs || len(s.subs) > 0
	}
	var sencBuf bytes.Buffer
	_ = binary.Write(&sencBuf, binary.BigEndian, uint32(len(samples)))
	for _, s := range samples {
		sencBuf.Write(s.iv)
		if hasSubs {
			_ = binary.Write(&sencBuf, binary.BigEndian, uint16(len(s.subs)))
			for _, sub := range s.subs {
				_ = binary.Write(&sencBuf, binary.BigEndian, uint16(sub.clear))
				_ = binary.Write(&sencBuf, binary.BigEndian, sub.protected)
			}
		}
	}
	var sencFlags uint32
	if hasSubs {
		sencFlags = 0x02
	}
	senc := makeFullBox("senc", 0, sencFlags, sencBuf.Bytes())

	tkhdPayload := make([]byte, 16)
	binary.BigEndian.PutUint32(tkhdPayload[8:12], trackID)
	tkhd := makeFullBox("tkhd", 0, 0, tkhdPayload)

	stbl := makeBox("stbl", bytes.Join([][]byte{stsd, stsz, stsc, stco, senc}, nil))
	return makeBox("trak", append(tkhd, makeBox("mdia", makeBox("minf", stbl))...))
}

// buildViewTestFile 返回 ftyp + moov + mdat 的加密文件、moov 的偏移与长度、以及期望的 mdat 明文负载。
func buildViewTestFile(t *testing.T, key []byte) (file []byte, moovOff, moovLen int, wantPayload []byte) {
	t.Helper()
	pattern := func(n int, seed byte) []byte {
		b := make([]byte, n)
		for i := range b {
			b[i] = seed + byte(i*7)
		}
		return b
	}
	video := []viewTestSample{
		{plain: pattern(100, 1), iv: []byte{1, 2, 3, 4, 5, 6, 7, 8}, subs: []subsample{{clear: 10, protected: 37}, {clear: 3, protected: 50}}},
		{plain: pattern(333, 2), iv: []byte{9, 9, 9, 9, 0xff, 0xff, 0xff, 0xff}, subs: []subsample{{clear: 33, protected: 300}}},
		{plain: pattern(57, 3), iv: []byte{8, 7, 6, 5, 4, 3, 2, 1}, subs: []subsample{{clear: 57, protected: 0}}},
	}
	audio := []viewTestSample{
		{plain: pattern(40, 4), iv: []byte{0xa, 0xb, 0xc, 0xd, 0xe, 0xf, 0x1, 0x2}},
		{plain: pattern(1000, 5), iv: []byte{0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff}},
	}

	ftyp := makeBox("ftyp", []byte("isom\x00\x00\x02\x00isomiso2"))
	moov := makeBox("moov", append(
		buildViewTestTrak(1, "encv", "hvc1", 78, video),
		buildViewTestTrak(2, "enca", "mp4a", 28, audio)...))

	// mdat 里音视频交错摆放：v0 a0 v1 a1 v2
	order := []struct {
		track, idx int
	}{{1, 0}, {2, 0}, {1, 1}, {2, 1}, {1, 2}}
	dataStart := len(ftyp) + len(moov) + 8
	var payload, want []byte
	offsets := map[int][]uint32{1: make([]uint32, len(video)), 2: make([]uint32, len(audio))}
	for _, o := range order {
		s := video
		if o.track == 2 {
			s = audio
		}
		offsets[o.track][o.idx] = uint32(dataStart + len(payload))
		payload = append(payload, s[o.idx].encrypted(t, key)...)
		want = append(want, s[o.idx].plain...)
	}

	// 回填两条轨道的 stco（按出现顺序：第一个 stco 是视频，第二个是音频）
	search := 0
	for _, track := range []int{1, 2} {
		idx := bytes.Index(moov[search:], []byte("stco")) + search
		for i, off := range offsets[track] {
			binary.BigEndian.PutUint32(moov[idx+12+4*i:], off)
		}
		search = idx + 4
	}

	file = bytes.Join([][]byte{ftyp, moov, makeBox("mdat", payload)}, nil)
	return file, len(ftyp), len(moov), want
}

func TestView_ApplyMatchesDecryptBytesAtAnyChunking(t *testing.T) {
	keyHex := "00112233445566778899aabbccddeeff"
	key, _ := hex.DecodeString(keyHex)
	enc, moovOff, moovLen, wantPayload := buildViewTestFile(t, key)

	ref := append([]byte(nil), enc...)
	if err := DecryptBytes(ref, keyHex); err != nil {
		t.Fatalf("DecryptBytes reference failed: %v", err)
	}
	if !bytes.Equal(ref[len(ref)-len(wantPayload):], wantPayload) {
		t.Fatalf("reference decrypt did not recover the plaintext payload")
	}
	if bytes.Equal(ref, enc) {
		t.Fatalf("test file is not actually encrypted")
	}

	moovCopy := append([]byte(nil), enc[moovOff:moovOff+moovLen]...)
	view, err := NewView(moovCopy, int64(moovOff), keyHex)
	if err != nil {
		t.Fatalf("NewView failed: %v", err)
	}
	if !bytes.Equal(moovCopy, enc[moovOff:moovOff+moovLen]) {
		t.Fatalf("NewView must not modify the caller's moov buffer")
	}

	// 任意切块大小（含 1 字节、跨 AES 块、跨样本、整文件）都必须与整文件解密逐字节一致
	for _, chunk := range []int{1, 5, 16, 17, 64, 250, len(enc)} {
		got := make([]byte, 0, len(enc))
		for pos := 0; pos < len(enc); pos += chunk {
			end := min(pos+chunk, len(enc))
			piece := append([]byte(nil), enc[pos:end]...)
			view.Apply(piece, int64(pos))
			got = append(got, piece...)
		}
		if !bytes.Equal(got, ref) {
			for i := range got {
				if got[i] != ref[i] {
					t.Fatalf("chunk=%d: first mismatch at byte %d (got %#x want %#x)", chunk, i, got[i], ref[i])
				}
			}
		}
	}

	// 从文件中间起读（模拟播放器 Range 请求）
	for _, start := range []int{moovOff + 3, len(enc) - 900, len(enc) - 1} {
		piece := append([]byte(nil), enc[start:]...)
		view.Apply(piece, int64(start))
		if !bytes.Equal(piece, ref[start:]) {
			t.Fatalf("range starting at %d does not match the reference", start)
		}
	}

	// nil 视图是直通
	var passthrough *View
	raw := append([]byte(nil), enc[:64]...)
	passthrough.Apply(raw, 0)
	if !bytes.Equal(raw, enc[:64]) {
		t.Fatalf("nil view must leave bytes untouched")
	}
}

func TestView_RejectsFilesItCannotDecryptFromMoovAlone(t *testing.T) {
	keyHex := "00112233445566778899aabbccddeeff"
	key, _ := hex.DecodeString(keyHex)
	enc, moovOff, moovLen, _ := buildViewTestFile(t, key)
	moov := enc[moovOff : moovOff+moovLen]

	// 分段文件（moov 带 mvex）
	fragmented := makeBox("moov", append(append([]byte(nil), moov[8:]...), makeBox("mvex", nil)...))
	if _, err := NewView(fragmented, 0, keyHex); !errors.Is(err, ErrViewUnsupported) {
		t.Fatalf("mvex moov: want ErrViewUnsupported, got %v", err)
	}

	// 没有 senc（加密信息只能从文件别处读）
	noSenc := append([]byte(nil), moov...)
	for {
		i := bytes.Index(noSenc, []byte("senc"))
		if i < 0 {
			break
		}
		copy(noSenc[i:], "skip")
	}
	if _, err := NewView(noSenc, int64(moovOff), keyHex); !errors.Is(err, ErrViewUnsupported) {
		t.Fatalf("moov without senc: want ErrViewUnsupported, got %v", err)
	}

	// 不完整的 moov、坏密钥都只能报错，不能 panic
	if _, err := NewView(moov[:len(moov)-5], int64(moovOff), keyHex); err == nil {
		t.Fatalf("truncated moov must be rejected")
	}
	if _, err := NewView(moov, int64(moovOff), "zz"); err == nil {
		t.Fatalf("bad key must be rejected")
	}
}

func TestCtrAt_MatchesSequentialKeystreamAcrossCarries(t *testing.T) {
	key, _ := hex.DecodeString("00112233445566778899aabbccddeeff")
	blk, _ := aes.NewCipher(key)
	iv := [16]byte{1, 2, 3, 4, 5, 6, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xfe}

	const total = 16*300 + 9
	want := make([]byte, total)
	cipher.NewCTR(blk, iv[:]).XORKeyStream(want, want)

	for _, pos := range []int{0, 1, 15, 16, 17, 31, 32, 16 * 2, 16*2 + 5, 16 * 255, 16*256 + 3, total - 1} {
		got := make([]byte, total-pos)
		ctrAt(blk, iv, int64(pos)).XORKeyStream(got, got)
		if !bytes.Equal(got, want[pos:]) {
			t.Fatalf("keystream from pos=%d does not match the sequential keystream", pos)
		}
	}
}
