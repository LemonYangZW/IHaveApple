package main

import (
	"context"
	"errors"
	"fmt"
	"log"
	"time"

	"github.com/beilunyang/openhongguo/sdk"
	"github.com/beilunyang/openhongguo/sdk/model"
)

// resolvedPlayback 是一次上游解析的结果：播放模型 + 内容密钥。
type resolvedPlayback struct {
	pb    *model.Playback
	key   string
	until time.Time
}

const (
	resolveCacheMaxAge  = 10 * time.Minute // 即使上游地址还没过期，也不复用更久
	resolveExpiryMargin = 90 * time.Second // 地址过期前留出的余量（一集下载要用到它）
	resolveCacheMaxSize = 512
)

// resolvePlayback 返回某集的播放模型与内容密钥。
//
// 一次起播会先后经过 /v1/play、/v1/stream、/v1/cache/prewarm，以前每一步都各自向上游
// 解析一遍；上游本来就会对「用过的设备」回空体，多解析只会更容易被拒。现在同一集在
// 地址有效期内只解析一次，并发的请求合并成一次。
func (a *app) resolvePlayback(ctx context.Context, epID string) (*model.Playback, string, error) {
	for {
		a.rmu.Lock()
		if e, ok := a.resolved[epID]; ok {
			if time.Now().Before(e.until) {
				a.rmu.Unlock()
				return e.pb, e.key, nil
			}
			delete(a.resolved, epID)
		}
		if ch, busy := a.resolving[epID]; busy {
			a.rmu.Unlock()
			select {
			case <-ch:
				continue // 别人解析完了：成功就命中缓存，失败就轮到自己再试
			case <-ctx.Done():
				return nil, "", ctx.Err()
			}
		}
		ch := make(chan struct{})
		if a.resolving == nil {
			a.resolving = map[string]chan struct{}{}
		}
		a.resolving[epID] = ch
		a.rmu.Unlock()

		resolveFn := a.resolveFn
		if resolveFn == nil {
			resolveFn = a.resolveUpstream
		}
		pb, key, err := resolveFn(ctx, epID)

		a.rmu.Lock()
		delete(a.resolving, epID)
		if err == nil {
			a.storeResolvedLocked(epID, pb, key)
		}
		close(ch)
		a.rmu.Unlock()
		return pb, key, err
	}
}

func (a *app) resolveUpstream(ctx context.Context, epID string) (*model.Playback, string, error) {
	c, cancel := context.WithTimeout(ctx, 45*time.Second)
	defer cancel()

	pb, err := a.cl.ResolvePlayback(c, epID, sdk.PlaybackOptions{})
	if errors.Is(err, sdk.ErrDRMProtected) && pb != nil {
		err = nil // 加密分集属于正常返回
	}
	if err != nil {
		return nil, "", err
	}
	if pb == nil || len(pb.Streams) == 0 {
		return nil, "", errors.New("no streams")
	}

	// pb.Protected 的含义是「所有档位都加密」。上游也会下发混合的分集（比如只有 1080p 加密），
	// 这时 pb.Protected 为 false，但加密的那一档照样需要密钥——以前这里只看 pb.Protected，
	// 结果是这种分集的加密档位被当成明文原样落盘，播出来是花屏 / 黑屏。
	key := ""
	if pb.Protected || hasProtectedStream(pb) {
		keyed := *pb
		keyed.Protected = true // sdk.ContentKey 只认整集标记；密钥材料本身是分集级的
		ck, kerr := sdk.ContentKey(&keyed)
		switch {
		case kerr == nil:
			key = ck.Hex
		case pb.Protected:
			return nil, "", fmt.Errorf("content key: %w", kerr)
		default:
			// 还有明文档位可播：不让整集失败，resolve 会避开加密的档位
			log.Printf("混合加密分集取密钥失败 ep=%s: %v（将只使用未加密的档位）", epID, kerr)
		}
	}
	return pb, key, nil
}

func hasProtectedStream(pb *model.Playback) bool {
	for _, s := range pb.Streams {
		if s.Protected && !s.HLS && !s.Dash && s.URL != "" {
			return true
		}
	}
	return false
}

func (a *app) storeResolvedLocked(epID string, pb *model.Playback, key string) {
	now := time.Now()
	until := now.Add(resolveCacheMaxAge)
	if pb.ExpiresAt > 0 {
		if exp := time.Unix(pb.ExpiresAt, 0).Add(-resolveExpiryMargin); exp.Before(until) {
			until = exp
		}
	}
	if !until.After(now) {
		return // 地址马上过期，不值得缓存
	}
	if a.resolved == nil {
		a.resolved = map[string]resolvedPlayback{}
	}
	if len(a.resolved) >= resolveCacheMaxSize {
		for id, e := range a.resolved {
			if !now.Before(e.until) {
				delete(a.resolved, id)
			}
		}
		if len(a.resolved) >= resolveCacheMaxSize {
			clear(a.resolved)
		}
	}
	a.resolved[epID] = resolvedPlayback{pb: pb, key: key, until: until}
}

// dropResolved 丢弃某集的解析缓存（下载失败时调用：地址可能已失效，下次重新解析）。
func (a *app) dropResolved(epID string) {
	a.rmu.Lock()
	delete(a.resolved, epID)
	a.rmu.Unlock()
}

func (a *app) dropAllResolved() {
	a.rmu.Lock()
	clear(a.resolved)
	a.rmu.Unlock()
}
