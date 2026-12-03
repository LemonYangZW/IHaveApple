package sdk

import (
	"testing"

	"github.com/beilunyang/openhongguo/internal/protocol"
	"github.com/beilunyang/openhongguo/internal/protocol/sign"
)

// 服务端会在两档播放签名之间翻转（docs/pitfalls.md §30 / §33），
// 这里锁住「记住上次成功的档位、失败再换另一档」这条自校准逻辑。
func TestPlaybackProfileOrderFollowsLastSuccess(t *testing.T) {
	var c Client
	restore := playbackProfilePreference.Load()
	defer playbackProfilePreference.Store(restore)

	// 没记录时按 A → B 起步。
	playbackProfilePreference.Store(0)
	if got := c.playbackProfileOrder(); got[0] != sign.ProfileA || got[1] != sign.ProfileB {
		t.Fatalf("默认顺序 = %v, 期望 [A B]", got)
	}

	// B 档成功过一次之后，B 排在前面，A 仍是回退。
	c.rememberPlaybackProfile(sign.ProfileB)
	if got := c.playbackProfileOrder(); got[0] != sign.ProfileB || got[1] != sign.ProfileA {
		t.Fatalf("B 档成功后的顺序 = %v, 期望 [B A]", got)
	}

	// 之后 B 档被服务端关掉、A 档成功，顺序跟着翻回去。
	c.rememberPlaybackProfile(sign.ProfileA)
	if got := c.playbackProfileOrder(); got[0] != sign.ProfileA || got[1] != sign.ProfileB {
		t.Fatalf("A 档成功后的顺序 = %v, 期望 [A B]", got)
	}

	// 越界值（脏状态）退回默认，不 panic。
	playbackProfilePreference.Store(99)
	if got := c.playbackProfileOrder(); got[0] != sign.ProfileA || got[1] != sign.ProfileB {
		t.Fatalf("脏值后的顺序 = %v, 期望 [A B]", got)
	}
}

// 两档的端点与报文形状只有四处差别，这里锁住路径/压缩这一段，避免以后改错。
func TestPlaybackAttemptMapsProfileToPath(t *testing.T) {
	if path, gz := playbackAttempt(sign.ProfileA); path != protocol.PathPlaybackV5 || !gz {
		t.Fatalf("A 档 = (%q, gzip=%v), 期望 (%q, true)", path, gz, protocol.PathPlaybackV5)
	}
	if path, gz := playbackAttempt(sign.ProfileB); path != protocol.PathPlaybackV5B || gz {
		t.Fatalf("B 档 = (%q, gzip=%v), 期望 (%q, false)", path, gz, protocol.PathPlaybackV5B)
	}
}
