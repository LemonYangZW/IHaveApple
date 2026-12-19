using IHaveApple.Models;
using IHaveApple.Native;
using IHaveApple.Services;
using Xunit;

namespace IHaveApple.Tests;

public sealed class CoreTests
{
    [Fact]
    public void FitAspect_RightEdge_Locks9To16Ratio()
    {
        const double aspect = 9.0 / 16.0;
        var rect = new IntRect(100, 100, 550, 900); // width = 450 -> expected height = 800
        var fitted = AspectRatioMath.FitAspect(AspectRatioMath.WmszRight, rect, aspect, 462, 1040);

        Assert.Equal(100, fitted.Left);
        Assert.Equal(100, fitted.Top);
        Assert.Equal(450, fitted.Width);
        Assert.Equal(800, fitted.Height);
    }

    [Fact]
    public void FitAspect_LeftEdge_KeepsRightEdgeAnchored()
    {
        const double aspect = 9.0 / 16.0;
        var rect = new IntRect(100, 100, 640, 1060); // width = 540 -> height = 960
        var fitted = AspectRatioMath.FitAspect(AspectRatioMath.WmszLeft, rect, aspect, 462, 1040);

        Assert.Equal(640, fitted.Right);
        Assert.Equal(540, fitted.Width);
        Assert.Equal(960, fitted.Height);
    }

    [Fact]
    public void FitAspect_LandscapeVideo_ClampsMinHeightForLandscape()
    {
        var (minW, minH) = AspectRatioMath.ComputeMinLogicalSize(16.0 / 9.0);
        Assert.Equal(340, minW);
        Assert.Equal(191, minH);
    }

    [Fact]
    public void SettingsStore_SaveLoadAndResumeNearEndAdvancesEpisode()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"iha_test_{Guid.NewGuid():N}.json");
        try
        {
            var store = new SettingsStore(tempFile);
            var drama = new DramaItem { Id = "7450012345678901234", Title = "测试短剧", EpisodeCount = 80, Description = "简介" };

            store.SaveProgress(drama, drama.Id, epIndex: 4, pos: 96.0, dur: 100.0, markListed: true);
            Assert.True(store.ToggleFavorite(drama));
            store.AddSearchTerm("战神");

            var reloaded = new SettingsStore(tempFile);
            var (ep, pos) = reloaded.ComputeResumePoint(drama.Id, 80);
            Assert.Equal(5, ep);
            Assert.Equal(0, pos);
            Assert.True(reloaded.IsFavorite(drama.Id));
            Assert.Single(reloaded.GetHistoryList());
            Assert.Equal("战神", reloaded.State.RecentSearches[0]);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void DanmakuLayoutEngine_SeparatesSimultaneousItemsAcrossLanes()
    {
        var engine = new DanmakuLayoutEngine();
        engine.UpdateViewport(540, 960);
        engine.SetItems(
        [
            new DanmakuItem { Id = "1", Text = "高能预警哈哈哈", OffsetMs = 1000 },
            new DanmakuItem { Id = "2", Text = "男主太帅了吧", OffsetMs = 1100 },
            new DanmakuItem { Id = "3", Text = "反转来得太快", OffsetMs = 1200 },
        ]);

        var active = new List<ActiveDanmaku>();
        engine.ComputeActive(2000, active);

        Assert.Equal(3, active.Count);
        Assert.Equal(3, active.Select(a => a.Lane).Distinct().Count());
    }

    [Fact]
    public void DanmakuLayoutEngine_PreventsOvertakingAndDropsExcessDenseItems()
    {
        var engine = new DanmakuLayoutEngine();
        engine.UpdateViewport(360, 640); // 150% 笔记本逻辑尺寸
        var dense = new List<DanmakuItem>();
        for (var i = 0; i < 40; i++)
        {
            dense.Add(new DanmakuItem
            {
                Id = i.ToString(),
                Text = i % 2 == 0 ? "1000集[捂脸]" : "这集，我高低得看看，这下有的看了[爱慕]这1000集留住了我",
                OffsetMs = 1000 + i * 60
            });
        }
        engine.SetItems(dense);

        var active = new List<ActiveDanmaku>();
        engine.ComputeActive(3500, active);

        // 同一轨道内的任意两条弹幕在屏幕上绝不发生水平像素重叠
        foreach (var laneGroup in active.GroupBy(a => a.Lane))
        {
            var ordered = laneGroup.OrderBy(a => a.X).ToList();
            for (var i = 1; i < ordered.Count; i++)
            {
                var prevRight = ordered[i - 1].X + DanmakuLayoutEngine.EstimateTextWidth(ordered[i - 1].Text, engine.FontSize);
                Assert.True(prevRight <= ordered[i].X + 1, $"Overlap in lane {laneGroup.Key}: prevRight={prevRight}, nextX={ordered[i].X}");
            }
        }
    }

    [Fact]
    public void SettingsStore_RecoversFromBackupWhenPrimaryCorrupted()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"iha_bak_{Guid.NewGuid():N}.json");
        var bakFile = tempFile + ".bak";
        try
        {
            var store = new SettingsStore(tempFile);
            store.Prefs.VideoPreset = "ultra";
            store.AddSearchTerm("神医");
            store.Save();
            store.AddSearchTerm("战神"); // 第二次保存生成 .bak

            // 模拟断电导致主配置文件损坏
            File.WriteAllText(tempFile, "{corrupted_json!!!");

            var recovered = new SettingsStore(tempFile);
            Assert.Equal("ultra", recovered.Prefs.VideoPreset);
            Assert.Contains("神医", recovered.State.RecentSearches);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
            if (File.Exists(bakFile)) File.Delete(bakFile);
        }
    }

    [Theory]
    [InlineData(260, 462, true, 4, 1)]   // 极窄竖屏迷你窗：触发标题栏折叠菜单，选集 4 列
    [InlineData(340, 191, true, 5, 1)]   // 极矮横屏迷你窗：隐藏简介与频道栏，不撞车
    [InlineData(360, 640, true, 6, 1)]   // 150% 缩放 1080p 笔记本
    [InlineData(540, 960, false, 9, 1)]  // 标准桌面竖屏
    [InlineData(1920, 1080, false, 10, 3)] // 1080p 全屏：控件居中限宽，整版 3 列
    [InlineData(3440, 1440, false, 10, 3)] // 21:9 带鱼屏全屏
    public void AdaptiveLayoutMath_CoversAllSizesCleanly(
        double w, double h, bool expectOverflow, int expectedEpCols, int expectedLibCols)
    {
        var m = AdaptiveLayoutMath.Compute(w, h, episodeSheetOpen: false);
        Assert.Equal(expectOverflow, m.ShowTitleOverflowMenu);
        Assert.Equal(expectedEpCols, m.EpisodeColumns);
        Assert.Equal(expectedLibCols, m.LibraryColumns);

        if (h < 250)
        {
            Assert.False(m.ShowChannelBar);
            Assert.False(m.ShowDramaInfoBar);
            Assert.True(m.TitleBarHeight <= 32);
        }
        if (w >= 1100)
        {
            Assert.True(m.ControlsMaxWidth <= 960);
            Assert.True(m.EpisodeSheetMaxWidth <= 720);
        }
    }

    [Fact]
    public void AdaptiveLayoutMath_ClampsOffScreenWindowBackIntoWorkArea()
    {
        var work = new IntRect(0, 0, 1920, 1040);
        // 模拟拔掉左侧副屏后窗口留在 x = -1200
        var offscreen = new IntRect(-1200, 50, -660, 1010);
        var clamped = AdaptiveLayoutMath.ClampToWorkArea(offscreen, work, 9.0 / 16.0, 1.5);

        Assert.True(clamped.Left >= work.Left);
        Assert.True(clamped.Right <= work.Right);
        Assert.True(clamped.Top >= work.Top);
        Assert.True(clamped.Bottom <= work.Bottom);
    }
}
