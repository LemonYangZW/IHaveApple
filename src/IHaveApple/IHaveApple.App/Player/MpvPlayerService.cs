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
    private double _speed = 1.0;
    private volatile bool _seekable;
    private volatile bool _partiallySeekable;

    // 以下字段只在 mpv 事件线程上读写
    private bool _videoCheckPending;
    private long _videoCheckDeadlineTick;
    private long _playbackStartTick; // 当前流第一次 PLAYBACK_RESTART 的时刻，0 = 还没开播
    // mpv 当前这条流开始时的加载代数。流的首帧 / 进度 / 播完 / 出错事件一律带着它发往界面：
    // 界面线程 Load 或作废之后代数已变，旧流迟到的事件（尤其是"播完"）就不会被算到新流头上。
    private long _activeFileGen;
    private string _lastMpvError = "";
    private double _lastDispatchedPos = -1;
    private long _lastPosDispatchTick;
    private long _voDrops;
    private long _decoderDrops;
    private long _dropWindowStartTick;
    private long _dropWindowStartCount;
    private long _lastDropAlertTick;
    private long _logWindowStartTick;
    private int _logLinesInWindow;
    private int _logLinesSuppressed;

    // UI 线程写、事件线程读：切流 / 拖动 / 改窗口尺寸后的这段时间里掉帧属于正常现象，不计入统计
    private long _dropGraceUntilTick;

    private const int VideoCheckGraceMs = 1500;
    private const int PositionDispatchIntervalMs = 100;
    private const int DropWindowMs = 10_000;
    private const int DropAlertThreshold = 30;
    private const int DropAlertCooldownMs = 30_000;
    private const int LogWindowMs = 60_000;
    private const int LogLinesPerWindow = 30;

    public double Position { get; private set; }
    public double Duration { get; private set; }
    public bool IsPaused { get; private set; } = true;
    public bool IsBuffering { get; private set; }
    public int VideoWidth { get; private set; }
    public int VideoHeight { get; private set; }
    public string HwdecCurrent { get; private set; } = "none";
    public VideoQualityPreset ActivePreset => _activePreset;
    public bool HasSwapChain => _attachedSwapChain != IntPtr.Zero;

    /// <summary>
    /// 当前流能否直接拖动到任意位置：本地文件、支持 Range 的边下边播流为 true；
    /// 只靠 mpv 自身缓存才"能拖"的流（例如转封装的 fMP4 直播式输出）为 false。
    /// </summary>
    public bool CanSeekDirectly => _seekable && !_partiallySeekable;

    /// <summary>首帧画面已经解出来（而不仅仅是开始播放）。</summary>
    public event Action? FirstFrameReady;
    /// <summary>已经开始播放但没有画面（解码器 / 渲染器起不来），参数是 mpv 报出的最后一条错误。</summary>
    public event Action<string>? VideoUnavailable;
    /// <summary>正常倍速播放时持续掉帧，参数是统计窗口内的掉帧数。</summary>
    public event Action<int>? SustainedFrameDrops;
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
        LibMpvNative.ObserveProperty(_mpv, 9, "seekable", LibMpvNative.MpvFormatFlag);
        LibMpvNative.ObserveProperty(_mpv, 10, "partially-seekable", LibMpvNative.MpvFormatFlag);
        LibMpvNative.ObserveProperty(_mpv, 11, "frame-drop-count", LibMpvNative.MpvFormatInt64);
        LibMpvNative.ObserveProperty(_mpv, 12, "decoder-frame-drop-count", LibMpvNative.MpvFormatInt64);

        // really-quiet 只关掉终端输出；这里把 warn 及以上的内核日志接进 app.log，否则解码 / 渲染失败无迹可查
        var logRc = LibMpvNative.RequestLogMessages(_mpv, "warn");
        if (logRc < 0)
            AppLogger.Warn($"[mpv] request_log_messages failed: {LibMpvNative.ErrorString(logRc)}");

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
            SuspendDropTracking(2000);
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
        _seekable = false;
        _partiallySeekable = false;
        Position = Math.Max(0, startSeconds);
        SuspendDropTracking(3000);

        SetPaused(!autoPlay);
        if (startSeconds > 0.25)
        {
            // 必须用不变区域格式：在小数点是逗号的系统区域下 "start=12,5" 会被 mpv 当成两个选项
            var start = startSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            LibMpvNative.RunCommand(_mpv, "loadfile", url, "replace", "0", $"start={start}");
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

    /// <summary>
    /// 作废当前流尚未送达 UI 的播完 / 出错 / 进度事件，但不打断播放与画面。
    /// 用于「下一集已在本地、马上就 Load」的切换：旧画面保留到新流接上，旧流的事件不再被当成新集的事件。
    /// </summary>
    public void InvalidatePending()
    {
        if (_mpv == IntPtr.Zero || _disposed) return;
        Interlocked.Increment(ref _loadGeneration);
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
        SuspendDropTracking(2500);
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
        _speed = sp;
        SuspendDropTracking(2000);
        LibMpvNative.SetProperty(_mpv, "speed", LibMpvNative.MpvFormatDouble, ref sp);
    }

    private void SuspendDropTracking(int milliseconds)
    {
        var until = Environment.TickCount64 + milliseconds;
        if (until > Volatile.Read(ref _dropGraceUntilTick))
            Volatile.Write(ref _dropGraceUntilTick, until);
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
        if (swapChainPtr == IntPtr.Zero)
        {
            // 渲染器被拆掉（设备丢失 / VO 重建）。忘掉旧指针，这样重建出来的交换链即使落在同一地址也会重新挂载；
            // 面板上保留最后一帧，不主动清空，避免重建期间闪黑。
            if (_attachedSwapChain != IntPtr.Zero)
            {
                AppLogger.Warn($"[mpv] display-swapchain 已失效 (was 0x{_attachedSwapChain.ToInt64():X})，等待渲染器重建后重新挂载");
                _attachedSwapChain = IntPtr.Zero;
            }
            return;
        }
        if (swapChainPtr == _attachedSwapChain) return;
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
        // 用本地句柄等事件：Dispose 会把 _mpv 置零，不能让 wait_event 拿到空句柄
        var mpv = _mpv;
        while (_running && _mpv != IntPtr.Zero)
        {
            var evPtr = LibMpvNative.WaitEvent(mpv, 0.2);
            if (!_running) return;

            var ev = evPtr != IntPtr.Zero
                ? Marshal.PtrToStructure<LibMpvNative.MpvEvent>(evPtr)
                : default;
            switch (ev.EventId)
            {
                case LibMpvNative.MpvEventNone:
                    break;

                case LibMpvNative.MpvEventShutdown:
                    _running = false;
                    return;

                case LibMpvNative.MpvEventStartFile:
                    _activeFileGen = Interlocked.Read(ref _loadGeneration);
                    _firstFrameSignaled = false;
                    _videoCheckPending = false;
                    _playbackStartTick = 0;
                    _lastMpvError = "";
                    _lastDispatchedPos = -1;
                    ResetDropWindow();
                    break;

                case LibMpvNative.MpvEventVideoReconfig:
                    // 只说明视频链在重配，不代表有画面：解码器起不来时这个事件照样会发
                    TryBindSwapChainFromMpv();
                    break;

                case LibMpvNative.MpvEventSeek:
                    ResetDropWindow();
                    break;

                case LibMpvNative.MpvEventPlaybackRestart:
                    TryBindSwapChainFromMpv();
                    ResetDropWindow();
                    if (_playbackStartTick == 0)
                        _playbackStartTick = Environment.TickCount64;
                    if (!_firstFrameSignaled && !_videoCheckPending)
                    {
                        if (HasFrameOnScreen())
                        {
                            SignalFirstFrame();
                        }
                        else
                        {
                            // 已经开播但渲染器手里还没有帧：渲染线程可能只是慢一拍，给一小段宽限再判
                            _videoCheckPending = true;
                            _videoCheckDeadlineTick = Environment.TickCount64 + VideoCheckGraceMs;
                        }
                    }
                    break;

                case LibMpvNative.MpvEventLogMessage:
                    if (ev.Data != IntPtr.Zero)
                        HandleLogMessage(Marshal.PtrToStructure<LibMpvNative.MpvLogMessageData>(ev.Data));
                    break;

                case LibMpvNative.MpvEventEndFile:
                    if (ev.Data != IntPtr.Zero)
                    {
                        var ef = Marshal.PtrToStructure<LibMpvNative.MpvEndFileData>(ev.Data);
                        var gen = _activeFileGen;
                        if (ef.Reason == LibMpvNative.MpvEndFileReasonEof)
                        {
                            if (EndedWithoutPlayingVideo())
                            {
                                // 解不出任何一帧的流（密文、损坏的文件）会在开播后一瞬间"正常播完"。
                                // 把它当成播完会让应用一集接一集地自动跳过，所以改报无画面。
                                ReportVideoUnavailable("流在出画面之前就结束了");
                            }
                            else
                            {
                                DispatchForGen(gen, () => Ended?.Invoke());
                            }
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

            if (_videoCheckPending)
                PollVideoCheck();
        }
    }

    /// <summary>
    /// 渲染器当前是否真的持有一帧画面。video-frame-info 只在 VO 有当前帧时可用；
    /// 不能用 dwidth / vo-configured 判断——开了 force-window 后没有视频它们也有值，
    /// video-params 在解不出帧的流上也会短暂出现（均已用本机 libmpv 实测）。
    /// </summary>
    private bool HasFrameOnScreen()
    {
        var mpv = _mpv;
        return mpv != IntPtr.Zero
            && LibMpvNative.GetPropertyFlag(mpv, "video-frame-info/interlaced", LibMpvNative.MpvFormatFlag, out _) >= 0;
    }

    private bool HasVideoParams()
    {
        var mpv = _mpv;
        return mpv != IntPtr.Zero
            && LibMpvNative.GetPropertyInt64(mpv, "video-params/w", LibMpvNative.MpvFormatInt64, out var w) >= 0
            && w > 0;
    }

    /// <summary>文件以 EOF 结束，但其实什么都没播出来。</summary>
    private bool EndedWithoutPlayingVideo()
    {
        if (!_firstFrameSignaled || _videoCheckPending) return true;
        // 报过首帧之后的兜底：时长明明有好几秒，却在开播 1.5 秒内、进度不到 1 秒时就"播完"了
        return Duration > 5 && Position < 1.0
            && _playbackStartTick != 0 && Environment.TickCount64 - _playbackStartTick < 1500;
    }

    private void SignalFirstFrame()
    {
        _firstFrameSignaled = true;
        _videoCheckPending = false;
        var gen = _activeFileGen;
        DispatchForGen(gen, () => FirstFrameReady?.Invoke());
    }

    private void PollVideoCheck()
    {
        if (HasFrameOnScreen())
        {
            SignalFirstFrame();
            return;
        }
        if (Environment.TickCount64 < _videoCheckDeadlineTick) return;

        if (HasVideoParams())
        {
            // 解码器有输出参数、只是查不到当前帧：宁可放行也不误报"无画面"
            AppLogger.Warn("[mpv] 宽限期内未查询到渲染器当前帧，但解码器已有输出，按有画面处理");
            SignalFirstFrame();
            return;
        }
        ReportVideoUnavailable("解码器或渲染器未就绪");
    }

    private void ReportVideoUnavailable(string what)
    {
        _videoCheckPending = false;
        _firstFrameSignaled = true; // 这条流不再报首帧
        var detail = _lastMpvError;
        var gen = _activeFileGen;
        // 界面已经切走（Load / 作废）之后旧流才结束：与新流无关，不报也不记错误日志
        if (gen != Interlocked.Read(ref _loadGeneration)) return;
        AppLogger.Error($"[mpv] 没有画面输出（{what}）: {(detail.Length > 0 ? detail : "mpv 未给出原因")}");
        DispatchForGen(gen, () => VideoUnavailable?.Invoke(detail));
    }

    private void HandleLogMessage(LibMpvNative.MpvLogMessageData log)
    {
        var text = (Marshal.PtrToStringUTF8(log.Text) ?? "").Trim();
        if (text.Length == 0) return;
        var prefix = Marshal.PtrToStringUTF8(log.Prefix) ?? "";
        var line = $"{prefix}: {text}";
        // "overflow" 是 mpv 自己报的"日志太多被丢弃"，不是真正的出错原因，不能盖掉前面那条
        if (log.LogLevel <= LibMpvNative.MpvLogLevelError && prefix != "overflow")
            _lastMpvError = line;

        // 限流：坏流可能每帧刷一条错误，不能让日志把磁盘和事件线程拖垮
        var now = Environment.TickCount64;
        if (now - _logWindowStartTick > LogWindowMs)
        {
            if (_logLinesSuppressed > 0)
                AppLogger.Warn($"[mpv] 上一分钟另有 {_logLinesSuppressed} 条内核日志被限流省略");
            _logWindowStartTick = now;
            _logLinesInWindow = 0;
            _logLinesSuppressed = 0;
        }
        if (_logLinesInWindow >= LogLinesPerWindow)
        {
            _logLinesSuppressed++;
            return;
        }
        _logLinesInWindow++;

        if (log.LogLevel <= LibMpvNative.MpvLogLevelError)
            AppLogger.Error($"[mpv/{prefix}] {text}");
        else
            AppLogger.Warn($"[mpv/{prefix}] {text}");
    }

    private void ResetDropWindow()
    {
        _dropWindowStartTick = 0;
    }

    private void OnDropCountChanged(ref long field, long value)
    {
        var reset = value < field; // 换流 / 重建解码器后计数器归零
        field = value;
        if (reset)
        {
            ResetDropWindow();
            return;
        }

        var now = Environment.TickCount64;
        var total = _voDrops + _decoderDrops;

        // 倍速高于 1× 时帧率超过刷新率属于正常丢帧；暂停、缓冲、刚切流 / 拖动 / 改尺寸的瞬间也不算
        if (_speed > 1.01 || IsPaused || IsBuffering || !_firstFrameSignaled
            || _activePreset == VideoQualityPreset.Eco
            || now < Volatile.Read(ref _dropGraceUntilTick))
        {
            ResetDropWindow();
            return;
        }

        if (_dropWindowStartTick == 0 || now - _dropWindowStartTick > DropWindowMs)
        {
            _dropWindowStartTick = now;
            _dropWindowStartCount = total;
            return;
        }

        var dropped = total - _dropWindowStartCount;
        if (dropped < DropAlertThreshold) return;

        ResetDropWindow();
        if (_lastDropAlertTick != 0 && now - _lastDropAlertTick < DropAlertCooldownMs) return;
        _lastDropAlertTick = now;
        AppLogger.Warn($"[mpv] {DropWindowMs / 1000}s 内掉帧 {dropped}（preset={_activePreset} hwdec={HwdecCurrent} {VideoWidth}x{VideoHeight}）");
        var count = (int)Math.Min(dropped, int.MaxValue);
        Dispatch(() => SustainedFrameDrops?.Invoke(count));
    }

    private void HandlePropertyChange(LibMpvNative.MpvEventProperty prop)
    {
        var name = Marshal.PtrToStringUTF8(prop.Name);
        if (string.IsNullOrEmpty(name)) return;

        switch (name)
        {
            case "display-swapchain":
                // 属性变成不可用（Format=None）或 0 都表示交换链没了
                var ptr = prop.Format == LibMpvNative.MpvFormatInt64 && prop.Data != IntPtr.Zero
                    ? new IntPtr(Marshal.ReadInt64(prop.Data))
                    : IntPtr.Zero;
                BindSwapChain(ptr);
                break;

            case "time-pos" when prop.Format == LibMpvNative.MpvFormatDouble && prop.Data != IntPtr.Zero:
                var pos = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(prop.Data));
                if (double.IsNaN(pos)) break;
                Position = pos;
                // mpv 每帧报一次进度（30~60 次/秒），界面用不着这么密：
                // 正常前进时按 100ms 节流；回退或跳变（拖动、换流）立即送达
                var nowTick = Environment.TickCount64;
                var delta = pos - _lastDispatchedPos;
                if (_lastDispatchedPos < 0 || delta < 0 || delta >= 1.0
                    || nowTick - _lastPosDispatchTick >= PositionDispatchIntervalMs)
                {
                    _lastDispatchedPos = pos;
                    _lastPosDispatchTick = nowTick;
                    var gen = _activeFileGen;
                    DispatchForGen(gen, () => PositionChanged?.Invoke(pos));
                }
                break;

            case "seekable":
                _seekable = prop.Format == LibMpvNative.MpvFormatFlag && prop.Data != IntPtr.Zero
                    && Marshal.ReadInt32(prop.Data) != 0;
                break;

            case "partially-seekable":
                _partiallySeekable = prop.Format == LibMpvNative.MpvFormatFlag && prop.Data != IntPtr.Zero
                    && Marshal.ReadInt32(prop.Data) != 0;
                break;

            case "frame-drop-count" when prop.Format == LibMpvNative.MpvFormatInt64 && prop.Data != IntPtr.Zero:
                OnDropCountChanged(ref _voDrops, Marshal.ReadInt64(prop.Data));
                break;

            case "decoder-frame-drop-count" when prop.Format == LibMpvNative.MpvFormatInt64 && prop.Data != IntPtr.Zero:
                OnDropCountChanged(ref _decoderDrops, Marshal.ReadInt64(prop.Data));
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
                    ResetDropWindow();
                    Dispatch(() => PauseChanged?.Invoke(paused));
                }
                break;

            case "paused-for-cache" when prop.Format == LibMpvNative.MpvFormatFlag && prop.Data != IntPtr.Zero:
                var buf = Marshal.ReadInt32(prop.Data) != 0;
                if (buf != IsBuffering)
                {
                    IsBuffering = buf;
                    ResetDropWindow();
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
