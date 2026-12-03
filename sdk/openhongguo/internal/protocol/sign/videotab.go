package sign

import (
	"encoding/hex"
	"fmt"
	"strings"
	"time"
)

// VideoTab 是取流请求里的设备形态（2026-11-25 对齐可见客户端，
// 2026-11-26 用真机 logcat 的播放器请求复核）。
// 服务端只校验 x-medusa：它的消息体必须与查询串（POST 时还包括 body）一致，
// 否则回 200 空体。
type VideoTabDevice struct {
	AppVersion string
	Channel    string
	Model      string
	Brand      string
}

// 取流端点。video_tab 是信息流预览接口（回退用），播放器端点才是官方客户端
// 真正调用的那一个。
const (
	PathVideoTab    = "/reading/bookapi/video_tab/multi_video_model/v1/"
	PathPlayerModel = "/novel/player/multi_video_model/player/v1"
)

type videoTabMsg struct {
	DeviceID string
	Nonce    string
	Version  string
	Channel  string
	Model    string
	Brand    string
	TS       uint32
	MsgRand  int64
	Digest   []byte
	Sm3      []byte
	Counters []byte
	Env13    []byte
	DevT1    int64
	DevT2    int64
}

var videoTabFlags = []byte{0x44, 0x80, 0, 0, 0, 0, 0, 0}

// 计数器与环保留可见客户端的取值：服务端只校验它们与设备形状自洽，
// 不要求与真机逐字节一致（MiniReel 也是自己造的）。
var videoTabCounters = []byte{0x08, 0xe2, 0x04, 0x10, 0x08, 0x18, 0xbe, 0xe1, 0x54, 0x28, 0xc4, 0xec, 0xfc, 0x89, 0x0c}
var videoTabEnv13 = []byte{0x08, 0xd0, 0xdd, 0xb3, 0xb0, 0x0d, 0x10, 0x03, 0x20, 0x90, 0x03}

func buildVideoTabMessage(m videoTabMsg) []byte {
	dev := concat(
		protoSInt(1, 1), protoSInt(2, 2), protoString(3, appID), protoString(4, m.DeviceID),
		protoString(5, m.Nonce), protoString(6, noPerm),
		protoSInt(7, noPermInt), protoSInt(8, noPermInt), protoSInt(9, 3), protoSInt(10, noPermInt),
		protoString(11, notSet), protoString(12, "Asia/Shanghai,8"), protoString(13, "zh_CN"),
		protoSInt(14, 4),
		protoFloat(16, 0), protoFloat(17, 0), protoFloat(18, 0), protoFloat(19, 0), protoFloat(20, 0), protoFloat(21, 0),
		protoString(22, "12"), protoSInt(23, 41), protoSInt(24, 36),
		protoSInt(25, m.DevT1), protoSInt(26, m.DevT1), protoSInt(27, m.DevT1), protoSInt(28, m.DevT2), protoSInt(29, -1),
		protoString(30, m.Model), protoString(31, m.Brand), protoString(32, m.Model), protoString(33, m.Model),
		protoString(34, m.Brand), protoString(35, m.Brand), protoString(36, m.Brand), protoSInt(38, 31),
	)
	env := concat(
		protoSInt(1, 104), protoSInt(2, 247235599), protoSInt(3, 247235596), protoSInt(5, 7),
		protoString(6, medusaV5EnvVersion), protoSInt(7, 10482), protoString(8, m.Channel),
		protoBytes(12, dev), protoBytes(13, videoTabEnv13), protoString(14, m.Version),
	)
	return concat(
		protoBytes(1, playbackV5Magic),
		protoSInt(2, 5),
		protoSInt(3, m.MsgRand),
		protoString(4, appID),
		protoString(5, m.DeviceID),
		protoString(6, playbackV5License),
		protoString(7, m.Version),
		protoString(8, medusaV5SDKVersion),
		protoSInt(9, int64(medusaV5SDKCode)),
		protoBytes(10, videoTabFlags),
		protoSInt(12, int64(m.TS)),
		protoBytes(13, m.Digest),
		protoBytes(14, m.Sm3),
		protoBytes(15, m.Counters),
		protoString(16, m.Nonce),
		protoSInt(17, int64(m.TS)),
		protoString(20, "none"),
		protoSInt(21, videoTabStatus),
		protoBytes(23, env),
		protoString(24, `{"cmr":16777216,"cmr2":16777216,"un_h":11,"vpn":0,"kd":0,"dyn":"","do":1,"tk":true}`),
	)
}

// SignVideoTab 为 video_tab 的查询串生成整套签名头（x-gorgon/argus/ladon + x-medusa/helios）。
// 返回实际要发送的查询串（含 _rticket）。
//
// 档位要显式传：服务端会在两档之间翻转（见 docs/pitfalls.md §30 / §33），
// 同一时刻只有一档的 video_tab 会被接受，另一档回 200 空体。
func SignVideoTab(profile PlaybackProfile, pairs [][2]string, nowMillis int64, deviceID, versionName string, dev VideoTabDevice) (string, map[string]string, error) {
	return signWithProfile(profile, PathVideoTab, pairs, nil, nowMillis, deviceID, versionName, dev)
}

// SignPlayerModel 为播放器取流端点生成整套签名头。和 video_tab 的区别是它带
// 请求体（biz_param + mixed_video_id_map 的 gzip）：x-medusa 的摘要要把 body
// 的 MD5 一起算进去，服务端才认（2026-11-26 实测）。
func SignPlayerModel(profile PlaybackProfile, path string, pairs [][2]string, body []byte, nowMillis int64, deviceID, versionName string, dev VideoTabDevice) (string, map[string]string, error) {
	return signWithProfile(profile, path, pairs, body, nowMillis, deviceID, versionName, dev)
}

// signWithProfile 在指定播放档位下签名，档位变量在锁内切换。
func signWithProfile(profile PlaybackProfile, path string, pairs [][2]string, body []byte, nowMillis int64, deviceID, versionName string, dev VideoTabDevice) (string, map[string]string, error) {
	defer lockProfile(profile)()
	return signSealed(path, pairs, body, nowMillis, deviceID, versionName, dev)
}

// signSealed 是 video_tab 与播放器端点共用的报文封装。
func signSealed(path string, pairs [][2]string, body []byte, nowMillis int64, deviceID, versionName string, dev VideoTabDevice) (string, map[string]string, error) {
	device := dev
	if device.AppVersion == "" {
		device.AppVersion = versionName
	}
	var query string
	var headers map[string]string
	var in medusaV5Input
	ok := false
	for attempt := int64(0); attempt < 64 && !ok; attempt++ {
		query, headers = SignPOST(path, pairs,
			nowMillis+attempt*1000, deviceID, versionName, nil, nil)
		// ts 必须取 SignPOST 实际发出去的那个 _rticket：pairs 里还留着一个空的
		// _rticket 占位（真机查询串的顺序），url.ParseQuery 取到的是它，ts 会变成 0。
		var ms int64
		fmt.Sscanf(headers["x-khronos"], "%d", &ms)
		in, ok = newMedusaV5Input(query, body, uint32(ms))
	}
	if !ok {
		// 这个 (查询串, body) 组合只落在本包未实现的摘要变体上；换一份等价的
		// body 字节就能换一组变体（见 ErrNoDigestVariant 的注释）。
		return "", nil, fmt.Errorf("%s: %w", path, ErrNoDigestVariant)
	}
	nonce := randomVideoTabNonce(25)
	msg := buildVideoTabMessage(videoTabMsg{
		DeviceID: deviceID, Nonce: nonce, Version: versionName,
		Channel: device.Channel, Model: device.Model, Brand: device.Brand,
		TS: in.ts, MsgRand: int64(time.Now().UnixNano() & 0x7fffffff),
		Digest: in.digest[:], Sm3: in.querySM3[:6], Counters: videoTabCounters,
		DevT1: int64(in.ts)*1000 - 2023, DevT2: int64(in.ts)*1000 + 48,
	})
	ent := drawEntropy(int64(in.ts) * 1000)
	if body != nil {
		sum := md5Raw(body)
		headers["x-ss-stub"] = strings.ToUpper(hex.EncodeToString(sum[:]))
	}
	headers["x-medusa"] = sealMedusaV5(msg, in, ent.medusaRandom(), videoTabFlags)
	headers["x-helios"] = heliosV5(in.ts, ent.HeliosRandom)
	headers["x-khronos"] = fmt.Sprintf("%d", in.ts)
	return query, headers, nil
}

func randomVideoTabNonce(n int) string {
	const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_"
	ent := drawEntropy(time.Now().UnixNano())
	seed := uint64(ent.MessageRandom)<<32 | uint64(ent.Random)
	out := make([]byte, n)
	for i := 0; i < n; i++ {
		seed = seed*6364136223846793005 + 1442695040888963407
		out[i] = alphabet[(seed>>33)%uint64(len(alphabet))]
	}
	return string(out)
}
