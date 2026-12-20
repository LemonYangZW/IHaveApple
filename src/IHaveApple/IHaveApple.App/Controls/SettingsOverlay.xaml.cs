using IHaveApple.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace IHaveApple.Controls;

public sealed partial class SettingsOverlay : UserControl
{
    private static readonly (string Action, string Label)[] ShortcutDefs =
    [
        ("playPause", "播放 / 暂停"),
        ("seekBack", "快退 5 秒"),
        ("seekForward", "快进 5 秒"),
        ("prevEpisode", "上一集 / 上一部"),
        ("nextEpisode", "下一集 / 下一部"),
        ("episodes", "打开选集"),
        ("fullscreen", "全屏沉浸"),
        ("mute", "静音切换"),
        ("favorite", "收藏当前剧"),
        ("danmaku", "弹幕开关"),
        ("speedDown", "降低倍速"),
        ("speedUp", "提高倍速")
    ];

    private SettingsStore? _settings;
    private HgApiClient? _api;
    private UpdaterService? _updater;
    private IntPtr _ownerHwnd;
    private bool _loading;
    private string? _capturingAction;
    private Button? _capturingButton;

    public bool IsOpen => RootGrid.Visibility == Visibility.Visible;

    public event Action? PreferencesChanged;
    public event Action? CloseRequested;
    public event Action<string>? ToastRequested;
    public event Action? CheckUpdateRequested;

    public SettingsOverlay()
    {
        InitializeComponent();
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
        GpuBadgeText.Text = string.IsNullOrEmpty(hwdec) || hwdec == "none"
            ? "渲染: D3D11"
            : $"GPU 硬解: {hwdec}";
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
        DanmakuOpacityLabel.Text = $"弹幕透明度 {Math.Round(DanmakuOpacitySlider.Value)}%";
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

        CachePathText.Text = $"缓存目录：{_settings.EffectiveCacheRoot}";
        VersionText.Text = $"当前版本：{_updater?.CurrentVersion ?? "dev"}";
        RebuildShortcutsList();
        _loading = false;

        RootGrid.Visibility = Visibility.Visible;
        _ = RefreshCacheSizeAsync();
    }

    public void Close()
    {
        RootGrid.Visibility = Visibility.Collapsed;
    }

    private async Task RefreshCacheSizeAsync()
    {
        if (_api is null) return;
        CacheSizeText.Text = "缓存占用：计算中...";
        var stats = await _api.ComputeCacheStatsAsync();
        CacheSizeText.Text = $"缓存占用：{HgApiClient.FormatBytes(stats.TotalBytes)}（已缓存 {stats.CachedEpisodeCount} 集）";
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
            DanmakuOpacityLabel.Text = $"弹幕透明度 {Math.Round(e.NewValue)}%";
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
            CachePathText.Text = $"缓存目录：{_settings.EffectiveCacheRoot}";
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

        var subtitleBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SubtitleBrush"];
        var pillStyle = (Style)Application.Current.Resources["CinemaPillButtonStyle"];

        foreach (var (action, label) in ShortcutDefs)
        {
            var row = new Grid();
            row.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = subtitleBrush,
                VerticalAlignment = VerticalAlignment.Center
            });

            var capturedAction = action;
            var btn = new Button
            {
                Content = _settings.GetShortcut(action),
                Style = pillStyle,
                HorizontalAlignment = HorizontalAlignment.Right,
                MinWidth = 76
            };
            btn.Click += (_, _) =>
            {
                if (_capturingButton is not null && _capturingAction is not null)
                    _capturingButton.Content = _settings.GetShortcut(_capturingAction);
                _capturingAction = capturedAction;
                _capturingButton = btn;
                btn.Content = "请按键...";
                btn.Focus(FocusState.Programmatic);
            };
            btn.KeyDown += (_, args) =>
            {
                if (_capturingAction != capturedAction) return;
                args.Handled = true;
                if (args.Key == VirtualKey.Escape)
                {
                    btn.Content = _settings.GetShortcut(capturedAction);
                    _capturingAction = null;
                    _capturingButton = null;
                    return;
                }
                var keyStr = KeyToDisplayName(args.Key);
                if (string.IsNullOrEmpty(keyStr)) return;
                _settings.SetShortcut(capturedAction, keyStr);
                btn.Content = keyStr;
                _capturingAction = null;
                _capturingButton = null;
                ToastRequested?.Invoke($"已将「{label}」设为 {keyStr}");
            };

            row.Children.Add(btn);
            ShortcutsListPanel.Children.Add(row);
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
