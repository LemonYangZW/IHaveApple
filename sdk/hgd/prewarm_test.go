package main

import (
	"bytes"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"testing"
)

func TestHandlePrewarm_EmptyDefinitionUsesLocalReadyAndWarmingState(t *testing.T) {
	dir := t.TempDir()
	a := &app{
		cache:       dir,
		prewarmSem:  make(chan struct{}, 2),
		warming:     map[string]bool{},
		warmingDone: map[string]chan struct{}{},
	}

	// 1) 已落盘默认清晰度（1080p）时，def="" 直接 200 ready，不触碰上游 SDK（a.cl == nil 也不会 panic）
	epReady := "ep_ready_001"
	if err := os.WriteFile(filepath.Join(dir, epReady+"_1080p.mp4"), bytes.Repeat([]byte("A"), 40*1024), 0o644); err != nil {
		t.Fatalf("write cached file: %v", err)
	}

	req := httptest.NewRequest(http.MethodGet, "/v1/cache/prewarm/"+epReady, nil)
	req.SetPathValue("episodeID", epReady)
	rec := httptest.NewRecorder()
	a.handlePrewarm(rec, req)

	if rec.Code != http.StatusOK {
		t.Fatalf("expected 200 for cached ready episode, got %d (%s)", rec.Code, rec.Body.String())
	}
	var resp struct {
		State      string `json:"state"`
		Definition string `json:"definition"`
	}
	if err := json.Unmarshal(rec.Body.Bytes(), &resp); err != nil {
		t.Fatalf("unmarshal response: %v", err)
	}
	if resp.State != "ready" || resp.Definition != *quality {
		t.Fatalf("unexpected ready response: %+v", resp)
	}

	// 2) 正在预热（哪怕实际匹配的是 720p）时，def="" 直接 202 warming，不重复调上游
	epWarm := "ep_warming_002"
	final720 := a.cachePath(epWarm, "720p")
	done, ok := a.beginWarming(final720)
	if !ok {
		t.Fatalf("beginWarming should acquire first time")
	}
	defer a.endWarming(final720, done)

	// 二次 beginWarming 必须被去重拒绝
	if _, ok2 := a.beginWarming(final720); ok2 {
		t.Fatalf("duplicate beginWarming should return false")
	}

	req2 := httptest.NewRequest(http.MethodGet, "/v1/cache/prewarm/"+epWarm, nil)
	req2.SetPathValue("episodeID", epWarm)
	rec2 := httptest.NewRecorder()
	a.handlePrewarm(rec2, req2)

	if rec2.Code != http.StatusAccepted {
		t.Fatalf("expected 202 for warming episode, got %d (%s)", rec2.Code, rec2.Body.String())
	}
	resp = struct {
		State      string `json:"state"`
		Definition string `json:"definition"`
	}{}
	if err := json.Unmarshal(rec2.Body.Bytes(), &resp); err != nil {
		t.Fatalf("unmarshal warming response: %v", err)
	}
	if resp.State != "warming" || resp.Definition != "720p" {
		t.Fatalf("unexpected warming response: %+v", resp)
	}
}
