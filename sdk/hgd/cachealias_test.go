package main

import (
	"bytes"
	"context"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/beilunyang/openhongguo/sdk/model"
)

// writeCacheFile 在测试缓存目录里放一个「已落盘」的分集文件。
func writeCacheFile(t *testing.T, a *app, epID, def string, body []byte, age time.Duration) string {
	t.Helper()
	p := a.cachePath(epID, def)
	if err := os.WriteFile(p, body, 0o644); err != nil {
		t.Fatalf("write cache file: %v", err)
	}
	if age > 0 {
		when := time.Now().Add(-age)
		if err := os.Chtimes(p, when, when); err != nil {
			t.Fatalf("chtimes: %v", err)
		}
	}
	return p
}

func TestAlias_RequestedDefinitionHitsTheFallbackFile(t *testing.T) {
	_, plain, _ := buildEncryptedMP4(t, 12, 4096)
	a := newTestApp(t)
	writeCacheFile(t, a, "ep1", "720p", plain, 0)

	if _, ok := a.exactCached("ep1", "1080p"); ok {
		t.Fatalf("without an alias a 1080p request must not silently hit the 720p file")
	}

	a.rememberAlias("ep1", "1080p", "720p")
	if def, ok := a.exactCached("ep1", "1080p"); !ok || def != "720p" {
		t.Fatalf("alias must resolve 1080p -> 720p, got %q %v", def, ok)
	}

	// 别名指向的文件被淘汰了：不能把不存在的文件报成已缓存
	if err := os.Remove(a.cachePath("ep1", "720p")); err != nil {
		t.Fatal(err)
	}
	if _, ok := a.exactCached("ep1", "1080p"); ok {
		t.Fatalf("alias to a missing file must not count as cached")
	}

	// 过期的别名要作废并清掉，好让下一次重新向上游确认
	writeCacheFile(t, a, "ep1", "720p", plain, 0)
	old := time.Now().Add(-aliasTTL - time.Hour)
	if err := os.Chtimes(a.aliasPath("ep1", "1080p"), old, old); err != nil {
		t.Fatal(err)
	}
	if _, ok := a.exactCached("ep1", "1080p"); ok {
		t.Fatalf("expired alias must be ignored")
	}
	if _, err := os.Stat(a.aliasPath("ep1", "1080p")); !os.IsNotExist(err) {
		t.Fatalf("expired alias file should have been removed (err=%v)", err)
	}
}

func TestAlias_RejectsNamesThatCouldEscapeTheCacheDir(t *testing.T) {
	a := newTestApp(t)
	outside := filepath.Join(filepath.Dir(a.cache), "escaped_1080p.alias")
	for _, c := range []struct{ ep, req, actual string }{
		{`..\escaped`, "1080p", "720p"},
		{"../escaped", "1080p", "720p"},
		{"ep1", `..\..\x`, "720p"},
		{"ep1", "1080p", `..\..\x`},
		{"ep1", "1080p", "720p/../../x"},
		{"", "1080p", "720p"},
	} {
		a.rememberAlias(c.ep, c.req, c.actual)
		if _, ok := a.aliasTarget(c.ep, c.req); ok {
			t.Fatalf("unsafe alias accepted: %+v", c)
		}
	}
	if _, err := os.Stat(outside); !os.IsNotExist(err) {
		t.Fatalf("alias written outside the cache dir (err=%v)", err)
	}
	entries, _ := os.ReadDir(a.cache)
	if len(entries) != 0 {
		t.Fatalf("unsafe alias left files behind: %v", entries)
	}

	// 手工放进来的别名文件内容不合法时也不能被采信
	if err := os.WriteFile(a.aliasPath("ep2", "1080p"), []byte(`..\..\evil`), 0o644); err != nil {
		t.Fatal(err)
	}
	if target, ok := a.aliasTarget("ep2", "1080p"); ok {
		t.Fatalf("alias with unsafe content accepted: %q", target)
	}
}

func TestResolve_RecordsAliasOnFallbackAndClearsItWhenTierAppears(t *testing.T) {
	a := newTestApp(t)
	streams := []model.Stream{{Definition: "720p", Height: 720, URL: "http://upstream.invalid/720"}}
	a.resolveFn = func(ctx context.Context, epID string) (*model.Playback, string, error) {
		return &model.Playback{EpisodeID: epID, ExpiresAt: time.Now().Unix() + 3600, Streams: streams}, "", nil
	}

	_, st, _, err := a.resolve(context.Background(), "ep3", "1080p")
	if err != nil || st.Definition != "720p" {
		t.Fatalf("expected fallback to 720p, got %+v err=%v", st, err)
	}
	if target, ok := a.aliasTarget("ep3", "1080p"); !ok || target != "720p" {
		t.Fatalf("fallback must be recorded as alias 1080p -> 720p, got %q %v", target, ok)
	}

	// 上游后来补上了 1080p：别名必须撤掉，否则会一直停在 720p
	streams = append(streams, model.Stream{Definition: "1080p", Height: 1080, URL: "http://upstream.invalid/1080"})
	a.dropResolved("ep3")
	_, st, _, err = a.resolve(context.Background(), "ep3", "1080p")
	if err != nil || st.Definition != "1080p" {
		t.Fatalf("expected the real 1080p tier, got %+v err=%v", st, err)
	}
	if _, ok := a.aliasTarget("ep3", "1080p"); ok {
		t.Fatalf("alias must be cleared once the requested tier exists upstream")
	}
}

func TestHandlePrewarm_AliasedCacheIsReadyWithoutUpstream(t *testing.T) {
	_, plain, _ := buildEncryptedMP4(t, 12, 4096)
	a := newTestApp(t)
	a.resolveFn = func(ctx context.Context, epID string) (*model.Playback, string, error) {
		t.Errorf("prewarm of an already cached (aliased) episode must not hit upstream")
		return nil, "", context.Canceled
	}
	writeCacheFile(t, a, "ep4", "720p", plain, 0)
	a.rememberAlias("ep4", "1080p", "720p")

	req := httptest.NewRequest(http.MethodGet, "/v1/cache/prewarm/ep4?definition=1080p", nil)
	req.SetPathValue("episodeID", "ep4")
	rec := httptest.NewRecorder()
	a.handlePrewarm(rec, req)
	if rec.Code != http.StatusOK || !strings.Contains(rec.Body.String(), `"ready"`) || !strings.Contains(rec.Body.String(), `"720p"`) {
		t.Fatalf("unexpected prewarm response: %d %s", rec.Code, rec.Body.String())
	}
}

func TestTrimCache_EvictsLeastRecentlyPlayedNotOldestDownload(t *testing.T) {
	prev := *maxCacheMB
	*maxCacheMB = 1
	t.Cleanup(func() { *maxCacheMB = prev })

	a := newTestApp(t)
	body := bytes.Repeat([]byte{0x5a}, 700*1024)
	watching := writeCacheFile(t, a, "watching", "1080p", body, 6*time.Hour) // 下得最早，但用户正在看
	stale := writeCacheFile(t, a, "stale", "1080p", body, 3*time.Hour)       // 下得晚，之后再没播过

	req := httptest.NewRequest(http.MethodGet, "/v1/stream/watching?definition=1080p", nil)
	rec := httptest.NewRecorder()
	a.serveCached(rec, req, "watching", "1080p")
	if rec.Code != http.StatusOK || rec.Body.Len() != len(body) {
		t.Fatalf("serveCached failed: %d (%d bytes)", rec.Code, rec.Body.Len())
	}

	a.trimCache()
	if _, err := os.Stat(watching); err != nil {
		t.Fatalf("the episode that was just played must survive the trim: %v", err)
	}
	if _, err := os.Stat(stale); !os.IsNotExist(err) {
		t.Fatalf("the episode not played since download should have been evicted (err=%v)", err)
	}
}

func TestBackgroundFill_YieldsWhileForegroundDownloadIsRunning(t *testing.T) {
	prev := bgYieldBudget
	bgYieldBudget = 10 * time.Second
	t.Cleanup(func() { bgYieldBudget = prev })

	enc, plain, _ := buildEncryptedMP4(t, 40, 4096) // 多块，保证后台下载有机会在块之间让路
	fgRelease := make(chan struct{})
	fgUpstream := gatedUpstream(t, enc, len(enc)/2, fgRelease, nil)
	open := make(chan struct{})
	close(open)
	bgUpstream := gatedUpstream(t, enc, len(enc)/2, open, nil)

	a := newTestApp(t)
	fg := a.startFill("playing", "1080p", fgUpstream.URL, liveTestKeyHex, true)
	deadline := time.Now().Add(3 * time.Second)
	for a.fgFills.Load() != 1 {
		if time.Now().After(deadline) {
			t.Fatalf("foreground fill was never counted as foreground")
		}
		time.Sleep(5 * time.Millisecond)
	}

	bg := a.startFill("preload", "1080p", bgUpstream.URL, liveTestKeyHex, false)
	time.Sleep(500 * time.Millisecond)
	if st := bg.snapshot(); st.finished {
		t.Fatalf("background fill finished while the foreground download was still running (have=%d total=%d)", st.have, st.total)
	}

	close(fgRelease)
	ctx, cancel := context.WithTimeout(context.Background(), 8*time.Second)
	defer cancel()
	if err := fg.wait(ctx); err != nil {
		t.Fatalf("foreground fill: %v", err)
	}
	if err := bg.wait(ctx); err != nil {
		t.Fatalf("background fill must resume once the foreground is done: %v", err)
	}
	for _, ep := range []string{"playing", "preload"} {
		cached, err := os.ReadFile(a.cachePath(ep, "1080p"))
		if err != nil || !bytes.Equal(cached, plain) {
			t.Fatalf("%s: cached file mismatch (err=%v)", ep, err)
		}
	}
	if n := a.fgFills.Load(); n != 0 {
		t.Fatalf("foreground counter leaked: %d", n)
	}
}

func TestBackgroundFill_StopsYieldingAfterItsBudget(t *testing.T) {
	prev := bgYieldBudget
	bgYieldBudget = 200 * time.Millisecond
	t.Cleanup(func() { bgYieldBudget = prev })

	enc, plain, _ := buildEncryptedMP4(t, 40, 4096)
	fgRelease := make(chan struct{})
	fgUpstream := gatedUpstream(t, enc, len(enc)/2, fgRelease, nil) // 前台一直卡着（弱网）
	open := make(chan struct{})
	close(open)
	bgUpstream := gatedUpstream(t, enc, len(enc)/2, open, nil)

	a := newTestApp(t)
	fg := a.startFill("playing", "1080p", fgUpstream.URL, liveTestKeyHex, true)
	deadline := time.Now().Add(3 * time.Second)
	for a.fgFills.Load() != 1 {
		if time.Now().After(deadline) {
			t.Fatalf("foreground fill was never counted as foreground")
		}
		time.Sleep(5 * time.Millisecond)
	}

	bg := a.startFill("preload", "1080p", bgUpstream.URL, liveTestKeyHex, false)
	ctx, cancel := context.WithTimeout(context.Background(), 8*time.Second)
	defer cancel()
	if err := bg.wait(ctx); err != nil {
		t.Fatalf("background fill must not be parked forever behind a stalled foreground: %v", err)
	}
	if fg.snapshot().finished {
		t.Fatalf("test setup broken: the foreground fill was supposed to still be stalled")
	}
	cached, err := os.ReadFile(a.cachePath("preload", "1080p"))
	if err != nil || !bytes.Equal(cached, plain) {
		t.Fatalf("cached file mismatch (err=%v)", err)
	}

	// 收尾：放行前台并等它结束，否则它还开着 .part，临时目录删不掉
	close(fgRelease)
	if err := fg.wait(ctx); err != nil {
		t.Fatalf("foreground fill: %v", err)
	}
}

// 上游会下发「只有部分档位加密」的分集：整集标记 Protected=false，但加密的那一档仍然需要密钥。
func TestResolve_MixedProtectionKeyFollowsTheChosenStream(t *testing.T) {
	a := newTestApp(t)
	key := "00112233445566778899aabbccddeeff"
	a.resolveFn = func(ctx context.Context, epID string) (*model.Playback, string, error) {
		return &model.Playback{
			EpisodeID: epID, ExpiresAt: time.Now().Unix() + 3600, Protected: false,
			Streams: []model.Stream{
				{Definition: "720p", Height: 720, URL: "http://upstream.invalid/720"},
				{Definition: "1080p", Height: 1080, URL: "http://upstream.invalid/1080", Protected: true},
			},
		}, key, nil
	}

	_, st, k, err := a.resolve(context.Background(), "mixed", "1080p")
	if err != nil || st.Definition != "1080p" || k != key {
		t.Fatalf("the encrypted tier must come with the content key, got def=%v key=%q err=%v", st, k, err)
	}
	_, st, k, err = a.resolve(context.Background(), "mixed", "720p")
	if err != nil || st.Definition != "720p" || k != "" {
		t.Fatalf("a clear tier must not be handed a decryption key, got def=%v key=%q err=%v", st, k, err)
	}

	// 密钥拿不到：加密档位只会播出密文，必须避开它退到明文档
	key = ""
	a.dropResolved("mixed")
	_, st, k, err = a.resolve(context.Background(), "mixed", "1080p")
	if err != nil || st.Definition != "720p" || k != "" {
		t.Fatalf("without a key the encrypted tier must be skipped, got def=%v key=%q err=%v", st, k, err)
	}
}

// 历史版本会把没解密的密文原样落盘：这种文件必须被识别出来并拒收 / 清理。
func TestStillEncryptedCacheFileIsRejectedAndPurged(t *testing.T) {
	enc, plain, _ := buildEncryptedMP4(t, 12, 4096)
	a := newTestApp(t)

	stale := writeCacheFile(t, a, "old", "1080p", enc, 0)
	if a.cacheReady("old", "1080p") {
		t.Fatalf("a cache file that is still encrypted must not be reported as ready")
	}
	if _, err := os.Stat(stale); !os.IsNotExist(err) {
		t.Fatalf("the still-encrypted cache file should have been removed (err=%v)", err)
	}

	writeCacheFile(t, a, "good", "1080p", plain, 0)
	if !a.cacheReady("good", "1080p") {
		t.Fatalf("a properly decrypted cache file must stay ready")
	}

	// 下载完没解密（没拿到密钥）的临时文件不能改名成正式缓存
	tmp := a.cachePath("fresh", "1080p") + ".part"
	if err := os.WriteFile(tmp, enc, 0o644); err != nil {
		t.Fatal(err)
	}
	if err := a.commitPart(tmp, a.cachePath("fresh", "1080p"), "fresh", "1080p"); err == nil {
		t.Fatalf("committing a still-encrypted file must fail")
	}
	if _, err := os.Stat(a.cachePath("fresh", "1080p")); !os.IsNotExist(err) {
		t.Fatalf("still-encrypted file was committed to the cache (err=%v)", err)
	}
}
