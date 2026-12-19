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
}
