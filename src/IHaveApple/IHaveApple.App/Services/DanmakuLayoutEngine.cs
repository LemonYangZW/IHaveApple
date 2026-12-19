using IHaveApple.Models;

namespace IHaveApple.Services;

public readonly record struct ActiveDanmaku(string Text, double X, double Y, int Lane);

/// <summary>
/// 弹幕贪心分道与二分窗口定位引擎（无 UI 依赖，可单元测试）。
/// </summary>
public sealed class DanmakuLayoutEngine
{
    public const double TravelMs = 8000.0;
    public const int MaxOnScreen = 48;

    private IReadOnlyList<DanmakuItem> _items = [];
    private int[] _lanes = [];
    private double[] _widths = [];
    private double _viewportWidth = 480;
    private double _bandTop = 88;
    private double _lineHeight = 24;
    private int _laneCount = 6;
    private double _fontSize = 15;

    public int ItemCount => _items.Count;

    public void SetItems(IReadOnlyList<DanmakuItem> items)
    {
        _items = items;
        AssignLanes();
    }

    public void UpdateViewport(double width, double height, double bandTop = 88)
    {
        _viewportWidth = Math.Max(120, width);
        _fontSize = Math.Max(13, Math.Round(height * 0.024));
        _lineHeight = Math.Round(_fontSize * 1.5);
        _bandTop = Math.Max(bandTop, Math.Round(height * 0.07));
        var bandBottom = Math.Round(height * 0.50);
        _laneCount = Math.Max(1, (int)Math.Floor((bandBottom - _bandTop) / _lineHeight));
        AssignLanes();
    }

    public double FontSize => _fontSize;

    public void AssignLanes()
    {
        var count = _items.Count;
        _lanes = new int[count];
        _widths = new double[count];
        if (count == 0) return;

        var free = new double[_laneCount];
        Array.Fill(free, -1e9);
        var gap = _fontSize * 1.2;

        for (var i = 0; i < count; i++)
        {
            var it = _items[i];
            var tw = Math.Min(EstimateTextWidth(it.Text, _fontSize), _viewportWidth * 0.9);
            _widths[i] = tw;
            var totalSpan = tw + gap;
            var hold = TravelMs * totalSpan / (_viewportWidth + totalSpan);

            var chosen = 0;
            for (var k = 0; k < _laneCount; k++)
            {
                if (free[k] <= it.OffsetMs)
                {
                    chosen = k;
                    break;
                }
                if (free[k] < free[chosen])
                    chosen = k;
            }
            free[chosen] = it.OffsetMs + hold;
            _lanes[i] = chosen;
        }
    }

    public void ComputeActive(double clockMs, List<ActiveDanmaku> output)
    {
        output.Clear();
        if (_items.Count == 0) return;

        var from = clockMs - TravelMs;
        int lo = 0, hi = _items.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (_items[mid].OffsetMs < from) lo = mid + 1;
            else hi = mid;
        }

        for (var i = lo; i < _items.Count && output.Count < MaxOnScreen; i++)
        {
            var it = _items[i];
            if (it.OffsetMs > clockMs) break;

            var progress = (clockMs - it.OffsetMs) / TravelMs;
            if (progress < 0 || progress > 1) continue;

            var tw = _widths[i];
            var x = _viewportWidth - progress * (_viewportWidth + tw);
            var y = _bandTop + _lanes[i] * _lineHeight;
            output.Add(new ActiveDanmaku(it.Text, x, y, _lanes[i]));
        }
    }

    public static double EstimateTextWidth(string text, double fontSize)
    {
        double w = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c)) { w += 1.0; continue; }
            if (char.IsLowSurrogate(c)) continue;
            if (c >= 0x2E80) w += 1.0;
            else if (c >= 0x20) w += 0.55;
        }
        return Math.Ceiling(w * fontSize);
    }
}
