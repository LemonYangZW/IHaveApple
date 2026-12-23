namespace IHaveApple.Native;

public readonly record struct ResponsiveLayoutMetrics(
    // 标题栏自适应
    double TitleBarHeight,
    double TitleButtonSize,
    bool ShowTitleHistoryBtn,
    bool ShowTitleFavoritesBtn,
    bool ShowTitleSettingsBtn,
    bool ShowTitlePinBtn,
    bool ShowTitleFitHeightBtn,
    bool ShowTitleOverflowMenu,
    double DramaHeaderTitleMaxWidth,
    bool CompactDramaHeaderEp,

    // 高度自适应（解决 340x191 等极矮横屏窗顶底撞车）
    bool ShowChannelBar,
    bool ShowDramaInfoBar,
    bool ShowDramaInfoDesc,
    double TitleCardFontSize,
    double TitleCardTopMargin,
    double PausedBadgeSize,
    double ToastBottomMargin,

    // 底部控件栏自适应
    bool ShowQualityBtn,
    bool ShowFitVideoBtn,
    bool ShowSpeedBtn,
    bool ShowVolumeBtn,
    bool ShowFavoriteBtn,
    bool ShowDanmakuBtn,
    bool CompactTimecode,
    double ControlsMaxWidth,

    // 选集面板与整版列表自适应
    int EpisodeColumns,
    double EpisodeSheetMaxHeight,
    double EpisodeSheetMaxWidth,
    int LibraryColumns
);

public readonly record struct SettingsLayoutMetrics(
    bool UseSidebar,
    double SidebarWidth,
    double ContentWidth,
    int CompactNavColumns,
    bool CompactNavShowIcons,
    double TopBarHeight,
    double SearchBoxWidth,
    bool ShowTopBarIcon,
    double ContentPadH,
    double ContentPadTop,
    double ContentPadBottom,
    double PageTitleFontSize,
    double PageTitleBottomMargin,
    bool StackCardControls,
    bool CompactCardPadding,
    double ComboWidth,
    double BossKeyWidth,
    double SliderPanelWidth,
    bool StackCacheActions
);

/// <summary>
/// 全尺寸（260x462 迷你竖窗 / 340x191 极矮横窗 / 150% 笔记本 / 4K 桌面 / 21:9 超宽全屏）
/// 统一响应式布局与窗口几何计算引擎（纯数学无 UI 依赖，可完整单元测试）。
/// </summary>
public static class AdaptiveLayoutMath
{
    public static ResponsiveLayoutMetrics Compute(double width, double height, bool episodeSheetOpen)
    {
        var w = Math.Max(220, width);
        var h = Math.Max(160, height);

        var shortWindow = h < 340;
        var ultraShort = h < 250;

        // 标题栏：保证在 260 DIP 极窄窗上仍留出充足拖拽区，绝不溢出
        var titleH = ultraShort ? 32.0 : 40.0;
        var titleBtnSz = w < 380 ? 28.0 : 32.0;
        var showPin = w >= 420;
        var showFit = w >= 390;
        var showSettings = w >= 360;
        var showFav = w >= 330;
        var showHist = w >= 305;
        var showOverflow = !(showPin && showFit && showSettings && showFav && showHist);
        var headerTitleMaxW = Math.Clamp(w - (showOverflow ? 190 : 280), 56, 360);
        var compactEp = w < 360;

        // 高度分层：避免矮横屏窗上顶栏 + 底部信息栏盖满视频
        var showChannelBar = h >= 250;
        var showDramaInfo = h >= 330 && !episodeSheetOpen;
        var showDramaDesc = h >= 420;
        var titleCardFont = Math.Clamp(Math.Round(h * 0.068), 22, 56);
        var titleCardTop = ultraShort ? 36.0 : Math.Clamp(Math.Round(h * 0.12), 48, 92);
        var pausedSize = h < 300 ? 44.0 : (h > 900 ? 74.0 : 62.0);

        // 选集面板：宽度自适应 4~10 列，高度严格不压顶栏
        var sheetMaxW = Math.Min(w, 720.0);
        var innerSheetW = Math.Max(200, sheetMaxW - 32);
        var epCols = Math.Clamp((int)Math.Floor((innerSheetW + 8) / 56.0), 4, 10);
        var sheetMaxH = Math.Clamp(Math.Round(h * 0.54), 110, 420);

        var toastBottom = episodeSheetOpen
            ? Math.Min(h - 60, sheetMaxH + 72)
            : Math.Clamp(Math.Round(h * 0.15), 62, 128);

        // 底部控件栏：确保 PlayPause / Next / Timecode / 选集 / 全屏 永不裁切
        var showQuality = w >= 485;
        var showFitVideo = w >= 450;
        var showSpeed = w >= 410;
        var showVolume = w >= 375;
        var showFavorite = w >= 340;
        var showDanmaku = w >= 305;
        var compactTime = w < 440;
        var controlsMaxW = w >= 1100 ? 960.0 : double.PositiveInfinity;

        // 整版搜索/历史/收藏页：宽屏自动 2~3 列网格
        var libCols = w >= 1060 ? 3 : (w >= 680 ? 2 : 1);

        return new ResponsiveLayoutMetrics(
            TitleBarHeight: titleH,
            TitleButtonSize: titleBtnSz,
            ShowTitleHistoryBtn: showHist,
            ShowTitleFavoritesBtn: showFav,
            ShowTitleSettingsBtn: showSettings,
            ShowTitlePinBtn: showPin,
            ShowTitleFitHeightBtn: showFit,
            ShowTitleOverflowMenu: showOverflow,
            DramaHeaderTitleMaxWidth: headerTitleMaxW,
            CompactDramaHeaderEp: compactEp,
            ShowChannelBar: showChannelBar,
            ShowDramaInfoBar: showDramaInfo,
            ShowDramaInfoDesc: showDramaDesc,
            TitleCardFontSize: titleCardFont,
            TitleCardTopMargin: titleCardTop,
            PausedBadgeSize: pausedSize,
            ToastBottomMargin: toastBottom,
            ShowQualityBtn: showQuality,
            ShowFitVideoBtn: showFitVideo,
            ShowSpeedBtn: showSpeed,
            ShowVolumeBtn: showVolume,
            ShowFavoriteBtn: showFavorite,
            ShowDanmakuBtn: showDanmaku,
            CompactTimecode: compactTime,
            ControlsMaxWidth: controlsMaxW,
            EpisodeColumns: epCols,
            EpisodeSheetMaxHeight: sheetMaxH,
            EpisodeSheetMaxWidth: sheetMaxW,
            LibraryColumns: libCols
        );
    }

    /// <summary>
    /// 设置页宽+高双维自适应计算：覆盖 260×462 极窄竖窗、340×191 极矮横窗、150% DPI 笔记本与大屏全屏，
    /// 保证所有分类标签、右侧控件与正文内容区在任何尺寸下都 100% 可见、可点击且不裁切。
    /// </summary>
    public static SettingsLayoutMetrics ComputeSettingsLayout(double width, double height)
    {
        var w = Math.Max(220, width);
        var h = Math.Max(160, height);
        var shortWin = h < 300;

        // 侧边栏仅在内容区仍有 >= 524 DIP 宽度时展开，避免 660~719 宽度段被侧边栏挤爆
        var useSidebar = w >= 720;
        var sidebarW = useSidebar ? (w >= 900 ? 220.0 : 196.0) : 0.0;
        var contentW = Math.Max(200, w - sidebarW);

        // 顶部紧凑导航：宽屏 1×6；窄竖屏 2×3（全部 6 项一屏可见零横滑）；极矮横屏 1×6 省高
        var compactNavCols = (w < 480 && !shortWin) ? 3 : 6;
        var compactNavIcons = !(w < 480 && shortWin);

        var topBarH = shortWin ? 36.0 : (w < 360 ? 44.0 : 48.0);
        var showTopIcon = w >= 320;
        var reservedTopLeft = showTopIcon ? 142.0 : 114.0;
        var maxSearchW = useSidebar ? 220.0 : 176.0;
        var searchW = Math.Clamp(w - reservedTopLeft, 96.0, maxSearchW);

        var compactPad = contentW < 500;
        var contentPadH = shortWin ? 10.0 : (contentW < 360 ? 10.0 : (useSidebar ? 24.0 : 14.0));
        var contentPadTop = shortWin ? 6.0 : (compactPad ? 10.0 : 18.0);
        var contentPadBottom = shortWin ? 14.0 : (compactPad ? 20.0 : 28.0);
        var pageTitleSize = shortWin ? 15.0 : (compactPad ? 18.0 : 22.0);
        var pageTitleMargin = shortWin ? 8.0 : (compactPad ? 10.0 : 14.0);

        // 内容区宽度 < 420 DIP 时自动把右侧宽控件（ComboBox/Slider/Button/TextBox）折行到第二行
        var stackControls = contentW < 420;
        var stackCacheActions = contentW < 360;
        var comboW = contentW < 480 ? 136.0 : 152.0;
        var bossKeyW = contentW < 480 ? 116.0 : 140.0;
        var sliderPanelW = contentW < 480 ? 140.0 : 162.0;

        return new SettingsLayoutMetrics(
            UseSidebar: useSidebar,
            SidebarWidth: sidebarW,
            ContentWidth: contentW,
            CompactNavColumns: compactNavCols,
            CompactNavShowIcons: compactNavIcons,
            TopBarHeight: topBarH,
            SearchBoxWidth: searchW,
            ShowTopBarIcon: showTopIcon,
            ContentPadH: contentPadH,
            ContentPadTop: contentPadTop,
            ContentPadBottom: contentPadBottom,
            PageTitleFontSize: pageTitleSize,
            PageTitleBottomMargin: pageTitleMargin,
            StackCardControls: stackControls,
            CompactCardPadding: compactPad,
            ComboWidth: comboW,
            BossKeyWidth: bossKeyW,
            SliderPanelWidth: sliderPanelW,
            StackCacheActions: stackCacheActions
        );
    }

    /// <summary>
    /// 按目标显示器工作区与 DPI 计算最舒适的初始居中窗口矩形（物理像素）。
    /// - 竖屏（9:16 等）：取工作区 88% 高度（上限 1120 DIP），1080p 下约 515×915、4K 150% 下约 630×1120 DIP，所有控件全量展开。
    /// - 横屏（16:9 等）：取工作区 78% 宽度且不超过 1280 DIP / 86% 高度（1080p 与 4K 150% 均约 1280×720 DIP，4K 150% 恰好 1:1 1080P）。
    /// </summary>
    public static IntRect ComputeInitialWindowRect(IntRect workArea, double dpiScale, double aspect)
    {
        if (aspect <= 0.05) aspect = 9.0 / 16.0;
        var scale = Math.Max(0.75, dpiScale);
        var (minLogW, minLogH) = AspectRatioMath.ComputeMinLogicalSize(aspect);
        var minPxW = (int)Math.Round(minLogW * scale);
        var minPxH = (int)Math.Round(minLogH * scale);

        int targetW;
        int targetH;
        if (aspect >= 1.0)
        {
            var maxComfortableW = (int)Math.Round(1280 * scale);
            targetW = Math.Min(maxComfortableW, (int)Math.Round(workArea.Width * 0.78));
            targetW = Math.Clamp(targetW, Math.Min(minPxW, workArea.Width), workArea.Width);
            targetH = (int)Math.Round(targetW / aspect);

            var maxLandscapeH = (int)Math.Round(workArea.Height * 0.86);
            if (targetH > maxLandscapeH)
            {
                targetH = Math.Clamp(maxLandscapeH, Math.Min(minPxH, workArea.Height), workArea.Height);
                targetW = Math.Min(workArea.Width, (int)Math.Round(targetH * aspect));
            }
        }
        else
        {
            var maxComfortableH = (int)Math.Round(1120 * scale);
            targetH = Math.Min(maxComfortableH, (int)Math.Round(workArea.Height * 0.88));
            targetH = Math.Clamp(targetH, Math.Min(minPxH, workArea.Height), workArea.Height);
            targetW = (int)Math.Round(targetH * aspect);

            if (targetW > workArea.Width)
            {
                targetW = workArea.Width;
                targetH = (int)Math.Round(targetW / aspect);
            }
            if (targetW < minPxW && minPxW <= workArea.Width)
            {
                targetW = minPxW;
                targetH = Math.Min(workArea.Height, (int)Math.Round(targetW / aspect));
            }
        }

        var x = workArea.Left + (workArea.Width - targetW) / 2;
        var y = workArea.Top + (workArea.Height - targetH) / 2;
        return new IntRect(x, y, x + targetW, y + targetH);
    }

    /// <summary>
    /// 切换片源比例时的平滑窗口适配：
    /// - 同向（竖↔竖 / 横↔横）：保持当前高度微调宽度；
    /// - 跨向（竖↔横，如 16:9 ↔ 9:16）：按当前窗口相对理想尺寸的比例对称映射，避免横切竖缩成迷你小窗或竖切横炸成巨屏。
    /// </summary>
    public static IntRect FitWindowForNewAspect(IntRect current, IntRect workArea, double newAspect, double dpiScale)
    {
        if (newAspect <= 0.05) newAspect = 9.0 / 16.0;
        var scale = Math.Max(0.75, dpiScale);
        var (minLogW, minLogH) = AspectRatioMath.ComputeMinLogicalSize(newAspect);
        var minPxW = (int)Math.Round(minLogW * scale);
        var minPxH = (int)Math.Round(minLogH * scale);

        var curAspect = (double)Math.Max(1, current.Width) / Math.Max(1, current.Height);
        var orientationChanged = (curAspect < 1.0) != (newAspect < 1.0);

        int h;
        int w;
        if (orientationChanged)
        {
            var curIdeal = ComputeInitialWindowRect(workArea, scale, curAspect);
            var nextIdeal = ComputeInitialWindowRect(workArea, scale, newAspect);
            var userRatio = Math.Clamp((double)current.Height / Math.Max(1, curIdeal.Height), 0.55, 1.15);
            h = (int)Math.Round(nextIdeal.Height * userRatio);
            h = Math.Clamp(h, Math.Min(minPxH, workArea.Height), workArea.Height);
            w = (int)Math.Round(h * newAspect);
        }
        else
        {
            h = Math.Clamp(current.Height, Math.Min(minPxH, workArea.Height), workArea.Height);
            w = (int)Math.Round(h * newAspect);
        }

        if (w > workArea.Width)
        {
            w = workArea.Width;
            h = (int)Math.Round(w / newAspect);
        }
        if (w < minPxW && minPxW <= workArea.Width)
        {
            w = minPxW;
            h = Math.Min(workArea.Height, (int)Math.Round(w / newAspect));
        }

        var cx = current.Left + current.Width / 2;
        var cy = current.Top + current.Height / 2;
        var nx = Math.Clamp(cx - w / 2, workArea.Left, Math.Max(workArea.Left, workArea.Right - w));
        var ny = Math.Clamp(cy - h / 2, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - h));
        return new IntRect(nx, ny, nx + w, ny + h);
    }

    /// <summary>
    /// 把可能漂出屏幕外（拔掉副屏 / 切换分辨率 / 远程桌面断开）的窗口安全钳位回目标显示器工作区。
    /// </summary>
    public static IntRect ClampToWorkArea(IntRect current, IntRect workArea, double aspect, double dpiScale)
    {
        if (aspect <= 0.05) aspect = 9.0 / 16.0;
        var scale = Math.Max(0.75, dpiScale);
        var (_, minLogH) = AspectRatioMath.ComputeMinLogicalSize(aspect);
        var minPxH = (int)Math.Round(minLogH * scale);

        var h = Math.Clamp(current.Height, Math.Min(minPxH, workArea.Height), workArea.Height);
        var w = (int)Math.Round(h * aspect);
        if (w > workArea.Width)
        {
            w = workArea.Width;
            h = (int)Math.Round(w / aspect);
        }

        var x = Math.Clamp(current.Left, workArea.Left, Math.Max(workArea.Left, workArea.Right - w));
        var y = Math.Clamp(current.Top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - h));
        return new IntRect(x, y, x + w, y + h);
    }
}
