package sdk

import (
	"context"
	"errors"
	"fmt"
	"sync/atomic"
	"time"

	"github.com/beilunyang/openhongguo/internal/drm"
	"github.com/beilunyang/openhongguo/internal/protocol"
	"github.com/beilunyang/openhongguo/internal/protocol/sign"
	"github.com/beilunyang/openhongguo/sdk/model"
)

// PlaybackOptions 预留给码流规格或接口的选择。
type PlaybackOptions struct{}

// ResolvePlayback 加载一集的各清晰度地址、编码和码率。
// 优先使用 V5 手机端协议，空响应或接口不支持时兼容旧播放接口。
// 受保护的模型与 ErrDRMProtected 一起返回，可继续交给 ContentKey。
func (c *Client) ResolvePlayback(ctx context.Context, episodeID string, _ PlaybackOptions) (*model.Playback, error) {
	if !validID(episodeID) {
		return nil, fmt.Errorf("invalid episode ID")
	}
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	bodyA, err := protocol.PlaybackV5Body(episodeID, 0)
	if err != nil {
		return nil, err
	}
	return withFreshDevice(ctx, c, true, func(ctx context.Context) (*model.Playback, error) {
		p, err := c.ensureSearchGuest(ctx)
		if err != nil {
			return nil, err
		}
		// 1) video_tab（GET，一次拿到完整播放模型）。两档各自一次请求，服务端当前只认其中一档，
		//    2026-12-03 实测：B 档返回完整模型，A 档回 200 空体（见 docs/pitfalls.md §33）。
		for _, profile := range c.playbackProfileOrder() {
			if ctxErr := ctx.Err(); ctxErr != nil {
				return nil, ctxErr
			}
			tabRaw, tabErr := c.resolveVideoTab(ctx, p, episodeID, profile)
			if tabErr != nil || len(tabRaw) == 0 {
				continue
			}
			pb, parseErr := protocol.ParsePlayback(tabRaw, episodeID)
			if parseErr != nil {
				continue
			}
			c.rememberPlaybackProfile(profile)
			if pb.Protected {
				return pb, ErrDRMProtected
			}
			return pb, nil
		}
		// 2) 播放器端点：服务端同一时间只认其中一档，且会在两档之间翻转
		// （见 docs/pitfalls.md §30）。档位顺序跟 video_tab 共用一份记忆，空体就换下一档。
		for _, profile := range c.playbackProfileOrder() {
			path, gzipBody := playbackAttempt(profile)
			// x-medusa 的摘要变体由 (查询串, body) 的哈希决定，本包只覆盖 16 种里的 2 种；
			// 命中不了就换一份字节不同、内容相同的 body 再签（见 sign.ErrNoDigestVariant）。
			for salt := 0; salt < 24; salt++ {
				var body []byte
				var berr error
				if profile == sign.ProfileB {
					body, berr = protocol.PlaybackV5BodyB(episodeID, salt)
				} else {
					body, berr = protocol.PlaybackV5Body(episodeID, salt)
				}
				if berr != nil {
					return nil, berr
				}
				raw, playerErr := c.resolvePlayerModel(ctx, p, profile, path, body, gzipBody)
				if errors.Is(playerErr, sign.ErrNoDigestVariant) {
					continue
				}
				if playerErr != nil || len(raw) == 0 {
					break
				}
				if pb, parseErr := protocol.ParsePlayback(raw, episodeID); parseErr == nil {
					c.rememberPlaybackProfile(profile)
					if pb.Protected {
						return pb, ErrDRMProtected
					}
					return pb, nil
				}
				break
			}
		}
		var raw []byte
		body := bodyA
		for attempt := 0; attempt < 2; attempt++ {
			if err = ctx.Err(); err != nil {
				return nil, err
			}
			var query string
			var headers map[string]string
			query, headers, err = c.playbackSigner.Sign(protocol.PlaybackV5Pairs(c.identity(p)), c.clock().UnixMilli(), body, nil)
			if err != nil {
				return nil, err
			}
			headers = anonymousHeaders(c, p, c.clock().UnixMilli(), headers)
			headers["User-Agent"] = protocol.PlaybackUserAgent(c.deviceOf(p))
			headers["Accept"] = "application/json; charset=utf-8,application/x-protobuf"
			headers["x-xs-from-web"] = "0"
			headers["Content-Encoding"] = "gzip"
			raw, _, err = c.doRaw(ctx, "POST", c.apiOrigin+protocol.PathPlaybackV5+"?"+query, headers, body)
			if ctxErr := ctx.Err(); ctxErr != nil {
				return nil, ctxErr
			}
			if !errors.Is(err, ErrAnonymousLimited) || attempt == 1 {
				break
			}
			if err = sleepContext(ctx, 300*time.Millisecond); err != nil {
				return nil, err
			}
		}
		if err != nil {
			if !errors.Is(err, ErrAnonymousLimited) && !playbackRouteUnavailable(err) {
				return nil, err
			}
			v5Err := err
			legacyBody, bodyErr := protocol.PlaybackBody(episodeID)
			if bodyErr != nil {
				return nil, bodyErr
			}
			ticket := c.clock().UnixMilli()
			query, headers := sign.SignPlaybackPOST(protocol.PathPlayback, protocol.DeviceQueryPairs(c.identity(p)), ticket, p.DeviceID, protocol.VersionName, legacyBody, nil)
			raw, _, err = c.doRaw(ctx, "POST", c.apiOrigin+protocol.PathPlayback+"?"+query, anonymousHeaders(c, p, ticket, headers), legacyBody)
			if ctxErr := ctx.Err(); ctxErr != nil {
				return nil, ctxErr
			}
			if err != nil {
				if playbackRouteUnavailable(err) {
					return nil, v5Err
				}
				return nil, err
			}
		}
		playback, err := protocol.ParsePlayback(raw, episodeID)
		if err != nil {
			return nil, err
		}
		if playback.Protected {
			return playback, ErrDRMProtected
		}
		return playback, nil
	})
}

func playbackRouteUnavailable(err error) bool {
	var api *APIError
	return errors.As(err, &api) && (api.HTTPStatus == 404 || api.HTTPStatus == 405)
}

// ContentKey 从播放模型算出加密分集的内容密钥。
// 播放模型就是 ResolvePlayback 连同 ErrDRMProtected 一起返回的那个。这是纯本地计算：
// 按官方播放器的方式从模型的 KeyMaterial 解包出密钥，不再发出任何请求。
// 模型的所有流共用这个密钥（同一集的每种清晰度都带有相同的 spade_a 和 kid，
// 2026-10-24 观察）。
//
// 未加密的模型返回 ErrNotProtected；当前版本无法解包的密钥材料返回
// ErrDRMProtected。
func ContentKey(pb *model.Playback) (model.ContentKey, error) {
	if pb == nil {
		return model.ContentKey{}, fmt.Errorf("playback model is missing")
	}
	if !pb.Protected {
		return model.ContentKey{}, ErrNotProtected
	}
	k, err := drm.Derive(pb.KeyMaterial)
	if err != nil {
		return model.ContentKey{}, fmt.Errorf("%w: %v", ErrDRMProtected, err)
	}
	return model.ContentKey{Hex: k.Hex, Version: k.Version}, nil
}

// resolvePlayerModel 调用官方客户端的播放器取流端点：POST 一集的播放模型，
// body 是 gzip 过的 biz_param + mixed_video_id_map。查询串仍走 PlaybackV5Pairs
// 的顺序，x-medusa 的摘要要同时覆盖查询串与 body（2026-11-26 真机复核）。
func (c *Client) resolvePlayerModel(ctx context.Context, p *DeviceProfile, profile sign.PlaybackProfile, path string, body []byte, gzipBody bool) ([]byte, error) {
	dev := c.deviceOf(p)
	query, signed, err := sign.SignPlayerModel(profile, path, protocol.PlaybackV5Pairs(c.identity(p)), body,
		c.clock().UnixMilli(), p.DeviceID, protocol.PlaybackVersionName,
		sign.VideoTabDevice{AppVersion: protocol.PlaybackVersionName, Channel: dev.Channel, Model: dev.Model, Brand: dev.Brand})
	if err != nil {
		return nil, err
	}
	headers := anonymousHeaders(c, p, c.clock().UnixMilli(), signed)
	headers["User-Agent"] = protocol.PlaybackUserAgent(dev)
	headers["Accept"] = "application/json; charset=utf-8,application/x-protobuf"
	headers["x-xs-from-web"] = "0"
	if gzipBody {
		headers["Content-Encoding"] = "gzip"
	}
	raw, _, err := c.doRaw(ctx, "POST", c.apiOrigin+path+"?"+query, headers, body)
	return raw, err
}

// resolveVideoTab 用 video_tab 一次拿到播放模型。档位必须和服务端当前认的那一档一致，
// 否则回 200 空体；调用方负责把两档都试一遍（见 Client.playbackProfileOrder）。
func (c *Client) resolveVideoTab(ctx context.Context, p *DeviceProfile, episodeID string, profile sign.PlaybackProfile) ([]byte, error) {
	dev := c.deviceOf(p)
	query, signed, err := sign.SignVideoTab(profile, protocol.VideoTabPairs(episodeID, c.identity(p)),
		c.clock().UnixMilli(), p.DeviceID, protocol.PlaybackVersionName,
		sign.VideoTabDevice{AppVersion: protocol.PlaybackVersionName, Channel: dev.Channel, Model: dev.Model, Brand: dev.Brand})
	if err != nil {
		return nil, err
	}
	headers := anonymousHeaders(c, p, c.clock().UnixMilli(), signed)
	headers["User-Agent"] = protocol.PlaybackUserAgent(dev)
	headers["Accept"] = "application/json; charset=utf-8,application/x-protobuf"
	headers["x-xs-from-web"] = "0"
	raw, _, err := c.doRaw(ctx, "GET", c.apiOrigin+protocol.PathVideoTab+"?"+query, headers, nil)
	return raw, err
}

// playbackAttempt 把档位映射到播放器端点的路径与报文形状：
// A 档（v04.10.03）走 `player/v1` + gzip 报文，B 档（v04.06.04）走 `multi_video_model/v1/` + 明文报文。
func playbackAttempt(profile sign.PlaybackProfile) (path string, gzipBody bool) {
	if profile == sign.ProfileB {
		return protocol.PathPlaybackV5B, false
	}
	return protocol.PathPlaybackV5, true
}

// playbackProfilePreference 记住上一次被服务端接受的播放档位。服务端会在两档之间
// 翻转（docs/pitfalls.md §30），记住上次成功的那一档可以让下一次播放第一次就命中，
// 失败时再换另一档。进程级、不落盘。
var playbackProfilePreference atomic.Int32

// playbackProfileOrder 返回本次播放尝试的档位顺序：上次成功的那一档在前。
func (c *Client) playbackProfileOrder() []sign.PlaybackProfile {
	first := sign.PlaybackProfile(playbackProfilePreference.Load())
	if first != sign.ProfileA && first != sign.ProfileB {
		first = sign.ProfileA
	}
	second := sign.ProfileA
	if first == sign.ProfileA {
		second = sign.ProfileB
	}
	return []sign.PlaybackProfile{first, second}
}

func (c *Client) rememberPlaybackProfile(p sign.PlaybackProfile) {
	playbackProfilePreference.Store(int32(p))
}
