using IHaveApple.Models;

namespace IHaveApple.Services;

public readonly record struct ActiveDanmaku(string Text, double X, double Y, int Lane);

/// <summary>
/// 全尺寸自适应弹幕防碰撞分道引擎（无 UI 依赖，可单元测试）：
/// - 按视口宽度动态计算恒定阅读速度（~95 DIP/s），260px 小窗不龟爬、3440px 带鱼屏不飞逝；
/// - 双重物理约束（右边缘入口间隔 + 长弹幕不追尾短弹幕），满道丢弃确保 0 重叠；
/// - 矮横屏窗（height &lt; 260）自动收缩顶部安全带，不遮挡画面中央。
/// </summary>
public sealed class DanmakuLayoutEngine
{
    public const int MaxOnScreen = 32;

    private IReadOnlyList<DanmakuItem> _items = [];
    private int[] _lanes = []; // -1 表示因满道被防重叠丢弃
    private double[] _widths = [];
    private double _viewportWidth = 480;
    private double _bandTop = 82;
    private double _lineHeight = 23;
    private int _laneCount = 6;
    private double _fontSize = 14;
    private double _travelMs = 8000.0;

    public int ItemCount => _items.Count;
    public double FontSize => _fontSize;
    public double TravelMs => _travelMs;

    public void SetItems(IReadOnlyList<DanmakuItem> items)
    {
        _items = items;
        AssignLanes();
    }

    public void UpdateViewport(double width, double height, double? explicitBandTop = null)
    {
        _viewportWidth = Math.Max(160, width);
        // 恒定阅读速度：基于视口宽度计算滚动耗时，全尺寸观感一致
        _travelMs = Math.Clamp((_viewportWidth + 180.0) / 0.095, 5500.0, 14000.0);

        _fontSize = Math.Clamp(Math.Round(Math.Min(height * 0.022, width * 0.042)), 11, 16);
        _lineHeight = Math.Round(_fontSize * 1.62);

        var defaultTop = height < 260 ? 34.0 : Math.Max(78.0, Math.Round(height * 0.11));
        _bandTop = explicitBandTop ?? defaultTop;
        var bandBottom = Math.Round(height * (height < 260 ? 0.58 : 0.42));
        _laneCount = Math.Max(1, Math.Min(8, (int)Math.Floor((bandBottom - _bandTop) / _lineHeight)));
        AssignLanes();
    }

    public void AssignLanes()
    {
        var count = _items.Count;
        _lanes = new int[count];
        _widths = new double[count];
        if (count == 0) return;

        var laneLastStart = new double[_laneCount];
        var laneLastWidth = new double[_laneCount];
        var laneOccupied = new bool[_laneCount];
        var gap = Math.Max(18.0, _fontSize * 1.5);

        for (var i = 0; i < count; i++)
        {
            var it = _items[i];
            var tw = Math.Min(EstimateTextWidth(it.Text, _fontSize), _viewportWidth * 0.86);
            _widths[i] = tw;

            var chosen = -1;
            for (var k = 0; k < _laneCount; k++)
            {
                if (!laneOccupied[k])
                {
                    chosen = k;
                    break;
                }

                var prevStart = laneLastStart[k];
                var prevW = laneLastWidth[k];

                // 约束 1：前一条尾部完全离开右边缘 + 安全间距
                var enterSafe = prevStart + _travelMs * (prevW + gap) / (_viewportWidth + prevW);

                // 约束 2：新弹幕更长导致速度更快时，离开左边缘前绝不追尾前一条尾部
                var catchupSafe = prevStart + _travelMs * (1.0 - _viewportWidth / (_viewportWidth + tw)) + 160.0;

                if (it.OffsetMs >= Math.Max(enterSafe, catchupSafe))
                {
                    chosen = k;
                    break;
                }
            }

            _lanes[i] = chosen;
            if (chosen >= 0)
            {
                laneOccupied[chosen] = true;
                laneLastStart[chosen] = it.OffsetMs;
                laneLastWidth[chosen] = tw;
            }
        }
    }

    public void ComputeActive(double clockMs, List<ActiveDanmaku> output)
    {
        output.Clear();
        if (_items.Count == 0) return;

        var from = clockMs - _travelMs;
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

            var lane = _lanes[i];
            if (lane < 0) continue;

            var progress = (clockMs - it.OffsetMs) / _travelMs;
            if (progress < 0 || progress > 1) continue;

            var tw = _widths[i];
            var x = _viewportWidth - progress * (_viewportWidth + tw);
            var y = _bandTop + lane * _lineHeight;
            output.Add(new ActiveDanmaku(it.Text, x, y, lane));
        }
    }

    public static double EstimateTextWidth(string text, double fontSize)
    {
        double w = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c)) { w += 1.05; continue; }
            if (char.IsLowSurrogate(c)) continue;
            if (c >= 0x2E80) w += 1.05;
            else if (c >= 0x20) w += 0.60;
        }
        return Math.Ceiling(w * fontSize);
    }
}
