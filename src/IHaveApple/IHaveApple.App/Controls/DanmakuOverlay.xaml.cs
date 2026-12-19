using System.Diagnostics;
using IHaveApple.Models;
using IHaveApple.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace IHaveApple.Controls;

public sealed partial class DanmakuOverlay : UserControl
{
    private readonly DanmakuLayoutEngine _engine = new();
    private readonly List<TextBlock> _pool = new(DanmakuLayoutEngine.MaxOnScreen);
    private readonly List<ActiveDanmaku> _active = new(DanmakuLayoutEngine.MaxOnScreen);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private double _clockMs;
    private double _lastPosMs = -1;
    private long _lastTickMs;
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

    private void InitPool()
    {
        var font = Application.Current.Resources["UiMediumFont"] as FontFamily;
        var brush = Application.Current.Resources["SubtitleBrush"] as Brush ?? new SolidColorBrush(Colors.White);

        for (var i = 0; i < DanmakuLayoutEngine.MaxOnScreen; i++)
        {
            var tb = new TextBlock
            {
                FontFamily = font,
                FontSize = 15,
                Foreground = brush,
                Opacity = 0.92,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };
            _pool.Add(tb);
            DanmakuCanvas.Children.Add(tb);
        }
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
        foreach (var tb in _pool) tb.Visibility = Visibility.Collapsed;
        UpdateRenderingHook();
    }

    public void SyncPosition(double positionSeconds)
    {
        var posMs = Math.Max(0, positionSeconds) * 1000.0;
        if (_lastPosMs < 0 || Math.Abs(posMs - _lastPosMs) > 450)
        {
            _clockMs = posMs;
        }
        _lastPosMs = posMs;
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
        _engine.UpdateViewport(e.NewSize.Width, e.NewSize.Height);
        foreach (var tb in _pool) tb.FontSize = _engine.FontSize;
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
            _clockMs += Math.Min(dt, 200);
        }
        RenderFrame();
    }

    private void RenderFrame()
    {
        if (!_isEnabled || _engine.ItemCount == 0)
        {
            foreach (var tb in _pool)
                if (tb.Visibility == Visibility.Visible) tb.Visibility = Visibility.Collapsed;
            return;
        }

        _engine.ComputeActive(_clockMs, _active);
        for (var i = 0; i < _active.Count; i++)
        {
            var item = _active[i];
            var tb = _pool[i];
            if (tb.Text != item.Text) tb.Text = item.Text;
            Canvas.SetLeft(tb, item.X);
            Canvas.SetTop(tb, item.Y);
            if (tb.Visibility != Visibility.Visible) tb.Visibility = Visibility.Visible;
        }
        for (var i = _active.Count; i < _pool.Count; i++)
        {
            if (_pool[i].Visibility != Visibility.Collapsed)
                _pool[i].Visibility = Visibility.Collapsed;
        }
    }
}
