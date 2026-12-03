package sign

// 本地探针：把播放端点「报文 × 档位 × 签名常量」扫一遍，看哪一组能让服务端回非空体。
// 不参与常规测试：不设置 OHG_PROBE=1 时直接跳过，也不会发起任何网络请求。
//
//	OHG_PROBE=1 OHG_PROBE_PROFILE=<档案.json> OHG_PROBE_EP=<集id> \
//	  go test ./internal/protocol/sign -run TestProbePlaybackKnobs -v
//
// 背景见 docs/pitfalls.md §33：播放器端点整条回 200 空体，video_tab 只有 B 档被接受。
// 这份探针用来定位「POST 到底缺哪一项」——一次跑完所有可疑维度，而不是每次只改一个地方。

import (
	"bytes"
	"compress/gzip"
	"crypto/md5"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"os"
	"strconv"
	"strings"
	"testing"
	"time"

	"github.com/beilunyang/openhongguo/internal/protocol"
)

type probeProfile struct {
	CDID        string `json:"cdid"`
	OpenUDID    string `json:"openudid"`
	DeviceID    string `json:"device_id_str"`
	InstallID   string `json:"install_id_str"`
	KlinkEGDI   string `json:"klink_egdi"`
	TTReq       string `json:"ttreq"`
	StoreRegion string `json:"store_region"`
	StoreSrc    string `json:"store_region_src"`
}

func (p probeProfile) identity() protocol.SearchIdentity {
	return protocol.SearchIdentity{
		DeviceID: p.DeviceID, InstallID: p.InstallID, CDID: p.CDID,
		OpenUDID: p.OpenUDID, KlinkEGDI: p.KlinkEGDI,
	}
}

const probeOrigin = "https://api5-normal-sinfonlinea.fqnovel.com"

func probeVersionName(code int) string {
	s := strconv.Itoa(code)
	return s[:1] + "." + s[2:3] + "." + s[3:]
}

func probeUA(code int) string {
	return fmt.Sprintf("%s/%d (Linux; U; Android 14; zh_CN; 23127PN0CC; Build/UKQ1.230804.001; Cronet/TTNetVersion:8d40f833 2026-03-03 QuicVersion:21ac1950 2025-11-18)",
		protocol.Package, code)
}

// bodySpec 描述一份报文的内容；salt 用来换字节（gzip 头 mtime / 明文尾随空白），
// 内容保持不变，只为让 x-medusa 落到本包实现的那两种摘要变体上。
type bodySpec struct {
	level  int
	dr     string
	mapKey string
	gzip   bool
}

func (s bodySpec) build(ep string, salt int) []byte {
	obj := map[string]any{
		"biz_param": map[string]any{
			"detail_page_version": 0, "device_level": s.level, "disable_digg_stat": false,
			"disable_video_relate_book": false, "need_all_video_definition": true,
			"need_mp4_align": false, "use_os_player": false, "use_server_dns": false,
			"video_platform": 1024,
		},
		"mixed_video_id_map": map[string][]string{s.mapKey: {ep}},
	}
	if s.dr != "" {
		obj["dr_scene"] = s.dr
	}
	raw, _ := json.Marshal(obj)
	if !s.gzip {
		return append(raw, bytes.Repeat([]byte{' '}, salt)...)
	}
	var buf bytes.Buffer
	w, _ := gzip.NewWriterLevel(&buf, gzip.BestCompression)
	w.ModTime = time.Unix(int64(1483228800+salt), 0)
	_, _ = w.Write(raw)
	_ = w.Close()
	return buf.Bytes()
}

// rekeyVersion 把查询串里的版本字段替换成指定版本号。
func rekeyVersion(pairs [][2]string, code int) [][2]string {
	out := make([][2]string, len(pairs))
	copy(out, pairs)
	v := strconv.Itoa(code)
	for i := range out {
		switch out[i][0] {
		case "version_code", "manifest_version_code", "update_version_code", "pv_player":
			out[i][1] = v
		case "version_name":
			out[i][1] = probeVersionName(code)
		}
	}
	return out
}

func TestProbePlaybackKnobs(t *testing.T) {
	if os.Getenv("OHG_PROBE") != "1" {
		t.Skip("设置 OHG_PROBE=1 才会发起网络请求（见文件头注释）")
	}
	ep := os.Getenv("OHG_PROBE_EP")
	if ep == "" {
		t.Fatal("需要 OHG_PROBE_EP=<集id>")
	}
	raw, err := os.ReadFile(os.Getenv("OHG_PROBE_PROFILE"))
	if err != nil {
		t.Fatalf("读档案失败: %v", err)
	}
	var p probeProfile
	if err = json.Unmarshal(raw, &p); err != nil {
		t.Fatalf("解析档案失败: %v", err)
	}
	id := p.identity()
	client := &http.Client{Timeout: 15 * time.Second}
	cookie := "passport_csrf_token=; passport_csrf_token_default=; store-region=" + p.StoreRegion +
		"; store-region-src=" + p.StoreSrc + "; install_id=" + p.InstallID + "; ttreq=" + p.TTReq

	type variant struct {
		name    string
		base    profileVars
		path    string
		version int
		body    bodySpec
		noTTDT  bool
		method  string // 空 = POST；"GET" 用来对照「同一个 video_tab 路径换方法」
		tabP    bool   // 用 VideoTabPairs（video_tab 的查询串）
		host    string // 空 = 默认 API host
	}
	mk := func(name string, base profileVars, path string, version int, body bodySpec) variant {
		return variant{name: name, base: base, path: path, version: version, body: body}
	}
	std := bodySpec{level: 1, dr: "player", mapKey: "1004", gzip: true}
	bBody := bodySpec{level: 4, dr: "", mapKey: "1004", gzip: false}

	var variants []variant
	for _, ord := range []struct {
		tag  string
		base profileVars
	}{{"A", profileA}, {"B", profileB}} {
		base := ord.base
		variants = append(variants,
			mk(ord.tag+"/基线 player/v1 gzip-L1-dr", base, protocol.PathPlaybackV5, 74332, std),
			mk(ord.tag+"/尾斜杠 player/v1/", base, protocol.PathPlaybackV5+"/", 74332, std),
			mk(ord.tag+"/multi_video_model/v1/ 明文", base, protocol.PathPlaybackV5B, 74332, bBody),
			mk(ord.tag+"/preload 端点", base, "/novel/player/multi_video_model/preload/v1", 74332, std),
			mk(ord.tag+"/dr_scene=feed", base, protocol.PathPlaybackV5, 74332, bodySpec{1, "feed", "1004", true}),
			mk(ord.tag+"/无 dr_scene", base, protocol.PathPlaybackV5, 74332, bodySpec{1, "", "1004", true}),
			mk(ord.tag+"/map key 9002", base, protocol.PathPlaybackV5, 74332, bodySpec{1, "player", "9002", true}),
			mk(ord.tag+"/map key 1002", base, protocol.PathPlaybackV5, 74332, bodySpec{1, "player", "1002", true}),
			mk(ord.tag+"/v7.4.5.32", base, protocol.PathPlaybackV5, 74532, std),
		)
	}
	// 单点替换 x-medusa 消息里的常量：字段 21（status）、SDK 版本串与 code、环境串。
	for _, st := range []int64{312, 369, 377} {
		v := profileA
		v.status = st
		variants = append(variants, mk(fmt.Sprintf("A/status=%d", st), v, protocol.PathPlaybackV5, 74332, std))
	}
	vB := profileA
	vB.envVersion, vB.sdkVersion, vB.sdkCode = "v04.06.04.03-bugfix", "v04.06.04-ml-android", 0x04060400
	variants = append(variants, mk("A/env=B 串", vB, protocol.PathPlaybackV5, 74332, std))
	vS := profileA
	vS.status = 377
	variants = append(variants, mk("A/status=377+env=A", vS, protocol.PathPlaybackV5, 74332, std))
	// 对照实验：GET video_tab 明明能过（B 档）。把同一个路径/查询串改成 POST 再发一次，
	// 若 POST 也空 → 问题在「方法 + 报文」，不在端点被关；若 POST 有体 → 端点被单独关了。
	postTab := mk("B/POST 打 video_tab 路径", profileB, protocol.PathVideoTab, 74332, bodySpec{level: 1, dr: "player", mapKey: "1004", gzip: false})
	postTab.method, postTab.tabP = "POST", true
	variants = append(variants, postTab)
	getTab := mk("B/GET video_tab（对照，应非空）", profileB, protocol.PathVideoTab, 74332, bodySpec{})
	getTab.method, getTab.tabP = "GET", true
	variants = append(variants, getTab)

	// host 对照：§2 说 reading.snssdk.com 也能跑
	for _, h := range []struct{ name, host string }{
		{"A/reading.snssdk.com", "https://reading.snssdk.com"},
		{"B/reading.snssdk.com", "https://reading.snssdk.com"},
	} {
		base := profileA
		if strings.HasPrefix(h.name, "B/") {
			base = profileB
		}
		v := mk(h.name, base, protocol.PathPlaybackV5, 74332, std)
		v.host = h.host
		variants = append(variants, v)
	}

	// 空值的 x-tt-dt 有时反而被判异常
	noTTDT := mk("A/不带 x-tt-dt", profileA, protocol.PathPlaybackV5, 74332, std)
	noTTDT.noTTDT = true
	variants = append(variants, noTTDT)

	only := os.Getenv("OHG_PROBE_ONLY")
	fails := 0
	for _, v := range variants {
		if only != "" && !strings.Contains(v.name, only) {
			continue
		}
		now := time.Now().UnixMilli()
		version := probeVersionName(v.version)
		pairs := rekeyVersion(protocol.PlaybackV5Pairs(id), v.version)
		if v.tabP {
			pairs = rekeyVersion(protocol.VideoTabPairs(ep, id), v.version)
		}
		dev := VideoTabDevice{AppVersion: version, Channel: "xiaomi_8662_64", Model: "23127PN0CC", Brand: "Xiaomi"}

		var query string
		var headers map[string]string
		var body []byte
		var serr error
		for salt := 0; salt < 40; salt++ {
			body = v.body.build(ep, salt)
			profileMu.Lock()
			setProfile(v.base)
			query, headers, serr = signSealed(v.path, pairs, body, now+int64(salt)*31, p.DeviceID, version, dev)
			profileMu.Unlock()
			if serr == nil {
				break
			}
		}
		if serr != nil {
			t.Logf("%-36s 签署失败: %v", v.name, serr)
			continue
		}

		host := probeOrigin
		if v.host != "" {
			host = v.host
		}
		url := host + v.path + "?" + query
		method := v.method
		if method == "" {
			method = "POST"
		}
		var payload io.Reader
		if method != "GET" {
			payload = bytes.NewReader(body)
		}
		req, rerr := http.NewRequest(method, url, payload)
		if rerr != nil {
			t.Fatalf("构造请求失败: %v", rerr)
		}
		for k, val := range headers {
			req.Header.Set(k, val)
		}
		req.Header.Set("User-Agent", probeUA(v.version))
		req.Header.Set("Accept", "application/json; charset=utf-8,application/x-protobuf")
		req.Header.Set("x-ss-dp", protocol.AID)
		req.Header.Set("lc", "101")
		req.Header.Set("x-xs-from-web", "0")
		req.Header.Set("Cookie", cookie)
		req.Header.Set("x-reading-request", protocol.ReadingRequestID(now, int32(now%100000)))
		if v.body.gzip && method != "GET" {
			req.Header.Set("Content-Encoding", "gzip")
		}
		if v.noTTDT {
			req.Header.Del("x-tt-dt")
		}
		if method != "GET" {
			sum := md5.Sum(body)
			req.Header.Set("x-ss-stub", strings.ToUpper(hex.EncodeToString(sum[:])))
		} else {
			req.Header.Del("x-ss-stub")
		}

		resp, derr := client.Do(req)
		if derr != nil {
			t.Logf("%-36s 请求失败: %v", v.name, derr)
			continue
		}
		respBody, _ := io.ReadAll(io.LimitReader(resp.Body, 1<<20))
		_ = resp.Body.Close()
		note := ""
		if len(respBody) == 0 {
			fails++
		} else {
			note = " <- " + strings.TrimSpace(strings.SplitN(string(respBody), "\n", 2)[0])
			if len(note) > 130 {
				note = note[:130]
			}
		}
		t.Logf("%-36s %-6d %d%s", v.name, len(respBody), resp.StatusCode, note)
		time.Sleep(300 * time.Millisecond)
	}
	t.Logf("空体 %d / 共 %d 组", fails, len(variants))
}

// TestProbeDigestInputs 扫「x-medusa 摘要到底把什么算进去了」这一维。
// 现象：POST 播放端点回 200 空体，但同一套签名给 GET video_tab 就过（§33）。
// 若摘要的输入组合和我们以为的不一样，本地算出来的摘要永远对不上，表现就是恒空体 —— 但不会报错。
//
//	OHG_PROBE=1 OHG_PROBE_DIGEST=1 ... go test ./internal/protocol/sign -run TestProbeDigestInputs -v
func TestProbeDigestInputs(t *testing.T) {
	if os.Getenv("OHG_PROBE_DIGEST") != "1" {
		t.Skip("设置 OHG_PROBE_DIGEST=1 才跑")
	}
	ep := os.Getenv("OHG_PROBE_EP")
	raw, err := os.ReadFile(os.Getenv("OHG_PROBE_PROFILE"))
	if err != nil {
		t.Fatalf("读档案失败: %v", err)
	}
	var p probeProfile
	if err = json.Unmarshal(raw, &p); err != nil {
		t.Fatalf("解析档案失败: %v", err)
	}
	id := p.identity()
	client := &http.Client{Timeout: 15 * time.Second}
	cookie := "passport_csrf_token=; passport_csrf_token_default=; store-region=" + p.StoreRegion +
		"; store-region-src=" + p.StoreSrc + "; install_id=" + p.InstallID + "; ttreq=" + p.TTReq

	spec := bodySpec{level: 1, dr: "player", mapKey: "1004", gzip: true}
	version := probeVersionName(74332)
	dev := VideoTabDevice{AppVersion: version, Channel: "xiaomi_8662_64", Model: "23127PN0CC", Brand: "Xiaomi"}

	type digestCase struct {
		name      string
		query     string // "" = 原样查询串（含 _rticket）
		bodyMD5Of string // "gzip" | "raw" | "stub" | "empty"
	}
	cases := []digestCase{
		{"基线（查询串 + gzip body）", "", "gzip"},
		{"摘要用解压后的 JSON", "", "raw"},
		{"摘要用 x-ss-stub 十六进制串", "", "stub"},
		{"摘要不含 body（零 MD5）", "", "empty"},
		{"查询串去掉 _rticket 再算", "no_rticket", "gzip"},
		{"查询串去掉 ts/_rticket 再算", "no_ts", "gzip"},
	}

	for _, ord := range []struct {
		tag  string
		base profileVars
	}{{"A", profileA}, {"B", profileB}} {
		for _, c := range cases {
			pairs := rekeyVersion(protocol.PlaybackV5Pairs(id), 74332)

			profileMu.Lock()
			setProfile(ord.base)
			profileMu.Unlock()

			// 摘要变体只实现了 16 种里的 2 种（§31）。实测：固定设备 + 固定 body 时，
			// 变体只在 {1, 8} 之间来回，推 ts 推不动 —— 必须换 body 字节才能跳组。
			// 所以这里同时扫 salt（换字节）和 ts（换查询串），直到落到变体 5 / 12 上。
			var query string
			var base map[string]string
			var ts uint32
			var body []byte
			var in medusaV5Input
			ok := false
			now := time.Now().UnixMilli()
			for salt := 0; salt < 48 && !ok; salt++ {
				body = spec.build(ep, salt)
				for attempt := 0; attempt < 6 && !ok; attempt++ {
					now = time.Now().UnixMilli() + int64(attempt)*1000
					pairsForCall := make([][2]string, len(pairs))
					copy(pairsForCall, pairs)
					query, base = SignPOST(protocol.PathPlaybackV5, pairsForCall, now, p.DeviceID, version, nil, nil)
					fmt.Sscanf(base["x-khronos"], "%d", &ts)

					hashQuery := query
					switch c.query {
					case "no_rticket":
						hashQuery = stripQueryKey(query, "_rticket")
					case "no_ts":
						hashQuery = stripQueryKey(stripQueryKey(query, "_rticket"), "ts")
					}
					var hashBody []byte
					switch c.bodyMD5Of {
					case "gzip":
						hashBody = body
					case "raw":
						hashBody = spec.buildPlain(ep, salt)
					case "stub":
						sum := md5Raw(body)
						hashBody = []byte(strings.ToUpper(hex.EncodeToString(sum[:])))
					case "empty":
						hashBody = []byte{}
					}
					in = medusaV5Input{querySM3: sm3Sum([]byte(hashQuery)), bodyMD5: md5Raw(hashBody), ts: ts}
					in.digest, ok = f13V5(in.querySM3, in.bodyMD5, ts)
				}
			}
			if !ok {
				t.Logf("%-40s 48×6 次都没落到实现的摘要变体上，跳过", ord.tag+"/"+c.name)
				continue
			}
			msg := buildVideoTabMessage(videoTabMsg{
				DeviceID: p.DeviceID, Nonce: randomVideoTabNonce(25), Version: version,
				Channel: dev.Channel, Model: dev.Model, Brand: dev.Brand,
				TS: ts, MsgRand: int64(time.Now().UnixNano() & 0x7fffffff),
				Digest: in.digest[:], Sm3: in.querySM3[:6], Counters: videoTabCounters,
				DevT1: int64(ts)*1000 - 2023, DevT2: int64(ts)*1000 + 48,
			})
			headers := map[string]string{}
			for k, v := range base {
				headers[k] = v
			}
			headers["x-medusa"] = sealMedusaV5(msg, in, drawEntropy(now).medusaRandom(), videoTabFlags)

			req, _ := http.NewRequest("POST", probeOrigin+protocol.PathPlaybackV5+"?"+query, bytes.NewReader(body))
			for k, v := range headers {
				req.Header.Set(k, v)
			}
			req.Header.Set("User-Agent", probeUA(74332))
			req.Header.Set("Accept", "application/json; charset=utf-8,application/x-protobuf")
			req.Header.Set("x-ss-dp", protocol.AID)
			req.Header.Set("lc", "101")
			req.Header.Set("x-xs-from-web", "0")
			req.Header.Set("Cookie", cookie)
			req.Header.Set("x-reading-request", protocol.ReadingRequestID(now, int32(now%100000)))
			req.Header.Set("Content-Encoding", "gzip")
			sum := md5Raw(body)
			req.Header.Set("x-ss-stub", strings.ToUpper(hex.EncodeToString(sum[:])))

			resp, derr := client.Do(req)
			if derr != nil {
				t.Logf("%-40s 请求失败: %v", c.name, derr)
				continue
			}
			respBody, _ := io.ReadAll(io.LimitReader(resp.Body, 1<<20))
			_ = resp.Body.Close()
			note := ""
			if len(respBody) > 0 {
				note = " <- " + strings.TrimSpace(strings.SplitN(string(respBody), "\n", 2)[0])
				if len(note) > 120 {
					note = note[:120]
				}
			}
			t.Logf("%-40s %-6d %d%s", ord.tag+"/"+c.name, len(respBody), resp.StatusCode, note)
			time.Sleep(300 * time.Millisecond)
		}
	}
}

// buildPlain 返回同一份内容的明文 JSON（用来做「摘要按解压结果算」的对照）。
func (s bodySpec) buildPlain(ep string, salt int) []byte {
	c := s
	c.gzip = false
	return c.build(ep, salt)
}

func stripQueryKey(query, key string) string {
	parts := strings.Split(query, "&")
	out := parts[:0]
	for _, kv := range parts {
		if strings.HasPrefix(kv, key+"=") {
			continue
		}
		out = append(out, kv)
	}
	return strings.Join(out, "&")
}

// jsonUnmarshalImpl 只给调试用，避免 import 顺序问题。
func jsonUnmarshalImpl(b []byte, v any) error { return json.Unmarshal(b, v) }
