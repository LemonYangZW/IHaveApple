package main

import (
	"bytes"
	"encoding/binary"
	"io"
	"log"
	"os"
	"path/filepath"
	"strings"
)

// isUnplayableCodecName 判断清晰度列表里的编码名是否属于常规 FFmpeg/libmpv 无法解码的私有编码（如 ByteVC2）。
func isUnplayableCodecName(codec string) bool {
	switch strings.ToLower(strings.TrimSpace(codec)) {
	case "bytevc2", "bvc2", "vvc", "vvc1", "vvi1", "h266", "h.266":
		return true
	default:
		return false
	}
}

func isUnplayableFourCC(fourcc []byte) bool {
	return bytes.Equal(fourcc, []byte("bvc2")) ||
		bytes.Equal(fourcc, []byte("vvc1")) ||
		bytes.Equal(fourcc, []byte("vvi1"))
}

// hasUnplayableVideoCodec 快速解析 MP4 的 moov -> trak -> mdia -> minf -> stbl -> stsd 盒，
// 判断这个缓存文件是否播不了：视频轨是 ByteVC2（bvc2）等私有编码，或者音视频轨仍是未解密的 encv / enca
// （单文件耗时 < 0.1ms，零外部依赖）。只应对「本应是明文」的缓存文件调用。
func hasUnplayableVideoCodec(path string) bool {
	f, err := os.Open(path)
	if err != nil {
		return false
	}
	defer f.Close()

	fi, err := f.Stat()
	if err != nil || fi.Size() < 16 {
		return false
	}
	fileSize := fi.Size()

	var pos int64
	var hdr [16]byte
	for pos+8 <= fileSize {
		if _, err := f.ReadAt(hdr[:8], pos); err != nil {
			return false
		}
		boxSize := int64(binary.BigEndian.Uint32(hdr[0:4]))
		hdrSize := int64(8)
		if boxSize == 1 {
			if pos+16 > fileSize {
				return false
			}
			if _, err := f.ReadAt(hdr[8:16], pos+8); err != nil {
				return false
			}
			boxSize = int64(binary.BigEndian.Uint64(hdr[8:16]))
			hdrSize = 16
		} else if boxSize == 0 {
			boxSize = fileSize - pos
		}
		if boxSize < hdrSize || pos+boxSize > fileSize {
			return false
		}

		if bytes.Equal(hdr[4:8], []byte("moov")) {
			payloadSize := boxSize - hdrSize
			if payloadSize <= 0 || payloadSize > 8*1024*1024 {
				return false
			}
			moov := make([]byte, payloadSize)
			if _, err := io.ReadFull(io.NewSectionReader(f, pos+hdrSize, payloadSize), moov); err != nil {
				return false
			}
			return moovHasUnplayableCodec(moov)
		}
		pos += boxSize
	}
	return false
}

func moovHasUnplayableCodec(buf []byte) bool {
	return walkMP4Boxes(buf, func(boxType []byte, payload []byte) bool {
		switch string(boxType) {
		case "trak", "mdia", "minf", "stbl":
			return moovHasUnplayableCodec(payload)
		case "stsd":
			// FullBox: 4 bytes version+flags + 4 bytes entry_count
			if len(payload) < 8 {
				return false
			}
			return stsdHasUnplayableCodec(payload[8:])
		default:
			return false
		}
	})
}

func stsdHasUnplayableCodec(entries []byte) bool {
	return walkMP4Boxes(entries, func(boxType []byte, payload []byte) bool {
		if isUnplayableFourCC(boxType) {
			return true
		}
		// 样本入口仍是 encv / enca：这个文件根本没被解密（历史版本在「同一集里只有部分档位加密」时
		// 不取密钥，把密文原样落了盘）。这个函数只用在本应是明文的缓存文件上，所以一律判为不可播，
		// 交给调用方删除重拉，而不是让播放器对着密文解出花屏 / 黑屏。
		return bytes.Equal(boxType, []byte("encv")) || bytes.Equal(boxType, []byte("enca"))
	})
}

func walkMP4Boxes(buf []byte, fn func(boxType []byte, payload []byte) bool) bool {
	for pos := 0; pos+8 <= len(buf); {
		boxSize := int(binary.BigEndian.Uint32(buf[pos : pos+4]))
		hdrSize := 8
		if boxSize == 1 {
			if pos+16 > len(buf) {
				return false
			}
			sz64 := binary.BigEndian.Uint64(buf[pos+8 : pos+16])
			if sz64 > uint64(len(buf)-pos) {
				return false
			}
			boxSize = int(sz64)
			hdrSize = 16
		} else if boxSize == 0 {
			boxSize = len(buf) - pos
		}
		if boxSize < hdrSize || pos+boxSize > len(buf) {
			return false
		}
		if fn(buf[pos+4:pos+8], buf[pos+hdrSize:pos+boxSize]) {
			return true
		}
		pos += boxSize
	}
	return false
}

// purgeUnplayableCache 启动时清理缓存目录中历史遗留的不可解码 ByteVC2（bvc2）MP4 文件。
func purgeUnplayableCache(cacheDir string) int {
	entries, err := os.ReadDir(cacheDir)
	if err != nil {
		return 0
	}
	removed := 0
	for _, e := range entries {
		if e.IsDir() || !strings.HasSuffix(e.Name(), ".mp4") {
			continue
		}
		p := filepath.Join(cacheDir, e.Name())
		if hasUnplayableVideoCodec(p) {
			if os.Remove(p) == nil {
				removed++
			}
		}
	}
	if removed > 0 {
		log.Printf("启动缓存自愈：已自动清理 %d 个不可播放的历史缓存文件（ByteVC2 编码或未解密）", removed)
	}
	return removed
}
