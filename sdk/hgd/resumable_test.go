package main

import (
	"bytes"
	"context"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

func TestDownloadWithResume_RecoversFromMidStreamDrops(t *testing.T) {
	payload := bytes.Repeat([]byte("IHAVEAPPLE_WEAK_NET_RESUMABLE_CHUNK_0123456789_"), 4000) // ~188 KB
	var calls atomic.Int32

	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		n := calls.Add(1)
		start := 0
		if rng := r.Header.Get("Range"); strings.HasPrefix(rng, "bytes=") {
			part := strings.TrimPrefix(rng, "bytes=")
			if dash := strings.IndexByte(part, '-'); dash > 0 {
				if v, err := strconv.Atoi(part[:dash]); err == nil && v >= 0 && v < len(payload) {
					start = v
				}
			}
		}

		if start > 0 {
			w.Header().Set("Content-Range", fmt.Sprintf("bytes %d-%d/%d", start, len(payload)-1, len(payload)))
			w.Header().Set("Content-Length", strconv.Itoa(len(payload)-start))
			w.WriteHeader(http.StatusPartialContent)
		} else {
			w.Header().Set("Content-Length", strconv.Itoa(len(payload)))
			w.WriteHeader(http.StatusOK)
		}

		// 前两次模拟弱网中途断流（每次只吐 60KB 就强行断开连接）
		chunk := payload[start:]
		if n <= 2 && len(chunk) > 60*1024 {
			_, _ = w.Write(chunk[:60*1024])
			if fl, ok := w.(http.Flusher); ok {
				fl.Flush()
			}
			if hj, ok := w.(http.Hijacker); ok {
				if conn, _, err := hj.Hijack(); err == nil {
					_ = conn.Close()
				}
			}
			return
		}
		_, _ = w.Write(chunk)
	}))
	defer srv.Close()

	tmp := filepath.Join(t.TempDir(), "ep_1080p.mp4.part")
	cl := newResilientDownloadClient(5 * time.Second)
	if err := downloadWithResume(context.Background(), cl, srv.URL, tmp, 6); err != nil {
		t.Fatalf("downloadWithResume failed: %v", err)
	}

	got, err := os.ReadFile(tmp)
	if err != nil {
		t.Fatalf("read result: %v", err)
	}
	if !bytes.Equal(got, payload) {
		t.Fatalf("resumed payload mismatch: got %d bytes want %d bytes", len(got), len(payload))
	}
	if calls.Load() != 3 {
		t.Fatalf("expected 3 HTTP calls (2 drops + 1 resume completion), got %d", calls.Load())
	}
}
