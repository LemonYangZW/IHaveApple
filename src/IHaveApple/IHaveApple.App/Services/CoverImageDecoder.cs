using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using IHaveApple.Native;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace IHaveApple.Services;

/// <summary>
/// 双层高可用海报解码器（0 外部依赖）：
/// - 标准 JPEG/PNG/WebP 直接零开销落盘；
/// - 上游红果签名 HEIC（ftypheic）海报优先走 Windows WIC 毫秒级转码 JPEG；
/// - 若系统未安装 HEIF 扩展，自动回退至已内置的 libmpv-2.dll（vo=image）无感转码 JPEG。
/// </summary>
public static class CoverImageDecoder
{
    private static readonly SemaphoreSlim MpvDecodeGate = new(2, 2);

    public static bool IsStandardWebImage(byte[] b)
    {
        if (b.Length < 12) return false;
        // JPEG (FF D8 FF), PNG (89 50 4E 47), WebP (RIFF....WEBP)
        if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return true;
        if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return true;
        if (b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' &&
            b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') return true;
        return false;
    }

    public static bool IsHeifImage(byte[] b)
    {
        if (b.Length < 12) return false;
        if (b[4] != 'f' || b[5] != 't' || b[6] != 'y' || b[7] != 'p') return false;
        var brand = System.Text.Encoding.ASCII.GetString(b, 8, 4);
        return brand is "heic" or "heix" or "mif1" or "msf1" or "hevc" or "hevx" or "avif";
    }

    public static async Task<bool> SaveAsDecodableImageAsync(byte[] rawBytes, string targetPath, CancellationToken ct)
    {
        if (rawBytes.Length < 12) return false;
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // 1) 标准 JPEG / PNG / WebP 直接原子落盘
        if (IsStandardWebImage(rawBytes))
        {
            await WriteAtomicAsync(targetPath, rawBytes, ct);
            return true;
        }

        if (!IsHeifImage(rawBytes))
            return false;

        // 2) Tier 1：Windows WIC 硬件/系统解码 HEIC -> JPEG（~5ms）
        if (await TryDecodeWithWicAsync(rawBytes, targetPath, ct))
            return true;

        // 3) Tier 2：通用兜底 — 利用已内置的 libmpv-2.dll（含完整 FFmpeg HEVC/HEIF）转码 JPEG
        return await TryDecodeWithLibMpvAsync(rawBytes, targetPath, ct);
    }

    private static async Task<bool> TryDecodeWithWicAsync(byte[] heicBytes, string targetPath, CancellationToken ct)
    {
        try
        {
            using var input = new InMemoryRandomAccessStream();
            await input.WriteAsync(heicBytes.AsBuffer()).AsTask(ct);
            input.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(input).AsTask(ct);
            using var softwareBitmap = await decoder.GetSoftwareBitmapAsync().AsTask(ct);

            using var output = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output).AsTask(ct);
            encoder.SetSoftwareBitmap(softwareBitmap);
            await encoder.FlushAsync().AsTask(ct);

            if (output.Size < 256) return false;
            var jpgBytes = new byte[output.Size];
            output.Seek(0);
            await output.ReadAsync(jpgBytes.AsBuffer(), (uint)jpgBytes.Length, InputStreamOptions.None).AsTask(ct);
            await WriteAtomicAsync(targetPath, jpgBytes, ct);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> TryDecodeWithLibMpvAsync(byte[] heicBytes, string targetPath, CancellationToken ct)
    {
        await MpvDecodeGate.WaitAsync(ct);
        var workDir = Path.Combine(Path.GetTempPath(), $"iha_heic_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(workDir);
            var inFile = Path.Combine(workDir, "in.heic");
            await File.WriteAllBytesAsync(inFile, heicBytes, ct);

            return await Task.Run(() =>
            {
                LibMpvNative.EnsureResolver();
                var ctx = LibMpvNative.Create();
                if (ctx == IntPtr.Zero) return false;
                try
                {
                    LibMpvNative.SetOptionString(ctx, "vo", "image");
                    LibMpvNative.SetOptionString(ctx, "vo-image-format", "jpg");
                    LibMpvNative.SetOptionString(ctx, "vo-image-jpeg-quality", "86");
                    LibMpvNative.SetOptionString(ctx, "vo-image-outdir", workDir);
                    LibMpvNative.SetOptionString(ctx, "audio", "no");
                    LibMpvNative.SetOptionString(ctx, "hwdec", "no");
                    LibMpvNative.SetOptionString(ctx, "frames", "1");
                    LibMpvNative.SetOptionString(ctx, "terminal", "no");
                    LibMpvNative.SetOptionString(ctx, "msg-level", "all=no");
                    if (LibMpvNative.Initialize(ctx) < 0) return false;

                    if (LibMpvNative.RunCommand(ctx, "loadfile", inFile) < 0) return false;

                    for (var i = 0; i < 60 && !ct.IsCancellationRequested; i++)
                    {
                        var evPtr = LibMpvNative.WaitEvent(ctx, 0.05);
                        if (evPtr == IntPtr.Zero) continue;
                        var evId = Marshal.ReadInt32(evPtr);
                        if (evId == LibMpvNative.MpvEventEndFile || evId == LibMpvNative.MpvEventShutdown)
                            break;
                    }
                }
                finally
                {
                    LibMpvNative.TerminateDestroy(ctx);
                }

                var produced = Directory.EnumerateFiles(workDir, "*.jpg").FirstOrDefault();
                if (string.IsNullOrEmpty(produced) || new FileInfo(produced).Length < 256)
                    return false;

                var tmpDest = targetPath + $".{Guid.NewGuid():N}.tmp";
                File.Copy(produced, tmpDest, overwrite: true);
                File.Move(tmpDest, targetPath, overwrite: true);
                return true;
            }, ct);
        }
        catch
        {
            return false;
        }
        finally
        {
            MpvDecodeGate.Release();
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private static async Task WriteAtomicAsync(string targetPath, byte[] bytes, CancellationToken ct)
    {
        var tmp = targetPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(tmp, bytes, ct);
            File.Move(tmp, targetPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
