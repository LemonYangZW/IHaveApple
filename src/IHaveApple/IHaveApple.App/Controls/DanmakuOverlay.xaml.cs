using System.Diagnostics;
using IHaveApple.Models;
using IHaveApple.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace IHaveApple.Controls;

/// <summary>
/// GPU 硬件合成弹幕层：
/// - 支持播放倍速实时同步（0.75x ~ 2.0x 及长按 2x 快进零跳变抖动）；
/// - 双层深色柔和阴影文字池，确保天空/白墙等亮场景清晰可读；
/// - 支持设置页动态调整透明度、密度、显示区域与文本表情过滤。
/// </summary>
public sealed partial class DanmakuOverlay : UserControl
{
    private readonly record struct PooledSlot(TextBlock Shadow, TextBlock Main);

    private readonly DanmakuLayoutEngine _engine = new();
    private readonly List<PooledSlot> _pool = new(DanmakuLayoutEngine.MaxOnScreen);
    private readonly List<ActiveDanmaku> _active = new(DanmakuLayoutEngine.MaxOnScreen);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private double _clockMs;
    private double _lastPosMs = -1;
    private long _lastTickMs;
    private double _playbackSpeed = 1.0;
    private double _opacity = 0.84;
    private bool _isPlaying;
    private bool _isEnabled = true;
    private bool _hooked;

    public DanmakuOverlay()
    {
        InitializeComponent();
        InitPool();
        SizeChanged += OnSizeChanged;
        Unloaded += (_, _) => UnhookRendering();
    }

    private Brush _normalBrush = new SolidColorBrush(Colors.White);
    private readonly Brush _hotBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xF8, 0xD6, 0x8B));

    private void InitPool()
    {
        var font = Application.Current.Resources["UiMediumFont"] as FontFamily;
        _normalBrush = Application.Current.Resources["SubtitleBrush"] as Brush ?? new SolidColorBrush(Colors.White);
        var shadowBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(185, 0, 0, 0));

        for (var i = 0; i < DanmakuLayoutEngine.MaxOnScreen; i++)
        {
            var shadow = new TextBlock
            {
                FontFamily = font,
                FontSize = 14,
                Foreground = shadowBrush,
                Opacity = _opacity * 0.85,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };
            var main = new TextBlock
            {
                FontFamily = font,
                FontSize = 14,
                Foreground = _normalBrush,
                Opacity = _opacity,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };
            _pool.Add(new PooledSlot(shadow, main));
            DanmakuCanvas.Children.Add(shadow);
            DanmakuCanvas.Children.Add(main);
        }
    }

    public void ApplyStyle(double opacity, string density, string area, bool filterEmojiTags)
    {
        _opacity = Math.Clamp(opacity, 0.35, 1.0);
        foreach (var slot in _pool)
        {
            slot.Main.Opacity = _opacity;
            slot.Shadow.Opacity = _opacity * 0.85;
        }
        _engine.Configure(density, area, filterEmojiTags);
        RenderFrame();
    }

    public void SetPlaybackSpeed(double speed)
    {
        _playbackSpeed = Math.Clamp(speed, 0.25, 4.0);
    }

    public void SetEnabled(bool enabled)
    {
        _isEnabled = enabled;
        Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        UpdateRenderingHook();
    }

    public void SetPlaying(bool playing)
    {
        _isPlaying = playing;
        _lastTickMs = _clock.ElapsedMilliseconds;
        UpdateRenderingHook();
    }

    public void SetItems(IReadOnlyList<DanmakuItem> items, double currentPosSeconds)
    {
        _engine.SetItems(items);
        _clockMs = Math.Max(0, currentPosSeconds) * 1000.0;
        _lastPosMs = _clockMs;
        _lastTickMs = _clock.ElapsedMilliseconds;
        UpdateRenderingHook();
        RenderFrame();
    }

    public void Clear()
    {
        _engine.SetItems([]);
        foreach (var slot in _pool)
        {
            slot.Shadow.Visibility = Visibility.Collapsed;
            slot.Main.Visibility = Visibility.Collapsed;
        }
        UpdateRenderingHook();
    }

    public void SyncPosition(double positionSeconds)
    {
        var posMs = Math.Max(0, positionSeconds) * 1000.0;
        if (_lastPosMs < 0 || Math.Abs(posMs - _lastPosMs) > 600)
        {
            _clockMs = posMs;
        }
        _lastPosMs = posMs;
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
        _engine.UpdateViewport(e.NewSize.Width, e.NewSize.Height);
        foreach (var slot in _pool)
        {
            slot.Shadow.FontSize = _engine.FontSize;
            slot.Main.FontSize = _engine.FontSize;
        }
        RenderFrame();
    }

    private void UpdateRenderingHook()
    {
        var shouldRun = _isEnabled && _isPlaying && _engine.ItemCount > 0;
        if (shouldRun && !_hooked)
        {
            _lastTickMs = _clock.ElapsedMilliseconds;
            CompositionTarget.Rendering += OnRenderTick;
            _hooked = true;
        }
        else if (!shouldRun && _hooked)
        {
            UnhookRendering();
        }
    }

    private void UnhookRendering()
    {
        if (_hooked)
        {
            CompositionTarget.Rendering -= OnRenderTick;
            _hooked = false;
        }
    }

    private void OnRenderTick(object? sender, object e)
    {
        var now = _clock.ElapsedMilliseconds;
        var dt = now - _lastTickMs;
        _lastTickMs = now;
        if (_isPlaying && dt > 0)
        {
            _clockMs += Math.Min(dt, 200) * _playbackSpeed;
        }
        RenderFrame();
    }

    private void RenderFrame()
    {
        if (!_isEnabled || _engine.ItemCount == 0)
        {
            foreach (var slot in _pool)
            {
                if (slot.Main.Visibility == Visibility.Visible)
                {
                    slot.Shadow.Visibility = Visibility.Collapsed;
                    slot.Main.Visibility = Visibility.Collapsed;
                }
            }
            return;
        }

        _engine.ComputeActive(_clockMs, _active);
        for (var i = 0; i < _active.Count; i++)
        {
            var item = _active[i];
            var slot = _pool[i];
            if (slot.Main.Text != item.Text)
            {
                slot.Shadow.Text = item.Text;
                slot.Main.Text = item.Text;
            }
            var targetBrush = item.IsHot ? _hotBrush : _normalBrush;
            if (!ReferenceEquals(slot.Main.Foreground, targetBrush))
                slot.Main.Foreground = targetBrush;
            Canvas.SetLeft(slot.Shadow, item.X + 1.2);
            Canvas.SetTop(slot.Shadow, item.Y + 1.2);
            Canvas.SetLeft(slot.Main, item.X);
            Canvas.SetTop(slot.Main, item.Y);
            if (slot.Main.Visibility != Visibility.Visible)
            {
                slot.Shadow.Visibility = Visibility.Visible;
                slot.Main.Visibility = Visibility.Visible;
            }
        }
        for (var i = _active.Count; i < _pool.Count; i++)
        {
            if (_pool[i].Main.Visibility != Visibility.Collapsed)
            {
                _pool[i].Shadow.Visibility = Visibility.Collapsed;
                _pool[i].Main.Visibility = Visibility.Collapsed;
            }
        }
    }
}
