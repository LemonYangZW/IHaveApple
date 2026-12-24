package main

import (
	"context"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"log"
	"net/http"
	"os"
	"os/exec"
	"strconv"
	"strings"
	"sync"
	"time"

	"hgd/internal/cenc"
)

// fillMode 决定「正在下载的一集」能不能边下边播。
type fillMode int

const (
	fillPending fillMode = iota // 还没下到 moov，暂时无法判断
	fillLive                    // 可以边下载边解密边回传
	fillWhole                   // 只能等整文件落盘（moov 在文件尾、分段文件、长度未知、已转入 ffmpeg 回退等）
)

// liveFill 是一集的下载会话：同一集同一档只会有一个，后台预热和前台播放共用它。
//
// 下载端把密文顺序写进 .part，并通过 onProgress 通报进度；播放端（serveLive）按块读取
// 已落到 .part 的密文，经 cenc.View 变成明文后回传给播放器，所以首帧不必等整集下完。
// 落盘流程本身没有变：下载完成 → 原地 DecryptFile → 改名为正式缓存文件。
type liveFill struct {
	final string // 正式缓存文件
	part  string // 下载中的临时文件（密文）
	key   string // 内容密钥（hex），空 = 未加密

	// promote 关闭表示前台要播这一集：还在后台预热队列里排队的会话立刻放行，不再等名额。
	promote     chan struct{}
	promoteOnce sync.Once

	// ioMu：播放端每读一块持读锁；下载端「原地解密 + 改名」持写锁。
	// Windows 上文件被别的句柄占用时改不了名，这把锁保证改名那一刻没有读者开着 .part。
	ioMu sync.RWMutex

	mu        sync.Mutex
	notify    chan struct{} // 状态变化广播：每次变化关闭旧通道并换新
	have      int64         // .part 已落盘的字节数
	total     int64         // 文件总长度，<=0 表示未知
	mode      fillMode
	view      *cenc.View // fillLive 时有效；nil = 未加密直通
	scanPos   int64      // 找 moov 时已扫过的顶层 box 位置
	finalized bool       // 已改名为正式缓存文件
	finished  bool       // 会话结束（成功或失败）
	err       error

	yielded time.Duration // 这次下载已经为前台让路暂停了多久（只在下载协程里读写）
}

// bgYieldBudget 是一次后台下载最多为前台让路多久。前台那一集正常几秒就下完；
// 设上限是为了弱网下后台下载不至于被无限期挂起、把上游连接和签名地址拖到过期。
var bgYieldBudget = 20 * time.Second

// yieldToForeground 在后台下载每写完一块后调用：只要有前台下载在跑，就先停手不读流。
// TCP 收不动了对端自然降速，带宽就回到正在播的那一集上。自己被提为前台时立刻返回。
func (a *app) yieldToForeground(lf *liveFill) {
	if a.fgFills.Load() == 0 {
		return
	}
	for a.fgFills.Load() > 0 && lf.yielded < bgYieldBudget {
		const step = 50 * time.Millisecond
		select {
		case <-lf.promote:
			return
		case <-time.After(step):
			lf.yielded += step
		}
	}
}

type fillState struct {
	have, total int64
	mode        fillMode
	finalized   bool
	finished    bool
	err         error
	notify      <-chan struct{}
}

func newLiveFill(final, key string) *liveFill {
	return &liveFill{
		final:   final,
		part:    final + ".part",
		key:     key,
		promote: make(chan struct{}),
		notify:  make(chan struct{}),
	}
}

func (lf *liveFill) promoteNow() {
	lf.promoteOnce.Do(func() { close(lf.promote) })
}

func (lf *liveFill) snapshot() fillState {
	lf.mu.Lock()
	defer lf.mu.Unlock()
	return fillState{
		have: lf.have, total: lf.total, mode: lf.mode,
		finalized: lf.finalized, finished: lf.finished, err: lf.err,
		notify: lf.notify,
	}
}

func (lf *liveFill) broadcastLocked() {
	close(lf.notify)
	lf.notify = make(chan struct{})
}

// onProgress 由下载端在每次写盘后调用。断点续传被迫从头重下时 have 会回退，
// 内容与之前完全相同，播放端只需多等一会儿。
func (lf *liveFill) onProgress(have, total int64) {
	lf.mu.Lock()
	defer lf.mu.Unlock()
	lf.have = have
	if total > 0 {
		lf.total = total
	}
	if lf.mode == fillPending {
		lf.tryInitViewLocked()
	}
	lf.broadcastLocked()
}

// tryInitViewLocked 在已下载的前缀里找 moov；找到就建立解密视图。
// moov 没下全时直接返回，等下一次进度回调再试。
func (lf *liveFill) tryInitViewLocked() {
	if lf.total <= 0 {
		lf.mode = fillWhole // 上游没给长度，没法给播放器声明 Content-Length / 支持 Range
		return
	}
	f, err := os.Open(lf.part)
	if err != nil {
		return
	}
	defer f.Close()

	for {
		if lf.scanPos+16 > lf.have {
			return // 头部还没下够
		}
		var hdr [16]byte
		if _, err := f.ReadAt(hdr[:], lf.scanPos); err != nil {
			return
		}
		size := int64(binary.BigEndian.Uint32(hdr[0:4]))
		typ := string(hdr[4:8])
		headerSize := int64(8)
		switch size {
		case 1:
			size = int64(binary.BigEndian.Uint64(hdr[8:16]))
			headerSize = 16
		case 0:
			size = lf.total - lf.scanPos
		}
		if size < headerSize || lf.scanPos+size > lf.total {
			lf.mode = fillWhole
			return
		}

		switch typ {
		case "moov":
			if size > 64*1024*1024 {
				lf.mode = fillWhole
				return
			}
			if lf.scanPos+size > lf.have {
				return // moov 还没下全
			}
			if lf.key == "" {
				lf.mode = fillLive // 未加密：直通
				return
			}
			moov := make([]byte, size)
			if _, err := io.ReadFull(io.NewSectionReader(f, lf.scanPos, size), moov); err != nil {
				return
			}
			view, verr := cenc.NewView(moov, lf.scanPos, lf.key)
			if verr != nil {
				log.Printf("边下边播不可用，改为整集落盘后播放 %s: %v", baseName(lf.final), verr)
				lf.mode = fillWhole
				return
			}
			lf.view = view
			lf.mode = fillLive
			return
		case "mdat", "moof":
			// moov 在媒体数据之后（或分段文件）：播放器必须等整个文件
			lf.mode = fillWhole
			return
		}
		lf.scanPos += size
	}
}

// markWhole 表示 .part 里的字节不再能接着已发出的内容往下发（下载端转入了 ffmpeg 回退）。
func (lf *liveFill) markWhole() {
	lf.mu.Lock()
	defer lf.mu.Unlock()
	lf.mode = fillWhole
	lf.view = nil
	lf.broadcastLocked()
}

// markFinalized 在持有 ioMu 写锁、且 .part 已改名为正式文件后调用。
func (lf *liveFill) markFinalized() {
	lf.mu.Lock()
	defer lf.mu.Unlock()
	lf.finalized = true
	if fi, err := os.Stat(lf.final); err == nil {
		lf.total = fi.Size()
		lf.have = fi.Size()
	}
	lf.broadcastLocked()
}

func (lf *liveFill) finish(err error) {
	lf.mu.Lock()
	defer lf.mu.Unlock()
	lf.finished = true
	lf.err = err
	if !lf.finalized && err == nil {
		lf.err = errors.New("cache fill ended without a file")
	}
	if lf.mode == fillPending {
		lf.mode = fillWhole
	}
	lf.broadcastLocked()
}

// wait 阻塞到会话结束，返回它的最终结果。
func (lf *liveFill) wait(ctx context.Context) error {
	for {
		st := lf.snapshot()
		if st.finished {
			return st.err
		}
		select {
		case <-st.notify:
		case <-ctx.Done():
			return ctx.Err()
		}
	}
}

// readAt 读出文件 off 处的明文：落盘前读 .part 的密文再过解密视图，落盘后直接读正式文件。
func (lf *liveFill) readAt(p []byte, off int64) (int, error) {
	lf.ioMu.RLock()
	defer lf.ioMu.RUnlock()

	lf.mu.Lock()
	finalized, view := lf.finalized, lf.view
	lf.mu.Unlock()

	path := lf.part
	if finalized {
		path = lf.final
	}
	f, err := os.Open(path)
	if err != nil {
		return 0, err
	}
	n, err := f.ReadAt(p, off)
	_ = f.Close()
	if n > 0 {
		if !finalized {
			view.Apply(p[:n], off)
		}
		return n, nil
	}
	return 0, err
}

func baseName(p string) string {
	if i := strings.LastIndexAny(p, `/\`); i >= 0 {
		return p[i+1:]
	}
	return p
}

// ---------- 下载会话的登记与执行 ----------

// startFill 确保某集有且只有一个下载会话在跑，并返回它；已经落盘时返回 nil。
//
// foreground=true 表示「现在就要播」：不排后台预热队列；如果这一集已经在后台排队，
// 会被立刻放行。以前前台播放会原地等排队中的后台任务，当前集反而排在预热后面。
func (a *app) startFill(epID, def, upstream, key string, foreground bool) *liveFill {
	if a.cacheReady(epID, def) {
		return nil
	}
	final := a.cachePath(epID, def)

	a.mu.Lock()
	if lf := a.fills[final]; lf != nil {
		a.mu.Unlock()
		if foreground {
			lf.promoteNow()
		}
		return lf
	}
	lf := newLiveFill(final, key)
	done := make(chan struct{})
	if a.fills == nil {
		a.fills = map[string]*liveFill{}
	}
	if a.warming == nil {
		a.warming = map[string]bool{}
	}
	if a.warmingDone == nil {
		a.warmingDone = map[string]chan struct{}{}
	}
	a.fills[final] = lf
	a.warming[final] = true
	a.warmingDone[final] = done
	a.mu.Unlock()

	if foreground {
		lf.promoteNow()
	}
	go a.runFill(lf, done, epID, def, upstream, key)
	return lf
}

// promoteFill 把一集正在排队的后台下载提到前台优先级（没有会话时什么也不做）。
func (a *app) promoteFill(epID, def string) {
	a.mu.Lock()
	lf := a.fills[a.cachePath(epID, def)]
	a.mu.Unlock()
	if lf != nil {
		lf.promoteNow()
	}
}

func (a *app) runFill(lf *liveFill, done chan struct{}, epID, def, upstream, key string) {
	defer a.endWarming(lf.final, done)
	var err error
	defer func() { lf.finish(err) }()

	// 后台预热受 prewarmSem 限流；被前台点名（promote）的会话不占名额、不排队
	select {
	case <-lf.promote:
	default:
		select {
		case a.prewarmSem <- struct{}{}:
			defer func() { <-a.prewarmSem }()
		case <-lf.promote:
		}
	}

	if a.cacheReady(epID, def) {
		lf.ioMu.Lock()
		lf.markFinalized()
		lf.ioMu.Unlock()
		return
	}

	// 从被前台点名的那一刻起到下载结束，这一集计入「前台下载」，其余后台下载为它让路
	fillDone := make(chan struct{})
	defer close(fillDone)
	go func() {
		select {
		case <-lf.promote:
			a.fgFills.Add(1)
			<-fillDone
			a.fgFills.Add(-1)
		case <-fillDone:
		}
	}()

	err = a.fillCacheBody(lf, epID, def, upstream, key)
}

// fillCacheBody 把整集下载、解密并落盘为普通 mp4（支持任意 seek）。
func (a *app) fillCacheBody(lf *liveFill, epID, def, upstream, key string) error {
	final, tmp := lf.final, lf.part
	ctx, cancel := context.WithTimeout(context.Background(), 6*time.Minute)
	defer cancel()

	client := a.dlClient
	if client == nil {
		client = newResilientDownloadClient(15 * time.Second)
	}

	// 优先纯 Go：断点续传下载（进度实时通报给播放端）→ 原地 AES-NI 解密
	err := downloadWithResumeProgress(ctx, client, upstream, tmp, 6, func(have, total int64) {
		lf.onProgress(have, total)
		a.yieldToForeground(lf)
	})
	if err == nil {
		lf.ioMu.Lock()
		if key != "" {
			err = cenc.DecryptFile(tmp, key)
		}
		if err == nil {
			if err = a.commitPart(tmp, final, epID, def); err == nil {
				lf.markFinalized()
			}
			lf.ioMu.Unlock()
			if err == nil {
				a.trimCache()
			}
			return err
		}
		lf.ioMu.Unlock()
	}

	log.Printf("纯 Go 解密回退 ep=%s: %v", epID, err)
	// 之后 .part 会被删除或由 ffmpeg 重写，已发出的字节接不上了；上游地址也可能已失效
	lf.markWhole()
	a.dropResolved(epID)
	_ = os.Remove(tmp)
	if a.ff == "" {
		return err
	}

	args := []string{"-v", "error", "-nostdin", "-y", "-tls_verify", "0"}
	if key != "" {
		args = append(args, "-decryption_key", key)
	}
	args = append(args,
		"-i", upstream,
		"-c", "copy",
		"-movflags", "+faststart",
		"-f", "mp4", tmp,
	)
	cmd := exec.CommandContext(ctx, a.ff, args...)
	cmd.Stderr = logWriter("ffmpeg/fill " + epID)
	if ferr := cmd.Run(); ferr != nil {
		_ = os.Remove(tmp)
		log.Printf("预热失败 %s: %v", epID, ferr)
		return ferr
	}

	lf.ioMu.Lock()
	cerr := a.commitPart(tmp, final, epID, def)
	if cerr == nil {
		lf.markFinalized()
	}
	lf.ioMu.Unlock()
	if cerr == nil {
		a.trimCache()
	}
	return cerr
}

// commitPart 校验下载好的临时文件并改名为正式缓存文件；不合格的直接丢弃。
func (a *app) commitPart(tmp, final, epID, def string) error {
	if fi, err := os.Stat(tmp); err != nil || fi.Size() < 32*1024 {
		_ = os.Remove(tmp)
		return errors.New("cache file missing or too small")
	}
	if hasUnplayableVideoCodec(tmp) {
		log.Printf("丢弃不可播放的缓存文件（ByteVC2 编码或未解密）ep=%s def=%s", epID, def)
		_ = os.Remove(tmp)
		return errors.New("unplayable cache file (bytevc2 codec or still encrypted)")
	}
	if err := os.Rename(tmp, final); err != nil {
		_ = os.Remove(tmp)
		return err
	}
	log.Printf("预热完成 %s -> %s", epID, baseName(final))
	return nil
}

// ---------- 边下边播 ----------

// serveLive 把一个下载会话回传给播放器。返回 false 表示下载失败且还没写过任何响应，
// 调用方可以改走别的回退路径；返回 true 表示已经处理完（含客户端断开）。
func (a *app) serveLive(w http.ResponseWriter, r *http.Request, lf *liveFill) bool {
	ctx := r.Context()

	// 等到能决定怎么发：可以边下边播 / 只能等整文件 / 已经结束
	var st fillState
	for {
		st = lf.snapshot()
		if st.finished || st.mode != fillPending {
			break
		}
		select {
		case <-st.notify:
		case <-ctx.Done():
			return true
		}
	}

	if st.mode != fillLive || st.finished {
		// 走不了边下边播：等整集落盘后按静态文件发（Range/seek 由标准库处理）
		if err := lf.wait(ctx); err != nil {
			return ctx.Err() != nil
		}
		w.Header().Set("Content-Type", "video/mp4")
		w.Header().Set("Accept-Ranges", "bytes")
		http.ServeFile(w, r, lf.final)
		return true
	}

	total := st.total
	start, end, partial, ok := parseSingleRange(r.Header.Get("Range"), total)
	if !ok {
		w.Header().Set("Content-Range", fmt.Sprintf("bytes */%d", total))
		http.Error(w, "range not satisfiable", http.StatusRequestedRangeNotSatisfiable)
		return true
	}

	h := w.Header()
	h.Set("Content-Type", "video/mp4")
	h.Set("Accept-Ranges", "bytes")
	h.Set("Cache-Control", "no-store")
	h.Set("Content-Length", strconv.FormatInt(end-start+1, 10))
	if partial {
		h.Set("Content-Range", fmt.Sprintf("bytes %d-%d/%d", start, end, total))
		w.WriteHeader(http.StatusPartialContent)
	} else {
		w.WriteHeader(http.StatusOK)
	}
	if r.Method == http.MethodHead {
		return true
	}
	flusher, _ := w.(http.Flusher)
	if flusher != nil {
		flusher.Flush() // 先把响应头发出去，播放器不必干等
	}

	// 提前返回（下载失败 / 字节接不上 / 读盘持续失败）时响应体不足 Content-Length，
	// 标准库会直接断开连接，播放器按网络错误走自己的重试。
	buf := make([]byte, 256*1024)
	readFailures := 0
	for pos := start; pos <= end; {
		st := lf.snapshot()
		if st.mode != fillLive || (st.finished && st.err != nil) {
			return true
		}
		avail := st.have
		if st.finalized {
			avail = st.total
		}
		if avail <= pos {
			if st.finished {
				return true
			}
			select {
			case <-st.notify:
			case <-ctx.Done():
				return true
			}
			continue
		}

		want := min(int64(len(buf)), avail-pos, end+1-pos)
		n, _ := lf.readAt(buf[:want], pos)
		if n == 0 {
			// 断点续传从头重下、或文件刚被改名的瞬间：稍等再读
			if readFailures++; readFailures > 60 {
				return true
			}
			select {
			case <-time.After(50 * time.Millisecond):
			case <-ctx.Done():
				return true
			}
			continue
		}
		readFailures = 0
		if _, werr := w.Write(buf[:n]); werr != nil {
			return true
		}
		if flusher != nil {
			flusher.Flush()
		}
		pos += int64(n)
	}
	return true
}

// parseSingleRange 解析 "bytes=a-b" / "bytes=a-" / "bytes=-n"。
// 没有 Range 或是多段 Range 时按整文件处理；起点越界返回 ok=false。
func parseSingleRange(header string, total int64) (start, end int64, partial, ok bool) {
	full := func() (int64, int64, bool, bool) { return 0, total - 1, false, true }
	spec, found := strings.CutPrefix(strings.TrimSpace(header), "bytes=")
	if !found || strings.Contains(spec, ",") {
		return full()
	}
	first, last, found := strings.Cut(strings.TrimSpace(spec), "-")
	if !found {
		return full()
	}
	first, last = strings.TrimSpace(first), strings.TrimSpace(last)

	if first == "" { // 末尾 n 字节
		n, err := strconv.ParseInt(last, 10, 64)
		if err != nil || n <= 0 {
			return full()
		}
		return max(0, total-n), total - 1, true, true
	}
	s, err := strconv.ParseInt(first, 10, 64)
	if err != nil || s < 0 {
		return full()
	}
	if s >= total {
		return 0, 0, false, false
	}
	e := total - 1
	if last != "" {
		if v, err := strconv.ParseInt(last, 10, 64); err == nil && v >= s {
			e = min(v, total-1)
		}
	}
	return s, e, true, true
}
