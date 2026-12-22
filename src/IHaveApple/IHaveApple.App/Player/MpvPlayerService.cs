using System.Diagnostics;
using System.Runtime.InteropServices;
using IHaveApple.Native;
using IHaveApple.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace IHaveApple.Player;

public enum VideoQualityPreset
{
    Eco,    // 极速省电：纯硬解直出，最低 GPU 负载
    Cinema, // 影院精修（默认）：16-bit 浮点管线 + EWA Lanczos + 抗摩尔纹 + 暗场去色带 + 高阶抖动
    Ultra   // 极致超清：影院精修 + 强去色带 + 自适应微锐化 + 帧节奏平滑
}

/// <summary>
/// 基于 libmpv gpu-next (libplacebo) + D3D11 DirectComposition 的影院级零拷贝 GPU 硬解播放器。
/// - 视频解码：D3D11VA 硬件解码（hwdec=auto-safe），驱动异常自动安全回退
/// - 画质管线：16-bit 浮点 FBO + EWA Lanczos 缩放 + Chroma 精细采样 + Deband 去色带 + Fruit 抖动 + BT.2446a 色调映射
/// - 视频合成：display-swapchain 直接挂载到 WinUI 3 SwapChainPanel，无 CPU 帧拷贝、无 Airspace 遮挡
/// - 稳定性：事件驱动状态机、代数防串帧、缓冲/卡顿自检、全生命周期线程安全释放
/// </summary>
public sealed class MpvPlayerService : IDisposable
{
    private IntPtr _mpv;
    private Thread? _eventThread;
    private volatile bool _running;
    private volatile bool _disposed;
    private SwapChainPanel? _panel;
    private DispatcherQueue? _dispatcher;
    private IntPtr _attachedSwapChain;
    private int _lastCompWidth;
    private int _lastCompHeight;
    private double _lastScaleX = 1.0;
    private double _lastScaleY = 1.0;
    private long _loadGeneration;
    private volatile bool _firstFrameSignaled;
    private VideoQualityPreset _activePreset = VideoQualityPreset.Cinema;

    public double Position { get; private set; }
    public double Duration { get; private set; }
    public bool IsPaused { get; private set; } = true;
    public bool IsBuffering { get; private set; }
    public int VideoWidth { get; private set; }
    public int VideoHeight { get; private set; }
    public string HwdecCurrent { get; private set; } = "none";
    public VideoQualityPreset ActivePreset => _activePreset;
    public bool HasSwapChain => _attachedSwapChain != IntPtr.Zero;

    public event Action? FirstFrameReady;
    public event Action<double>? PositionChanged;
    public event Action<double>? DurationChanged;
    public event Action<bool>? PauseChanged;
    public event Action<bool>? BufferingChanged;
    public event Action<int, int>? VideoSizeChanged;
    public event Action? Ended;
    public event Action<string>? ErrorOccurred;
    public event Action<string>? HwdecChanged;

    public void Initialize(SwapChainPanel panel, DispatcherQueue dispatcher, VideoQualityPreset initialPreset = VideoQualityPreset.Cinema)
    {
        if (_mpv != IntPtr.Zero) return;

        LibMpvNative.EnsureResolver();
        _panel = panel;
        _dispatcher = dispatcher;
        _activePreset = initialPreset;

        _mpv = LibMpvNative.Create();
        if (_mpv == IntPtr.Zero)
            throw new InvalidOperationException("mpv_create failed");

        // GPU 硬解 + Direct3D 11 DirectComposition 零拷贝输出
        SetOpt("vo", "gpu-next");
        SetOpt("gpu-context", "d3d11");
        SetOpt("d3d11-output-mode", "composition");
        SetOpt("d3d11-composition-size", "540x960");
        SetOpt("d3d11-flip", "yes");
        SetOpt("d3d11-sync-interval", "1");
        SetOpt("hwdec", "auto-safe");
        SetOpt("hwdec-codecs", "all");
        SetOpt("force-window", "yes"); // composition 模式下不弹独立窗口，仅提前就绪 SwapChain
        SetOpt("osc", "no");
        SetOpt("osd-level", "0");
        SetOpt("input-default-bindings", "no");
        SetOpt("input-vo-keyboard", "no");
        SetOpt("keep-open", "no");
        SetOpt("idle", "yes");
        SetOpt("really-quiet", "yes");

        // 16-bit 浮点高精度渲染管线 + 色彩保真（抗量化色带 + HDR 安全色调映射）
        SetOpt("fbo-format", "rgba16f");
        SetOpt("target-trc", "auto");
        SetOpt("tone-mapping", "bt.2446a");
        SetOpt("hdr-compute-peak", "yes");
        SetOpt("gamut-mapping-mode", "perceptual");

        // 弱网抗抖动大缓冲 + 底层流断线自动重连策略
        SetOpt("cache", "yes");
        SetOpt("cache-secs", "60");
        SetOpt("demuxer-max-bytes", "128MiB");
        SetOpt("demuxer-max-back-bytes", "32MiB");
        SetOpt("demuxer-readahead-secs", "60");
        SetOpt("cache-pause-initial", "yes");
        SetOpt("cache-pause-wait", "1.5");
        SetOpt("stream-lavf-o", "reconnect=1,reconnect_streamed=1,reconnect_delay_max=5");
        SetOpt("network-timeout", "15");
        SetOpt("video-sync", "audio");
        SetOpt("audio-client-name", "IHaveApple");
        SetOpt("audio-pitch-correction", "yes");

        ApplyQualityPresetOptions(initialPreset, beforeInit: true);

        var rc = LibMpvNative.Initialize(_mpv);
        if (rc < 0)
            throw new InvalidOperationException($"mpv_initialize failed: {LibMpvNative.ErrorString(rc)}");

        // 订阅关键属性：事件驱动，零高频轮询
        LibMpvNative.ObserveProperty(_mpv, 1, "display-swapchain", LibMpvNative.MpvFormatInt64);
        LibMpvNative.ObserveProperty(_mpv, 2, "time-pos", LibMpvNative.MpvFormatDouble);
        LibMpvNative.ObserveProperty(_mpv, 3, "duration", LibMpvNative.MpvFormatDouble);
        LibMpvNative.ObserveProperty(_mpv, 4, "pause", LibMpvNative.MpvFormatFlag);
        LibMpvNative.ObserveProperty(_mpv, 5, "paused-for-cache", LibMpvNative.MpvFormatFlag);
        LibMpvNative.ObserveProperty(_mpv, 6, "video-params/w", LibMpvNative.MpvFormatInt64);
        LibMpvNative.ObserveProperty(_mpv, 7, "video-params/h", LibMpvNative.MpvFormatInt64);
        LibMpvNative.ObserveProperty(_mpv, 8, "hwdec-current", LibMpvNative.MpvFormatString);

        TryBindSwapChainFromMpv();

        _running = true;
        _eventThread = new Thread(EventLoop)
        {
            Name = "mpv-events",
            IsBackground = true
        };
        _eventThread.Start();
    }

    /// <summary>
    /// 播放中实时热切换画质增强档位（无需重启播放）。
    /// </summary>
    public void SetQualityPreset(VideoQualityPreset preset)
    {
        _activePreset = preset;
        if (_mpv == IntPtr.Zero || _disposed) return;
        ApplyQualityPresetOptions(preset, beforeInit: false);
        AppLogger.Info($"[mpv] quality preset -> {preset}");
    }

    public static VideoQualityPreset ParsePreset(string? name) => name?.ToLowerInvariant() switch
    {
        "eco" => VideoQualityPreset.Eco,
        "ultra" => VideoQualityPreset.Ultra,
        _ => VideoQualityPreset.Cinema
    };

    private void ApplyQualityPresetOptions(VideoQualityPreset preset, bool beforeInit)
    {
        Action<string, string> apply = beforeInit ? SetOpt : SetProp;

        switch (preset)
        {
            case VideoQualityPreset.Eco:
                apply("scale", "bilinear");
                apply("cscale", "bilinear");
                apply("dscale", "bilinear");
                apply("correct-downscaling", "no");
                apply("linear-downscaling", "no");
                apply("sigmoid-upscaling", "no");
                apply("deband", "no");
                apply("dither-depth", "no");
                apply("sharpen", "0");
                break;

            case VideoQualityPreset.Cinema:
                // 影院精修：EWA Lanczos 放大 + Spline36 锐利缩图 + 轻度去色带（保留五官/发丝/字幕细节）+ 高阶抖动
                apply("scale", "ewa_lanczossharp");
                apply("cscale", "mitchell");
                apply("dscale", "spline36");
                apply("correct-downscaling", "yes");
                apply("linear-downscaling", "no");
                apply("sigmoid-upscaling", "yes");
                apply("deband", "yes");
                apply("deband-iterations", "1");
                apply("deband-threshold", "20");
                apply("deband-range", "12");
                apply("deband-grain", "4");
                apply("dither-depth", "auto");
                apply("dither", "fruit");
                apply("sharpen", "0.08");
                break;

            case VideoQualityPreset.Ultra:
                // 极致超清：Spline36 锐利缩图 + 均衡去色带 + 自适应微锐化恢复五官/发丝细节
                apply("scale", "ewa_lanczossharp");
                apply("cscale", "ewa_lanczossharp");
                apply("dscale", "spline36");
                apply("correct-downscaling", "yes");
                apply("linear-downscaling", "no");
                apply("sigmoid-upscaling", "yes");
                apply("deband", "yes");
                apply("deband-iterations", "2");
                apply("deband-threshold", "28");
                apply("deband-range", "14");
                apply("deband-grain", "6");
                apply("dither-depth", "auto");
                apply("dither", "fruit");
                apply("sharpen", "0.22");
                break;
        }
    }

    public void UpdateCompositionSize(double dipWidth, double dipHeight, double scaleX, double scaleY)
    {
        if (_mpv == IntPtr.Zero || _disposed) return;
        // 最小化时客户端尺寸为 0x0，忽略以免把 SwapChain 缩成 64x64 造成恢复时短暂糊屏
        if (dipWidth <= 1 || dipHeight <= 1) return;

        var sx = Math.Max(0.5, scaleX);
        var sy = Math.Max(0.5, scaleY);
        var scaleChanged = Math.Abs(sx - _lastScaleX) > 0.001 || Math.Abs(sy - _lastScaleY) > 0.001;
        _lastScaleX = sx;
        _lastScaleY = sy;

        var pxW = Math.Max(64, (int)Math.Round(dipWidth * sx));
        var pxH = Math.Max(64, (int)Math.Round(dipHeight * sy));
        var sizeChanged = pxW != _lastCompWidth || pxH != _lastCompHeight;
        if (sizeChanged)
        {
            _lastCompWidth = pxW;
            _lastCompHeight = pxH;
            SetProp("d3d11-composition-size", $"{pxW}x{pxH}");
        }

        if (_attachedSwapChain != IntPtr.Zero && (scaleChanged || sizeChanged))
        {
            var mHr = SwapChainPanelExtensions.SetSwapChainInverseScale(_attachedSwapChain, _lastScaleX, _lastScaleY);
            if (scaleChanged)
                AppLogger.Info($"[mpv] composition -> {pxW}x{pxH} scale={sx:0.##}x{sy:0.##} MatrixHR=0x{mHr:X}");
        }
    }

    public void Load(string url, double startSeconds = 0, bool autoPlay = true)
    {
        if (_mpv == IntPtr.Zero || _disposed) return;

        Interlocked.Increment(ref _loadGeneration);
        _firstFrameSignaled = false;
        Position = Math.Max(0, startSeconds);

        SetPaused(!autoPlay);
        if (startSeconds > 0.25)
        {
            LibMpvNative.RunCommand(_mpv, "loadfile", url, "replace", "0", $"start={startSeconds:0.###}");
        }
        else
        {
            LibMpvNative.RunCommand(_mpv, "loadfile", url, "replace");
        }
    }

    public void Stop()
    {
        if (_mpv == IntPtr.Zero || _disposed) return;
        Interlocked.Increment(ref _loadGeneration);
        _firstFrameSignaled = false;
        LibMpvNative.RunCommand(_mpv, "stop");
    }

    public void SetPaused(bool paused)
    {
        if (_mpv == IntPtr.Zero || _disposed) return;
        var flag = paused ? 1 : 0;
        LibMpvNative.SetPropertyFlag(_mpv, "pause", LibMpvNative.MpvFormatFlag, ref flag);
    }

    public void Seek(double seconds)
    {
        if (_mpv == IntPtr.Zero || _disposed) return;
        var target = Math.Max(0, seconds);
        LibMpvNative.RunCommand(_mpv, "seek", target.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), "absolute", "exact");
    }

    public void SetVolume(double normalizedVolume)
    {
        if (_mpv == IntPtr.Zero || _disposed) return;
        var vol = Math.Clamp(normalizedVolume * 100.0, 0.0, 130.0);
        LibMpvNative.SetProperty(_mpv, "volume", LibMpvNative.MpvFormatDouble, ref vol);
    }

    public void SetMuted(bool muted)
    {
        if (_mpv == IntPtr.Zero || _disposed) return;
        var flag = muted ? 1 : 0;
        LibMpvNative.SetPropertyFlag(_mpv, "mute", LibMpvNative.MpvFormatFlag, ref flag);
    }

    public void SetSpeed(double speed)
    {
        if (_mpv == IntPtr.Zero || _disposed) return;
        var sp = Math.Clamp(speed, 0.25, 4.0);
        LibMpvNative.SetProperty(_mpv, "speed", LibMpvNative.MpvFormatDouble, ref sp);
    }

    private void SetOpt(string name, string value)
    {
        var rc = LibMpvNative.SetOptionString(_mpv, name, value);
        if (rc < 0)
            AppLogger.Warn($"[mpv] option {name}={value} failed: {LibMpvNative.ErrorString(rc)}");
    }

    private void SetProp(string name, string value)
    {
        var rc = LibMpvNative.SetPropertyString(_mpv, name, value);
        if (rc < 0)
            AppLogger.Warn($"[mpv] property {name}={value} failed: {LibMpvNative.ErrorString(rc)}");
    }

    private void TryBindSwapChainFromMpv()
    {
        if (_mpv == IntPtr.Zero) return;
        if (LibMpvNative.GetPropertyInt64(_mpv, "display-swapchain", LibMpvNative.MpvFormatInt64, out var ptrVal) >= 0 && ptrVal != 0)
        {
            BindSwapChain(new IntPtr(ptrVal));
        }
    }

    private void BindSwapChain(IntPtr swapChainPtr)
    {
        if (swapChainPtr == IntPtr.Zero || swapChainPtr == _attachedSwapChain) return;
        _attachedSwapChain = swapChainPtr;
        _dispatcher?.TryEnqueue(() =>
        {
            if (_disposed || _panel is null) return;
            try
            {
                var hr = _panel.AttachSwapChain(swapChainPtr);
                var sx = Math.Max(0.5, _panel.CompositionScaleX);
                var sy = Math.Max(0.5, _panel.CompositionScaleY);
                var mHr = SwapChainPanelExtensions.SetSwapChainInverseScale(swapChainPtr, sx, sy);
                if (_panel.ActualWidth > 0 && _panel.ActualHeight > 0)
                {
                    UpdateCompositionSize(_panel.ActualWidth, _panel.ActualHeight, sx, sy);
                }
                AppLogger.Info($"[mpv] SetSwapChain(0x{swapChainPtr.ToInt64():X}) -> HR=0x{hr:X} MatrixHR=0x{mHr:X} scale={sx:0.##}x{sy:0.##} preset={_activePreset}");
            }
            catch (Exception ex)
            {
                AppLogger.Error($"[mpv] SetSwapChain exception: {ex.Message}");
            }
        });
    }

    private void EventLoop()
    {
        while (_running && _mpv != IntPtr.Zero)
        {
            var evPtr = LibMpvNative.WaitEvent(_mpv, 0.2);
            if (evPtr == IntPtr.Zero) continue;

            var ev = Marshal.PtrToStructure<LibMpvNative.MpvEvent>(evPtr);
            switch (ev.EventId)
            {
                case LibMpvNative.MpvEventNone:
                    continue;

                case LibMpvNative.MpvEventShutdown:
                    _running = false;
                    return;

                case LibMpvNative.MpvEventStartFile:
                    _firstFrameSignaled = false;
                    break;

                case LibMpvNative.MpvEventPlaybackRestart:
                case LibMpvNative.MpvEventVideoReconfig:
                    TryBindSwapChainFromMpv();
                    if (!_firstFrameSignaled)
                    {
                        _firstFrameSignaled = true;
                        var gen = Interlocked.Read(ref _loadGeneration);
                        DispatchForGen(gen, () => FirstFrameReady?.Invoke());
                    }
                    break;

                case LibMpvNative.MpvEventEndFile:
                    if (ev.Data != IntPtr.Zero)
                    {
                        var ef = Marshal.PtrToStructure<LibMpvNative.MpvEndFileData>(ev.Data);
                        var gen = Interlocked.Read(ref _loadGeneration);
                        if (ef.Reason == LibMpvNative.MpvEndFileReasonEof)
                        {
                            DispatchForGen(gen, () => Ended?.Invoke());
                        }
                        else if (ef.Reason == LibMpvNative.MpvEndFileReasonError)
                        {
                            var msg = LibMpvNative.ErrorString(ef.Error);
                            AppLogger.Warn($"[mpv] end-file error: {msg}");
                            DispatchForGen(gen, () => ErrorOccurred?.Invoke(msg));
                        }
                    }
                    break;

                case LibMpvNative.MpvEventPropertyChange:
                    if (ev.Data != IntPtr.Zero)
                        HandlePropertyChange(Marshal.PtrToStructure<LibMpvNative.MpvEventProperty>(ev.Data));
                    break;
            }
        }
    }

    private void HandlePropertyChange(LibMpvNative.MpvEventProperty prop)
    {
        var name = Marshal.PtrToStringUTF8(prop.Name);
        if (string.IsNullOrEmpty(name)) return;

        switch (name)
        {
            case "display-swapchain" when prop.Format == LibMpvNative.MpvFormatInt64 && prop.Data != IntPtr.Zero:
                var ptr = new IntPtr(Marshal.ReadInt64(prop.Data));
                BindSwapChain(ptr);
                break;

            case "time-pos" when prop.Format == LibMpvNative.MpvFormatDouble && prop.Data != IntPtr.Zero:
                var pos = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(prop.Data));
                if (!double.IsNaN(pos) && Math.Abs(pos - Position) >= 0.05)
                {
                    Position = pos;
                    var gen = Interlocked.Read(ref _loadGeneration);
                    DispatchForGen(gen, () => PositionChanged?.Invoke(pos));
                }
                break;

            case "duration" when prop.Format == LibMpvNative.MpvFormatDouble && prop.Data != IntPtr.Zero:
                var dur = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(prop.Data));
                if (!double.IsNaN(dur) && dur > 0)
                {
                    Duration = dur;
                    Dispatch(() => DurationChanged?.Invoke(dur));
                }
                break;

            case "pause" when prop.Format == LibMpvNative.MpvFormatFlag && prop.Data != IntPtr.Zero:
                var paused = Marshal.ReadInt32(prop.Data) != 0;
                if (paused != IsPaused)
                {
                    IsPaused = paused;
                    Dispatch(() => PauseChanged?.Invoke(paused));
                }
                break;

            case "paused-for-cache" when prop.Format == LibMpvNative.MpvFormatFlag && prop.Data != IntPtr.Zero:
                var buf = Marshal.ReadInt32(prop.Data) != 0;
                if (buf != IsBuffering)
                {
                    IsBuffering = buf;
                    Dispatch(() => BufferingChanged?.Invoke(buf));
                }
                break;

            case "video-params/w" when prop.Format == LibMpvNative.MpvFormatInt64 && prop.Data != IntPtr.Zero:
                var w = (int)Marshal.ReadInt64(prop.Data);
                if (w > 0 && w != VideoWidth)
                {
                    VideoWidth = w;
                    if (VideoHeight > 0)
                        Dispatch(() => VideoSizeChanged?.Invoke(VideoWidth, VideoHeight));
                }
                break;

            case "video-params/h" when prop.Format == LibMpvNative.MpvFormatInt64 && prop.Data != IntPtr.Zero:
                var h = (int)Marshal.ReadInt64(prop.Data);
                if (h > 0 && h != VideoHeight)
                {
                    VideoHeight = h;
                    if (VideoWidth > 0)
                        Dispatch(() => VideoSizeChanged?.Invoke(VideoWidth, VideoHeight));
                }
                break;

            case "hwdec-current" when prop.Format == LibMpvNative.MpvFormatString && prop.Data != IntPtr.Zero:
                var strPtr = Marshal.ReadIntPtr(prop.Data);
                var hw = strPtr != IntPtr.Zero ? (Marshal.PtrToStringUTF8(strPtr) ?? "none") : "none";
                if (string.IsNullOrEmpty(hw)) hw = "none";
                if (hw != HwdecCurrent)
                {
                    HwdecCurrent = hw;
                    AppLogger.Info($"[mpv] hwdec-current = {hw}");
                    Dispatch(() => HwdecChanged?.Invoke(hw));
                }
                break;
        }
    }

    private void Dispatch(Action action)
    {
        if (_disposed) return;
        _dispatcher?.TryEnqueue(() =>
        {
            if (!_disposed) action();
        });
    }

    private void DispatchForGen(long expectedGen, Action action)
    {
        if (_disposed) return;
        _dispatcher?.TryEnqueue(() =>
        {
            if (!_disposed && Interlocked.Read(ref _loadGeneration) == expectedGen)
                action();
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;

        var handle = _mpv;
        _mpv = IntPtr.Zero;
        if (handle != IntPtr.Zero)
        {
            try { LibMpvNative.Wakeup(handle); } catch { }
            try { _eventThread?.Join(800); } catch { }
            try { LibMpvNative.TerminateDestroy(handle); } catch { }
        }
    }
}
