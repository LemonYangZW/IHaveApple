package protocol

import (
	"bytes"
	"compress/gzip"
	"fmt"
	"strconv"
	"time"

	"github.com/beilunyang/openhongguo/sdk/model"
)

const (
	PathPlaybackV5      = "/novel/player/multi_video_model/player/v1"
	// PathPlaybackV5B 是旧档（v04.06.04）用的路径：dr_scene 不进路径段。
	PathPlaybackV5B = "/novel/player/multi_video_model/v1/"
	PlaybackVersionCode = 74332
	PlaybackVersionName = "7.4.3.32"
)

// PlaybackUserAgent is the Cronet User-Agent the 7.4.3.32 client sends with
// the V5 playback request: UserAgent's format with the playback version.
func PlaybackUserAgent(d model.Device) string {
	d = d.OrDefault()
	return fmt.Sprintf("%s/%d (Linux; U; Android %s; zh_CN; %s; Build/%s; Cronet/TTNetVersion:8d40f833 2026-03-03 QuicVersion:21ac1950 2025-11-18)",
		Package, PlaybackVersionCode, d.OSVersion, d.Model, d.Build)
}

// PlaybackV5Pairs is the V5 playback query in the order the 7.4.3.32 client
// sends it (captured 2026-11-18), with the profile's device and anonymous
// install. The empty _rticket marks where the signer puts the ticket; order
// is part of the signature.
func PlaybackV5Pairs(id SearchIdentity) [][2]string {
	d := id.Device.OrDefault()
	kind, pad := "phone", "0"
	if d.Pad {
		kind, pad = "pad", "1"
	}
	version := strconv.Itoa(PlaybackVersionCode)
	return [][2]string{
		{"device_platform", DevicePlatform},
		{"os", "android"},
		{"ssmix", "a"},
		{"_rticket", ""},
		{"cdid", id.CDID},
		{"channel", d.Channel},
		{"aid", AID},
		{"app_name", AppName},
		{"version_code", version},
		{"version_name", PlaybackVersionName},
		{"manifest_version_code", version},
		{"update_version_code", version},
		{"resolution", d.Resolution},
		{"dpi", strconv.Itoa(d.DPI)},
		{"device_type", d.Model},
		{"device_brand", d.Brand},
		{"language", "zh"},
		{"os_api", strconv.Itoa(d.OSAPI)},
		{"os_version", d.OSVersion},
		{"ac", "wifi"},
		{"host_abi", "arm64-v8a"},
		{"dragon_device_type", kind},
		{"pv_player", version},
		{"compliance_status", "0"},
		{"need_personal_recommend", "1"},
		{"player_so_load", "1"},
		{"is_android_pad_screen", pad},
		{"iid", id.InstallID},
		{"device_id", id.DeviceID},
	}
}

// PlaybackV5BodyB 是旧档（v04.06.04）的报文体：明文、device_level 4、没有 dr_scene。
func PlaybackV5BodyB(episodeID string, salt int) ([]byte, error) {
	body, err := jsonMarshal(map[string]any{
		"biz_param": map[string]any{
			"detail_page_version": 0, "device_level": 4, "disable_digg_stat": false,
			"disable_video_relate_book": false, "need_all_video_definition": true,
			"need_mp4_align": false, "use_os_player": false, "use_server_dns": false, "video_platform": 1024,
		},
		"mixed_video_id_map": map[string][]string{"1004": {episodeID}},
	})
	if err != nil {
		return nil, err
	}
	// 明文 body 靠末尾空白换字节：JSON 允许尾随空白，服务端解析结果不变。
	return append(body, bytes.Repeat([]byte{' '}, salt)...), nil
}

// PlaybackV5Body 只压缩一次；调用方将返回的原始字节同时用于签名和发送。
//
// device_level 保持 1，和 App 的 3 不同。曾经以为 3 会把 1080p 以下的码流换成
// bytevc2（App 自带解码器，ffmpeg/mpv 解不了），但 2026-11-26 用播放器端点
// 把 1/2/3/4 都试了一遍：码阶完全一致，bytevc2 只跟片源有关，与 device_level 无关。
func PlaybackV5Body(episodeID string, salt int) ([]byte, error) {
	body, err := jsonMarshal(map[string]any{
		"biz_param": map[string]any{
			"detail_page_version": 0, "device_level": 1, "disable_digg_stat": false,
			"disable_video_relate_book": false, "need_all_video_definition": true,
			"need_mp4_align": false, "use_os_player": false, "use_server_dns": false, "video_platform": 1024,
		},
		"mixed_video_id_map": map[string][]string{"1004": {episodeID}},
		"dr_scene":           "player",
	})
	if err != nil {
		return nil, err
	}
	var output bytes.Buffer
	writer := gzip.NewWriter(&output)
	// gzip 头里的 mtime 不影响解压结果，只用来换一份字节（x-medusa 的摘要变体按 body 的 MD5 选）。
	writer.ModTime = time.Unix(int64(1483228800+salt), 0)
	if _, err = writer.Write(body); err != nil {
		return nil, err
	}
	if err = writer.Close(); err != nil {
		return nil, err
	}
	return output.Bytes(), nil
}
