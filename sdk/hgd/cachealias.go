package main

import (
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"time"
)

// ---------------- 清晰度别名 ----------------
//
// 用户手选了某一档（比如 1080p），而这一集上游根本没有这一档时，pickStream 会回落到最高可播档，
// 文件于是以实际档位落盘（ep_720p.mp4）。之后每次再按 1080p 来问，ep_1080p.mp4 都不存在，
// 结果是：每次开播都要重新向上游解析、客户端的本地秒开永远不命中、断网时这一集直接播不了。
//
// 别名文件 ep_1080p.alias 里只写一行实际档位（"720p"），表示「这一集要 1080p 时，给的就是 720p」。
// 守护进程和客户端都认它；它有保质期，过期后会重新向上游确认一次（上游后来补了高清档就能换上）。

const (
	aliasTTL = 7 * 24 * time.Hour
	// 缓存文件被播放时刷新修改时间，供 trimCache 按「最近播放」而不是「下载时间」淘汰。
	// 间隔内重复播放不再重复写元数据。
	cacheTouchInterval = 10 * time.Minute
)

// safeCacheToken 限定可以拼进缓存文件名的片段，别名文件的名字和内容都必须过这一关。
func safeCacheToken(s string, maxLen int) bool {
	if s == "" || len(s) > maxLen {
		return false
	}
	for _, c := range s {
		switch {
		case c >= '0' && c <= '9', c >= 'a' && c <= 'z', c >= 'A' && c <= 'Z', c == '_', c == '-':
		default:
			return false
		}
	}
	return true
}

func (a *app) aliasPath(epID, def string) string {
	return filepath.Join(a.cache, fmt.Sprintf("%s_%s.alias", epID, strings.ToLower(def)))
}

// rememberAlias 记下「这一集请求 reqDef 时，上游实际给的是 actualDef」。
func (a *app) rememberAlias(epID, reqDef, actualDef string) {
	if !safeCacheToken(epID, 64) || !safeCacheToken(reqDef, 16) || !safeCacheToken(actualDef, 16) {
		return
	}
	if strings.EqualFold(reqDef, actualDef) {
		return
	}
	p := a.aliasPath(epID, reqDef)
	// 内容没变且还新鲜就不重写：resolve 每次播放都会走到这里
	if fi, err := os.Stat(p); err == nil && time.Since(fi.ModTime()) < aliasTTL/2 {
		if b, rerr := os.ReadFile(p); rerr == nil && strings.EqualFold(strings.TrimSpace(string(b)), actualDef) {
			return
		}
	}
	tmp := p + ".tmp"
	if err := os.WriteFile(tmp, []byte(actualDef), 0o644); err != nil {
		return
	}
	if err := os.Rename(tmp, p); err != nil {
		_ = os.Remove(tmp)
	}
}

// forgetAlias 在上游确实给出了请求的那一档时清掉旧别名。
func (a *app) forgetAlias(epID, reqDef string) {
	if !safeCacheToken(epID, 64) || !safeCacheToken(reqDef, 16) {
		return
	}
	_ = os.Remove(a.aliasPath(epID, reqDef))
}

// aliasTarget 返回 reqDef 的别名档位。只说明「有这条记录且没过期」，目标文件在不在由调用方判断。
func (a *app) aliasTarget(epID, reqDef string) (string, bool) {
	if !safeCacheToken(epID, 64) || !safeCacheToken(reqDef, 16) {
		return "", false
	}
	p := a.aliasPath(epID, reqDef)
	fi, err := os.Stat(p)
	if err != nil || fi.IsDir() || fi.Size() > 16 {
		return "", false
	}
	if time.Since(fi.ModTime()) > aliasTTL {
		_ = os.Remove(p)
		return "", false
	}
	b, err := os.ReadFile(p)
	if err != nil {
		return "", false
	}
	target := strings.TrimSpace(string(b))
	if !safeCacheToken(target, 16) || strings.EqualFold(target, reqDef) {
		return "", false
	}
	return target, true
}

// touchCacheFile 把缓存文件标记为「刚被播放过」。
func touchCacheFile(path string) {
	fi, err := os.Stat(path)
	if err != nil || time.Since(fi.ModTime()) < cacheTouchInterval {
		return
	}
	now := time.Now()
	_ = os.Chtimes(path, now, now)
}

// pruneStaleAliases 清掉过期的别名文件，以及目标缓存已被淘汰的别名（随 trimCache 一起跑）。
func (a *app) pruneStaleAliases(entries []os.DirEntry) {
	for _, e := range entries {
		name := e.Name()
		if e.IsDir() || !strings.HasSuffix(name, ".alias") {
			continue
		}
		p := filepath.Join(a.cache, name)
		info, err := e.Info()
		if err != nil {
			continue
		}
		if time.Since(info.ModTime()) > aliasTTL {
			_ = os.Remove(p)
			continue
		}
		epID, _, ok := strings.Cut(strings.TrimSuffix(name, ".alias"), "_")
		if !ok {
			_ = os.Remove(p)
			continue
		}
		b, rerr := os.ReadFile(p)
		target := strings.TrimSpace(string(b))
		if rerr != nil || !safeCacheToken(target, 16) {
			_ = os.Remove(p)
			continue
		}
		// 别名在解析时就写下了，目标文件可能还在下载：给足时间再判定「目标已被淘汰」
		if _, serr := os.Stat(a.cachePath(epID, target)); serr != nil && time.Since(info.ModTime()) > 15*time.Minute {
			_ = os.Remove(p)
		}
	}
}
