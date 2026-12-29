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

    [Theory]
    [InlineData(696, 1.5)]   // 1366x768 150%
    [InlineData(1008, 1.5)]  // 1080p 150%
    [InlineData(984, 2.0)]   // 1080p 200%
    [InlineData(960, 2.5)]   // 1080p 250%
    [InlineData(1104, 2.0)]  // 1920x1200 200%
    public void ComputeMinPixelSize_LeavesResizeRangeOnHighDpiLaptops(int workHeight, double scale)
    {
        foreach (var aspect in new[] { 9.0 / 16.0, 9.0 / 19.5, 16.0 / 9.0 })
        {
            var (minW, minH) = AspectRatioMath.ComputeMinPixelSize(aspect, scale, workHeight);
            Assert.True(minH <= workHeight * 0.85 + 1, $"min {minH} / work {workHeight}");

            // 拖到最小时，等比修正的结果不得小于系统最小跟踪尺寸
            var fitted = AspectRatioMath.FitAspect(AspectRatioMath.WmszBottom, new IntRect(0, 0, 50, 50), aspect, minH, workHeight);
            Assert.Equal(minH, fitted.Height);
            Assert.True(fitted.Width >= minW);
        }
    }

    [Fact]
    public void ComputeMinPixelSize_KeepsDesignMinimumOnDesktop()
    {
        Assert.Equal((259, 462), AspectRatioMath.ComputeMinPixelSize(9.0 / 16.0, 1.0, 1032));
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
            store.Flush(); // Save 只排队后台写盘，Flush 才保证此刻已落盘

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
            store.Flush();
            store.AddSearchTerm("战神"); // 第二次落盘生成 .bak
            store.Flush();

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

    [Theory]
    [InlineData(260, 462, false, 3, true, true, true)]    // 极窄竖屏：2×3 导航全可见 + 控件折行 + 缓存按钮纵向堆叠
    [InlineData(340, 191, false, 6, false, true, true)]   // 极矮横屏：1×6 紧凑导航省高 + 顶栏压缩 + 控件折行
    [InlineData(360, 640, false, 3, true, true, false)]   // 150% DPI 笔记本竖屏：2×3 导航全可达 + 控件折行
    [InlineData(540, 960, false, 6, true, false, false)]  // 标准桌面竖屏：1×6 导航 + 横向 Win11 卡片
    [InlineData(660, 371, false, 6, true, false, false)]  // 中等横屏：不提前展侧边栏避免挤爆内容区
    [InlineData(720, 405, true, 6, true, false, false)]   // 侧边栏阈值：侧边栏 196 + 内容区 524 宽裕
    [InlineData(1472, 828, true, 6, true, false, false)]  // 宽屏 16:9：侧边栏 220 + 内容区居中限宽
    public void AdaptiveLayoutMath_SettingsLayoutKeepsContentReachableAtAllSizes(
        double w, double h, bool expectSidebar, int expectNavCols, bool expectNavIcons, bool expectStackControls, bool expectStackCache)
    {
        var s = AdaptiveLayoutMath.ComputeSettingsLayout(w, h);
        Assert.Equal(expectSidebar, s.UseSidebar);
        Assert.Equal(expectNavCols, s.CompactNavColumns);
        Assert.Equal(expectNavIcons, s.CompactNavShowIcons);
        Assert.Equal(expectStackControls, s.StackCardControls);
        Assert.Equal(expectStackCache, s.StackCacheActions);

        // 任何尺寸下内容区宽度、顶栏剩余宽度和垂直可视高度都必须保持充足
        Assert.True(s.ContentWidth >= 260, $"ContentWidth too small: {s.ContentWidth}");
        if (s.UseSidebar)
            Assert.True(s.ContentWidth >= 520, $"Sidebar squeezed content pane to {s.ContentWidth}");

        var navHeight = s.UseSidebar ? 0.0 : (s.CompactNavColumns == 3 ? 66.0 : (s.CompactNavShowIcons ? 36.0 : 28.0));
        var visibleContentH = h - s.TopBarHeight - navHeight;
        Assert.True(visibleContentH >= 120, $"Visible settings content height too small ({visibleContentH}) for {w}x{h}");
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

    [Fact]
    public void AdaptiveLayoutMath_InitialWindowAndOrientationSwitchStayComfortable()
    {
        // 1) 4K 150% DPI 屏：竖屏默认约 630x1120 DIP，横屏默认 1280x720 DIP（1920x1080 物理 1:1）
        var work4k = new IntRect(0, 0, 3840, 2112);
        var port4k = AdaptiveLayoutMath.ComputeInitialWindowRect(work4k, 1.5, 9.0 / 16.0);
        Assert.True(port4k.Width / 1.5 >= 580 && port4k.Height / 1.5 >= 1040, $"4K portrait too small: {port4k.Width}x{port4k.Height}");

        var land4k = AdaptiveLayoutMath.ComputeInitialWindowRect(work4k, 1.5, 16.0 / 9.0);
        Assert.Equal(1920, land4k.Width);
        Assert.Equal(1080, land4k.Height);

        // 2) 1080p 100% DPI 屏：竖屏默认 ~515x915、横屏默认 1280x720；横屏 1180x677 切到竖屏 9:16 应平滑映射到 ~475x844（而非 381x677 迷你窗）
        var work1080 = new IntRect(0, 0, 1920, 1040);
        var port1080 = AdaptiveLayoutMath.ComputeInitialWindowRect(work1080, 1.0, 9.0 / 16.0);
        Assert.True(port1080.Width >= 500 && port1080.Height >= 900, $"1080p portrait too small: {port1080.Width}x{port1080.Height}");
        var land1080 = AdaptiveLayoutMath.ComputeInitialWindowRect(work1080, 1.0, 16.0 / 9.0);
        Assert.Equal(1280, land1080.Width);
        Assert.Equal(720, land1080.Height);

        var savedLand = new IntRect(300, 150, 300 + 1180, 150 + 677);
        var toPortrait = AdaptiveLayoutMath.FitWindowForNewAspect(savedLand, work1080, 9.0 / 16.0, 1.0);
        Assert.True(toPortrait.Width >= 460 && toPortrait.Height >= 820, $"Landscape->Portrait shrank too much: {toPortrait.Width}x{toPortrait.Height}");

        // 3) 竖屏舒适窗切到 16:9 横屏也不应炸满全屏或缩成极小窗
        var backToLand = AdaptiveLayoutMath.FitWindowForNewAspect(toPortrait, work1080, 16.0 / 9.0, 1.0);
        Assert.True(backToLand.Width is >= 1000 and <= 1500, $"Portrait->Landscape size awkward: {backToLand.Width}x{backToLand.Height}");
    }

    [Fact]
    public void SettingsStore_MigratesLegacyQtRecordsAndSkipsUnchangedProgressWrites()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"iha_qt_{Guid.NewGuid():N}.json");
        try
        {
            var store = new SettingsStore(tempFile);
            const string progressJson = """
            {
                "7450099999999999999": {
                    "title": "旧版追更短剧",
                    "total": 60,
                    "ep": 12,
                    "pos": 45.5,
                    "dur": 120.0,
                    "at": 1766100000000,
                    "listed": true
                }
            }
            """;
            const string favJson = """
            [
                {
                    "id": "7450099999999999999",
                    "title": "旧版追更短剧",
                    "total": 60,
                    "at": 1766100000000
                }
            ]
            """;
            const string searchesJson = """["战神归来", "重生首富"]""";

            var migrated = store.ImportLegacyQtRecordsJson(progressJson, favJson, searchesJson);
            Assert.True(migrated);
            Assert.True(store.IsFavorite("7450099999999999999"));
            var (ep, pos) = store.ComputeResumePoint("7450099999999999999", 60);
            Assert.Equal(12, ep);
            Assert.Equal(45.5, pos, 1);
            Assert.Contains("战神归来", store.State.RecentSearches);
            // JS 毫秒时间戳应被折算为秒
            Assert.True(store.State.Progress["7450099999999999999"].UpdatedAt < 2_000_000_000L);

            // 验证进度脏标志：相同集数且位移 < 1 秒不触发落盘
            var drama = new DramaItem { Id = "7450099999999999999", Title = "旧版追更短剧", EpisodeCount = 60 };
            store.SaveProgress(drama, drama.Id, 12, 50.0, 120.0, markListed: true);
            store.Flush();
            var firstWrite = File.GetLastWriteTimeUtc(tempFile);
            Thread.Sleep(30);
            store.SaveProgress(drama, drama.Id, 12, 50.4, 120.0, markListed: true);
            store.Flush();
            var secondWrite = File.GetLastWriteTimeUtc(tempFile);
            Assert.Equal(firstWrite, secondWrite);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
            if (File.Exists(tempFile + ".bak")) File.Delete(tempFile + ".bak");
        }
    }

    [Fact]
    public void SettingsStore_SaveWritesInBackgroundAndFlushPersistsLatestSnapshot()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"iha_async_{Guid.NewGuid():N}.json");
        try
        {
            var store = new SettingsStore(tempFile);

            // 连续多次 Save：Flush 之后磁盘上必须是最后一份，而不是中间某一份
            for (var i = 1; i <= 50; i++)
            {
                store.Prefs.ControlsIdleMs = 1000 + i;
                store.Save();
            }
            store.Flush();
            Assert.Equal(1050, new SettingsStore(tempFile).Prefs.ControlsIdleMs);

            // 没有待写内容时 Flush 不碰磁盘
            var stamp = File.GetLastWriteTimeUtc(tempFile);
            Thread.Sleep(30);
            store.Flush();
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(tempFile));

            // 不调 Flush，后台也会自己把最新状态写下去
            store.Prefs.ControlsIdleMs = 4321;
            store.Save();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            var landed = false;
            while (DateTime.UtcNow < deadline && !landed)
            {
                Thread.Sleep(50);
                landed = new SettingsStore(tempFile).Prefs.ControlsIdleMs == 4321;
            }
            Assert.True(landed, "后台写盘 10 秒内没有落地");
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
            if (File.Exists(tempFile + ".bak")) File.Delete(tempFile + ".bak");
            if (File.Exists(tempFile + ".tmp")) File.Delete(tempFile + ".tmp");
        }
    }

    [Fact]
    public void DanmakuLayoutEngine_DedupesSpamStripsEmojiTagsAndPrioritizesLikes()
    {
        var engine = new DanmakuLayoutEngine();
        engine.UpdateViewport(540, 960);
        engine.Configure(density: "low", area: "top", filterEmojiTags: true);

        var items = new List<DanmakuItem>
        {
            // 5 秒内刷屏重复弹幕（不同表情括号）应合并为 1 条
            new() { Id = "dup1", Text = "666[捂脸]", OffsetMs = 1000, Likes = 2 },
            new() { Id = "dup2", Text = "666[笑哭]", OffsetMs = 2000, Likes = 1 },
            new() { Id = "dup3", Text = "666", OffsetMs = 3000, Likes = 0 },
            // 6 秒后再次出现应放行
            new() { Id = "dup4", Text = "666", OffsetMs = 7000, Likes = 0 },
            // 纯表情标签过滤后应丢弃
            new() { Id = "only_emoji", Text = "[捂脸][爱慕]", OffsetMs = 1200, Likes = 99 },
        };

        // 同 1 秒桶内塞入超载弹幕，检验高赞优先保留
        items.Add(new DanmakuItem { Id = "low_like_1", Text = "普通弹幕甲", OffsetMs = 10100, Likes = 0 });
        items.Add(new DanmakuItem { Id = "low_like_2", Text = "普通弹幕乙", OffsetMs = 10150, Likes = 1 });
        items.Add(new DanmakuItem { Id = "low_like_3", Text = "普通弹幕丙", OffsetMs = 10200, Likes = 2 });
        items.Add(new DanmakuItem { Id = "low_like_4", Text = "普通弹幕丁", OffsetMs = 10250, Likes = 3 });
        items.Add(new DanmakuItem { Id = "high_like", Text = "神评高赞弹幕", OffsetMs = 10300, Likes = 500 });

        engine.SetItems(items);

        var active = new List<ActiveDanmaku>();
        engine.ComputeActive(2500, active);
        // 2500ms 时只应有 1 条清洗后的 "666"，纯表情和重复刷屏均已剔除
        Assert.Single(active);
        Assert.Equal("666", active[0].Text);

        // 11500ms 时高赞弹幕必须抢到轨道，且总使用轨道数不超过 low 密度上限 4
        engine.ComputeActive(11500, active);
        Assert.Contains(active, a => a.Text == "神评高赞弹幕");
        Assert.True(active.Select(a => a.Lane).Distinct().Count() <= 4,
            $"low density should cap at 4 lanes, got {active.Select(a => a.Lane).Distinct().Count()}");
        // 同 10s 桶内 5 条并发弹幕在 4 条轨道中最多保留 4 条（低赞的被淘汰）
        var tenSecItems = active.Where(a => a.Text != "666").ToList();
        Assert.True(tenSecItems.Count <= 4, $"expected at most 4 items from saturated 10s bucket, got {tenSecItems.Count}");
    }

    [Fact]
    public void DanmakuLayoutEngine_HighlightsPlusOnesResonanceAndFormatsMultiplier()
    {
        var engine = new DanmakuLayoutEngine();
        engine.UpdateViewport(540, 960);
        engine.SetItems(
        [
            new DanmakuItem { Id = "p1", Text = "男主太帅了", OffsetMs = 1000, Likes = 5, PlusOnes = 3 },
            new DanmakuItem { Id = "p2", Text = "普通弹幕", OffsetMs = 1100, Likes = 1, PlusOnes = 0 }
        ]);

        var active = new List<ActiveDanmaku>();
        engine.ComputeActive(2000, active);

        var hot = active.First(a => a.Text.StartsWith("男主太帅了"));
        Assert.Equal("男主太帅了 ×4", hot.Text);
        Assert.True(hot.IsHot);

        var normal = active.First(a => a.Text == "普通弹幕");
        Assert.False(normal.IsHot);
    }
}
