package main

import (
	"encoding/binary"
	"os"
	"path/filepath"
	"testing"

	"github.com/beilunyang/openhongguo/sdk/model"
)

func makeMP4Box(boxType string, payload []byte) []byte {
	out := make([]byte, 8+len(payload))
	binary.BigEndian.PutUint32(out[0:4], uint32(len(out)))
	copy(out[4:8], boxType)
	copy(out[8:], payload)
	return out
}

func makeSyntheticMP4(videoFourCC string) []byte {
	ftyp := makeMP4Box("ftyp", []byte("isom\x00\x00\x02\x00isom"))
	sampleEntry := makeMP4Box(videoFourCC, make([]byte, 78))
	stsdPayload := make([]byte, 8+len(sampleEntry))
	binary.BigEndian.PutUint32(stsdPayload[4:8], 1)
	copy(stsdPayload[8:], sampleEntry)
	stsd := makeMP4Box("stsd", stsdPayload)
	stbl := makeMP4Box("stbl", stsd)
	minf := makeMP4Box("minf", stbl)
	mdia := makeMP4Box("mdia", minf)
	trak := makeMP4Box("trak", mdia)
	moov := makeMP4Box("moov", trak)
	mdat := makeMP4Box("mdat", make([]byte, 64))
	out := append(ftyp, moov...)
	return append(out, mdat...)
}

func TestHasUnplayableVideoCodecAndPurge(t *testing.T) {
	dir := t.TempDir()
	bvc2File := filepath.Join(dir, "1001_1080p.mp4")
	hvc1File := filepath.Join(dir, "1002_1080p.mp4")
	avc1File := filepath.Join(dir, "1003_1080p.mp4")

	if err := os.WriteFile(bvc2File, makeSyntheticMP4("bvc2"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(hvc1File, makeSyntheticMP4("hvc1"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(avc1File, makeSyntheticMP4("avc1"), 0o644); err != nil {
		t.Fatal(err)
	}

	if !hasUnplayableVideoCodec(bvc2File) {
		t.Fatal("expected bvc2 MP4 to be flagged as unplayable")
	}
	if hasUnplayableVideoCodec(hvc1File) {
		t.Fatal("expected hvc1 MP4 to be playable")
	}
	if hasUnplayableVideoCodec(avc1File) {
		t.Fatal("expected avc1 MP4 to be playable")
	}

	removed := purgeUnplayableCache(dir)
	if removed != 1 {
		t.Fatalf("purgeUnplayableCache removed = %d, want 1", removed)
	}
	if _, err := os.Stat(bvc2File); !os.IsNotExist(err) {
		t.Fatalf("expected bvc2 file to be deleted")
	}
	if _, err := os.Stat(hvc1File); err != nil {
		t.Fatalf("expected hvc1 file to remain: %v", err)
	}
}

func TestPickStreamPrefersPlayableOverByteVC2(t *testing.T) {
	pb := &model.Playback{
		Streams: []model.Stream{
			{Definition: "1080p", Height: 1080, Codec: "bytevc2", URL: "https://a.invalid/bvc2.mp4"},
			{Definition: "720p", Height: 720, Codec: "h265", URL: "https://a.invalid/h265.mp4"},
		},
	}
	st, err := pickStream(pb, "1080p")
	if err != nil {
		t.Fatal(err)
	}
	if st.Codec != "h265" || st.Definition != "720p" {
		t.Fatalf("picked %+v, want playable h265 720p", st)
	}
}
