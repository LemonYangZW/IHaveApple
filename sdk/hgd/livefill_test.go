package main

import (
	"bytes"
	"context"
	"crypto/aes"
	"crypto/cipher"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/beilunyang/openhongguo/sdk/model"
	"hgd/internal/cenc"
)

const liveTestKeyHex = "00112233445566778899aabbccddeeff"

func liveBox(typ string, payload []byte) []byte {
	out := make([]byte, 8+len(payload))
	binary.BigEndian.PutUint32(out[0:4], uint32(len(out)))
	copy(out[4:8], typ)
	copy(out[8:], payload)
	return out
}

func liveFullBox(typ string, flags uint32, payload []byte) []byte {
	body := make([]byte, 4+len(payload))
	body[1], body[2], body[3] = byte(flags>>16), byte(flags>>8), byte(flags)
	copy(body[4:], payload)
	return liveBox(typ, body)
}

// buildEncryptedMP4 构造一个 moov 在前的 CENC 加密 MP4（单轨、整样本加密），
// 返回密文文件、期望的明文文件（= DecryptFile 之后的样子）以及 mdat 负载的起始偏移。
func buildEncryptedMP4(t *testing.T, sampleCount, sampleSize int) (enc, plain []byte, dataStart int) {
	t.Helper()
	key, _ := hex.DecodeString(liveTestKeyHex)
	blk, err := aes.NewCipher(key)
	if err != nil {
		t.Fatal(err)
	}

	frma := liveBox("frma", []byte("hvc1"))
	tencBody := make([]byte, 20)
	tencBody[3] = 8
	sinf := liveBox("sinf", append(frma, liveBox("schi", liveFullBox("tenc", 0, tencBody))...))
	encv := liveBox("encv", append(make([]byte, 78), sinf...))
	stsdPayload := make([]byte, 4+len(encv))
	binary.BigEndian.PutUint32(stsdPayload, 1)
	copy(stsdPayload[4:], encv)

	stsz := make([]byte, 8+4*sampleCount)
	binary.BigEndian.PutUint32(stsz[4:], uint32(sampleCount))
	stco := make([]byte, 4+4*sampleCount)
	binary.BigEndian.PutUint32(stco, uint32(sampleCount))
	var senc bytes.Buffer
	_ = binary.Write(&senc, binary.BigEndian, uint32(sampleCount))
	ivs := make([][]byte, sampleCount)
	for i := range ivs {
		ivs[i] = []byte{byte(i + 1), 0x5a, 0, 0, 0, 0, 0xff, byte(0xf0 + i)}
		binary.BigEndian.PutUint32(stsz[8+4*i:], uint32(sampleSize))
		senc.Write(ivs[i])
	}
	stsc := make([]byte, 4+12)
	binary.BigEndian.PutUint32(stsc[0:], 1)
	binary.BigEndian.PutUint32(stsc[4:], 1)
	binary.BigEndian.PutUint32(stsc[8:], 1)
	binary.BigEndian.PutUint32(stsc[12:], 1)
	tkhd := make([]byte, 16)
	binary.BigEndian.PutUint32(tkhd[8:], 1)

	stbl := liveBox("stbl", bytes.Join([][]byte{
		liveFullBox("stsd", 0, stsdPayload),
		liveFullBox("stsz", 0, stsz),
		liveFullBox("stsc", 0, stsc),
		liveFullBox("stco", 0, stco),
		liveFullBox("senc", 0, senc.Bytes()),
	}, nil))
	trak := liveBox("trak", append(liveFullBox("tkhd", 0, tkhd), liveBox("mdia", liveBox("minf", stbl))...))
	ftyp := liveBox("ftyp", []byte("isom\x00\x00\x02\x00isomiso2"))
	moov := liveBox("moov", trak)

	dataStart = len(ftyp) + len(moov) + 8
	stcoIdx := bytes.Index(moov, []byte("stco"))
	var payload []byte
	for i := 0; i < sampleCount; i++ {
		binary.BigEndian.PutUint32(moov[stcoIdx+12+4*i:], uint32(dataStart+len(payload)))
		sample := make([]byte, sampleSize)
		for j := range sample {
			sample[j] = byte(i*31 + j*7)
		}
		var iv16 [16]byte
		copy(iv16[:], ivs[i])
		cipher.NewCTR(blk, iv16[:]).XORKeyStream(sample, sample)
		payload = append(payload, sample...)
	}

	enc = bytes.Join([][]byte{ftyp, moov, liveBox("mdat", payload)}, nil)
	plain = append([]byte(nil), enc...)
	if err := cenc.DecryptBytes(plain, liveTestKeyHex); err != nil {
		t.Fatalf("reference decrypt failed: %v", err)
	}
	if bytes.Equal(plain, enc) {
		t.Fatalf("test file is not actually encrypted")
	}
	return enc, plain, dataStart
}

// gatedUpstream 模拟慢速上游：先吐前 gateAt 字节，然后一直卡到 release 关闭才吐剩下的。
func gatedUpstream(t *testing.T, body []byte, gateAt int, release <-chan struct{}, hits *atomic.Int32) *httptest.Server {
	t.Helper()
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if hits != nil {
			hits.Add(1)
		}
		w.Header().Set("Content-Length", strconv.Itoa(len(body)))
		w.WriteHeader(http.StatusOK)
		_, _ = w.Write(body[:gateAt])
		if fl, ok := w.(http.Flusher); ok {
			fl.Flush()
		}
		select {
		case <-release:
		case <-r.Context().Done():
			return
		}
		_, _ = w.Write(body[gateAt:])
	}))
	t.Cleanup(srv.Close)
	return srv
}

func newTestApp(t *testing.T) *app {
	t.Helper()
	return &app{
		cache:       t.TempDir(),
		dlClient:    newResilientDownloadClient(5 * time.Second),
		prewarmSem:  make(chan struct{}, 2),
		warming:     map[string]bool{},
		warmingDone: map[string]chan struct{}{},
	}
}

// readWithin 在限定时间内读满 n 字节；读不到说明服务端还在等整集下完。
func readWithin(t *testing.T, r io.Reader, n int, d time.Duration, what string) []byte {
	t.Helper()
	buf := make([]byte, n)
	errc := make(chan error, 1)
	go func() {
		_, err := io.ReadFull(r, buf)
		errc <- err
	}()
	select {
	case err := <-errc:
		if err != nil {
			t.Fatalf("%s: read failed: %v", what, err)
		}
	case <-time.After(d):
		t.Fatalf("%s: no data within %v", what, d)
	}
	return buf
}

func TestServeLive_PlaysDecryptedBytesWhileStillDownloading(t *testing.T) {
	enc, plain, dataStart := buildEncryptedMP4(t, 12, 4096) // ~49 KB
	gateAt := dataStart + 2*4096 + 100                      // moov + 两个多样本之后卡住
	release := make(chan struct{})
	upstream := gatedUpstream(t, enc, gateAt, release, nil)

	a := newTestApp(t)
	lf := a.startFill("ep1", "1080p", upstream.URL, liveTestKeyHex, true)
	if lf == nil {
		t.Fatalf("startFill returned nil for an uncached episode")
	}
	player := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		a.serveLive(w, r, lf)
	}))
	defer player.Close()

	resp, err := http.Get(player.URL)
	if err != nil {
		t.Fatalf("player request failed: %v", err)
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK || resp.ContentLength != int64(len(plain)) {
		t.Fatalf("unexpected live response: status=%d content-length=%d want %d", resp.StatusCode, resp.ContentLength, len(plain))
	}

	// 上游还卡着没下完，播放器就必须已经拿到开头这一段明文（含改写后的 moov）
	head := readWithin(t, resp.Body, gateAt, 5*time.Second, "first bytes during download")
	if !bytes.Equal(head, plain[:gateAt]) {
		t.Fatalf("bytes served during download are not the decrypted content")
	}
	if _, err := os.Stat(a.cachePath("ep1", "1080p")); err == nil {
		t.Fatalf("cache file exists before the download finished; test is not exercising the live path")
	}

	// 下载中途的 Range 请求（已下载范围内）同样要给出明文
	req, _ := http.NewRequest(http.MethodGet, player.URL, nil)
	req.Header.Set("Range", fmt.Sprintf("bytes=%d-%d", dataStart+10, dataStart+4500))
	rresp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatalf("range request failed: %v", err)
	}
	rbody := readWithin(t, rresp.Body, 4491, 5*time.Second, "range during download")
	rresp.Body.Close()
	if rresp.StatusCode != http.StatusPartialContent || !bytes.Equal(rbody, plain[dataStart+10:dataStart+4501]) {
		t.Fatalf("range during download: status=%d, body mismatch=%v", rresp.StatusCode, !bytes.Equal(rbody, plain[dataStart+10:dataStart+4501]))
	}

	close(release)
	rest, err := io.ReadAll(resp.Body)
	if err != nil {
		t.Fatalf("reading the rest failed: %v", err)
	}
	if !bytes.Equal(rest, plain[gateAt:]) {
		t.Fatalf("remaining bytes do not match the decrypted content (got %d want %d)", len(rest), len(plain)-gateAt)
	}

	if err := lf.wait(context.Background()); err != nil {
		t.Fatalf("fill session failed: %v", err)
	}
	cached, err := os.ReadFile(a.cachePath("ep1", "1080p"))
	if err != nil || !bytes.Equal(cached, plain) {
		t.Fatalf("cached file must equal the decrypted content (err=%v)", err)
	}
	if _, err := os.Stat(a.cachePath("ep1", "1080p") + ".part"); !os.IsNotExist(err) {
		t.Fatalf(".part must be gone after commit (err=%v)", err)
	}
	if a.startFill("ep1", "1080p", upstream.URL, liveTestKeyHex, true) != nil {
		t.Fatalf("startFill must return nil once the episode is cached")
	}
}

func TestServeLive_MoovAtEndWaitsForWholeFile(t *testing.T) {
	enc, plain, dataStart := buildEncryptedMP4(t, 12, 4096)
	// 把 moov 挪到文件尾：ftyp + mdat + moov，并把 stco 里的偏移整体前移
	ftypLen := 24
	moov := append([]byte(nil), enc[ftypLen:dataStart-8]...)
	mdat := enc[dataStart-8:]
	stcoIdx := bytes.Index(moov, []byte("stco"))
	for i := 0; i < 12; i++ {
		off := binary.BigEndian.Uint32(moov[stcoIdx+12+4*i:])
		binary.BigEndian.PutUint32(moov[stcoIdx+12+4*i:], off-uint32(len(moov)))
	}
	tail := bytes.Join([][]byte{enc[:ftypLen], mdat, moov}, nil)
	want := append([]byte(nil), tail...)
	if err := cenc.DecryptBytes(want, liveTestKeyHex); err != nil {
		t.Fatalf("reference decrypt failed: %v", err)
	}
	_ = plain

	release := make(chan struct{})
	close(release)
	upstream := gatedUpstream(t, tail, len(tail)/2, release, nil)

	a := newTestApp(t)
	lf := a.startFill("ep2", "1080p", upstream.URL, liveTestKeyHex, true)
	rec := httptest.NewRecorder()
	if !a.serveLive(rec, httptest.NewRequest(http.MethodGet, "/v1/stream/ep2", nil), lf) {
		t.Fatalf("serveLive reported failure for a moov-at-end file")
	}
	if rec.Code != http.StatusOK || !bytes.Equal(rec.Body.Bytes(), want) {
		t.Fatalf("moov-at-end file must be served whole and decrypted: status=%d len=%d want=%d", rec.Code, rec.Body.Len(), len(want))
	}
}

func TestServeLive_FailedDownloadLetsCallerFallBack(t *testing.T) {
	upstream := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		http.Error(w, "gone", http.StatusForbidden)
	}))
	defer upstream.Close()

	a := newTestApp(t)
	a.resolved = map[string]resolvedPlayback{"ep3": {pb: &model.Playback{}, until: time.Now().Add(time.Minute)}}
	lf := a.startFill("ep3", "1080p", upstream.URL, liveTestKeyHex, true)
	rec := httptest.NewRecorder()
	if a.serveLive(rec, httptest.NewRequest(http.MethodGet, "/v1/stream/ep3", nil), lf) {
		t.Fatalf("serveLive must report failure (nothing written) when the download fails")
	}
	if rec.Body.Len() != 0 {
		t.Fatalf("no response bytes may be written before the caller's fallback")
	}
	if _, ok := a.resolved["ep3"]; ok {
		t.Fatalf("a failed download must drop the cached resolve result so the next try re-resolves")
	}
}

func TestStartFill_ForegroundDoesNotQueueBehindBackgroundPrewarm(t *testing.T) {
	enc, plain, _ := buildEncryptedMP4(t, 12, 4096)
	release := make(chan struct{})
	close(release)
	var hits atomic.Int32
	upstream := gatedUpstream(t, enc, len(enc)/2, release, &hits)

	a := newTestApp(t)
	// 后台预热名额已被别的下载占满
	a.prewarmSem <- struct{}{}
	a.prewarmSem <- struct{}{}

	bg := a.startFill("ep4", "1080p", upstream.URL, liveTestKeyHex, false)
	time.Sleep(200 * time.Millisecond)
	if hits.Load() != 0 || bg.snapshot().finished {
		t.Fatalf("background fill must wait for a prewarm slot (hits=%d)", hits.Load())
	}

	// 用户现在要播这一集：必须接管同一个会话并立刻开始，而不是排在预热后面
	fg := a.startFill("ep4", "1080p", upstream.URL, liveTestKeyHex, true)
	if fg != bg {
		t.Fatalf("foreground play must reuse the queued session, not start a second download")
	}
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	if err := fg.wait(ctx); err != nil {
		t.Fatalf("promoted fill did not complete: %v", err)
	}
	if hits.Load() != 1 {
		t.Fatalf("expected exactly one upstream download, got %d", hits.Load())
	}
	cached, err := os.ReadFile(a.cachePath("ep4", "1080p"))
	if err != nil || !bytes.Equal(cached, plain) {
		t.Fatalf("cached file mismatch after promoted fill (err=%v)", err)
	}
	if len(a.prewarmSem) != 2 {
		t.Fatalf("promoted fill must not take or release a prewarm slot (len=%d)", len(a.prewarmSem))
	}
}

func TestHandlePrewarm_PriorityPromotesQueuedFill(t *testing.T) {
	enc, _, _ := buildEncryptedMP4(t, 12, 4096)
	release := make(chan struct{})
	close(release)
	upstream := gatedUpstream(t, enc, len(enc)/2, release, nil)

	a := newTestApp(t)
	a.prewarmSem <- struct{}{}
	a.prewarmSem <- struct{}{}
	lf := a.startFill("ep5", "720p", upstream.URL, liveTestKeyHex, false)

	req := httptest.NewRequest(http.MethodGet, "/v1/cache/prewarm/ep5?definition=720p&priority=1", nil)
	req.SetPathValue("episodeID", "ep5")
	rec := httptest.NewRecorder()
	a.handlePrewarm(rec, req)
	if rec.Code != http.StatusAccepted || !strings.Contains(rec.Body.String(), `"warming"`) {
		t.Fatalf("unexpected prewarm response: %d %s", rec.Code, rec.Body.String())
	}
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	if err := lf.wait(ctx); err != nil {
		t.Fatalf("priority prewarm must release the queued fill: %v", err)
	}
}

func TestResolvePlayback_CachesAndCoalescesUpstreamCalls(t *testing.T) {
	var calls atomic.Int32
	fail := atomic.Bool{}
	expiresIn := atomic.Int64{}
	expiresIn.Store(3600)
	a := &app{}
	a.resolveFn = func(ctx context.Context, epID string) (*model.Playback, string, error) {
		calls.Add(1)
		time.Sleep(60 * time.Millisecond)
		if fail.Load() {
			return nil, "", errors.New("anonymous response was empty")
		}
		return &model.Playback{EpisodeID: epID, ExpiresAt: time.Now().Unix() + expiresIn.Load()}, "key-" + epID, nil
	}
	ctx := context.Background()

	// 一次起播的三步（play / stream / prewarm）并发打进来，只应向上游解析一次
	var wg sync.WaitGroup
	for i := 0; i < 8; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			pb, key, err := a.resolvePlayback(ctx, "epA")
			if err != nil || pb.EpisodeID != "epA" || key != "key-epA" {
				t.Errorf("unexpected resolve result: %v %v %v", pb, key, err)
			}
		}()
	}
	wg.Wait()
	if _, _, err := a.resolvePlayback(ctx, "epA"); err != nil || calls.Load() != 1 {
		t.Fatalf("same episode must hit upstream once, got %d calls (err=%v)", calls.Load(), err)
	}

	// 不同分集互不影响
	if _, _, err := a.resolvePlayback(ctx, "epB"); err != nil || calls.Load() != 2 {
		t.Fatalf("a different episode must resolve separately, got %d calls", calls.Load())
	}

	// 失败不缓存
	fail.Store(true)
	if _, _, err := a.resolvePlayback(ctx, "epC"); err == nil {
		t.Fatalf("expected the upstream error to surface")
	}
	fail.Store(false)
	if _, _, err := a.resolvePlayback(ctx, "epC"); err != nil || calls.Load() != 4 {
		t.Fatalf("errors must not be cached, got %d calls (err=%v)", calls.Load(), err)
	}

	// 地址快过期（余量内）的结果不复用
	expiresIn.Store(30)
	_, _, _ = a.resolvePlayback(ctx, "epD")
	_, _, _ = a.resolvePlayback(ctx, "epD")
	if calls.Load() != 6 {
		t.Fatalf("near-expiry results must not be reused, got %d calls", calls.Load())
	}

	// 主动失效后重新解析
	a.dropResolved("epA")
	_, _, _ = a.resolvePlayback(ctx, "epA")
	if calls.Load() != 7 {
		t.Fatalf("dropResolved must force a new upstream call, got %d calls", calls.Load())
	}
}

func TestParseSingleRange(t *testing.T) {
	cases := []struct {
		header            string
		start, end        int64
		partial, wantOKAY bool
	}{
		{"", 0, 99, false, true},
		{"bytes=0-", 0, 99, true, true},
		{"bytes=10-19", 10, 19, true, true},
		{"bytes=90-500", 90, 99, true, true},
		{"bytes=-10", 90, 99, true, true},
		{"bytes=0-9,20-29", 0, 99, false, true},
		{"bytes=100-", 0, 0, false, false},
		{"items=1-2", 0, 99, false, true},
	}
	for _, c := range cases {
		s, e, p, ok := parseSingleRange(c.header, 100)
		if s != c.start || e != c.end || p != c.partial || ok != c.wantOKAY {
			t.Errorf("parseSingleRange(%q) = (%d,%d,%v,%v), want (%d,%d,%v,%v)", c.header, s, e, p, ok, c.start, c.end, c.partial, c.wantOKAY)
		}
	}
}
