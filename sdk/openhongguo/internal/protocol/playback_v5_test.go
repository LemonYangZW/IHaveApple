package protocol

import (
	"bytes"
	"compress/gzip"
	"encoding/json"
	"io"
	"testing"

	"github.com/beilunyang/openhongguo/sdk/model"
)

func TestVideoTabPairsUseIdentityDevice(t *testing.T) {
	id := SearchIdentity{
		DeviceID:  "device-id",
		InstallID: "install-id",
		CDID:      "cdid",
		Device: model.Device{
			Channel:   "xiaomi_8662_64",
			Model:     "23127PN0CC",
			OSVersion: "14",
		},
	}

	got := make(map[string]string)
	for _, pair := range VideoTabPairs("episode-id", id) {
		got[pair[0]] = pair[1]
	}

	for key, want := range map[string]string{
		"channel":     "xiaomi_8662_64",
		"device_type": "23127PN0CC",
		"os_version":  "14",
	} {
		if got[key] != want {
			t.Errorf("VideoTabPairs[%q] = %q, want %q", key, got[key], want)
		}
	}
}

// 每个 salt 都要产出「字节不同、内容相同」的 body：x-medusa 的摘要变体按 body 的
// MD5 选，签名器只覆盖 16 种里的 2 种，命中不了就靠换 body 重投（见 sign.ErrNoDigestVariant）。
func TestPlaybackV5BodySaltedVariants(t *testing.T) {
	base, err := PlaybackV5Body("7707621349409180734", 0)
	if err != nil {
		t.Fatalf("body: %v", err)
	}
	other, err := PlaybackV5Body("7707621349409180734", 3)
	if err != nil {
		t.Fatalf("body salt=3: %v", err)
	}
	if bytes.Equal(base, other) {
		t.Fatal("salt 没有改变 gzip 字节，重投不会换摘要变体")
	}
	if got, want := gunzipOf(t, other), gunzipOf(t, base); !bytes.Equal(got, want) {
		t.Fatalf("salt 改变了 body 内容：\n got=%s\nwant=%s", got, want)
	}

	plain, err := PlaybackV5BodyB("7707621349409180734", 2)
	if err != nil {
		t.Fatalf("bodyB: %v", err)
	}
	if !bytes.HasSuffix(plain, []byte("  ")) {
		t.Fatalf("明文 body 应该以空白结尾：%q", plain)
	}
	if !json.Valid(plain) {
		t.Fatalf("加了尾随空白的明文 body 仍然应该是合法 JSON：%q", plain)
	}
}

func gunzipOf(t *testing.T, raw []byte) []byte {
	t.Helper()
	zr, err := gzip.NewReader(bytes.NewReader(raw))
	if err != nil {
		t.Fatalf("gzip: %v", err)
	}
	defer zr.Close()
	out, err := io.ReadAll(zr)
	if err != nil {
		t.Fatalf("gunzip: %v", err)
	}
	return out
}
