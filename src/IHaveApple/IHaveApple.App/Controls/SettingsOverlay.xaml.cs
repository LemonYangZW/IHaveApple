using IHaveApple.Native;
using IHaveApple.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace IHaveApple.Controls;

public sealed partial class SettingsOverlay : UserControl
{
    private readonly record struct NavCategory(string Title, string ShortTitle, string TinyTitle, string Glyph, StackPanel Page);
    private readonly record struct CompactNavItem(Button Btn, Border Indicator, TextBlock Icon, TextBlock Label, string ShortTitle, string TinyTitle);
    private readonly record struct StackableCard(Grid Grid, FrameworkElement TitleElement, FrameworkElement ControlElement, HorizontalAlignment DefaultAlignment);

    private static readonly (string Action, string Label, string Glyph)[] ShortcutDefs =
    [
        ("playPause", "播放 / 暂停", "\uE768"),
        ("seekBack", "快退 5 秒", "\uE892"),
        ("seekForward", "快进 5 秒", "\uE893"),
        ("prevEpisode", "上一集 / 上一部", "\uE74A"),
        ("nextEpisode", "下一集 / 下一部", "\uE74B"),
        ("episodes", "打开选集面板", "\uE8FD"),
        ("fullscreen", "切换全屏沉浸", "\uE740"),
        ("mute", "静音切换", "\uE74F"),
        ("favorite", "收藏 / 取消收藏", "\uE734"),
        ("danmaku", "弹幕开关", "\uE8BD"),
        ("speedDown", "降低倍速", "\uE949"),
        ("speedUp", "提高倍速", "\uE948")
    ];

    private SettingsStore? _settings;
    private HgApiClient? _api;
    private UpdaterService? _updater;
    private IntPtr _ownerHwnd;
    private bool _loading;
    private string? _capturingAction;
    private Button? _capturingButton;

    private NavCategory[] _categories = [];
    private readonly List<(Button Btn, Border Indicator)> _sidebarItems = [];
    private readonly List<CompactNavItem> _compactItems = [];
    private readonly List<Border> _staticCards = [];
    private readonly List<StackableCard> _stackableCards = [];
    private SettingsLayoutMetrics _lastMetrics = AdaptiveLayoutMath.ComputeSettingsLayout(540, 960);
    private double _lastViewportW;
    private double _lastViewportH;
    private int _activeCategoryIndex;
    private long _lastCacheBytes;
    private int _lastCachedEpisodes;

    public bool IsOpen => RootGrid.Visibility == Visibility.Visible;
    public UIElement DragRegion => SettingsDragRegion;

    public event Action? PreferencesChanged;
    public event Action? CloseRequested;
    public event Action<string>? ToastRequested;
    public event Action? CheckUpdateRequested;

    public SettingsOverlay()
    {
        InitializeComponent();
        InitNavigation();
        RegisterResponsiveCards();
    }

    private void InitNavigation()
    {
        _categories =
        [
            new("播放与画质", "播放", "播放", "\uE768", PagePlayback),
            new("弹幕体验", "弹幕", "弹幕", "\uE8BD", PageDanmaku),
            new("窗口与操控", "窗口", "窗口", "\uE737", PageWindow),
            new("快捷键", "快捷键", "按键", "\uE765", PageShortcuts),
            new("缓存与网络", "缓存", "缓存", "\uEDA2", PageCache),
            new("关于与更新", "关于", "关于", "\uE946", PageAbout)
        ];

        var iconFont = (FontFamily)Application.Current.Resources["IconFont"];
        var uiFont = (FontFamily)Application.Current.Resources["UiMediumFont"];
        var textPrimary = (Brush)Application.Current.Resources["Win11TextPrimaryBrush"];
        var accent = (Brush)Application.Current.Resources["CrabappleBrush"];

        SidebarNavPanel.Children.Clear();
        CompactNavGrid.Children.Clear();
        _sidebarItems.Clear();
        _compactItems.Clear();

        for (var i = 0; i < _categories.Length; i++)
        {
            var idx = i;
            var cat = _categories[i];

            // 宽屏侧边栏项：左侧 3px Win11 强调指示条 + 图标 + 标题
            var sideIndicator = new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(1.5),
                Background = accent,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };
            var sideRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                VerticalAlignment = VerticalAlignment.Center
            };
            sideRow.Children.Add(sideIndicator);
            sideRow.Children.Add(new TextBlock
            {
                Text = cat.Glyph,
                FontFamily = iconFont,
                FontSize = 15,
                Foreground = textPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                Width = 18,
                TextAlignment = TextAlignment.Center
            });
            sideRow.Children.Add(new TextBlock
            {
                Text = cat.Title,
                FontFamily = uiFont,
                FontSize = 13,
                Foreground = textPrimary,
                VerticalAlignment = VerticalAlignment.Center
            });

            var sideBtn = new Button
            {
                Content = sideRow,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Height = 36,
                Padding = new Thickness(6, 0, 10, 0),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            };
            sideBtn.Click += (_, _) => SelectCategory(idx);
            SidebarNavPanel.Children.Add(sideBtn);
            _sidebarItems.Add((sideBtn, sideIndicator));

            // 窄窗顶部紧凑导航项：自适应 1×6 或 2×3 网格，全部分类一屏直达
            var topIndicator = new Border
            {
                Height = 2,
                CornerRadius = new CornerRadius(1),
                Background = accent,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(4, 0, 4, 0),
                Visibility = Visibility.Collapsed
            };
            var topIcon = new TextBlock
            {
                Text = cat.Glyph,
                FontFamily = iconFont,
                FontSize = 12,
                Foreground = textPrimary,
                VerticalAlignment = VerticalAlignment.Center
            };
            var topLabel = new TextBlock
            {
                Text = cat.ShortTitle,
                FontFamily = uiFont,
                FontSize = 12,
                Foreground = textPrimary,
                VerticalAlignment = VerticalAlignment.Center
            };
            var topInner = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 2)
            };
            topInner.Children.Add(topIcon);
            topInner.Children.Add(topLabel);
            var topStack = new StackPanel { Spacing = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            topStack.Children.Add(topInner);
            topStack.Children.Add(topIndicator);

            var topBtn = new Button
            {
                Content = topStack,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Height = 30,
                Padding = new Thickness(4, 3, 4, 0),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            };
            topBtn.Click += (_, _) => SelectCategory(idx);
            CompactNavGrid.Children.Add(topBtn);
            _compactItems.Add(new CompactNavItem(topBtn, topIndicator, topIcon, topLabel, cat.ShortTitle, cat.TinyTitle));
        }

        SelectCategory(0);
    }

    /// <summary>
    /// 扫描全部静态设置卡，自动为含宽右侧控件（ComboBox/Slider/TextBox/Button）的卡片补齐第二行定义，
    /// 以便窄窗下无损折行、杜绝右侧控件被裁切出屏幕。
    /// </summary>
    private void RegisterResponsiveCards()
    {
        _staticCards.Clear();
        _stackableCards.Clear();

        foreach (var cat in _categories)
        {
            foreach (var child in cat.Page.Children)
            {
                if (child is not Border card) continue;
                _staticCards.Add(card);

                if (card.Child is not Grid grid || grid.ColumnDefinitions.Count != 3) continue;
                FrameworkElement? titleEl = null;
                FrameworkElement? ctrlEl = null;
                foreach (var gc in grid.Children)
                {
                    if (gc is not FrameworkElement fe) continue;
                    var col = Grid.GetColumn(fe);
                    if (col == 1) titleEl = fe;
                    else if (col == 2) ctrlEl = fe;
                }

                // ToggleSwitch 仅 44px 宽，即使 260px 极窄窗也能单行舒适展示；其余宽控件在窄窗自动折行
                if (titleEl is not null && ctrlEl is not null && ctrlEl is not ToggleSwitch)
                {
                    if (grid.RowDefinitions.Count < 2)
                    {
                        grid.RowDefinitions.Clear();
                        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    }
                    _stackableCards.Add(new StackableCard(grid, titleEl, ctrlEl, ctrlEl.HorizontalAlignment));
                }
            }
        }
    }

    private void SelectCategory(int index)
    {
        if (index < 0 || index >= _categories.Length) return;
        _activeCategoryIndex = index;

        if (!string.IsNullOrEmpty(SettingsSearchBox.Text))
            SettingsSearchBox.Text = "";

        ApplyCategoryVisuals();
        ContentScroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void ApplyCategoryVisuals()
    {
        var selectedBg = (Brush)Application.Current.Resources["Win11SubtleSelectedBrush"];
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        for (var i = 0; i < _categories.Length; i++)
        {
            var isActive = i == _activeCategoryIndex;
            _categories[i].Page.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
            ResetPageChildrenVisibility(_categories[i].Page);

            _sidebarItems[i].Btn.Background = isActive ? selectedBg : transparent;
            _sidebarItems[i].Indicator.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;

            _compactItems[i].Btn.Background = isActive ? selectedBg : transparent;
            _compactItems[i].Indicator.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        }

        PageTitleText.Text = _categories[_activeCategoryIndex].Title;
        SearchEmptyPanel.Visibility = Visibility.Collapsed;
    }

    private static void ResetPageChildrenVisibility(StackPanel page)
    {
        foreach (var child in page.Children)
        {
            child.Visibility = Visibility.Visible;
            if (child is StackPanel sub)
            {
                foreach (var sc in sub.Children)
                    sc.Visibility = Visibility.Visible;
            }
        }
    }

    private void OnOverlaySizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateViewportSize(e.NewSize.Width, e.NewSize.Height);
    }

    private void OnContentScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateContentRootWidth(e.NewSize.Width);
    }

    private void UpdateContentRootWidth(double viewportWidth)
    {
        if (viewportWidth <= 0) return;
        // 显式宽度 + Left 对齐替代 MaxWidth+Stretch，彻底规避 WinUI 3 ScrollViewer ArrangeCore 居中偏右导致右侧控件被裁切
        ContentRoot.Width = Math.Max(200, Math.Min(viewportWidth, 840));
    }

    public void UpdateViewportSize(double width, double height)
    {
        if (width <= 0) return;
        var h = height > 0 ? height : (ActualHeight > 0 ? ActualHeight : 640);
        _lastViewportW = width;
        _lastViewportH = h;
        ApplyResponsiveLayout(width, h);
    }

    private void ApplyResponsiveLayout(double width, double height)
    {
        if (width <= 0) return;
        var m = AdaptiveLayoutMath.ComputeSettingsLayout(width, height);
        _lastMetrics = m;

        // 1) 顶栏自适应（极矮窗压缩高度，极窄窗收紧图标与搜索框）
        TopBarGrid.Height = m.TopBarHeight;
        TopBarGrid.Padding = m.TopBarHeight <= 40 ? new Thickness(8, 2, 10, 2) : new Thickness(10, 6, 12, 6);
        TopBarIcon.Visibility = m.ShowTopBarIcon ? Visibility.Visible : Visibility.Collapsed;
        SettingsSearchBox.Width = m.SearchBoxWidth;

        // 2) 宽窄双态导航：>= 720 侧边栏，< 720 顶部 1×6 或 2×3 自适应网格（全部分类一屏可达）
        SidebarColumn.Width = m.UseSidebar ? new GridLength(m.SidebarWidth) : new GridLength(0);
        SidebarPane.Visibility = m.UseSidebar ? Visibility.Visible : Visibility.Collapsed;
        CompactNavContainer.Visibility = m.UseSidebar ? Visibility.Collapsed : Visibility.Visible;
        if (!m.UseSidebar)
            RelayoutCompactNav(m.CompactNavColumns, m.CompactNavShowIcons);

        // 3) 内容区外框、显式宽度与内边距（右侧多留出滚动条安全间距）
        ContentFrame.CornerRadius = m.UseSidebar ? new CornerRadius(8, 0, 0, 0) : new CornerRadius(0);
        ContentFrame.BorderThickness = m.UseSidebar ? new Thickness(1, 1, 0, 0) : new Thickness(0, 1, 0, 0);
        var rightPad = Math.Max(m.ContentPadH, 16.0);
        ContentRoot.Padding = new Thickness(m.ContentPadH, m.ContentPadTop, rightPad, m.ContentPadBottom);
        UpdateContentRootWidth(ContentScroll.ActualWidth > 0 ? ContentScroll.ActualWidth : m.ContentWidth);
        PageTitleText.FontSize = m.PageTitleFontSize;
        PageTitleText.Margin = new Thickness(0, 0, 0, m.PageTitleBottomMargin);

        // 4) 卡片内边距与窄窗两行折行：右侧宽控件折到第二行并铺满宽度，彻底杜绝裁切与文字竖排挤压
        var cardPad = m.CompactCardPadding ? new Thickness(12, 10, 12, 10) : new Thickness(16, 12, 16, 12);
        var cardSpacing = m.CompactCardPadding ? 10.0 : 14.0;
        foreach (var card in _staticCards)
        {
            card.Padding = cardPad;
            if (card.Child is Grid g)
                g.ColumnSpacing = cardSpacing;
        }

        foreach (var sc in _stackableCards)
        {
            if (m.StackCardControls)
            {
                Grid.SetColumnSpan(sc.TitleElement, 2);
                Grid.SetRow(sc.ControlElement, 1);
                Grid.SetColumn(sc.ControlElement, 0);
                Grid.SetColumnSpan(sc.ControlElement, 3);
                sc.ControlElement.HorizontalAlignment = HorizontalAlignment.Stretch;
                sc.ControlElement.Margin = new Thickness(0, 8, 0, 0);
                if (sc.ControlElement is ComboBox or TextBox || sc.ControlElement == DanmakuOpacityPanel)
                    sc.ControlElement.Width = double.NaN;
            }
            else
            {
                Grid.SetColumnSpan(sc.TitleElement, 1);
                Grid.SetRow(sc.ControlElement, 0);
                Grid.SetColumn(sc.ControlElement, 2);
                Grid.SetColumnSpan(sc.ControlElement, 1);
                sc.ControlElement.HorizontalAlignment = sc.DefaultAlignment;
                sc.ControlElement.Margin = new Thickness(0);
                if (sc.ControlElement is ComboBox)
                    sc.ControlElement.Width = m.ComboWidth;
                else if (sc.ControlElement == BossKeyBox)
                    sc.ControlElement.Width = m.BossKeyWidth;
                else if (sc.ControlElement == DanmakuOpacityPanel)
                    sc.ControlElement.Width = m.SliderPanelWidth;
            }
        }

        // 5) 缓存页 3 个操作按钮：极窄窗自动转为纵向 3 行，避免按钮文字裁切
        RelayoutCacheActions(m.StackCacheActions);

        // 6) 动态快捷键卡片同步紧凑边距
        var scPad = m.CompactCardPadding ? new Thickness(12, 6, 12, 6) : new Thickness(16, 8, 16, 8);
        foreach (var child in ShortcutsListPanel.Children)
        {
            if (child is Border b)
            {
                b.Padding = scPad;
                if (b.Child is Grid g) g.ColumnSpacing = cardSpacing;
            }
        }
    }

    private void RelayoutCompactNav(int columns, bool showIcons)
    {
        var cols = Math.Max(1, columns);
        var rows = (_compactItems.Count + cols - 1) / cols;

        if (CompactNavGrid.ColumnDefinitions.Count != cols)
        {
            CompactNavGrid.ColumnDefinitions.Clear();
            for (var c = 0; c < cols; c++)
                CompactNavGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        if (CompactNavGrid.RowDefinitions.Count != rows)
        {
            CompactNavGrid.RowDefinitions.Clear();
            for (var r = 0; r < rows; r++)
                CompactNavGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        CompactNavContainer.Padding = showIcons ? new Thickness(10, 0, 10, 6) : new Thickness(8, 0, 8, 4);
        var btnH = showIcons ? 30.0 : 24.0;
        var fontSize = showIcons ? 12.0 : 11.0;

        for (var i = 0; i < _compactItems.Count; i++)
        {
            var item = _compactItems[i];
            Grid.SetRow(item.Btn, i / cols);
            Grid.SetColumn(item.Btn, i % cols);
            item.Btn.Height = btnH;
            item.Icon.Visibility = showIcons ? Visibility.Visible : Visibility.Collapsed;
            item.Label.Text = showIcons ? item.ShortTitle : item.TinyTitle;
            item.Label.FontSize = fontSize;
        }
    }

    private void RelayoutCacheActions(bool stacked)
    {
        CacheActionsGrid.ColumnDefinitions.Clear();
        CacheActionsGrid.RowDefinitions.Clear();
        if (stacked)
        {
            CacheActionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var r = 0; r < 3; r++)
                CacheActionsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(CacheDirBtn, 0); Grid.SetColumn(CacheDirBtn, 0);
            Grid.SetRow(CacheClearBtn, 1); Grid.SetColumn(CacheClearBtn, 0);
            Grid.SetRow(CacheResetBtn, 2); Grid.SetColumn(CacheResetBtn, 0);
        }
        else
        {
            CacheActionsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var c = 0; c < 3; c++)
                CacheActionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(CacheDirBtn, 0); Grid.SetColumn(CacheDirBtn, 0);
            Grid.SetRow(CacheClearBtn, 0); Grid.SetColumn(CacheClearBtn, 1);
            Grid.SetRow(CacheResetBtn, 0); Grid.SetColumn(CacheResetBtn, 2);
        }
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        var query = SettingsSearchBox.Text.Trim();
        if (string.IsNullOrEmpty(query))
        {
            ApplyCategoryVisuals();
            return;
        }

        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        for (var i = 0; i < _categories.Length; i++)
        {
            _sidebarItems[i].Btn.Background = transparent;
            _sidebarItems[i].Indicator.Visibility = Visibility.Collapsed;
            _compactItems[i].Btn.Background = transparent;
            _compactItems[i].Indicator.Visibility = Visibility.Collapsed;
        }

        var totalMatches = 0;
        foreach (var cat in _categories)
        {
            var pageMatches = 0;
            foreach (var child in cat.Page.Children)
            {
                if (child is Border card)
                {
                    var match = MatchesQuery(card.Tag as string, query);
                    card.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                    if (match) pageMatches++;
                }
                else if (child is StackPanel sub && sub == ShortcutsListPanel)
                {
                    var subMatches = 0;
                    foreach (var sc in sub.Children)
                    {
                        if (sc is Border scCard)
                        {
                            var match = MatchesQuery(scCard.Tag as string, query);
                            scCard.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                            if (match) subMatches++;
                        }
                    }
                    sub.Visibility = subMatches > 0 ? Visibility.Visible : Visibility.Collapsed;
                    pageMatches += subMatches;
                }
                else
                {
                    // 搜索模式下隐藏分组小标题，避免出现空分组标题
                    child.Visibility = Visibility.Collapsed;
                }
            }

            cat.Page.Visibility = pageMatches > 0 ? Visibility.Visible : Visibility.Collapsed;
            totalMatches += pageMatches;
        }

        PageTitleText.Text = $"搜索「{query}」";
        SearchEmptyPanel.Visibility = totalMatches == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool MatchesQuery(string? keywords, string query)
    {
        if (string.IsNullOrWhiteSpace(keywords)) return false;
        return keywords.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    public void Bind(SettingsStore settings, HgApiClient api, UpdaterService updater, IntPtr ownerHwnd)
    {
        _settings = settings;
        _api = api;
        _updater = updater;
        _ownerHwnd = ownerHwnd;
    }

    public void UpdateGpuStatus(string hwdec)
    {
        var label = string.IsNullOrEmpty(hwdec) || hwdec == "none"
            ? "渲染: D3D11"
            : $"GPU 硬解: {hwdec}";
        GpuBadgeText.Text = label;
        SidebarGpuText.Text = label;
    }

    public void Open()
    {
        if (_settings is null) return;
        _loading = true;
        var p = _settings.Prefs;

        AutoNextToggle.IsOn = p.AutoNext;
        PauseOnMinToggle.IsOn = p.PauseOnMinimize;
        TitleCardToggle.IsOn = p.TitleCard;
        DanmakuToggle.IsOn = p.Danmaku;
        DanmakuOpacitySlider.Value = Math.Round(Math.Clamp(p.DanmakuOpacity, 0.35, 1.0) * 100);
        DanmakuOpacityLabel.Text = $"{Math.Round(DanmakuOpacitySlider.Value)}%";
        SelectByTag(DanmakuDensityCombo, p.DanmakuDensity);
        SelectByTag(DanmakuAreaCombo, p.DanmakuArea);
        DanmakuFilterEmojiToggle.IsOn = p.DanmakuFilterEmojiTags;
        KeepAwakeToggle.IsOn = p.KeepAwake;
        FitWindowToggle.IsOn = p.FitWindow;
        AlwaysOnTopToggle.IsOn = p.AlwaysOnTop;
        AutoUpdateToggle.IsOn = p.AutoCheckUpdate;
        BossKeyBox.Text = p.BossKey;

        SelectByContent(QualityCombo, p.Quality);
        SelectByTag(VideoPresetCombo, p.VideoPreset);
        SelectByTag(CloseActionCombo, p.CloseAction);
        SelectByTag(WheelActionCombo, p.WheelAction);
        SelectByTag(UpdateChannelCombo, p.UpdateChannel);
        SelectByTag(PreloadCountCombo, p.PreloadCount.ToString());
        SelectByTag(MaxCacheCombo, p.MaxCacheMB.ToString());

        CachePathText.Text = $"存储位置：{_settings.EffectiveCacheRoot}";
        VersionText.Text = $"当前版本：{_updater?.CurrentVersion ?? "dev"}";
        SettingsSearchBox.Text = "";
        RebuildShortcutsList();
        ApplyCategoryVisuals();
        _loading = false;

        RootGrid.Visibility = Visibility.Visible;
        var w = ActualWidth > 0 ? ActualWidth : _lastViewportW;
        var h = ActualHeight > 0 ? ActualHeight : _lastViewportH;
        if (w > 0) UpdateViewportSize(w, h);
        _ = RefreshCacheSizeAsync();
    }

    public void Close()
    {
        RootGrid.Visibility = Visibility.Collapsed;
    }

    private async Task RefreshCacheSizeAsync()
    {
        if (_api is null) return;
        CacheSizeText.Text = "正在计算缓存占用...";
        var stats = await _api.ComputeCacheStatsAsync();
        _lastCacheBytes = stats.TotalBytes;
        _lastCachedEpisodes = stats.CachedEpisodeCount;
        UpdateCacheUsageVisual();
    }

    private void UpdateCacheUsageVisual()
    {
        var maxMb = Math.Max(512, _settings?.Prefs.MaxCacheMB ?? 2048);
        var limitBytes = (double)maxMb * 1024.0 * 1024.0;
        var pct = Math.Clamp(_lastCacheBytes / limitBytes * 100.0, 0.0, 100.0);

        CacheUsageBar.Value = pct;
        CacheUsagePercentText.Text = $"{Math.Round(pct)}%";
        CacheSizeText.Text = $"已占用 {HgApiClient.FormatBytes(_lastCacheBytes)} / 上限 {maxMb / 1024} GB · 已缓存 {_lastCachedEpisodes} 集";
    }

    private void SaveFromUi()
    {
        if (_loading || _settings is null) return;
        var p = _settings.Prefs;

        p.AutoNext = AutoNextToggle.IsOn;
        p.PauseOnMinimize = PauseOnMinToggle.IsOn;
        p.TitleCard = TitleCardToggle.IsOn;
        p.Danmaku = DanmakuToggle.IsOn;
        p.DanmakuOpacity = Math.Clamp(DanmakuOpacitySlider.Value / 100.0, 0.35, 1.0);
        if (DanmakuDensityCombo.SelectedItem is ComboBoxItem dd && dd.Tag is string dds)
            p.DanmakuDensity = dds;
        if (DanmakuAreaCombo.SelectedItem is ComboBoxItem da && da.Tag is string das)
            p.DanmakuArea = das;
        p.DanmakuFilterEmojiTags = DanmakuFilterEmojiToggle.IsOn;
        p.KeepAwake = KeepAwakeToggle.IsOn;
        p.FitWindow = FitWindowToggle.IsOn;
        p.AlwaysOnTop = AlwaysOnTopToggle.IsOn;
        p.AutoCheckUpdate = AutoUpdateToggle.IsOn;

        if (QualityCombo.SelectedItem is ComboBoxItem q && q.Content is string qs)
            p.Quality = qs;
        if (VideoPresetCombo.SelectedItem is ComboBoxItem vp && vp.Tag is string vps)
            p.VideoPreset = vps;
        if (CloseActionCombo.SelectedItem is ComboBoxItem ca && ca.Tag is string cas)
            p.CloseAction = cas;
        if (WheelActionCombo.SelectedItem is ComboBoxItem wa && wa.Tag is string was)
            p.WheelAction = was;
        if (UpdateChannelCombo.SelectedItem is ComboBoxItem uc && uc.Tag is string ucs)
            p.UpdateChannel = ucs;
        if (PreloadCountCombo.SelectedItem is ComboBoxItem pc && pc.Tag is string pcs && int.TryParse(pcs, out var pcv))
            p.PreloadCount = pcv;

        _settings.Save();
        PreferencesChanged?.Invoke();
    }

    private async void OnMaxCacheChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _settings is null || _api is null) return;
        if (MaxCacheCombo.SelectedItem is ComboBoxItem mc && mc.Tag is string mcs && int.TryParse(mcs, out var mb))
        {
            if (_settings.Prefs.MaxCacheMB == mb) return;
            _settings.Prefs.MaxCacheMB = mb;
            _settings.Save();
            UpdateCacheUsageVisual();
            await _api.ApplyCacheLimitAsync();
            ToastRequested?.Invoke($"缓存上限已调整为 {mb / 1024} GB");
        }
    }

    private static void SelectByContent(ComboBox combo, string value)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && string.Equals(item.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    private static void SelectByTag(ComboBox combo, string tag)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    private void OnPrefChanged(object sender, RoutedEventArgs e) => SaveFromUi();
    private void OnComboChanged(object sender, SelectionChangedEventArgs e) => SaveFromUi();

    private void OnDanmakuOpacityChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (DanmakuOpacityLabel is not null)
            DanmakuOpacityLabel.Text = $"{Math.Round(e.NewValue)}%";
        SaveFromUi();
    }

    private async void OnChangeCacheDirClicked(object sender, RoutedEventArgs e)
    {
        if (_api is null || _settings is null || _ownerHwnd == IntPtr.Zero) return;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, _ownerHwnd);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;

            ToastRequested?.Invoke("正在切换缓存目录并重启片源服务...");
            await _api.SwitchCacheDirAsync(folder.Path);
            CachePathText.Text = $"存储位置：{_settings.EffectiveCacheRoot}";
            await RefreshCacheSizeAsync();
            ToastRequested?.Invoke("缓存目录已更新");
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"切换目录失败：{ex.Message}");
        }
    }

    private void RebuildShortcutsList()
    {
        if (_settings is null) return;
        ShortcutsListPanel.Children.Clear();
        _capturingAction = null;
        _capturingButton = null;

        var cardStyle = (Style)Application.Current.Resources["Win11SettingsCardStyle"];
        var iconStyle = (Style)Application.Current.Resources["Win11CardIconStyle"];
        var titleStyle = (Style)Application.Current.Resources["Win11CardTitleStyle"];
        var keycapStyle = (Style)Application.Current.Resources["Win11KeycapButtonStyle"];
        var accentBg = (Brush)Application.Current.Resources["CrabappleDeepBrush"];
        var normalKeyBg = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x33, 0x33, 0x33));

        foreach (var (action, label, glyph) in ShortcutDefs)
        {
            var currentKey = _settings.GetShortcut(action);

            var grid = new Grid { ColumnSpacing = _lastMetrics.CompactCardPadding ? 10 : 14 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new TextBlock { Text = glyph, Style = iconStyle };
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);

            var title = new TextBlock
            {
                Text = label,
                Style = titleStyle,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(title, 1);
            grid.Children.Add(title);

            var capturedAction = action;
            var btn = new Button
            {
                Content = currentKey,
                Style = keycapStyle,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(btn, 2);

            btn.Click += (_, _) =>
            {
                if (_capturingButton is not null && _capturingAction is not null)
                {
                    _capturingButton.Content = _settings.GetShortcut(_capturingAction);
                    _capturingButton.Background = normalKeyBg;
                }
                _capturingAction = capturedAction;
                _capturingButton = btn;
                btn.Content = "请按键...";
                btn.Background = accentBg;
                btn.Focus(FocusState.Programmatic);
            };
            btn.KeyDown += (_, args) =>
            {
                if (_capturingAction != capturedAction) return;
                args.Handled = true;
                if (args.Key == VirtualKey.Escape)
                {
                    btn.Content = _settings.GetShortcut(capturedAction);
                    btn.Background = normalKeyBg;
                    _capturingAction = null;
                    _capturingButton = null;
                    return;
                }
                var keyStr = KeyToDisplayName(args.Key);
                if (string.IsNullOrEmpty(keyStr)) return;
                _settings.SetShortcut(capturedAction, keyStr);
                btn.Content = keyStr;
                btn.Background = normalKeyBg;
                _capturingAction = null;
                _capturingButton = null;
                ToastRequested?.Invoke($"已将「{label}」设为 {keyStr}");
            };

            grid.Children.Add(btn);

            var card = new Border
            {
                Style = cardStyle,
                MinHeight = 46,
                Padding = _lastMetrics.CompactCardPadding ? new Thickness(12, 6, 12, 6) : new Thickness(16, 8, 16, 8),
                Tag = $"快捷键 {label} {currentKey} 键盘",
                Child = grid
            };
            ShortcutsListPanel.Children.Add(card);
        }
    }

    private static string KeyToDisplayName(VirtualKey key) => key switch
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

    private void OnResetShortcutsClicked(object sender, RoutedEventArgs e)
    {
        _settings?.ResetShortcuts();
        RebuildShortcutsList();
        ToastRequested?.Invoke("快捷键已恢复默认");
    }

    private void OnBossKeyLostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading || _settings is null) return;
        _settings.Prefs.BossKey = BossKeyBox.Text.Trim();
        _settings.Save();
        PreferencesChanged?.Invoke();
    }

    private async void OnClearCacheClicked(object sender, RoutedEventArgs e)
    {
        if (_api is null) return;
        await _api.ClearCacheAsync();
        await RefreshCacheSizeAsync();
        ToastRequested?.Invoke("缓存已清理");
    }

    private async void OnResetDeviceClicked(object sender, RoutedEventArgs e)
    {
        if (_api is null) return;
        try
        {
            await _api.ResetDeviceAsync();
            ToastRequested?.Invoke("匿名设备已重置");
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"重置失败：{ex.Message}");
        }
    }

    private void OnClearHistoryClicked(object sender, RoutedEventArgs e)
    {
        _settings?.ClearHistory();
        ToastRequested?.Invoke("观看历史已清空");
    }

    private void OnOpenLogsClicked(object sender, RoutedEventArgs e) => AppLogger.OpenLogDirectory();

    private void OnCheckUpdateClicked(object sender, RoutedEventArgs e) => CheckUpdateRequested?.Invoke();
    private void OnBackClicked(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
