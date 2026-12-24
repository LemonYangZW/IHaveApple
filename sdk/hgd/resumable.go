package main

import (
	"context"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"os"
	"strconv"
	"strings"
	"time"
)

// stallTimeoutConn 给每次底层网络 Read 设置滑动超时，防止弱网半开连接长时间假死。
type stallTimeoutConn struct {
	net.Conn
	readTimeout time.Duration
}

func (c *stallTimeoutConn) Read(b []byte) (int, error) {
	if c.readTimeout > 0 {
		_ = c.Conn.SetReadDeadline(time.Now().Add(c.readTimeout))
	}
	return c.Conn.Read(b)
}

func newResilientDownloadClient(readStallTimeout time.Duration) *http.Client {
	dialer := &net.Dialer{
		Timeout:   10 * time.Second,
		KeepAlive: 15 * time.Second,
	}
	tr := &http.Transport{
		DialContext: func(ctx context.Context, network, addr string) (net.Conn, error) {
			conn, err := dialer.DialContext(ctx, network, addr)
			if err != nil {
				return nil, err
			}
			return &stallTimeoutConn{Conn: conn, readTimeout: readStallTimeout}, nil
		},
		TLSHandshakeTimeout:   10 * time.Second,
		ResponseHeaderTimeout: 15 * time.Second,
		ExpectContinueTimeout: 2 * time.Second,
		IdleConnTimeout:       60 * time.Second,
		MaxIdleConns:          16,
		MaxIdleConnsPerHost:   8,
	}
	return &http.Client{Transport: tr}
}

// downloadWithResume 支持 HTTP Range 断点续传、卡死连接自断与指数退避重试。
// 弱网下下载到一半断开时不会丢弃已下字节，直接从断点继续拉取直至完整性校验通过。
func downloadWithResume(ctx context.Context, client *http.Client, url, tmpPath string, maxAttempts int) error {
	return downloadWithResumeProgress(ctx, client, url, tmpPath, maxAttempts, nil)
}

// progressWriter 在每次写盘成功后通报「已落盘字节数 / 总长度」。
type progressWriter struct {
	w           io.Writer
	have, total int64
	report      func(have, total int64)
}

func (p *progressWriter) Write(b []byte) (int, error) {
	n, err := p.w.Write(b)
	if n > 0 {
		p.have += int64(n)
		p.report(p.have, p.total)
	}
	return n, err
}

// downloadWithResumeProgress 与 downloadWithResume 相同，另外在每次写盘后回调 onProgress，
// 供「边下边播」得知 tmpPath 里已有多少字节可读。被迫从头重下时 have 会从 0 重新增长。
func downloadWithResumeProgress(ctx context.Context, client *http.Client, url, tmpPath string, maxAttempts int, onProgress func(have, total int64)) error {
	if maxAttempts <= 0 {
		maxAttempts = 6
	}

	var expectedTotal int64 = -1
	var lastErr error

	for attempt := 0; attempt < maxAttempts; attempt++ {
		if attempt > 0 {
			backoff := time.Duration(300<<(attempt-1)) * time.Millisecond
			if backoff > 5*time.Second {
				backoff = 5 * time.Second
			}
			select {
			case <-ctx.Done():
				return ctx.Err()
			case <-time.After(backoff):
			}
		}

		var offset int64
		if fi, err := os.Stat(tmpPath); err == nil && fi.Size() > 0 {
			offset = fi.Size()
			if expectedTotal > 0 && offset == expectedTotal {
				return nil
			}
			if expectedTotal > 0 && offset > expectedTotal {
				_ = os.Remove(tmpPath)
				offset = 0
			}
		}

		req, err := http.NewRequestWithContext(ctx, http.MethodGet, url, nil)
		if err != nil {
			return err
		}
		if offset > 0 {
			req.Header.Set("Range", fmt.Sprintf("bytes=%d-", offset))
		}

		resp, err := client.Do(req)
		if err != nil {
			lastErr = err
			continue
		}

		// 处理 416 Range Not Satisfiable：说明本地大小与远端不一致，清零重下
		if resp.StatusCode == http.StatusRequestedRangeNotSatisfiable {
			resp.Body.Close()
			if expectedTotal > 0 && offset == expectedTotal {
				return nil
			}
			_ = os.Remove(tmpPath)
			expectedTotal = -1
			lastErr = fmt.Errorf("range not satisfiable at %d", offset)
			continue
		}

		if resp.StatusCode != http.StatusOK && resp.StatusCode != http.StatusPartialContent {
			resp.Body.Close()
			lastErr = fmt.Errorf("upstream status %d", resp.StatusCode)
			// 403/404/410 属于签名过期或资源失效，无须盲目重试 6 次
			if resp.StatusCode == http.StatusForbidden || resp.StatusCode == http.StatusNotFound || resp.StatusCode == http.StatusGone {
				return lastErr
			}
			continue
		}

		var flags int
		if resp.StatusCode == http.StatusPartialContent && offset > 0 {
			if total := parseContentRangeTotal(resp.Header.Get("Content-Range")); total > 0 {
				expectedTotal = total
			} else if resp.ContentLength > 0 {
				expectedTotal = offset + resp.ContentLength
			}
			flags = os.O_WRONLY | os.O_CREATE | os.O_APPEND
		} else {
			offset = 0
			if resp.ContentLength > 0 {
				expectedTotal = resp.ContentLength
			}
			flags = os.O_WRONLY | os.O_CREATE | os.O_TRUNC
		}

		f, err := os.OpenFile(tmpPath, flags, 0o644)
		if err != nil {
			resp.Body.Close()
			return err
		}

		var dst io.Writer = f
		if onProgress != nil {
			dst = &progressWriter{w: f, have: offset, total: expectedTotal, report: onProgress}
		}
		buf := make([]byte, 64*1024)
		written, copyErr := io.CopyBuffer(dst, resp.Body, buf)
		resp.Body.Close()
		closeErr := f.Close()

		if closeErr != nil {
			return closeErr
		}

		curSize := offset + written
		if copyErr != nil {
			// 保留 .part 已写入部分，下一轮直接 Range 续传！
			lastErr = copyErr
			continue
		}

		if expectedTotal > 0 && curSize < expectedTotal {
			lastErr = fmt.Errorf("short read: got %d want %d", curSize, expectedTotal)
			continue
		}
		if curSize <= 0 {
			lastErr = errors.New("empty response body")
			continue
		}
		return nil
	}

	return fmt.Errorf("download failed after %d attempts: %w", maxAttempts, lastErr)
}

func parseContentRangeTotal(header string) int64 {
	// e.g. "bytes 1024-4095/8192"
	slash := strings.LastIndexByte(header, '/')
	if slash < 0 || slash+1 >= len(header) {
		return -1
	}
	v, err := strconv.ParseInt(strings.TrimSpace(header[slash+1:]), 10, 64)
	if err != nil || v <= 0 {
		return -1
	}
	return v
}
