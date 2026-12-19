using IHaveApple.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace IHaveApple.Controls;

public sealed partial class SettingsOverlay : UserControl
{
    private SettingsStore? _settings;
    private HgApiClient? _api;
    private UpdaterService? _updater;
    private bool _loading;

    public bool IsOpen => RootGrid.Visibility == Visibility.Visible;

    public event Action? PreferencesChanged;
    public event Action? CloseRequested;
    public event Action<string>? ToastRequested;
    public event Action? CheckUpdateRequested;

    public SettingsOverlay()
    {
        InitializeComponent();
    }

    public void Bind(SettingsStore settings, HgApiClient api, UpdaterService updater)
    {
        _settings = settings;
        _api = api;
        _updater = updater;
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
