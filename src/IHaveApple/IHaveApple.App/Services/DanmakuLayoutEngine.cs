using IHaveApple.Models;

namespace IHaveApple.Services;

public readonly record struct ActiveDanmaku(string Text, double X, double Y, int Lane);

/// <summary>
/// 弹幕防碰撞分道与二分窗口定位引擎（无 UI 依赖，可单元测试）：
/// 同时校验「右边缘入口间隔」与「长弹幕追尾短弹幕」双重物理约束；
/// 当所有轨道均被占满时优雅丢弃超密弹幕，数学上保证 0 重叠。
/// </summary>
public sealed class DanmakuLayoutEngine
{
    public const double TravelMs = 8200.0;
    public const int MaxOnScreen = 32;

    private IReadOnlyList<DanmakuItem> _items = [];
    private int[] _lanes = []; // -1 表示因满道被防重叠丢弃
    private double[] _widths = [];
    private double _viewportWidth = 480;
    private double _bandTop = 86;
    private double _lineHeight = 23;
    private int _laneCount = 6;
    private double _fontSize = 14;

    public int ItemCount => _items.Count;
    public double FontSize => _fontSize;

    public void SetItems(IReadOnlyList<DanmakuItem> items)
    {
        _items = items;
        AssignLanes();
    }

    public void UpdateViewport(double width, double height, double bandTop = 82)
    {
        _viewportWidth = Math.Max(160, width);
        _fontSize = Math.Clamp(Math.Round(height * 0.020), 12, 15);
        _lineHeight = Math.Round(_fontSize * 1.65);
        _bandTop = Math.Max(bandTop, Math.Round(height * 0.11));
        var bandBottom = Math.Round(height * 0.42);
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
        var gap = Math.Max(20.0, _fontSize * 1.6);

        for (var i = 0; i < count; i++)
        {
            var it = _items[i];
            var tw = Math.Min(EstimateTextWidth(it.Text, _fontSize), _viewportWidth * 0.88);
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
                var enterSafe = prevStart + TravelMs * (prevW + gap) / (_viewportWidth + prevW);

                // 约束 2：新弹幕更长导致速度更快时，到达左边缘前不可追尾前一条的尾部
                var catchupSafe = prevStart + TravelMs * (1.0 - _viewportWidth / (_viewportWidth + tw)) + 160.0;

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

            var lane = _lanes[i];
            if (lane < 0) continue;

            var progress = (clockMs - it.OffsetMs) / TravelMs;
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
