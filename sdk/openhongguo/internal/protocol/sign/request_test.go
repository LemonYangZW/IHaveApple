package sign

import (
	"net/url"
	"strings"
	"testing"
)

// SignPOST 必须在查询串里只放一个 _rticket：真机报文本身就是带着 _rticket
// 占位发出去的，签名器要在占位处填票，而不是再追加一个。重复的 _rticket
// 会被服务端判成无效报文（2026-12-02 全站播放空体的根因）。
func TestSignPOSTFillsTicketInPlace(t *testing.T) {
	pairs := [][2]string{
		{"device_platform", "android"},
		{"_rticket", ""},
		{"iid", "1598007048408988"},
	}
	query, headers := SignPOST(PathPlayerModel, pairs, 1796220802000, "1598007048159132", "7.4.3.32", []byte("{}"), nil)

	if n := strings.Count(query, "_rticket="); n != 1 {
		t.Fatalf("查询串里 _rticket 出现 %d 次，应为 1 次：%s", n, query)
	}
	if n := strings.Count(query, "ts="); n != 1 {
		t.Fatalf("查询串里 ts 出现 %d 次，应为 1 次：%s", n, query)
	}
	values, err := url.ParseQuery(query)
	if err != nil {
		t.Fatalf("查询串解析失败: %v", err)
	}
	if got, want := values.Get("_rticket"), headers["x-ss-req-ticket"]; got != want {
		t.Fatalf("_rticket=%q，x-ss-req-ticket=%q，两者应一致", got, want)
	}
	if values.Get("_rticket") == "" {
		t.Fatalf("_rticket 是空的：%s", query)
	}
	// 占位在中间，顺序要保住：iid 必须仍然排在 _rticket 后面。
	if strings.Index(query, "iid=") < strings.Index(query, "_rticket=") {
		t.Fatalf("_rticket 占位的位置被挪动了：%s", query)
	}
	if headers["x-khronos"] == "" || headers["x-khronos"] == "0" {
		t.Fatalf("x-khronos=%q，不应为空或 0", headers["x-khronos"])
	}
}
