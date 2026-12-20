using System.Text.RegularExpressions;
using IHaveApple.Models;

namespace IHaveApple.Services;

public readonly record struct ActiveDanmaku(string Text, double X, double Y, int Lane, bool IsHot = false);

/// <summary>
/// 全尺寸自适应弹幕防碰撞精选分道引擎（无 UI 依赖，可单元测试）：
/// - 5 秒滑动窗口同文刷屏去重 + 同秒桶内按点赞数高赞优先占位；
/// - 可配密度（low/normal/high）、显示区域（top/half）与可选过滤 [表情] 标签；
/// - 按视口宽度恒定阅读速度（~95 DIP/s）+ 双重物理防重叠约束（满道丢弃 0 重叠）。
/// </summary>
public sealed partial class DanmakuLayoutEngine
{
    public const int MaxOnScreen = 32;

    private IReadOnlyList<DanmakuItem> _rawItems = [];
    private List<DanmakuItem> _items = [];
    private int[] _lanes = []; // -1 表示因满道被防重叠丢弃
    private double[] _widths = [];
    private double _viewportWidth = 480;
    private double _viewportHeight = 800;
    private double _bandTop = 82;
    private double _lineHeight = 23;
    private int _laneCount = 6;
    private double _fontSize = 14;
    private double _travelMs = 8000.0;

    private string _density = "normal"; // low | normal | high
    private string _area = "top";       // top | half
    private bool _filterEmojiTags;

    public int ItemCount => _items.Count;
    public double FontSize => _fontSize;
    public double TravelMs => _travelMs;

    public void Configure(string density, string area, bool filterEmojiTags)
    {
        var changed = _density != density || _area != area || _filterEmojiTags != filterEmojiTags;
        _density = density;
        _area = area;
        _filterEmojiTags = filterEmojiTags;
        if (changed)
        {
            RebuildFilteredAndAssign();
        }
    }

    public void SetItems(IReadOnlyList<DanmakuItem> items)
    {
        _rawItems = items;
        RebuildFilteredAndAssign();
    }

    public void UpdateViewport(double width, double height, double? explicitBandTop = null)
    {
        _viewportWidth = Math.Max(160, width);
        _viewportHeight = Math.Max(160, height);
        _travelMs = Math.Clamp((_viewportWidth + 180.0) / 0.095, 5500.0, 14000.0);

        _fontSize = Math.Clamp(Math.Round(Math.Min(height * 0.022, width * 0.042)), 11, 16);
        _lineHeight = Math.Round(_fontSize * 1.62);

        var defaultTop = height < 260 ? 34.0 : Math.Max(78.0, Math.Round(height * 0.11));
        _bandTop = explicitBandTop ?? defaultTop;

        var bottomFrac = height < 260
            ? 0.58
            : (_area == "half" ? 0.48 : 0.34);
        var bandBottom = Math.Round(height * bottomFrac);

        var densityMaxLanes = _density switch
        {
            "low" => 4,
            "high" => 8,
            _ => 6
        };
        _laneCount = Math.Max(1, Math.Min(densityMaxLanes, (int)Math.Floor((bandBottom - _bandTop) / _lineHeight)));
        AssignLanes();
    }

    private void RebuildFilteredAndAssign()
    {
        if (_rawItems.Count == 0)
        {
            _items = [];
            _lanes = [];
            _widths = [];
            return;
        }

        // 1) 清洗文本 + 5 秒滑动窗口同文刷屏去重（保留点赞最高或最早的一条）
        var lastSeenByText = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var deduped = new List<DanmakuItem>(_rawItems.Count);
        foreach (var raw in _rawItems)
        {
            var text = _filterEmojiTags ? EmojiTagRegex().Replace(raw.Text, "").Trim() : raw.Text.Trim();
            if (string.IsNullOrEmpty(text)) continue;

            if (lastSeenByText.TryGetValue(text, out var prevMs) && raw.OffsetMs - prevMs < 5000)
                continue;

            lastSeenByText[text] = raw.OffsetMs;
            var display = raw.PlusOnes >= 2 ? $"{text} ×{raw.PlusOnes + 1}" : text;
            deduped.Add(new DanmakuItem
            {
                Id = raw.Id,
                Text = display,
                OffsetMs = raw.OffsetMs,
                Likes = raw.Likes,
                PlusOnes = raw.PlusOnes
            });
        }

        deduped.Sort((a, b) => a.OffsetMs.CompareTo(b.OffsetMs));
        _items = deduped;
        UpdateViewport(_viewportWidth, _viewportHeight);
    }

    public void AssignLanes()
    {
        var count = _items.Count;
        _lanes = new int[count];
        _widths = new double[count];
        if (count == 0) return;

        Array.Fill(_lanes, -1);

        // 按 1 秒时间桶内点赞数降序决定轨道分配优先级（高赞优先占道，低赞超密自动丢弃），
        // 再按真实 OffsetMs 顺序推进物理防重叠状态。
        var order = Enumerable.Range(0, count)
            .OrderBy(i => _items[i].OffsetMs / 1000)
            .ThenByDescending(i => _items[i].Likes + _items[i].PlusOnes * 3)
            .ThenBy(i => _items[i].OffsetMs)
            .ToArray();

        var laneLastStart = new double[_laneCount];
        var laneLastWidth = new double[_laneCount];
        var laneOccupied = new bool[_laneCount];
        var gapMult = _density switch
        {
            "low" => 2.4,
            "high" => 1.2,
            _ => 1.6
        };
        var gap = Math.Max(18.0, _fontSize * gapMult);

        foreach (var i in order)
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
                if (it.OffsetMs < prevStart) continue;

                var enterSafe = prevStart + _travelMs * (prevW + gap) / (_viewportWidth + prevW);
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
            var isHot = it.Likes >= 10 || it.PlusOnes >= 2;
            output.Add(new ActiveDanmaku(it.Text, x, y, lane, isHot));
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

    [GeneratedRegex(@"\[[^\]]{1,8}\]")]
    private static partial Regex EmojiTagRegex();
}
