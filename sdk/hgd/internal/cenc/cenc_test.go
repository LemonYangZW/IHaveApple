package cenc

import (
	"bytes"
	"crypto/aes"
	"crypto/cipher"
	"encoding/binary"
	"encoding/hex"
	"os"
	"path/filepath"
	"testing"
)

func makeBox(typ string, payload []byte) []byte {
	out := make([]byte, 8+len(payload))
	binary.BigEndian.PutUint32(out[0:4], uint32(len(out)))
	copy(out[4:8], typ)
	copy(out[8:], payload)
	return out
}

func makeFullBox(typ string, ver byte, flags uint32, payload []byte) []byte {
	body := make([]byte, 4+len(payload))
	body[0] = ver
	body[1] = byte(flags >> 16)
	body[2] = byte(flags >> 8)
	body[3] = byte(flags)
	copy(body[4:], payload)
	return makeBox(typ, body)
}

func TestDecryptBytes_NonFragmentedSubsampleCENC(t *testing.T) {
	keyHex := "00112233445566778899aabbccddeeff"
	key, _ := hex.DecodeString(keyHex)
	iv := []byte{1, 2, 3, 4, 5, 6, 7, 8}

	plainSample := []byte("CLEAR12345" + "SECRET_HEVC_PAYLOAD_0123456789ABCDEF")
	encSample := append([]byte(nil), plainSample...)

	// 加密后半段（前 10 字节明文，后 36 字节加密）
	var iv16 [16]byte
	copy(iv16[:], iv)
	blk, _ := aes.NewCipher(key)
	cipher.NewCTR(blk, iv16[:]).XORKeyStream(encSample[10:], encSample[10:])

	// 构造 sinf -> frma(hvc1) + schi(tenc ivSize=8)
	frma := makeBox("frma", []byte("hvc1"))
	tencBody := make([]byte, 20)
	tencBody[3] = 8 // defaultPerSampleIVSize
	tenc := makeFullBox("tenc", 0, 0, tencBody)
	schi := makeBox("schi", tenc)
	sinf := makeBox("sinf", append(frma, schi...))

	encvPayload := append(make([]byte, 78), sinf...)
	encv := makeBox("encv", encvPayload)
	stsdPayload := make([]byte, 4+len(encv))
	binary.BigEndian.PutUint32(stsdPayload[0:4], 1)
	copy(stsdPayload[4:], encv)
	stsd := makeFullBox("stsd", 0, 0, stsdPayload)

	stszPayload := make([]byte, 8+4)
	binary.BigEndian.PutUint32(stszPayload[4:8], 1)
	binary.BigEndian.PutUint32(stszPayload[8:12], uint32(len(encSample)))
	stsz := makeFullBox("stsz", 0, 0, stszPayload)

	stscPayload := make([]byte, 4+12)
	binary.BigEndian.PutUint32(stscPayload[0:4], 1)
	binary.BigEndian.PutUint32(stscPayload[4:8], 1)
	binary.BigEndian.PutUint32(stscPayload[8:12], 1)
	binary.BigEndian.PutUint32(stscPayload[12:16], 1)
	stsc := makeFullBox("stsc", 0, 0, stscPayload)

	// senc（flags=0x02 含 subsample）
	var sencBuf bytes.Buffer
	_ = binary.Write(&sencBuf, binary.BigEndian, uint32(1))
	sencBuf.Write(iv)
	_ = binary.Write(&sencBuf, binary.BigEndian, uint16(1))  // subsample count
	_ = binary.Write(&sencBuf, binary.BigEndian, uint16(10)) // clear
	_ = binary.Write(&sencBuf, binary.BigEndian, uint32(len(encSample)-10))
	senc := makeFullBox("senc", 0, 0x02, sencBuf.Bytes())

	// 占位 stco，稍后回填 mdat 数据起始偏移
	stcoPayload := make([]byte, 8)
	binary.BigEndian.PutUint32(stcoPayload[0:4], 1)
	stco := makeFullBox("stco", 0, 0, stcoPayload)

	tkhdPayload := make([]byte, 16)
	binary.BigEndian.PutUint32(tkhdPayload[8:12], 1) // trackID=1
	tkhd := makeFullBox("tkhd", 0, 0, tkhdPayload)

	stbl := makeBox("stbl", bytes.Join([][]byte{stsd, stsz, stsc, stco, senc}, nil))
	minf := makeBox("minf", stbl)
	mdia := makeBox("mdia", minf)
	trak := makeBox("trak", append(tkhd, mdia...))
	moov := makeBox("moov", trak)
	mdat := makeBox("mdat", encSample)

	// 回填 stco 中的 chunk offset = len(moov) + 8
	stcoIdx := bytes.Index(moov, []byte("stco"))
	binary.BigEndian.PutUint32(moov[stcoIdx+12:stcoIdx+16], uint32(len(moov)+8))

	mp4 := append(moov, mdat...)
	if err := DecryptBytes(mp4, keyHex); err != nil {
		t.Fatalf("DecryptBytes failed: %v", err)
	}

	// 验证 mdat 负载完全恢复成明文
	gotSample := mp4[len(mp4)-len(plainSample):]
	if !bytes.Equal(gotSample, plainSample) {
		t.Fatalf("decrypted sample mismatch:\n got: %q\nwant: %q", gotSample, plainSample)
	}
	// 验证 encv 已还原为 hvc1，sinf/senc 已清除
	if !bytes.Contains(mp4, []byte("hvc1")) {
		t.Fatalf("expected encv to be patched to hvc1")
	}
	if bytes.Contains(mp4, []byte("sinf")) || bytes.Contains(mp4, []byte("senc")) {
		t.Fatalf("expected sinf/senc to be neutralized to free boxes")
	}
}

func TestDecryptBytes_MalformedAndTruncatedInputNeverPanics(t *testing.T) {
	keyHex := "00112233445566778899aabbccddeeff"
	cases := [][]byte{
		{},
		[]byte("short"),
		{0x00, 0x00, 0x00, 0x04, 'm', 'o', 'o', 'v'}, // invalid size < 8
		{0xFF, 0xFF, 0xFF, 0xFF, 'm', 'o', 'o', 'v'}, // huge size > len
		makeBox("moov", []byte{0x00, 0x00, 0x00, 0x99, 't', 'r', 'a', 'k'}),
	}
	for i, c := range cases {
		if err := DecryptBytes(c, keyHex); err == nil {
			t.Fatalf("case %d: expected error for malformed input", i)
		}
	}
}

func TestDecryptBytes_FragmentedMoofCENC(t *testing.T) {
	keyHex := "102030405060708090a0b0c0d0e0f001"
	key, _ := hex.DecodeString(keyHex)
	iv := []byte{9, 8, 7, 6, 5, 4, 3, 2}

	plain := []byte("FRAGMENTED_CENC_SAMPLE_PAYLOAD_OK!")
	enc := append([]byte(nil), plain...)
	var iv16 [16]byte
	copy(iv16[:], iv)
	blk, _ := aes.NewCipher(key)
	cipher.NewCTR(blk, iv16[:]).XORKeyStream(enc, enc)

	// moov with trackID=1 encrypted hvc1
	frma := makeBox("frma", []byte("hvc1"))
	tencBody := make([]byte, 20)
	tencBody[3] = 8
	sinf := makeBox("sinf", append(frma, makeBox("schi", makeFullBox("tenc", 0, 0, tencBody))...))
	encv := makeBox("encv", append(make([]byte, 78), sinf...))
	stsdP := make([]byte, 4+len(encv))
	binary.BigEndian.PutUint32(stsdP[0:4], 1)
	copy(stsdP[4:], encv)
	stbl := makeBox("stbl", makeFullBox("stsd", 0, 0, stsdP))
	tkhdP := make([]byte, 16)
	binary.BigEndian.PutUint32(tkhdP[8:12], 1)
	moov := makeBox("moov", makeBox("trak", append(makeFullBox("tkhd", 0, 0, tkhdP), makeBox("mdia", makeBox("minf", stbl))...)))

	// moof: tfhd(trackID=1) + trun(data_offset + sample_size) + senc(no subsamples)
	tfhdP := make([]byte, 4)
	binary.BigEndian.PutUint32(tfhdP[0:4], 1)
	tfhd := makeFullBox("tfhd", 0, 0, tfhdP)

	var sencB bytes.Buffer
	_ = binary.Write(&sencB, binary.BigEndian, uint32(1))
	sencB.Write(iv)
	senc := makeFullBox("senc", 0, 0, sencB.Bytes())

	// trun flags = 0x01 (data_offset) | 0x200 (sample_size)
	trunP := make([]byte, 12)
	binary.BigEndian.PutUint32(trunP[0:4], 1)
	// data_offset placeholder at [4:8], sample_size at [8:12]
	binary.BigEndian.PutUint32(trunP[8:12], uint32(len(enc)))
	trun := makeFullBox("trun", 0, 0x201, trunP)

	traf := makeBox("traf", bytes.Join([][]byte{tfhd, trun, senc}, nil))
	moof := makeBox("moof", traf)
	// patch trun data_offset = len(moof) + 8 (start of mdat payload)
	trunIdx := bytes.Index(moof, []byte("trun"))
	binary.BigEndian.PutUint32(moof[trunIdx+12:trunIdx+16], uint32(len(moof)+8))

	mdat := makeBox("mdat", enc)
	fmp4 := bytes.Join([][]byte{moov, moof, mdat}, nil)

	if err := DecryptBytes(fmp4, keyHex); err != nil {
		t.Fatalf("fMP4 DecryptBytes failed: %v", err)
	}
	got := fmp4[len(fmp4)-len(plain):]
	if !bytes.Equal(got, plain) {
		t.Fatalf("fMP4 decrypted mismatch: got=%q want=%q", got, plain)
	}
}

func TestDecryptFile_StreamingInPlaceMatchesBytes(t *testing.T) {
	keyHex := "102030405060708090a0b0c0d0e0f001"
	key, _ := hex.DecodeString(keyHex)
	iv := []byte{5, 4, 3, 2, 1, 0, 9, 8}

	plain := []byte("CLEAR01234" + "STREAMING_INPLACE_DECRYPT_SAMPLE_DATA_OK_999999")
	enc := append([]byte(nil), plain...)
	var iv16 [16]byte
	copy(iv16[:], iv)
	blk, _ := aes.NewCipher(key)
	cipher.NewCTR(blk, iv16[:]).XORKeyStream(enc[10:], enc[10:])

	frma := makeBox("frma", []byte("hvc1"))
	tencBody := make([]byte, 20)
	tencBody[3] = 8
	sinf := makeBox("sinf", append(frma, makeBox("schi", makeFullBox("tenc", 0, 0, tencBody))...))
	encv := makeBox("encv", append(make([]byte, 78), sinf...))
	stsdP := make([]byte, 4+len(encv))
	binary.BigEndian.PutUint32(stsdP[0:4], 1)
	copy(stsdP[4:], encv)
	stsd := makeFullBox("stsd", 0, 0, stsdP)

	stszP := make([]byte, 12)
	binary.BigEndian.PutUint32(stszP[4:8], 1)
	binary.BigEndian.PutUint32(stszP[8:12], uint32(len(enc)))
	stsz := makeFullBox("stsz", 0, 0, stszP)

	stscP := make([]byte, 16)
	binary.BigEndian.PutUint32(stscP[0:4], 1)
	binary.BigEndian.PutUint32(stscP[4:8], 1)
	binary.BigEndian.PutUint32(stscP[8:12], 1)
	binary.BigEndian.PutUint32(stscP[12:16], 1)
	stsc := makeFullBox("stsc", 0, 0, stscP)

	var sencB bytes.Buffer
	_ = binary.Write(&sencB, binary.BigEndian, uint32(1))
	sencB.Write(iv)
	_ = binary.Write(&sencB, binary.BigEndian, uint16(1))
	_ = binary.Write(&sencB, binary.BigEndian, uint16(10))
	_ = binary.Write(&sencB, binary.BigEndian, uint32(len(enc)-10))
	senc := makeFullBox("senc", 0, 0x02, sencB.Bytes())

	stcoP := make([]byte, 8)
	binary.BigEndian.PutUint32(stcoP[0:4], 1)
	stco := makeFullBox("stco", 0, 0, stcoP)

	tkhdP := make([]byte, 16)
	binary.BigEndian.PutUint32(tkhdP[8:12], 1)
	moov := makeBox("moov", makeBox("trak", append(makeFullBox("tkhd", 0, 0, tkhdP), makeBox("mdia", makeBox("minf", makeBox("stbl", bytes.Join([][]byte{stsd, stsz, stsc, stco, senc}, nil))))...)))
	stcoIdx := bytes.Index(moov, []byte("stco"))
	binary.BigEndian.PutUint32(moov[stcoIdx+12:stcoIdx+16], uint32(len(moov)+8))

	mp4 := append(moov, makeBox("mdat", enc)...)
	filePath := filepath.Join(t.TempDir(), "stream_test.mp4")
	if err := os.WriteFile(filePath, mp4, 0o644); err != nil {
		t.Fatal(err)
	}
	if err := DecryptFile(filePath, keyHex); err != nil {
		t.Fatalf("DecryptFile streaming failed: %v", err)
	}
	out, err := os.ReadFile(filePath)
	if err != nil {
		t.Fatal(err)
	}
	got := out[len(out)-len(plain):]
	if !bytes.Equal(got, plain) {
		t.Fatalf("streaming decrypted mismatch:\n got: %q\nwant: %q", got, plain)
	}
	if !bytes.Contains(out, []byte("hvc1")) || bytes.Contains(out, []byte("sinf")) || bytes.Contains(out, []byte("senc")) {
		t.Fatalf("expected streaming patch to rewrite encv->hvc1 and neutralize sinf/senc")
	}
}
