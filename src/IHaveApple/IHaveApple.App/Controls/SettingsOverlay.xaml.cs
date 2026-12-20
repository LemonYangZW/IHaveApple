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
    private readonly record struct NavCategory(string Title, string ShortTitle, string Glyph, StackPanel Page);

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
    private readonly List<(Button Btn, Border Indicator)> _compactItems = [];
    private int _activeCategoryIndex;
    private long _lastCacheBytes;
    private int _lastCachedEpisodes;

    public bool IsOpen => RootGrid.Visibility == Visibility.Visible;

    public event Action? PreferencesChanged;
    public event Action? CloseRequested;
    public event Action<string>? ToastRequested;
    public event Action? CheckUpdateRequested;

    public SettingsOverlay()
    {
        InitializeComponent();
        InitNavigation();
    }

    private void InitNavigation()
    {
        _categories =
        [
            new("播放与画质", "播放", "\uE768", PagePlayback),
            new("弹幕体验", "弹幕", "\uE8BD", PageDanmaku),
            new("窗口与操控", "窗口", "\uE737", PageWindow),
            new("快捷键", "快捷键", "\uE765", PageShortcuts),
            new("缓存与网络", "缓存", "\uEDA2", PageCache),
            new("关于与更新", "关于", "\uE946", PageAbout)
        ];

        var iconFont = (FontFamily)Application.Current.Resources["IconFont"];
        var uiFont = (FontFamily)Application.Current.Resources["UiMediumFont"];
        var textPrimary = (Brush)Application.Current.Resources["Win11TextPrimaryBrush"];
        var accent = (Brush)Application.Current.Resources["CrabappleBrush"];

        SidebarNavPanel.Children.Clear();
        CompactNavPanel.Children.Clear();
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

            // 窄窗顶部紧凑导航项：图标 + 短标题 + 底部 2px 指示条
            var topIndicator = new Border
            {
                Height = 2,
                CornerRadius = new CornerRadius(1),
                Background = accent,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(6, 0, 6, 0),
                Visibility = Visibility.Collapsed
            };
            var topInner = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 3)
            };
            topInner.Children.Add(new TextBlock
            {
                Text = cat.Glyph,
                FontFamily = iconFont,
                FontSize = 12,
                Foreground = textPrimary,
                VerticalAlignment = VerticalAlignment.Center
            });
            topInner.Children.Add(new TextBlock
            {
                Text = cat.ShortTitle,
                FontFamily = uiFont,
                FontSize = 12,
                Foreground = textPrimary,
                VerticalAlignment = VerticalAlignment.Center
            });
            var topStack = new StackPanel { Spacing = 0 };
            topStack.Children.Add(topInner);
            topStack.Children.Add(topIndicator);

            var topBtn = new Button
            {
                Content = topStack,
                Height = 32,
                Padding = new Thickness(10, 4, 10, 0),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            };
            topBtn.Click += (_, _) => SelectCategory(idx);
            CompactNavPanel.Children.Add(topBtn);
            _compactItems.Add((topBtn, topIndicator));
        }

        SelectCategory(0);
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
        ApplyResponsiveLayout(e.NewSize.Width);
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0) return;
        var compact = width < 660;

        SidebarColumn.Width = compact ? new GridLength(0) : new GridLength(220);
        SidebarPane.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactNavScroll.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;

        ContentFrame.CornerRadius = compact ? new CornerRadius(0) : new CornerRadius(8, 0, 0, 0);
        ContentFrame.BorderThickness = compact ? new Thickness(0, 1, 0, 0) : new Thickness(1, 1, 0, 0);
        ContentRoot.Padding = compact ? new Thickness(12, 12, 12, 24) : new Thickness(24, 18, 24, 28);
        PageTitleText.FontSize = compact ? 18 : 22;

        // 极窄竖屏窗口（< 420 DIP）同步收紧搜索框和下拉框宽度，避免卡片内容过窄
        var narrow = width < 420;
        SettingsSearchBox.Width = narrow ? Math.Max(118, width - 150) : (compact ? 170 : 220);
        var comboW = narrow ? 132.0 : 152.0;
        VideoPresetCombo.Width = comboW;
        QualityCombo.Width = comboW;
        DanmakuDensityCombo.Width = comboW;
        DanmakuAreaCombo.Width = comboW;
        CloseActionCombo.Width = comboW;
        WheelActionCombo.Width = comboW;
        BossKeyBox.Width = narrow ? 104.0 : 140.0;
        PreloadCountCombo.Width = comboW;
        MaxCacheCombo.Width = comboW;
        UpdateChannelCombo.Width = comboW;
        DanmakuOpacitySlider.Width = narrow ? 78.0 : 116.0;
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
        if (ActualWidth > 0) ApplyResponsiveLayout(ActualWidth);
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

            var grid = new Grid { ColumnSpacing = 14 };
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
                MinHeight = 50,
                Padding = new Thickness(16, 8, 16, 8),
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
