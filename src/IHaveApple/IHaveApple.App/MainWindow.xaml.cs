using System.Diagnostics;
using System.Net.NetworkInformation;
using IHaveApple.Controls;
using IHaveApple.Models;
using IHaveApple.Native;
using IHaveApple.Player;
using IHaveApple.Services;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace IHaveApple;

public sealed partial class MainWindow : Window
{
    private const double DesignAspect = 9.0 / 16.0;
    private static readonly double[] Speeds = [0.75, 1.0, 1.25, 1.5, 2.0];
    private static readonly string[] Qualities = ["自动", "1080P", "720P", "480P"];

    private readonly SettingsStore _settings;
    private readonly OhgdProcessHost _ohgd;
    private readonly HgApiClient _api;
    private readonly UpdaterService _updater;
    private readonly MpvPlayerService _player = new();
    private readonly SmtcBridge _smtc = new();

    private IntPtr _hwnd;
    private AppWindow _appWindow = null!;
    private WindowNativeServices _native = null!;

    // 频道与剧单状态
    private readonly List<DramaItem> _feed = [];
    private string _feedCursor = "";
    private bool _feedHasMore = true;
    private bool _loadingMore;
    private string _currentChannel = "推荐";

    // 当前播放状态
    private DramaItem? _currentDrama;
    private List<EpisodeItem> _currentEpisodes = [];
    private int _currentEpIndex;
    private bool _dramaMode;
    private bool _currentStreamCached;
    // 因持续掉帧被临时降到 Eco 之前的画质档；null 表示没有降档
    private VideoQualityPreset? _autoEcoFromPreset;
    private string _currentEpisodeId = "";
    private double _appliedVideoAspect = DesignAspect;
    private bool _fitHeightMode;
    private RectInt32 _normalBounds;
    private bool _immersive;
    private bool _bossHidden;
    private bool _pausedByBoss;
    private bool _pausedByOverlay;
    private bool _pausedByMinimize;
    private bool _quitting;
    private bool _muted;
    private bool _heldAtEnd;
    private bool _seeking;
    private bool _updatingSliderFromPlayer;
    private double? _pendingSeekTarget;
    private long _seekLockDeadlineMs;
    private int _prefetchCheckedEp = -1;
    private CancellationTokenSource? _playCts;
    private long _playSeq;
    // 播放器里装的是否就是 _currentDrama / _currentEpIndex 这一集。
    // 切集、切剧后到新流 Load 之前为 false：这段时间 _player.Position 还是旧集的，不能拿来存档或续播。
    private bool _playerHoldsCurrent;
    private double _requestedStartPos;
    private int _errorRetryCount;
    private bool _waitingForNetworkRecovery;
    private double _pendingResumePos;
    private bool _pendingPreloadAfterFirstFrame;
    private SeasonItem? _nextSeason;
    private readonly DispatcherTimer _stallWatchdog = new() { Interval = TimeSpan.FromSeconds(12) };
    private readonly DispatcherTimer _loadingDelayTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _volumeSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _boundsSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private string _pendingLoadingMsg = "";

    // 交互手势：拖拽画卷 & 长按 2x
    private bool _pointerDown;
    private bool _draggingReel;
    private double _dragStartY;
    private double _dragDeltaY;
    private bool _fastForwardActive;
    private double _savedSpeedBeforeFf = 1.0;

    // 定时器
    private readonly DispatcherTimer _idleTimer = new();
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _longPressTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromMilliseconds(2200) };
    private readonly DispatcherTimer _titleCardTimer = new() { Interval = TimeSpan.FromMilliseconds(1400) };

    public MainWindow(SettingsStore settings, OhgdProcessHost ohgd, HgApiClient api, UpdaterService updater)
    {
        _settings = settings;
        _ohgd = ohgd;
        _api = api;
        _updater = updater;

        InitializeComponent();
        SetupWindowChrome();
        SetupMenusAndChannels();
        BindEvents();
        ApplyPreferencesToRuntime();

        _ = BootstrapAsync();
    }

    private void SetupWindowChrome()
    {
        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
            presenter.IsResizable = true;
            // 系统最大化会把左右下边框推到屏幕外且破坏锁定比例，拖顶栏又会弹回原尺寸；放大统一走「适应屏幕高度」/ 全屏
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = true;
        }

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(iconPath))
            _appWindow.SetIcon(iconPath);

        _native = new WindowNativeServices(_hwnd);
        _native.SetAspect(DesignAspect);

        // 初始尺寸：优先按上次所在显示器与原比例恢复（绝不强压 9:16 缩成小窗）；首次启动或尺寸过小时使用当前屏最舒适默认尺寸
        var p = _settings.Prefs;
        IntRect initRect;
        if (p.WindowW is > 200 && p.WindowH is > 150 && p.WindowX.HasValue && p.WindowY.HasValue)
        {
            var saved = new IntRect(p.WindowX.Value, p.WindowY.Value, p.WindowX.Value + p.WindowW.Value, p.WindowY.Value + p.WindowH.Value);
            var (targetWork, targetScale) = _native.GetMonitorWorkAreaAndScaleForRect(saved);
            var savedAspect = p.FitWindow
                ? Math.Clamp((double)saved.Width / saved.Height, 0.4, 2.5)
                : DesignAspect;
            _appliedVideoAspect = savedAspect;
            _native.SetAspect(savedAspect);
            var (minPxW, minPxH) = AspectRatioMath.ComputeMinPixelSize(savedAspect, targetScale, targetWork.Height);
            // 若旧版本已将上次窗口压扁到最小尺寸底线，自动恢复为目标屏最舒适默认尺寸
            initRect = (saved.Width <= minPxW + 8 && saved.Height <= minPxH + 8)
                ? AdaptiveLayoutMath.ComputeInitialWindowRect(targetWork, targetScale, savedAspect)
                : AdaptiveLayoutMath.ClampToWorkArea(saved, targetWork, savedAspect, targetScale);
        }
        else
        {
            var work = _native.GetCurrentMonitorWorkArea();
            var scale = _native.GetDpiScale();
            initRect = AdaptiveLayoutMath.ComputeInitialWindowRect(work, scale, DesignAspect);
        }
        // 先移至目标屏触发对应 DPI 切换，再精确设尺寸，防止跨屏恢复时被 WM_DPICHANGED 二次缩放
        _appWindow.Move(new PointInt32(initRect.Left, initRect.Top));
        _appWindow.MoveAndResize(new RectInt32(initRect.Left, initRect.Top, initRect.Width, initRect.Height));

        _appWindow.Closing += OnAppWindowClosing;
        _appWindow.Changed += OnAppWindowChanged;

        _smtc.Initialize(_hwnd);
        _smtc.PlayRequested += () => DispatcherQueue.TryEnqueue(() => SetPlaying(true));
        _smtc.PauseRequested += () => DispatcherQueue.TryEnqueue(() => SetPlaying(false));
        _smtc.NextRequested += () => DispatcherQueue.TryEnqueue(() => StepEpisodeOrDrama(1));
        _smtc.PreviousRequested += () => DispatcherQueue.TryEnqueue(() => StepEpisodeOrDrama(-1));
    }

    private void SetupMenusAndChannels()
    {
        foreach (var sp in Speeds)
        {
            var captured = sp;
            var item = new MenuFlyoutItem { Text = $"{sp:0.##}×" };
            item.Click += (_, _) => SetSpeed(captured);
            SpeedMenu.Items.Add(item);
        }

        foreach (var q in Qualities)
        {
            var captured = q;
            var item = new MenuFlyoutItem { Text = q };
            item.Click += (_, _) => SetQuality(captured);
            QualityMenu.Items.Add(item);
        }

        _currentChannel = HgApiClient.Channels.Contains(_settings.Prefs.Channel)
            ? _settings.Prefs.Channel
            : "推荐";
        RebuildChannelTabs();

        LibraryOverlay.Bind(_api, _settings);
        SettingsOverlay.Bind(_settings, _api, _updater, _hwnd);
    }

    private void BindEvents()
    {
        // libmpv GPU 硬解内核事件（启动即载入影院精修/用户配置的画质预设）
        _player.Initialize(VideoSwapChainPanel, DispatcherQueue, MpvPlayerService.ParsePreset(_settings.Prefs.VideoPreset));
        _player.FirstFrameReady += OnFirstFrameReady;
        _player.PositionChanged += OnPositionChanged;
        _player.DurationChanged += OnDurationChanged;
        _player.PauseChanged += OnPauseChanged;
        _player.BufferingChanged += OnBufferingChanged;
        _player.VideoSizeChanged += OnVideoSizeChanged;
        _player.Ended += OnPlaybackEnded;
        _player.ErrorOccurred += OnPlaybackError;
        _player.VideoUnavailable += OnVideoUnavailable;
        _player.SustainedFrameDrops += OnSustainedFrameDrops;
        _player.HwdecChanged += hw => SettingsOverlay.UpdateGpuStatus(hw);

        // 12 秒缓冲死锁看门狗：流卡死时自动重取并原位续播
        _stallWatchdog.Tick += (_, _) =>
        {
            _stallWatchdog.Stop();
            if (_currentDrama is not null && _playerHoldsCurrent && !_player.IsPaused && _errorRetryCount < 3)
            {
                _errorRetryCount++;
                AppLogger.Warn($"[watchdog] 缓冲超时 12s，触发第 {_errorRetryCount} 次自愈重载");
                ShowToast("网络波动，正在自动恢复播放...");
                _ = PlayEpisodeAsync(_currentEpIndex, _player.Position);
            }
        };

        // Win32 老板键、跨屏 DPI/分辨率变化 & 托盘事件
        _native.BossKeyPressed += () => DispatcherQueue.TryEnqueue(ToggleBossHide);
        _native.DisplayOrDpiChanged += () => DispatcherQueue.TryEnqueue(OnDisplayOrDpiChanged);
        _native.TrayShowRequested += () => DispatcherQueue.TryEnqueue(ToggleShowFromTray);
        _native.TrayPlayPauseRequested += () => DispatcherQueue.TryEnqueue(TogglePlayPause);
        _native.TrayNextRequested += () => DispatcherQueue.TryEnqueue(() => StepEpisodeOrDrama(1));
        _native.TrayQuitRequested += () => DispatcherQueue.TryEnqueue(QuitApp);

        // 子面板事件
        EpisodeSheet.EpisodePicked += ep => _ = GoToEpisodeAsync(ep);
        EpisodeSheet.BatchCacheRequested += () => _ = StartBatchOfflineCacheAsync();
        EpisodeSheet.CloseRequested += CloseEpisodeSheet;

        LibraryOverlay.DramaSelected += (drama, enterFullSeries) =>
        {
            CloseLibraryOverlay(resumePlayback: false);
            _ = OpenDramaAsync(drama, enterFullSeries: enterFullSeries);
        };
        LibraryOverlay.CloseRequested += () => CloseLibraryOverlay(resumePlayback: true);

        SettingsOverlay.PreferencesChanged += ApplyPreferencesToRuntime;
        SettingsOverlay.CloseRequested += CloseSettingsOverlay;
        SettingsOverlay.ToastRequested += ShowToast;
        SettingsOverlay.CheckUpdateRequested += () => _ = CheckUpdatesAsync(manual: true);

        // 定时器
        _idleTimer.Tick += (_, _) =>
        {
            _idleTimer.Stop();
            if (!_player.IsPaused && !EpisodeSheet.IsOpen && !LibraryOverlay.IsOpen && !SettingsOverlay.IsOpen)
            {
                FadeChrome(visible: false);
            }
        };
        _saveTimer.Tick += (_, _) => SaveCurrentProgress();
        _longPressTimer.Tick += (_, _) =>
        {
            _longPressTimer.Stop();
            if (_pointerDown && !_draggingReel && !_player.IsPaused)
            {
                _fastForwardActive = true;
                _savedSpeedBeforeFf = _settings.Prefs.Speed;
                _player.SetSpeed(2.0);
                DanmakuLayer.SetPlaybackSpeed(2.0);
                FastForwardPill.Visibility = Visibility.Visible;
            }
        };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBanner.Opacity = 0;
        };
        _titleCardTimer.Tick += (_, _) =>
        {
            _titleCardTimer.Stop();
            AnimateOpacity(TitleCardContainer, 0, 240);
        };

        // 250ms 防闪烁延迟：本地已缓存剧集 30-80ms 即出首帧，彻底消除加载圈闪烁感
        _loadingDelayTimer.Tick += (_, _) =>
        {
            _loadingDelayTimer.Stop();
            LoadingText.Text = _pendingLoadingMsg;
            LoadingBadge.Visibility = Visibility.Visible;
        };
        _volumeSaveTimer.Tick += (_, _) =>
        {
            _volumeSaveTimer.Stop();
            _settings.Save();
        };
        _boundsSaveTimer.Tick += (_, _) =>
        {
            _boundsSaveTimer.Stop();
            PersistCurrentWindowBounds();
        };

        // 监听 Windows 网络状态变化：断网提示但不打断本地缓存播放，恢复瞬间自动续播并续预载
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;

        // Slider 内部会标记 PointerPressed/Released 为 Handled，必须用 handledEventsToo=true 才能稳定捕获点击与拖动
        SeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnSeekPointerPressed), handledEventsToo: true);
        SeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnSeekPointerReleased), handledEventsToo: true);
        SeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnSeekPointerReleased), handledEventsToo: true);

        RootHost.SizeChanged += (_, e) =>
        {
            ApplyResponsiveLayout(e.NewSize.Width, e.NewSize.Height);
            UpdateResizeBorders();
        };
        // 适应高度后又手动缩放：以用户拖出的尺寸为准，双击不再弹回旧尺寸
        _native.UserResizing += () => _fitHeightMode = false;
        _native.MaximizeRequested += () => DispatcherQueue.TryEnqueue(ToggleFitHeight);
        Closed += OnWindowClosed;
    }

    private async Task BootstrapAsync()
    {
        ShowLoading("正在启动本地片源服务...");
        var ok = await _api.EnsureReadyAsync();
        if (!ok)
        {
            ShowLoading("未检测到 ohgd.exe，请确认 hgd 目录完整");
            return;
        }

        await LoadChannelAsync(_currentChannel, autoplayRecommended: true);

        if (_settings.Prefs.AutoCheckUpdate)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(3500);
                DispatcherQueue.TryEnqueue(() => _ = CheckUpdatesAsync(manual: false));
            });
        }
    }

    private async Task LoadChannelAsync(string channel, bool autoplayRecommended)
    {
        _currentChannel = channel;
        _settings.Prefs.Channel = channel;
        _settings.Save();
        RebuildChannelTabs();

        // 1) 优先秒读本地频道缓存，零等待起播
        var cached = await _api.LoadFeedCacheAsync(channel);
        if (cached is { Items.Count: > 0 })
        {
            _feed.Clear();
            _feed.AddRange(cached.Items);
            _feedCursor = cached.Cursor;
            _feedHasMore = cached.HasMore;
            if (autoplayRecommended)
            {
                var pick = _feed[Random.Shared.Next(_feed.Count)];
                _ = OpenDramaAsync(pick, enterFullSeries: false);
            }
        }
        else
        {
            ShowLoading($"正在加载「{channel}」推荐...");
        }

        // 2) 后台刷新线上最新流
        try
        {
            var fresh = await _api.FetchFeedAsync(channel);
            if (fresh.Items.Count > 0)
            {
                var hadItems = _feed.Count > 0;
                _feed.Clear();
                _feed.AddRange(fresh.Items);
                _feedCursor = fresh.Cursor;
                _feedHasMore = fresh.HasMore;
                if (autoplayRecommended && !hadItems)
                {
                    var pick = _feed[Random.Shared.Next(_feed.Count)];
                    await OpenDramaAsync(pick, enterFullSeries: false);
                }
            }
            else if (_feed.Count == 0)
            {
                ShowLoading($"「{channel}」暂时没有内容，换个频道看看");
            }
        }
        catch (Exception ex)
        {
            if (_feed.Count == 0)
                ShowLoading($"加载失败：{ex.Message}");
            else
                ShowToast("网络波动，当前使用本地缓存剧单");
        }
    }

    private async Task OpenDramaAsync(DramaItem drama, bool enterFullSeries)
    {
        SaveCurrentProgress();

        var (previewEp, _) = _settings.ComputeResumePoint(drama.Id, drama.EpisodeCount);
        var previewCached = _api.IsEpisodeCachedLocally(drama.Id, previewEp);
        DetachPlayerFromCurrent(nextIsLocal: previewCached);

        _currentDrama = drama;
        _dramaMode = enterFullSeries;
        _heldAtEnd = false;
        _prefetchCheckedEp = -1;
        _nextSeason = null;
        CloseEpisodeSheet();
        EndScreenOverlay.Visibility = Visibility.Collapsed;
        ErrorOverlay.Visibility = Visibility.Collapsed;

        UpdateDramaChromeUi();
        InfoDramaRichMeta.Visibility = Visibility.Collapsed;
        _ = LoadSeriesRichMetaAsync(drama.Id);
        if (!previewCached)
            ShowLoadingDelayed($"正在载入《{drama.Title}》...");

        try
        {
            _currentEpisodes = await _api.GetEpisodesAsync(drama.Id);
            if (_currentEpisodes.Count > 0)
                drama.EpisodeCount = _currentEpisodes.Count;

            var (epIdx, resumePos) = _settings.ComputeResumePoint(drama.Id, drama.EpisodeCount);
            _currentEpIndex = Math.Clamp(epIdx, 0, Math.Max(0, drama.EpisodeCount - 1));

            if (enterFullSeries)
                _settings.SaveProgress(drama, drama.Id, _currentEpIndex, resumePos, _api.GetKnownDuration(drama.Id, _currentEpIndex), markListed: true);

            UpdateDramaChromeUi();
            await PlayEpisodeAsync(_currentEpIndex, resumePos);
            MaybeLoadMoreFeed();
        }
        catch (Exception ex)
        {
            ShowLoading($"剧集加载失败：{ex.Message}");
        }
    }

    private async Task GoToEpisodeAsync(int epIndex)
    {
        if (_currentDrama is null || epIndex < 0 || epIndex >= Math.Max(1, _currentDrama.EpisodeCount))
            return;

        SaveCurrentProgress();
        DetachPlayerFromCurrent(nextIsLocal: _api.IsEpisodeCachedLocally(_currentDrama.Id, epIndex));
        _currentEpIndex = epIndex;
        _heldAtEnd = false;
        _prefetchCheckedEp = -1;
        EndScreenOverlay.Visibility = Visibility.Collapsed;

        UpdateDramaChromeUi();
        EpisodeSheet.UpdateActiveEpisode(epIndex, 0);
        await PlayEpisodeAsync(epIndex, 0);
    }

    /// <summary>
    /// 播放目标（剧 / 集）已经换了、新流还没 Load：让播放器与「当前集」脱钩。
    /// 不脱钩的话，解析新集期间旧片照常播放，会出三种错：
    /// 定时存档把旧片进度记到新集号上；旧片恰好播完触发自动下一集而跳集；旧片出错触发对新集的重试。
    /// </summary>
    private void DetachPlayerFromCurrent(bool nextIsLocal)
    {
        _playerHoldsCurrent = false;
        _requestedStartPos = 0;
        Interlocked.Increment(ref _playSeq); // 作废还在路上的延迟重试
        _playCts?.Cancel();
        _saveTimer.Stop();
        _stallWatchdog.Stop();

        if (nextIsLocal)
            _player.InvalidatePending(); // 本地秒开：保留旧画面到新流接上，只作废旧流事件，避免每次换集黑一下
        else
            _player.Stop();              // 要走网络：立刻停掉旧片的画面和声音
    }

    private async Task PlayEpisodeAsync(int epIndex, double startPosition)
    {
        if (_currentDrama is null) return;

        var seq = Interlocked.Increment(ref _playSeq);
        _requestedStartPos = startPosition;
        _playCts?.Cancel();
        _playCts = new CancellationTokenSource();
        var ct = _playCts.Token;

        _stallWatchdog.Stop();
        ErrorOverlay.Visibility = Visibility.Collapsed;
        _pendingSeekTarget = startPosition > 0.25 ? startPosition : null;
        _seekLockDeadlineMs = startPosition > 0.25 ? Environment.TickCount64 + 3000 : 0;
        // 已在本地缓存的剧集零加载提示秒开；未缓存的延迟 250ms 再出轻提示
        if (!_api.IsEpisodeCachedLocally(_currentDrama.Id, epIndex))
            ShowLoadingDelayed($"正在解析第 {epIndex + 1} 集...");
        else
            HideLoading();
        DanmakuLayer.Clear();

        try
        {
            var defParam = _settings.Prefs.DefinitionParam;
            var play = await _api.ResolvePlayAsync(
                _currentDrama.Id,
                epIndex,
                defParam,
                strict: !string.IsNullOrEmpty(defParam),
                ct: ct);

            if (ct.IsCancellationRequested || seq != _playSeq) return;

            _currentStreamCached = play.Cached;
            _currentEpisodeId = play.EpisodeId;
            _waitingForNetworkRecovery = false;

            if (play.DurationSeconds > 0)
            {
                _updatingSliderFromPlayer = true;
                try
                {
                    SeekSlider.Maximum = play.DurationSeconds;
                    SeekSlider.Value = Math.Clamp(startPosition, 0, play.DurationSeconds);
                }
                finally
                {
                    _updatingSliderFromPlayer = false;
                }
                UpdateTimecode(startPosition, play.DurationSeconds);
            }

            // 如果要中途续播且服务端尚未落盘，稍等落盘以支持精准 Seek
            if (startPosition > 3 && !play.Cached)
            {
                ShowLoading("正在定位续播进度...");
                var ready = await _api.WaitForCachedAsync(play.EpisodeId, play.Definition, 15, ct, foreground: true);
                if (ct.IsCancellationRequested || seq != _playSeq) return;
                _currentStreamCached = ready;
            }

            // 标记在首帧出画后触发后继剧集预载（在 Load 前设置，避免极速本地首帧回调竞态）
            _pendingPreloadAfterFirstFrame = true;
            _player.SetVolume(_settings.Prefs.Volume);
            _player.SetMuted(_muted);
            _player.SetSpeed(_settings.Prefs.Speed);
            _player.Load(play.StreamUrl, startPosition, autoPlay: true);
            _playerHoldsCurrent = true;

            ShowTitleCard(epIndex + 1);
            _smtc.UpdateMetadata(_currentDrama.Title, $"第 {epIndex + 1} 集", _currentDrama.LocalCoverPath ?? _currentDrama.CoverUrl);
            _saveTimer.Start();

            // 更新清晰度按钮提示（含真实编码与文件体积；本地缓存命中时也显示真实清晰度）
            var activeQ = play.Qualities.FirstOrDefault(q =>
                string.Equals(q.Definition, play.Definition, StringComparison.OrdinalIgnoreCase)) ?? play.Qualities.FirstOrDefault();
            var qParts = new List<string> { string.IsNullOrEmpty(play.Definition) ? _settings.Prefs.Quality : play.Definition.ToUpperInvariant() };
            if (activeQ is not null)
            {
                if (!string.IsNullOrWhiteSpace(activeQ.Codec)) qParts.Add(activeQ.Codec.ToUpperInvariant());
                if (activeQ.Size > 0) qParts.Add(HgApiClient.FormatBytes(activeQ.Size));
            }
            else if (play.Cached)
            {
                qParts.Add("本地缓存");
            }
            ToolTipService.SetToolTip(QualityBtn, $"清晰度 · {string.Join(" / ", qParts)}");

            // 后台加载弹幕
            _ = LoadDanmakuForCurrentAsync(_currentDrama.Id, epIndex, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _waitingForNetworkRecovery = true;
            _pendingResumePos = startPosition;
            ShowLoading($"网络不稳定，等待恢复后自动续播（{ex.Message}）");
            ShowToast($"第 {epIndex + 1} 集加载受阻，联网将自动重试");
        }
    }

    private async Task LoadDanmakuForCurrentAsync(string dramaId, int epIndex, CancellationToken ct)
    {
        if (!_settings.Prefs.Danmaku) return;
        try
        {
            var items = await _api.GetDanmakuAsync(dramaId, epIndex, ct);
            if (!ct.IsCancellationRequested && _currentDrama?.Id == dramaId && _currentEpIndex == epIndex)
            {
                DanmakuLayer.SetItems(items, _player.Position);
                var total = _api.GetKnownDanmakuTotal(dramaId, epIndex);
                ToolTipService.SetToolTip(DanmakuBtn, total > 0
                    ? $"弹幕开关 · 本集 {HgApiClient.FormatCount(total)} 条弹幕"
                    : "弹幕开关");
            }
        }
        catch { }
    }

    private void SchedulePreloadAhead()
    {
        if (_currentDrama is null) return;
        var count = Math.Clamp(_settings.Prefs.PreloadCount, 1, 10);
        var epTotal = Math.Max(_currentDrama.EpisodeCount, _currentEpisodes.Count);
        var list = new List<(string, int)>();

        if (_dramaMode || EpisodeSheet.IsOpen)
        {
            for (var k = 1; k <= count && _currentEpIndex + k < epTotal; k++)
                list.Add((_currentDrama.Id, _currentEpIndex + k));
        }
        else
        {
            // 信息流模式下自然播完也会自动续播本剧下一集，必须优先预热本剧下一集消除换集读条
            if (_currentEpIndex + 1 < epTotal)
                list.Add((_currentDrama.Id, _currentEpIndex + 1));

            if (_feed.Count > 1)
            {
                var curIdx = _feed.FindIndex(d => d.Id == _currentDrama.Id);
                if (curIdx < 0) curIdx = 0;
                for (var k = 1; k <= count && k < _feed.Count; k++)
                {
                    var next = _feed[(curIdx + k) % _feed.Count];
                    if (next.Id == _currentDrama.Id) continue;
                    var (ep, _) = _settings.ComputeResumePoint(next.Id, next.EpisodeCount);
                    list.Add((next.Id, ep));
                }
            }
        }

        if (list.Count > 0)
            _api.SchedulePreload(list, _settings.Prefs.DefinitionParam);
    }

    private void MaybeLoadMoreFeed()
    {
        if (_loadingMore || !_feedHasMore || _currentDrama is null || _feed.Count == 0) return;
        var idx = _feed.FindIndex(d => d.Id == _currentDrama.Id);
        if (idx >= 0 && idx >= _feed.Count - 3)
        {
            _loadingMore = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    var more = await _api.FetchFeedAsync(_currentChannel, _feedCursor);
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        var existing = _feed.Select(d => d.Id).ToHashSet();
                        foreach (var item in more.Items)
                            if (existing.Add(item.Id)) _feed.Add(item);
                        _feedCursor = more.Cursor;
                        _feedHasMore = more.HasMore && _feed.Count < 240;
                    });
                }
                catch { }
                finally
                {
                    _loadingMore = false;
                }
            });
        }
    }

    // ---------- 播放器回调 ----------

    private void OnFirstFrameReady()
    {
        _errorRetryCount = 0;
        _waitingForNetworkRecovery = false;
        _stallWatchdog.Stop();
        HideLoading();
        ErrorOverlay.Visibility = Visibility.Collapsed;
        PausedCenterBadge.Visibility = Visibility.Collapsed;
        ResetIdleTimer();

        if (_pendingPreloadAfterFirstFrame)
        {
            _pendingPreloadAfterFirstFrame = false;
            SchedulePreloadAhead();
        }
    }

    private void OnPositionChanged(double pos)
    {
        // Seek 目标锁定窗口：在 mpv 完成目标关键帧跳转前忽略残留的旧 time-pos，彻底杜绝闪回
        if (_pendingSeekTarget.HasValue)
        {
            var target = _pendingSeekTarget.Value;
            if (Math.Abs(pos - target) <= 1.5 || Environment.TickCount64 >= _seekLockDeadlineMs)
            {
                _pendingSeekTarget = null;
            }
            else
            {
                return;
            }
        }

        if (!_seeking)
        {
            var max = Math.Max(SeekSlider.Maximum, pos);
            _updatingSliderFromPlayer = true;
            try
            {
                if (SeekSlider.Maximum < max) SeekSlider.Maximum = max;
                SeekSlider.Value = pos;
            }
            finally
            {
                _updatingSliderFromPlayer = false;
            }
            UpdateTimecode(pos, SeekSlider.Maximum);
        }
        DanmakuLayer.SyncPosition(pos);
        if (SeekSlider.Maximum > 0)
            EpisodeSheet.UpdateLiveProgress(pos / SeekSlider.Maximum);

        // 剩余 20 秒兜底确认下一集已预热（若下一集已在本地则不打断正在进行的更远预载）
        var epTotal = _currentDrama is not null ? Math.Max(_currentDrama.EpisodeCount, _currentEpisodes.Count) : 0;
        if (_currentDrama is not null && _prefetchCheckedEp != _currentEpIndex && pos >= 5 && SeekSlider.Maximum > 0)
        {
            var remain = SeekSlider.Maximum - pos;
            if (remain > 0 && remain <= _settings.Prefs.PrefetchLeadSeconds && _currentEpIndex + 1 < epTotal)
            {
                _prefetchCheckedEp = _currentEpIndex;
                if (!_api.IsEpisodeCachedLocally(_currentDrama.Id, _currentEpIndex + 1))
                    SchedulePreloadAhead();
            }
        }
    }

    private void OnDurationChanged(double dur)
    {
        if (dur > 0)
        {
            _updatingSliderFromPlayer = true;
            try
            {
                SeekSlider.Maximum = dur;
            }
            finally
            {
                _updatingSliderFromPlayer = false;
            }
            UpdateTimecode(_seeking ? SeekSlider.Value : (_pendingSeekTarget ?? _player.Position), dur);
        }
    }

    private void OnPauseChanged(bool paused)
    {
        PlayPauseBtn.Content = paused ? "\uE768" : "\uE769";
        PausedCenterBadge.Visibility = paused && LoadingBadge.Visibility != Visibility.Visible && EndScreenOverlay.Visibility != Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;
        DanmakuLayer.SetPlaying(!paused);
        _smtc.UpdateState(!paused);
        _native.SetKeepAwake(!paused && _settings.Prefs.KeepAwake);

        if (paused)
            FadeChrome(visible: true);
        else
            ResetIdleTimer();
    }

    private void OnBufferingChanged(bool buffering)
    {
        if (buffering)
        {
            ShowLoadingDelayed("缓冲中...");
            _stallWatchdog.Start();
        }
        else
        {
            _stallWatchdog.Stop();
            HideLoading();
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!e.IsAvailable)
            {
                NetworkStatusText.Text = "网络已断开 · 已缓存剧集可继续流畅观看";
                NetworkStatusPill.Visibility = Visibility.Visible;
                AppLogger.Warn("[net] 检测到系统网络断开");
            }
            else
            {
                NetworkStatusPill.Visibility = Visibility.Collapsed;
                AppLogger.Info("[net] 检测到系统网络恢复，自动续传预载与播控");
                _api.ResumePendingPreload();
                if (_waitingForNetworkRecovery && _currentDrama is not null)
                {
                    _waitingForNetworkRecovery = false;
                    ShowToast("网络已恢复，自动续播中...");
                    _ = PlayEpisodeAsync(_currentEpIndex, _pendingResumePos);
                }
            }
        });
    }

    private void OnPlaybackError(string msg)
    {
        _stallWatchdog.Stop();
        if (_currentDrama is not null && _errorRetryCount < 3)
        {
            _errorRetryCount++;
            var resumePos = _player.Position;
            var delayMs = _errorRetryCount * 800;
            AppLogger.Warn($"[recover] 播放出错 ({msg})，{delayMs}ms 后执行第 {_errorRetryCount} 次自动续播 @{resumePos:0.0}s");
            ShowToast($"流连接中断，正在自动重连 ({_errorRetryCount}/3)...");
            var seqAtError = Interlocked.Read(ref _playSeq);
            _ = Task.Run(async () =>
            {
                await Task.Delay(delayMs);
                DispatcherQueue.TryEnqueue(() =>
                {
                    // 等待期间用户已经换了集 / 换了剧：这次重试连同它的续播位置都作废
                    if (_currentDrama is not null && Interlocked.Read(ref _playSeq) == seqAtError)
                        _ = PlayEpisodeAsync(_currentEpIndex, resumePos);
                });
            });
            return;
        }
        HideLoading();
        ErrorReasonText.Text = string.IsNullOrWhiteSpace(msg) ? "网络波动或片源临时不可用" : msg;
        ErrorOverlay.Visibility = Visibility.Visible;
        FadeChrome(visible: true);
    }

    /// <summary>
    /// 有声音没画面：解码器或渲染器没起来。重连救不了它（同一个文件再载一次还是一样），
    /// 所以不走自动重试，直接停下来把原因摆给用户，由用户选重试 / 换清晰度。
    /// </summary>
    private void OnVideoUnavailable(string detail)
    {
        _stallWatchdog.Stop();
        _saveTimer.Stop();
        _player.SetPaused(true);
        HideLoading();
        PausedCenterBadge.Visibility = Visibility.Collapsed;
        ErrorReasonText.Text = string.IsNullOrWhiteSpace(detail)
            ? "这一集的画面无法解码（只有声音）。可以重试，或切到 720P 再试"
            : $"这一集的画面无法解码（只有声音）：{detail}";
        ErrorOverlay.Visibility = Visibility.Visible;
        FadeChrome(visible: true);
    }

    /// <summary>
    /// 正常倍速下持续掉帧：说明当前画质档对这台机器的显卡太重。本次运行临时降到「极速省电」，
    /// 不改用户在设置里保存的选择；用户之后手动换档会解除这个临时降档。
    /// </summary>
    private void OnSustainedFrameDrops(int dropped)
    {
        if (_player.ActivePreset == VideoQualityPreset.Eco) return;
        // 窗口最小化 / 老板键隐藏时系统会节流画面提交，那种掉帧不是性能问题
        if (_bossHidden || _appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) return;

        _autoEcoFromPreset = _player.ActivePreset;
        AppLogger.Warn($"[perf] 持续掉帧 {dropped}，本次运行由 {_autoEcoFromPreset} 临时降到 Eco");
        _player.SetQualityPreset(VideoQualityPreset.Eco);
        ShowToast("画面掉帧较多，本次已临时切到「极速省电」画质");
    }

    private void OnVideoSizeChanged(int vw, int vh)
    {
        if (vw <= 0 || vh <= 0) return;
        var aspect = (double)vw / vh;
        if (Math.Abs(aspect - _appliedVideoAspect) < 0.01) return;
        _appliedVideoAspect = aspect;
        if (_settings.Prefs.FitWindow && !_immersive)
        {
            ApplyWindowAspect(aspect);
        }
    }

    private void OnPlaybackEnded()
    {
        if (_currentDrama is null) return;
        if (_currentEpIndex + 1 >= _currentDrama.EpisodeCount)
        {
            NextSeasonBtn.Visibility = Visibility.Collapsed;
            EndRecommendSection.Visibility = Visibility.Collapsed;
            EndRecommendList.Children.Clear();
            EndScreenOverlay.Visibility = Visibility.Visible;
            FadeChrome(visible: true);
            _ = ProbeNextSeasonAsync(_currentDrama.Id);
            _ = LoadEndScreenRecommendAsync(_currentDrama.Id);
            return;
        }
        if (_settings.Prefs.AutoNext || _heldAtEnd)
        {
            _heldAtEnd = false;
            _ = GoToEpisodeAsync(_currentEpIndex + 1);
            return;
        }
        _heldAtEnd = true;
        _player.SetPaused(true);
        ShowToast("本集已播完，按播放继续下一集");
    }

    // ---------- 交互与手势（120fps 跟手画卷 + 长按 2x + 精准 Seek） ----------

    private void OnStagePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(GestureLayer).Properties.IsLeftButtonPressed) return;
        _pointerDown = true;
        _draggingReel = false;
        _dragStartY = e.GetCurrentPoint(RootHost).Position.Y;
        _dragDeltaY = 0;
        GestureLayer.CapturePointer(e.Pointer);
        _longPressTimer.Start();
        WakeChrome();
    }

    private void OnStagePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_pointerDown) return;
        var y = e.GetCurrentPoint(RootHost).Position.Y;
        var dy = y - _dragStartY;

        if (!_draggingReel && Math.Abs(dy) > 10)
        {
            _longPressTimer.Stop();
            if (!_fastForwardActive)
                _draggingReel = true;
        }

        if (_draggingReel)
        {
            var dir = dy < 0 ? 1 : -1; // 往上拖 = 下一个
            var atBoundary = IsAtNavigationBoundary(dir);
            _dragDeltaY = atBoundary ? dy * 0.3 : dy * 0.72;
            ReelTransform.Y = _dragDeltaY;

            DragHintPill.Visibility = Visibility.Visible;
            DragHintText.Text = BuildDragHint(dir, Math.Abs(dy) >= 60, atBoundary);
        }
    }

    private void OnStagePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_pointerDown) return;
        _pointerDown = false;
        _longPressTimer.Stop();
        GestureLayer.ReleasePointerCapture(e.Pointer);

        if (_fastForwardActive)
        {
            _fastForwardActive = false;
            FastForwardPill.Visibility = Visibility.Collapsed;
            _player.SetSpeed(_savedSpeedBeforeFf);
            DanmakuLayer.SetPlaybackSpeed(_savedSpeedBeforeFf);
            return;
        }

        if (_draggingReel)
        {
            _draggingReel = false;
            DragHintPill.Visibility = Visibility.Collapsed;
            var dy = e.GetCurrentPoint(RootHost).Position.Y - _dragStartY;
            var dir = dy < 0 ? 1 : -1;
            AnimateReelBack();
            if (Math.Abs(dy) >= 60 && !IsAtNavigationBoundary(dir))
            {
                StepEpisodeOrDrama(dir);
            }
            return;
        }

        // 单击切换播放 / 暂停
        TogglePlayPause();
    }

    private void OnStagePointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        _pointerDown = false;
        _draggingReel = false;
        _longPressTimer.Stop();
        DragHintPill.Visibility = Visibility.Collapsed;
        if (_fastForwardActive)
        {
            _fastForwardActive = false;
            FastForwardPill.Visibility = Visibility.Collapsed;
            _player.SetSpeed(_savedSpeedBeforeFf);
            DanmakuLayer.SetPlaybackSpeed(_savedSpeedBeforeFf);
        }
        AnimateReelBack();
    }

    private void OnStageDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        ToggleFitHeight();
    }

    private void OnStagePointerWheel(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(GestureLayer).Properties.MouseWheelDelta;
        if (delta == 0) return;
        var dir = delta < 0 ? 1 : -1;
        if (_settings.Prefs.WheelAction == "volume")
            StepVolume(-dir);
        else
            StepEpisodeOrDrama(dir);
        e.Handled = true;
    }

    private void AnimateReelBack()
    {
        var sb = new Storyboard();
        var anim = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(anim, ReelTransform);
        Storyboard.SetTargetProperty(anim, "Y");
        sb.Children.Add(anim);
        sb.Begin();
    }

    private bool IsAtNavigationBoundary(int dir)
    {
        if (_dramaMode || EpisodeSheet.IsOpen)
        {
            var next = _currentEpIndex + dir;
            return _currentDrama is null || next < 0 || next >= _currentDrama.EpisodeCount;
        }
        return _feed.Count < 2;
    }

    private string BuildDragHint(int dir, bool ready, bool boundary)
    {
        if (_dramaMode || EpisodeSheet.IsOpen)
        {
            if (boundary) return dir < 0 ? "已经是第 1 集" : "已经是最后一集";
            var target = _currentEpIndex + dir + 1;
            return ready ? $"松手切换至第 {target} 集" : $"继续滑动切换第 {target} 集";
        }
        if (boundary) return "暂无更多推荐剧";
        var nextDrama = GetNeighborDrama(dir);
        var title = nextDrama?.Title ?? "下一部";
        return ready ? $"松手切换《{title}》" : $"继续滑动看《{title}》";
    }

    private DramaItem? GetNeighborDrama(int dir)
    {
        if (_feed.Count < 2 || _currentDrama is null) return null;
        var idx = _feed.FindIndex(d => d.Id == _currentDrama.Id);
        if (idx < 0) idx = 0;
        var nextIdx = (idx + dir + _feed.Count) % _feed.Count;
        return _feed[nextIdx];
    }

    private void StepEpisodeOrDrama(int dir)
    {
        if (_dramaMode || EpisodeSheet.IsOpen)
        {
            if (_currentDrama is null) return;
            var next = _currentEpIndex + dir;
            if (next < 0 || next >= _currentDrama.EpisodeCount)
            {
                ShowToast(next < 0 ? "已经是第 1 集了" : "已经是最后一集了");
                return;
            }
            _ = GoToEpisodeAsync(next);
            return;
        }

        var nextDrama = GetNeighborDrama(dir);
        if (nextDrama is not null)
        {
            _ = OpenDramaAsync(nextDrama, enterFullSeries: false);
        }
    }

    // ---------- 窗口几何、置顶、全屏、老板键、托盘 ----------

    /// <summary>
    /// 系统缩放边框全在可见窗口外侧，窗口贴住屏幕边时就抓不到；在可见边缘内侧再补一圈拖拽区。
    /// </summary>
    private void UpdateResizeBorders()
    {
        var source = InputNonClientPointerSource.GetForWindowId(_appWindow.Id);
        var w = _appWindow.ClientSize.Width;
        var h = _appWindow.ClientSize.Height;
        var g = (int)Math.Round(6 * _native.GetDpiScale());
        void Set(NonClientRegionKind kind, RectInt32 rect) =>
            source.SetRegionRects(kind, _immersive || w <= g * 2 || h <= g * 2 ? [] : [rect]);
        Set(NonClientRegionKind.LeftBorder, new RectInt32(0, 0, g, h));
        Set(NonClientRegionKind.RightBorder, new RectInt32(w - g, 0, g, h));
        Set(NonClientRegionKind.TopBorder, new RectInt32(0, 0, w, g));
        Set(NonClientRegionKind.BottomBorder, new RectInt32(0, h - g, w, g));
    }

    private void ApplyWindowAspect(double aspect)
    {
        _native.SetAspect(aspect);
        var cur = _appWindow.Size;
        var pos = _appWindow.Position;
        var work = _native.GetCurrentMonitorWorkArea();
        var scale = _native.GetDpiScale();
        var currentRect = new IntRect(pos.X, pos.Y, pos.X + cur.Width, pos.Y + cur.Height);
        var next = AdaptiveLayoutMath.FitWindowForNewAspect(currentRect, work, aspect, scale);
        _appWindow.MoveAndResize(new RectInt32(next.Left, next.Top, next.Width, next.Height));
        _fitHeightMode = false;
    }

    private void ToggleFitHeight()
    {
        if (_immersive)
        {
            SetImmersive(false);
            return;
        }
        if (_fitHeightMode)
        {
            _appWindow.MoveAndResize(_normalBounds);
            _fitHeightMode = false;
            return;
        }

        _normalBounds = new RectInt32(_appWindow.Position.X, _appWindow.Position.Y, _appWindow.Size.Width, _appWindow.Size.Height);
        var work = _native.GetCurrentMonitorWorkArea();
        var aspect = _settings.Prefs.FitWindow ? _appliedVideoAspect : DesignAspect;
        var h = work.Height;
        var w = Math.Min(work.Width, (int)Math.Round(h * aspect));
        var x = work.Left + (work.Width - w) / 2;
        _appWindow.MoveAndResize(new RectInt32(x, work.Top, w, h));
        _fitHeightMode = true;
    }

    private void SetImmersive(bool on)
    {
        _immersive = on;
        _appWindow.SetPresenter(on ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
        if (!on && _appWindow.Presenter is OverlappedPresenter p)
        {
            p.SetBorderAndTitleBar(true, false);
            p.IsAlwaysOnTop = _settings.Prefs.AlwaysOnTop;
        }
        _native.ApplyWin11Chrome(rounded: !on);
        UpdateResizeBorders();
        FullscreenBtn.Content = on ? "\uE73F" : "\uE740";
    }

    private void ToggleBossHide()
    {
        if (!_bossHidden)
        {
            _bossHidden = true;
            _pausedByBoss = !_player.IsPaused;
            if (_pausedByBoss) _player.SetPaused(true);
            _native.RemoveTrayIcon();
            _native.ShowWindowNative(false);
        }
        else
        {
            _bossHidden = false;
            _native.ShowWindowNative(true);
            if (_settings.Prefs.CloseAction == "tray")
                _native.EnsureTrayIcon(true);
            if (_pausedByBoss)
            {
                _player.SetPaused(false);
                _pausedByBoss = false;
            }
        }
    }

    private void ToggleShowFromTray()
    {
        _native.ShowWindowNative(true);
        if (_pausedByMinimize)
        {
            _player.SetPaused(false);
            _pausedByMinimize = false;
        }
    }

    private void QuitApp()
    {
        _quitting = true;
        SaveCurrentProgress();
        Close();
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_quitting && _settings.Prefs.CloseAction == "tray")
        {
            args.Cancel = true;
            SaveCurrentProgress();
            if (_settings.Prefs.PauseOnMinimize && !_player.IsPaused)
            {
                _pausedByMinimize = true;
                _player.SetPaused(true);
            }
            _native.EnsureTrayIcon(true);
            _native.ShowWindowNative(false);
        }
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if ((args.DidPositionChange || args.DidSizeChange) && !_immersive && !_fitHeightMode)
        {
            _boundsSaveTimer.Stop();
            _boundsSaveTimer.Start();
        }

        if (args.DidPresenterChange && _appWindow.Presenter is OverlappedPresenter p)
        {
            var minimized = p.State == OverlappedPresenterState.Minimized;
            if (minimized && _settings.Prefs.PauseOnMinimize && !_player.IsPaused)
            {
                _pausedByMinimize = true;
                _player.SetPaused(true);
            }
            else if (!minimized && _pausedByMinimize)
            {
                _pausedByMinimize = false;
                _player.SetPaused(false);
            }
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        SaveCurrentProgress();
        PersistCurrentWindowBounds();
        _settings.Flush(); // 平时存档是后台合并写盘，退出前必须同步落一次
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        _playCts?.Cancel();
        _idleTimer.Stop();
        _saveTimer.Stop();
        _stallWatchdog.Stop();
        _loadingDelayTimer.Stop();
        _volumeSaveTimer.Stop();
        _boundsSaveTimer.Stop();
        _player.Dispose();
        _smtc.Dispose();
        _native.Dispose();
    }

    // ---------- 偏好同步 & UI 辅助 ----------

    private void ApplyPreferencesToRuntime()
    {
        var p = _settings.Prefs;
        var prefPreset = MpvPlayerService.ParsePreset(p.VideoPreset);
        if (_autoEcoFromPreset is { } degradedFrom && degradedFrom != prefPreset)
            _autoEcoFromPreset = null; // 用户在设置里换了档：以用户的新选择为准
        // 偏好里任何一项变化都会走到这里（音量、弹幕……），画质档没变就不要重设十几个渲染属性
        if (_autoEcoFromPreset is null && _player.ActivePreset != prefPreset)
            _player.SetQualityPreset(prefPreset);
        _player.SetVolume(p.Volume);
        _player.SetSpeed(p.Speed);
        DanmakuLayer.SetPlaybackSpeed(p.Speed);
        DanmakuLayer.ApplyStyle(p.DanmakuOpacity, p.DanmakuDensity, p.DanmakuArea, p.DanmakuFilterEmojiTags);
        VolumeSlider.Value = Math.Round(p.Volume * 100);
        VolumeLabel.Text = $"音量 {Math.Round(p.Volume * 100)}%";
        SpeedBtn.Content = $"{p.Speed:0.##}×";
        QualityBtn.Content = p.Quality;
        DanmakuLayer.SetEnabled(p.Danmaku);
        DanmakuBtn.Background = p.Danmaku
            ? (Brush)Application.Current.Resources["CrabappleDeepBrush"]
            : (Brush)Application.Current.Resources["Subtitle08Brush"];

        if (_appWindow.Presenter is OverlappedPresenter presenter)
            presenter.IsAlwaysOnTop = p.AlwaysOnTop;
        PinBtn.Foreground = p.AlwaysOnTop
            ? (Brush)Application.Current.Resources["CrabappleBrush"]
            : (Brush)Application.Current.Resources["SubtitleBrush"];

        FitVideoBtn.Foreground = p.FitWindow
            ? (Brush)Application.Current.Resources["CrabappleBrush"]
            : (Brush)Application.Current.Resources["SubtitleBrush"];

        _idleTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(800, p.ControlsIdleMs));
        _native.RegisterBossKey(p.BossKey);
        _native.SetKeepAwake(!_player.IsPaused && p.KeepAwake);
        _native.EnsureTrayIcon(p.CloseAction == "tray");
    }

    private void RebuildChannelTabs()
    {
        ChannelBarPanel.Children.Clear();
        var activeBrush = (Brush)Application.Current.Resources["SubtitleBrush"];
        var asideBrush = (Brush)Application.Current.Resources["AsideBrush"];
        var crabapple = (Brush)Application.Current.Resources["CrabappleBrush"];
        var uiBold = (FontFamily)Application.Current.Resources["UiBoldFont"];
        var uiFont = (FontFamily)Application.Current.Resources["UiFont"];

        foreach (var ch in HgApiClient.Channels)
        {
            var isCur = ch == _currentChannel;
            var captured = ch;

            var stack = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(new TextBlock
            {
                Text = ch,
                FontFamily = isCur ? uiBold : uiFont,
                FontSize = 14,
                Foreground = isCur ? activeBrush : asideBrush,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            stack.Children.Add(new Border
            {
                Width = 18,
                Height = 2.5,
                CornerRadius = new CornerRadius(1.25),
                Background = isCur ? crabapple : new SolidColorBrush(Colors.Transparent),
                HorizontalAlignment = HorizontalAlignment.Center
            });

            var btn = new Button
            {
                Content = stack,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6, 4, 6, 2)
            };
            btn.Click += (_, _) =>
            {
                if (captured == _currentChannel)
                {
                    // 再点当前频道：随机换一部
                    if (_feed.Count >= 2)
                    {
                        var others = _feed.Where(d => d.Id != _currentDrama?.Id).ToList();
                        if (others.Count > 0)
                            _ = OpenDramaAsync(others[Random.Shared.Next(others.Count)], enterFullSeries: false);
                    }
                }
                else
                {
                    _ = LoadChannelAsync(captured, autoplayRecommended: true);
                }
            };
            ChannelBarPanel.Children.Add(btn);
        }
    }

    private void UpdateDramaChromeUi()
    {
        var hasDrama = _currentDrama is not null;
        Title = hasDrama ? $"{_currentDrama!.Title} - IHaveApple" : "IHaveApple";

        DramaHeaderPanel.Visibility = _dramaMode && hasDrama ? Visibility.Visible : Visibility.Collapsed;

        if (hasDrama)
        {
            DramaHeaderTitle.Text = _currentDrama!.Title;
            DramaHeaderEp.Text = _lastMetrics.CompactDramaHeaderEp
                ? $"{_currentEpIndex + 1}/{Math.Max(1, _currentDrama.EpisodeCount)}"
                : $"第 {_currentEpIndex + 1} / {Math.Max(1, _currentDrama.EpisodeCount)} 集";
            InfoDramaTitle.Text = _currentDrama.Title;
            InfoDramaDesc.Text = _currentDrama.Description;
            InfoEpisodeMeta.Text = _currentDrama.EpisodeCount > 0
                ? $"查看全集 · 当前第 {_currentEpIndex + 1} 集 / 共 {_currentDrama.EpisodeCount} 集"
                : $"查看全集 · 第 {_currentEpIndex + 1} 集";

            var fav = _settings.IsFavorite(_currentDrama.Id);
            FavoriteBtn.Content = fav ? "\uE735" : "\uE734";
            FavoriteBtn.Foreground = fav
                ? (Brush)Application.Current.Resources["CrabappleBrush"]
                : (Brush)Application.Current.Resources["SubtitleBrush"];
        }

        ApplyResponsiveLayout(RootHost.ActualWidth, RootHost.ActualHeight);
    }

    private ResponsiveLayoutMetrics _lastMetrics = AdaptiveLayoutMath.Compute(540, 960, false);

    private void ApplyResponsiveLayout(double width, double height)
    {
        if (width <= 0 || height <= 0) return;

        var m = AdaptiveLayoutMath.Compute(width, height, EpisodeSheet.IsOpen);
        _lastMetrics = m;

        // 1) 标题栏：极窄窗自动将次要按钮折叠入 ⋯ 菜单，保证拖拽区与关闭按钮永不溢出
        TitleBarGrid.Height = m.TitleBarHeight;
        foreach (var btn in new[] { SearchBtn, HistoryBtn, FavoritesBtn, SettingsBtn, PinBtn, FitHeightBtn, TitleOverflowBtn, MinimizeBtn, CloseBtn })
        {
            btn.Width = m.TitleButtonSize;
            btn.Height = m.TitleButtonSize;
        }
        HistoryBtn.Visibility = m.ShowTitleHistoryBtn ? Visibility.Visible : Visibility.Collapsed;
        RankBtn.Visibility = m.ShowTitleHistoryBtn ? Visibility.Visible : Visibility.Collapsed;
        RankBtn.Width = m.TitleButtonSize;
        RankBtn.Height = m.TitleButtonSize;
        FavoritesBtn.Visibility = m.ShowTitleFavoritesBtn ? Visibility.Visible : Visibility.Collapsed;
        SettingsBtn.Visibility = m.ShowTitleSettingsBtn ? Visibility.Visible : Visibility.Collapsed;
        PinBtn.Visibility = m.ShowTitlePinBtn ? Visibility.Visible : Visibility.Collapsed;
        FitHeightBtn.Visibility = m.ShowTitleFitHeightBtn ? Visibility.Visible : Visibility.Collapsed;
        TitleOverflowBtn.Visibility = m.ShowTitleOverflowMenu ? Visibility.Visible : Visibility.Collapsed;
        DramaHeaderTitle.MaxWidth = m.DramaHeaderTitleMaxWidth;
        DramaHeaderTitle.Visibility = m.ShowDramaHeaderText ? Visibility.Visible : Visibility.Collapsed;
        DramaHeaderEp.Visibility = m.ShowDramaHeaderText ? Visibility.Visible : Visibility.Collapsed;

        // 2) 高度分层：矮横屏窗（如 340x191）自动隐藏频道栏与底部简介，避免顶底撞车盖住画面
        ChannelBarPanel.Visibility = !_dramaMode && m.ShowChannelBar ? Visibility.Visible : Visibility.Collapsed;
        var hasDrama = _currentDrama is not null;
        DramaInfoBar.Visibility = !_dramaMode && hasDrama && m.ShowDramaInfoBar ? Visibility.Visible : Visibility.Collapsed;
        InfoDramaDesc.Visibility = m.ShowDramaInfoDesc && !string.IsNullOrWhiteSpace(_currentDrama?.Description)
            ? Visibility.Visible
            : Visibility.Collapsed;

        // 3) 字幕卡、暂停徽标、Toast 比例缩放
        TitleCardText.FontSize = m.TitleCardFontSize;
        TitleCardContainer.Margin = new Thickness(Math.Clamp(width * 0.04, 12, 24), m.TitleCardTopMargin, 0, 0);
        PausedCenterBadge.Width = m.PausedBadgeSize;
        PausedCenterBadge.Height = m.PausedBadgeSize;
        PausedCenterBadge.CornerRadius = new CornerRadius(m.PausedBadgeSize / 2.0);
        ToastBanner.Margin = new Thickness(0, 0, 0, m.ToastBottomMargin);

        // 4) 底部控件栏自适应折叠 + 全屏/超宽屏居中限宽
        QualityBtn.Visibility = m.ShowQualityBtn ? Visibility.Visible : Visibility.Collapsed;
        FitVideoBtn.Visibility = m.ShowFitVideoBtn ? Visibility.Visible : Visibility.Collapsed;
        SpeedBtn.Visibility = m.ShowSpeedBtn ? Visibility.Visible : Visibility.Collapsed;
        VolumeBtn.Visibility = m.ShowVolumeBtn ? Visibility.Visible : Visibility.Collapsed;
        FavoriteBtn.Visibility = m.ShowFavoriteBtn ? Visibility.Visible : Visibility.Collapsed;
        DanmakuBtn.Visibility = m.ShowDanmakuBtn ? Visibility.Visible : Visibility.Collapsed;
        ControlsBarInner.MaxWidth = m.ControlsMaxWidth;
        _compactTimecode = m.CompactTimecode;
        TimecodeText.Visibility = m.ShowTimecode ? Visibility.Visible : Visibility.Collapsed;
        UpdateTimecode(_player.Position, SeekSlider.Maximum);

        // 5) 选集面板动态 4~10 列、整版列表 1~3 列 & 设置页宽+高双维自适应
        EpisodeSheet.UpdateLayoutMetrics(m.EpisodeColumns, m.EpisodeSheetMaxHeight, m.EpisodeSheetMaxWidth);
        LibraryOverlay.UpdateLayoutColumns(m.LibraryColumns);
        SettingsOverlay.UpdateViewportSize(width, height);
    }

    private void OnDisplayOrDpiChanged()
    {
        if (!_immersive)
        {
            var pos = _appWindow.Position;
            var sz = _appWindow.Size;
            var cur = new IntRect(pos.X, pos.Y, pos.X + sz.Width, pos.Y + sz.Height);
            var work = _native.GetCurrentMonitorWorkArea();
            var aspect = _settings.Prefs.FitWindow ? _appliedVideoAspect : DesignAspect;
            var clamped = AdaptiveLayoutMath.ClampToWorkArea(cur, work, aspect, _native.GetDpiScale());
            if (clamped != cur)
            {
                _appWindow.MoveAndResize(new RectInt32(clamped.Left, clamped.Top, clamped.Width, clamped.Height));
            }
        }
        _player.UpdateCompositionSize(
            VideoSwapChainPanel.ActualWidth,
            VideoSwapChainPanel.ActualHeight,
            VideoSwapChainPanel.CompositionScaleX,
            VideoSwapChainPanel.CompositionScaleY);
    }

    private bool _compactTimecode;

    private void UpdateTimecode(double pos, double dur)
    {
        TimecodeText.Text = _compactTimecode
            ? FormatTime(pos)
            : $"{FormatTime(pos)} / {FormatTime(dur)}";
    }

    private static string FormatTime(double sec)
    {
        if (double.IsNaN(sec) || sec < 0) sec = 0;
        var ts = TimeSpan.FromSeconds(sec);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }

    /// <summary>重载当前集（换清晰度 / 手动重试）时该从哪里接着播。新集还没 Load 时不能读播放器里上一集的位置。</summary>
    private double ResumePositionForReload() => _playerHoldsCurrent ? _player.Position : _requestedStartPos;

    private void SaveCurrentProgress()
    {
        // 新集还没 Load 时播放器里的位置属于上一集，存下去会把进度记串
        if (_currentDrama is null || !_playerHoldsCurrent) return;
        _settings.SaveProgress(_currentDrama, _currentDrama.Id, _currentEpIndex, _player.Position, SeekSlider.Maximum, markListed: _dramaMode);
    }

    private void ShowLoading(string message)
    {
        _loadingDelayTimer.Stop();
        LoadingText.Text = message;
        LoadingBadge.Visibility = Visibility.Visible;
    }

    private void ShowLoadingDelayed(string message)
    {
        _pendingLoadingMsg = message;
        _loadingDelayTimer.Stop();
        _loadingDelayTimer.Start();
    }

    private void HideLoading()
    {
        _loadingDelayTimer.Stop();
        LoadingBadge.Visibility = Visibility.Collapsed;
    }

    private void ShowTitleCard(int episodeNumber)
    {
        if (!_settings.Prefs.TitleCard) return;
        TitleCardText.Text = $"第 {episodeNumber} 集";
        if (WindowNativeServices.SystemReducedMotion())
            TitleCardContainer.Opacity = 1;
        else
            AnimateOpacity(TitleCardContainer, 1, 160);
        _titleCardTimer.Stop();
        _titleCardTimer.Start();
    }

    private void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastBanner.Margin = new Thickness(0, 0, 0, _lastMetrics.ToastBottomMargin);
        ToastBanner.Opacity = 1;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void WakeChrome()
    {
        FadeChrome(visible: true);
        ResetIdleTimer();
    }

    private void ResetIdleTimer()
    {
        _idleTimer.Stop();
        if (!_player.IsPaused && !EpisodeSheet.IsOpen && !LibraryOverlay.IsOpen && !SettingsOverlay.IsOpen)
            _idleTimer.Start();
    }

    private void FadeChrome(bool visible)
    {
        // 控件隐藏时同步隐藏视频区光标，提供纯粹放映厅沉浸感
        _native.SetCursorHidden(!visible && !LibraryOverlay.IsOpen && !SettingsOverlay.IsOpen && !EpisodeSheet.IsOpen);
        var target = visible ? 1.0 : 0.0;
        if (Math.Abs(ChromeOverlay.Opacity - target) < 0.01) return;
        AnimateOpacity(ChromeOverlay, target, WindowNativeServices.SystemReducedMotion() ? 0 : 180);
        ChromeOverlay.IsHitTestVisible = visible;
    }

    private static void AnimateOpacity(UIElement target, double to, int durationMs)
    {
        if (durationMs <= 0)
        {
            target.Opacity = to;
            return;
        }
        var sb = new Storyboard();
        var anim = new DoubleAnimation { To = to, Duration = TimeSpan.FromMilliseconds(durationMs) };
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, "Opacity");
        sb.Children.Add(anim);
        sb.Begin();
    }

    private void SetPlaying(bool playing) => _player.SetPaused(!playing);

    private void TogglePlayPause()
    {
        if (_heldAtEnd && _currentDrama is not null && _currentEpIndex + 1 < _currentDrama.EpisodeCount)
        {
            _heldAtEnd = false;
            _ = GoToEpisodeAsync(_currentEpIndex + 1);
            return;
        }
        _pausedByMinimize = false;
        _player.SetPaused(!_player.IsPaused);
    }

    private void StepVolume(int dir)
    {
        _muted = false;
        _player.SetMuted(false);
        var next = Math.Clamp(Math.Round(_settings.Prefs.Volume * 20 + dir) / 20.0, 0.0, 1.0);
        _settings.Prefs.Volume = next;
        _settings.Save();
        _player.SetVolume(next);
        VolumeSlider.Value = Math.Round(next * 100);
        VolumeLabel.Text = $"音量 {Math.Round(next * 100)}%";
        ShowToast($"音量 {Math.Round(next * 100)}%");
    }

    private void SetSpeed(double speed)
    {
        _settings.Prefs.Speed = speed;
        _settings.Save();
        _player.SetSpeed(speed);
        DanmakuLayer.SetPlaybackSpeed(speed);
        SpeedBtn.Content = $"{speed:0.##}×";
        ShowToast($"倍速 {speed:0.##}×");
    }

    private void StepSpeed(int dir)
    {
        var idx = Array.FindIndex(Speeds, s => Math.Abs(s - _settings.Prefs.Speed) < 0.05);
        if (idx < 0) idx = 1;
        SetSpeed(Speeds[Math.Clamp(idx + dir, 0, Speeds.Length - 1)]);
    }

    private void SetQuality(string quality)
    {
        if (_settings.Prefs.Quality == quality) return;
        _settings.Prefs.Quality = quality;
        _settings.Save();
        QualityBtn.Content = quality;
        ShowToast($"正在切换清晰度：{quality}");
        if (_currentDrama is not null)
            _ = PlayEpisodeAsync(_currentEpIndex, ResumePositionForReload());
    }

    private void OpenEpisodeSheet()
    {
        if (_currentDrama is null) return;
        if (!_dramaMode)
        {
            _dramaMode = true;
            SaveCurrentProgress();
            SchedulePreloadAhead();
        }
        var frac = SeekSlider.Maximum > 0 ? _player.Position / SeekSlider.Maximum : 0;
        // 面板先用上次的缓存标记立刻打开，磁盘扫描放到后台，扫完再校正标记
        var cachedSet = _api.GetCachedEpisodeIndicesSnapshot(_currentDrama.Id);
        var (hotSet, newSet) = _api.GetEpisodeBadges(_currentDrama.Id);
        EpisodeSheet.Open(_currentDrama.EpisodeCount, _currentEpIndex, frac, cachedSet, hotSet, newSet);
        _ = RefreshEpisodeSheetCacheMarksAsync(_currentDrama.Id);
        ControlsBarGrid.Background = (Brush)Application.Current.Resources["ScrimDeepBrush"];
        UpdateDramaChromeUi();
        FadeChrome(visible: true);
    }

    private async Task RefreshEpisodeSheetCacheMarksAsync(string dramaId)
    {
        try
        {
            var cached = await _api.GetCachedEpisodeIndicesAsync(dramaId);
            // 扫描期间用户可能已经关了面板或换了剧
            if (EpisodeSheet.IsOpen && _currentDrama?.Id == dramaId)
                EpisodeSheet.UpdateCachedIndices(cached);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[episodes] 刷新已缓存标记失败: {ex.Message}");
        }
    }

    private void CloseEpisodeSheet()
    {
        if (!EpisodeSheet.IsOpen) return;
        EpisodeSheet.Close();
        ControlsBarGrid.Background = ControlsBarGradient;
        UpdateDramaChromeUi();
        ResetIdleTimer();
    }

    private void OpenLibraryOverlay(LibraryTab tab)
    {
        if (!_player.IsPaused)
        {
            _pausedByOverlay = true;
            _player.SetPaused(true);
        }
        SettingsOverlay.Close();
        SetTitleBar(TitleBarDragRegion);
        LibraryOverlay.Open(tab);
    }

    private void CloseLibraryOverlay(bool resumePlayback)
    {
        LibraryOverlay.Close();
        if (resumePlayback && _pausedByOverlay)
        {
            _pausedByOverlay = false;
            _player.SetPaused(false);
        }
        else
        {
            _pausedByOverlay = false;
        }
    }

    private void OpenSettingsOverlay()
    {
        if (!_player.IsPaused)
        {
            _pausedByOverlay = true;
            _player.SetPaused(true);
        }
        LibraryOverlay.Close();
        SettingsOverlay.UpdateViewportSize(RootHost.ActualWidth, RootHost.ActualHeight);
        SettingsOverlay.Open();
        SetTitleBar(SettingsOverlay.DragRegion);
    }

    private void CloseSettingsOverlay()
    {
        SettingsOverlay.Close();
        SetTitleBar(TitleBarDragRegion);
        if (_pausedByOverlay)
        {
            _pausedByOverlay = false;
            _player.SetPaused(false);
        }
    }

    private async Task CheckUpdatesAsync(bool manual)
    {
        var res = await _updater.CheckAsync(_settings.Prefs.UpdateChannel);
        if (!string.IsNullOrEmpty(res.Error))
        {
            if (manual) ShowToast($"检查更新失败：{res.Error}");
            return;
        }
        if (!res.HasUpdate)
        {
            if (manual) ShowToast($"已是最新版本（{_updater.CurrentVersion}）");
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = RootHost.XamlRoot,
            Title = $"发现新版本 {res.LatestTag}",
            Content = new ScrollViewer
            {
                MaxHeight = 240,
                Content = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(res.ReleaseNotes) ? "有可用更新，是否立即下载并安装？" : res.ReleaseNotes,
                    TextWrapping = TextWrapping.Wrap
                }
            },
            PrimaryButtonText = "立即更新",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary
        };

        var choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.Primary)
        {
            ShowToast("正在下载新版安装包...");
            try
            {
                var prog = new Progress<double>(p => ShowToast($"下载更新 {Math.Round(p * 100)}%"));
                await _updater.DownloadAndLaunchInstallerAsync(_settings.Prefs.UpdateChannel, res.DownloadUrl, prog);
                QuitApp();
            }
            catch (Exception ex)
            {
                ShowToast($"下载更新失败：{ex.Message}");
            }
        }
    }

    // ---------- XAML 事件接线 ----------

    private void OnSwapChainSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _player.UpdateCompositionSize(e.NewSize.Width, e.NewSize.Height, VideoSwapChainPanel.CompositionScaleX, VideoSwapChainPanel.CompositionScaleY);
    }

    private void OnSwapChainScaleChanged(SwapChainPanel sender, object args)
    {
        _player.UpdateCompositionSize(sender.ActualWidth, sender.ActualHeight, sender.CompositionScaleX, sender.CompositionScaleY);
    }

    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e) => WakeChrome();

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (LibraryOverlay.IsOpen || SettingsOverlay.IsOpen)
        {
            if (e.Key == VirtualKey.Escape)
            {
                if (LibraryOverlay.IsOpen) CloseLibraryOverlay(resumePlayback: true);
                if (SettingsOverlay.IsOpen) CloseSettingsOverlay();
                e.Handled = true;
            }
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            if (EpisodeSheet.IsOpen) CloseEpisodeSheet();
            else if (_dramaMode) { _dramaMode = false; UpdateDramaChromeUi(); }
            else if (_immersive) SetImmersive(false);
            e.Handled = true;
            return;
        }

        // 支持设置页自定义快捷键动态匹配
        var pressed = KeyToShortcutToken(e.Key);
        if (string.IsNullOrEmpty(pressed)) return;

        if (MatchesShortcut("playPause", pressed)) { TogglePlayPause(); e.Handled = true; }
        else if (MatchesShortcut("seekBack", pressed)) { _ = SeekSmartAsync(_player.Position - 5); e.Handled = true; }
        else if (MatchesShortcut("seekForward", pressed)) { _ = SeekSmartAsync(_player.Position + 5); e.Handled = true; }
        else if (MatchesShortcut("prevEpisode", pressed)) { StepEpisodeOrDrama(-1); e.Handled = true; }
        else if (MatchesShortcut("nextEpisode", pressed)) { StepEpisodeOrDrama(1); e.Handled = true; }
        else if (MatchesShortcut("episodes", pressed)) { OnToggleEpisodesClicked(this, new RoutedEventArgs()); e.Handled = true; }
        else if (MatchesShortcut("fullscreen", pressed)) { SetImmersive(!_immersive); e.Handled = true; }
        else if (MatchesShortcut("mute", pressed)) { OnMuteToggleClicked(this, new RoutedEventArgs()); e.Handled = true; }
        else if (MatchesShortcut("favorite", pressed)) { OnFavoriteClicked(this, new RoutedEventArgs()); e.Handled = true; }
        else if (MatchesShortcut("danmaku", pressed)) { OnDanmakuToggleClicked(this, new RoutedEventArgs()); e.Handled = true; }
        else if (MatchesShortcut("speedDown", pressed)) { StepSpeed(-1); e.Handled = true; }
        else if (MatchesShortcut("speedUp", pressed)) { StepSpeed(1); e.Handled = true; }
    }

    private bool MatchesShortcut(string action, string pressedToken)
        => string.Equals(_settings.GetShortcut(action), pressedToken, StringComparison.OrdinalIgnoreCase);

    private static string KeyToShortcutToken(VirtualKey key) => key switch
    {
        (VirtualKey)219 => "[",
        (VirtualKey)221 => "]",
        VirtualKey.Space => "Space",
        VirtualKey.Left => "Left",
        VirtualKey.Right => "Right",
        VirtualKey.Up => "Up",
        VirtualKey.Down => "Down",
        >= VirtualKey.A and <= VirtualKey.Z => key.ToString(),
        >= VirtualKey.Number0 and <= VirtualKey.Number9 => ((char)('0' + (key - VirtualKey.Number0))).ToString(),
        >= VirtualKey.F1 and <= VirtualKey.F12 => key.ToString(),
        _ => ""
    };

    private async Task SeekSmartAsync(double targetSeconds)
    {
        var clamped = Math.Clamp(targetSeconds, 0, Math.Max(0, SeekSlider.Maximum));

        // 立刻锁定滑块与时间码在目标位置，防止 mpv 异步 seek 完成前的旧 time-pos 造成闪回
        _pendingSeekTarget = clamped;
        _seekLockDeadlineMs = Environment.TickCount64 + 1400;
        _updatingSliderFromPlayer = true;
        try
        {
            SeekSlider.Value = clamped;
        }
        finally
        {
            _updatingSliderFromPlayer = false;
        }
        UpdateTimecode(clamped, SeekSlider.Maximum);
        DanmakuLayer.SyncPosition(clamped);

        // 本地文件、以及支持按字节范围读取的边下边播流都可以直接拖：没下到的位置由守护进程等数据到了再给。
        // 只有转封装兜底的流（不支持范围读取）才需要等整集落盘后重载。
        if (_currentStreamCached || string.IsNullOrEmpty(_currentEpisodeId) || _player.CanSeekDirectly)
        {
            _player.Seek(clamped);
            return;
        }

        // 不可拖动的实时流：等待本地缓存就绪后精准定位
        ShowToast("正在就绪本地缓存以跳转进度...");
        _seekLockDeadlineMs = Environment.TickCount64 + 16000;
        var ready = await _api.WaitForCachedAsync(_currentEpisodeId, _settings.Prefs.DefinitionParam, 15, foreground: true);
        if (ready && _currentDrama is not null)
        {
            _currentStreamCached = true;
            await PlayEpisodeAsync(_currentEpIndex, clamped);
        }
        else
        {
            _seekLockDeadlineMs = Environment.TickCount64 + 1400;
            _player.Seek(clamped);
        }
    }

    private void OnSeekPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _seeking = true;
        _pendingSeekTarget = null;
        WakeChrome();
    }

    private void OnSeekPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_seeking) return;
        _seeking = false;
        var target = SeekSlider.Value;
        _ = SeekSmartAsync(target);
    }

    private void OnSeekValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_updatingSliderFromPlayer) return;
        if (_seeking)
        {
            UpdateTimecode(e.NewValue, SeekSlider.Maximum);
            return;
        }
        // 非拖动状态下的用户改动（例如点击进度条轨道或焦点键盘方向键微调）
        if (Math.Abs(e.NewValue - _player.Position) >= 0.35)
        {
            _ = SeekSmartAsync(e.NewValue);
        }
    }

    private void OnPlayPauseClicked(object sender, RoutedEventArgs e) => TogglePlayPause();
    private void OnNextClicked(object sender, RoutedEventArgs e) => StepEpisodeOrDrama(1);
    private void OnReplayClicked(object sender, RoutedEventArgs e) => _ = GoToEpisodeAsync(0);

    private void OnFavoriteClicked(object sender, RoutedEventArgs e)
    {
        if (_currentDrama is null) return;
        var added = _settings.ToggleFavorite(_currentDrama);
        UpdateDramaChromeUi();
        ShowToast(added ? "已收藏，可在收藏夹里续播" : "已取消收藏");
    }

    private void OnDanmakuToggleClicked(object sender, RoutedEventArgs e)
    {
        _settings.Prefs.Danmaku = !_settings.Prefs.Danmaku;
        _settings.Save();
        ApplyPreferencesToRuntime();
        ShowToast(_settings.Prefs.Danmaku ? "弹幕已开启" : "弹幕已关闭");
        if (_settings.Prefs.Danmaku && _currentDrama is not null)
            _ = LoadDanmakuForCurrentAsync(_currentDrama.Id, _currentEpIndex, CancellationToken.None);
    }

    private void OnMuteToggleClicked(object sender, RoutedEventArgs e)
    {
        _muted = !_muted;
        _player.SetMuted(_muted);
        VolumeBtn.Content = _muted ? "\uE74F" : "\uE767";
        ShowToast(_muted ? "已静音" : "已取消静音");
    }

    private void OnVolumeSliderChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        var norm = e.NewValue / 100.0;
        _settings.Prefs.Volume = norm;
        _muted = norm <= 0.001;
        _player.SetMuted(_muted);
        _player.SetVolume(norm);
        VolumeLabel.Text = $"音量 {Math.Round(e.NewValue)}%";
        VolumeBtn.Content = _muted ? "\uE74F" : "\uE767";
        _volumeSaveTimer.Stop();
        _volumeSaveTimer.Start();
    }

    private void OnSeekPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (SeekSlider.ActualWidth <= 10 || SeekSlider.Maximum <= 0) return;
        var pt = e.GetCurrentPoint(SeekSlider).Position;
        var frac = Math.Clamp(pt.X / SeekSlider.ActualWidth, 0, 1);
        var hoverSec = frac * SeekSlider.Maximum;
        SeekPreviewText.Text = FormatTime(hoverSec);
        var left = Math.Clamp(pt.X - 24, 0, Math.Max(0, SeekSlider.ActualWidth - 52));
        SeekPreviewPill.Margin = new Thickness(left, -28, 0, 0);
        SeekPreviewPill.Visibility = Visibility.Visible;
    }

    private void OnSeekPointerExited(object sender, PointerRoutedEventArgs e)
    {
        SeekPreviewPill.Visibility = Visibility.Collapsed;
    }

    private void PersistCurrentWindowBounds()
    {
        if (_immersive || _fitHeightMode || _appWindow is null) return;
        if (_appWindow.Presenter is OverlappedPresenter p && p.State != OverlappedPresenterState.Restored)
            return;
        var pos = _appWindow.Position;
        var sz = _appWindow.Size;
        if (sz.Width < 200 || sz.Height < 150) return;
        if (_settings.Prefs.WindowX == pos.X && _settings.Prefs.WindowY == pos.Y &&
            _settings.Prefs.WindowW == sz.Width && _settings.Prefs.WindowH == sz.Height)
            return;
        _settings.Prefs.WindowX = pos.X;
        _settings.Prefs.WindowY = pos.Y;
        _settings.Prefs.WindowW = sz.Width;
        _settings.Prefs.WindowH = sz.Height;
        _settings.Save();
    }

    private async Task LoadSeriesRichMetaAsync(string seriesId)
    {
        var detail = await _api.GetSeriesDetailAsync(seriesId);
        if (detail is null || _currentDrama?.Id != seriesId) return;

        var parts = new List<string>();
        if (detail.Heat > 0) parts.Add($"{HgApiClient.FormatCount(detail.Heat)}热度");
        if (detail.PlayCount > 0) parts.Add($"{HgApiClient.FormatCount(detail.PlayCount)}播放");
        if (detail.FollowCount > 0) parts.Add($"{HgApiClient.FormatCount(detail.FollowCount)}追剧");
        foreach (var row in detail.Rows.Take(2))
        {
            if (!string.IsNullOrWhiteSpace(row.Text))
                parts.Add(row.Text);
        }
        if (detail.Novel is not null && !string.IsNullOrWhiteSpace(detail.Novel.Title))
            parts.Add($"原著《{detail.Novel.Title}》");

        if (parts.Count > 0)
        {
            InfoDramaRichMeta.Text = string.Join(" · ", parts);
            InfoDramaRichMeta.Visibility = Visibility.Visible;
        }
    }

    private async Task LoadEndScreenRecommendAsync(string seriesId)
    {
        var rec = await _api.GetRecommendAsync(seriesId);
        if (rec is null || rec.Items.Count == 0 || _currentDrama?.Id != seriesId || EndScreenOverlay.Visibility != Visibility.Visible)
            return;

        EndRecommendList.Children.Clear();
        var pillStyle = (Style)Application.Current.Resources["CinemaPillButtonStyle"];
        foreach (var item in rec.Items.Take(4))
        {
            var captured = item;
            var label = item.EpisodeCount > 0 ? $"{item.Title}（{item.EpisodeCount}集）" : item.Title;
            var btn = new Button
            {
                Content = label,
                Style = pillStyle,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            btn.Click += (_, _) => _ = OpenDramaAsync(captured, enterFullSeries: true);
            EndRecommendList.Children.Add(btn);
        }
        EndRecommendSection.Visibility = EndRecommendList.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ProbeNextSeasonAsync(string seriesId)
    {
        var seasons = await _api.GetSeasonsAsync(seriesId);
        if (seasons.Count < 2 || _currentDrama?.Id != seriesId) return;
        var ordered = seasons.OrderBy(s => s.Index).ToList();
        var idx = ordered.FindIndex(s => s.SeriesId == seriesId);
        if (idx >= 0 && idx + 1 < ordered.Count)
        {
            _nextSeason = ordered[idx + 1];
            NextSeasonBtn.Content = string.IsNullOrWhiteSpace(_nextSeason.Title)
                ? $"继续看第 {_nextSeason.Index} 季"
                : $"继续看第 {_nextSeason.Index} 季：{_nextSeason.Title}";
            NextSeasonBtn.Visibility = Visibility.Visible;
        }
    }

    private void OnNextSeasonClicked(object sender, RoutedEventArgs e)
    {
        if (_nextSeason is null) return;
        var next = new DramaItem
        {
            Id = _nextSeason.SeriesId,
            Title = _nextSeason.Title,
            EpisodeCount = _nextSeason.EpisodeCount,
            CoverUrl = _nextSeason.CoverUrl
        };
        _ = OpenDramaAsync(next, enterFullSeries: true);
    }

    private async Task StartBatchOfflineCacheAsync()
    {
        if (_currentDrama is null) return;
        var dramaId = _currentDrama.Id;
        EpisodeSheet.SetBatchCacheStatus("准备缓存...", busy: true);
        ShowToast("开始离线缓存后续 20 集（断点续传）");
        try
        {
            var prog = new Progress<(int Done, int Total)>(p =>
            {
                EpisodeSheet.SetBatchCacheStatus($"缓存 {p.Done}/{p.Total}", busy: true);
                _ = RefreshEpisodeSheetCacheMarksAsync(dramaId);
            });
            var (done, total) = await _api.CacheBatchEpisodesAsync(dramaId, _currentEpIndex, 20, prog);
            EpisodeSheet.SetBatchCacheStatus(null, busy: false);
            await RefreshEpisodeSheetCacheMarksAsync(dramaId);
            ShowToast($"离线缓存完成：已就绪 {done}/{total} 集，断网可秒播");
        }
        catch (OperationCanceledException)
        {
            EpisodeSheet.SetBatchCacheStatus(null, busy: false);
        }
        catch (Exception ex)
        {
            EpisodeSheet.SetBatchCacheStatus(null, busy: false);
            ShowToast($"离线缓存中断：{ex.Message}");
        }
    }

    private void OnErrorRetryClicked(object sender, RoutedEventArgs e)
    {
        _errorRetryCount = 0;
        ErrorOverlay.Visibility = Visibility.Collapsed;
        if (_currentDrama is not null)
            _ = PlayEpisodeAsync(_currentEpIndex, ResumePositionForReload());
    }

    private void OnErrorFallback720Clicked(object sender, RoutedEventArgs e)
    {
        _errorRetryCount = 0;
        ErrorOverlay.Visibility = Visibility.Collapsed;
        SetQuality("720P");
    }

    private async void OnErrorResetDeviceClicked(object sender, RoutedEventArgs e)
    {
        ErrorOverlay.Visibility = Visibility.Collapsed;
        ShowToast("正在重置匿名设备并重连...");
        try
        {
            await _api.ResetDeviceAsync();
            _errorRetryCount = 0;
            if (_currentDrama is not null)
                await PlayEpisodeAsync(_currentEpIndex, ResumePositionForReload());
        }
        catch (Exception ex)
        {
            ErrorReasonText.Text = $"设备重置失败：{ex.Message}";
            ErrorOverlay.Visibility = Visibility.Visible;
        }
    }

    private void OnToggleFitVideoClicked(object sender, RoutedEventArgs e)
    {
        if (_immersive) SetImmersive(false);
        _settings.Prefs.FitWindow = !_settings.Prefs.FitWindow;
        _settings.Save();
        ApplyPreferencesToRuntime();
        ApplyWindowAspect(_settings.Prefs.FitWindow ? _appliedVideoAspect : DesignAspect);
        ShowToast(_settings.Prefs.FitWindow ? "窗口已适配视频比例" : "窗口已恢复 9:16");
    }

    private void OnToggleEpisodesClicked(object sender, RoutedEventArgs e)
    {
        if (EpisodeSheet.IsOpen) CloseEpisodeSheet();
        else OpenEpisodeSheet();
    }

    private void OnToggleFullscreenClicked(object sender, RoutedEventArgs e) => SetImmersive(!_immersive);
    private void OnEnterDramaModeClicked(object sender, RoutedEventArgs e)
    {
        var entered = !_dramaMode;
        _dramaMode = true;
        SaveCurrentProgress();
        UpdateDramaChromeUi();
        if (entered) SchedulePreloadAhead();
        ShowToast("已进入全剧模式，上下滑动切换本剧上下集");
    }
    private void OnExitDramaModeClicked(object sender, RoutedEventArgs e)
    {
        _dramaMode = false;
        CloseEpisodeSheet();
        UpdateDramaChromeUi();
    }

    private void OnOpenSearchClicked(object sender, RoutedEventArgs e) => OpenLibraryOverlay(LibraryTab.Search);
    private void OnOpenRankClicked(object sender, RoutedEventArgs e) => OpenLibraryOverlay(LibraryTab.Rank);
    private void OnOpenFilterClicked(object sender, RoutedEventArgs e) => OpenLibraryOverlay(LibraryTab.Filter);
    private void OnOpenCalendarClicked(object sender, RoutedEventArgs e) => OpenLibraryOverlay(LibraryTab.Calendar);
    private void OnOpenHistoryClicked(object sender, RoutedEventArgs e) => OpenLibraryOverlay(LibraryTab.History);
    private void OnOpenFavoritesClicked(object sender, RoutedEventArgs e) => OpenLibraryOverlay(LibraryTab.Favorites);
    private void OnOpenSettingsClicked(object sender, RoutedEventArgs e) => OpenSettingsOverlay();
    private void OnTogglePinClicked(object sender, RoutedEventArgs e)
    {
        _settings.Prefs.AlwaysOnTop = !_settings.Prefs.AlwaysOnTop;
        _settings.Save();
        ApplyPreferencesToRuntime();
        ShowToast(_settings.Prefs.AlwaysOnTop ? "已置顶窗口" : "已取消置顶");
    }
    private void OnFitHeightClicked(object sender, RoutedEventArgs e) => ToggleFitHeight();
    private void OnMinimizeClicked(object sender, RoutedEventArgs e)
    {
        if (_appWindow.Presenter is OverlappedPresenter p) p.Minimize();
    }
    private void OnCloseClicked(object sender, RoutedEventArgs e) => Close();
    private void OnOverflowChannelLiveClicked(object sender, RoutedEventArgs e) => _ = LoadChannelAsync("真人剧", autoplayRecommended: true);
    private void OnOverflowChannelComicClicked(object sender, RoutedEventArgs e) => _ = LoadChannelAsync("漫剧", autoplayRecommended: true);
    private void OnOverflowChannelRecClicked(object sender, RoutedEventArgs e) => _ = LoadChannelAsync("推荐", autoplayRecommended: true);
}
