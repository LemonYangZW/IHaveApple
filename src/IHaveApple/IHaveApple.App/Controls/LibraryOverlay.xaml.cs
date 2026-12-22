using IHaveApple.Models;
using IHaveApple.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace IHaveApple.Controls;

public enum LibraryTab { Search, Rank, Filter, Calendar, History, Favorites }

public sealed partial class LibraryOverlay : UserControl
{
    private static readonly (string Key, string Label)[] SearchFilterDefs =
    [
        ("", "全部"),
        ("short_play", "真人剧"),
        ("comic", "漫剧"),
        ("ai", "AI剧"),
        ("unwatched", "未看过")
    ];

    private static readonly (string Id, string Label)[] RankContentDefs =
    [
        ("all", "全部"),
        ("human", "真人剧"),
        ("comic_series_rank", "漫剧"),
        ("ai_playlet", "AI剧"),
        ("series_album", "系列剧"),
        ("ranklist_celebrity", "演员")
    ];

    private HgApiClient? _api;
    private SettingsStore? _settings;
    private LibraryTab _tab = LibraryTab.Search;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _suggestCts;
    private int _columns = 1;
    private readonly List<UIElement> _currentCards = [];

    // 搜索状态
    private string _searchFilter = "";
    private string _searchCursor = "";
    private string _lastSearchQuery = "";

    // 榜单状态
    private string _rankContent = "all";
    private string _rankBoard = "";
    private string _rankCursor = "";
    private readonly Dictionary<string, List<RankBoardItem>> _rankBoardsCache = new();

    // 演员主页状态
    private string? _activeActorUserId;
    private string _actorWorksCursor = "";

    // 片库筛选状态
    private List<FilterRowItem> _filterRows = [];
    private readonly Dictionary<string, string> _filterSelections = new();
    private string _filterCursor = "";

    // 上新日历状态
    private string _calendarDate = "";
    private string _calendarCursor = "";
    private List<string> _calendarDates = [];

    public bool IsOpen => RootGrid.Visibility == Visibility.Visible;

    public event Action<DramaItem, bool>? DramaSelected; // (drama, enterFullSeries)
    public event Action? CloseRequested;

    public LibraryOverlay()
    {
        InitializeComponent();
        BuildSearchFilterChips();
        BuildRankContentChips();
    }

    public void Bind(HgApiClient api, SettingsStore settings)
    {
        _api = api;
        _settings = settings;
    }

    public void Open(LibraryTab tab)
    {
        _tab = tab;
        _activeActorUserId = null;
        RootGrid.Visibility = Visibility.Visible;
        if (BodyScroll.ActualWidth > 0)
            BodyContentRoot.Width = Math.Max(200, Math.Min(BodyScroll.ActualWidth, 1120));
        RefreshTabView();
        if (tab == LibraryTab.Search)
        {
            SearchBox.Focus(FocusState.Programmatic);
        }
    }

    public void Close()
    {
        _loadCts?.Cancel();
        _suggestCts?.Cancel();
        _activeActorUserId = null;
        RootGrid.Visibility = Visibility.Collapsed;
    }

    public void UpdateLayoutColumns(int columns)
    {
        var c = Math.Clamp(columns, 1, 3);
        if (c == _columns) return;
        _columns = c;
        RelayoutCards();
    }

    private void OnBodyScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0)
            BodyContentRoot.Width = Math.Max(200, Math.Min(e.NewSize.Width, 1120));
    }

    private CancellationToken ResetLoadToken()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        return _loadCts.Token;
    }

    private void ClearCards()
    {
        _currentCards.Clear();
        ItemsGrid.Children.Clear();
        ItemsGrid.RowDefinitions.Clear();
        ItemsGrid.ColumnDefinitions.Clear();
        LoadMoreBtn.Visibility = Visibility.Collapsed;
    }

    private void SetCards(List<UIElement> cards, bool append = false)
    {
        if (!append) _currentCards.Clear();
        _currentCards.AddRange(cards);
        RelayoutCards();
    }

    private void RelayoutCards()
    {
        ItemsGrid.Children.Clear();
        ItemsGrid.RowDefinitions.Clear();
        ItemsGrid.ColumnDefinitions.Clear();
        if (_currentCards.Count == 0) return;

        for (var c = 0; c < _columns; c++)
            ItemsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var rows = (_currentCards.Count + _columns - 1) / _columns;
        for (var r = 0; r < rows; r++)
            ItemsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var i = 0; i < _currentCards.Count; i++)
        {
            var card = _currentCards[i];
            Grid.SetRow((FrameworkElement)card, i / _columns);
            Grid.SetColumn((FrameworkElement)card, i % _columns);
            ItemsGrid.Children.Add(card);
        }
    }

    private void RefreshTabView()
    {
        var activeBg = (Brush)Application.Current.Resources["CrabappleDeepBrush"];
        var idleBg = (Brush)Application.Current.Resources["Win11ControlFillBrush"];

        TabSearchBtn.Background = _tab == LibraryTab.Search ? activeBg : idleBg;
        TabRankBtn.Background = _tab == LibraryTab.Rank ? activeBg : idleBg;
        TabFilterBtn.Background = _tab == LibraryTab.Filter ? activeBg : idleBg;
        TabCalendarBtn.Background = _tab == LibraryTab.Calendar ? activeBg : idleBg;
        TabHistoryBtn.Background = _tab == LibraryTab.History ? activeBg : idleBg;
        TabFavoritesBtn.Background = _tab == LibraryTab.Favorites ? activeBg : idleBg;

        var inActor = !string.IsNullOrEmpty(_activeActorUserId);
        SearchHeader.Visibility = _tab == LibraryTab.Search ? Visibility.Visible : Visibility.Collapsed;
        RankHeader.Visibility = _tab == LibraryTab.Rank && !inActor ? Visibility.Visible : Visibility.Collapsed;
        FilterHeader.Visibility = _tab == LibraryTab.Filter ? Visibility.Visible : Visibility.Collapsed;
        CalendarHeader.Visibility = _tab == LibraryTab.Calendar ? Visibility.Visible : Visibility.Collapsed;
        ActorProfileHeader.Visibility = inActor ? Visibility.Visible : Visibility.Collapsed;
        HotDiscoveryPanel.Visibility = Visibility.Collapsed;

        ClearCards();
        EmptyHintText.Visibility = Visibility.Collapsed;
        BodyScroll.ChangeView(null, 0, null, disableAnimation: true);

        if (inActor)
        {
            _ = LoadActorProfileAsync(_activeActorUserId!, appendWorks: false);
            return;
        }

        switch (_tab)
        {
            case LibraryTab.Search:
                BuildRecentChips();
                if (!string.IsNullOrWhiteSpace(SearchBox.Text))
                    _ = RunSearchAsync(SearchBox.Text, append: false);
                else
                {
                    SuggestScroller.Visibility = Visibility.Collapsed;
                    _ = LoadHotDiscoveryAsync();
                }
                break;

            case LibraryTab.Rank:
                _ = LoadRankAsync(append: false);
                break;

            case LibraryTab.Filter:
                _ = LoadFilterViewAsync(append: false);
                break;

            case LibraryTab.Calendar:
                _ = LoadCalendarAsync(append: false);
                break;

            case LibraryTab.History:
                PopulateHistory();
                break;

            case LibraryTab.Favorites:
                PopulateFavorites();
                break;
        }
    }

    // ==================== 1. 搜索 + 筛选 + 热搜榜 ====================

    private void BuildSearchFilterChips()
    {
        SearchFilterPanel.Children.Clear();
        var activeBg = (Brush)Application.Current.Resources["CrabappleDeepBrush"];
        var idleBg = (Brush)Application.Current.Resources["Win11ControlFillBrush"];
        var style = (Style)Application.Current.Resources["CinemaPillButtonStyle"];

        foreach (var (key, label) in SearchFilterDefs)
        {
            var captured = key;
            var btn = new Button
            {
                Content = label,
                Style = style,
                Background = _searchFilter == key ? activeBg : idleBg
            };
            btn.Click += (_, _) =>
            {
                if (_searchFilter == captured) return;
                _searchFilter = captured;
                BuildSearchFilterChips();
                if (!string.IsNullOrWhiteSpace(SearchBox.Text))
                    _ = RunSearchAsync(SearchBox.Text, append: false);
            };
            SearchFilterPanel.Children.Add(btn);
        }
    }

    private void BuildRecentChips()
    {
        RecentChipsPanel.Children.Clear();
        if (_settings is null || _settings.State.RecentSearches.Count == 0)
        {
            RecentScroller.Visibility = Visibility.Collapsed;
            return;
        }
        var style = (Style)Application.Current.Resources["CinemaPillButtonStyle"];
        foreach (var term in _settings.State.RecentSearches)
        {
            var captured = term;
            var btn = new Button { Content = term, Style = style };
            btn.Click += (_, _) =>
            {
                SearchBox.Text = captured;
                _ = RunSearchAsync(captured, append: false);
            };
            RecentChipsPanel.Children.Add(btn);
        }
        RecentScroller.Visibility = Visibility.Visible;
    }

    private async Task RunSearchAsync(string query, bool append)
    {
        var q = query.Trim();
        if (string.IsNullOrEmpty(q) || _api is null || _settings is null) return;

        var ct = ResetLoadToken();
        if (!append)
        {
            _lastSearchQuery = q;
            _searchCursor = "";
            _settings.AddSearchTerm(q);
            BuildRecentChips();
            ClearCards();
            HotDiscoveryPanel.Visibility = Visibility.Collapsed;
            SuggestScroller.Visibility = Visibility.Collapsed;
            ShowHint("正在搜索...");
        }
        else
        {
            LoadMoreBtn.IsEnabled = false;
        }

        try
        {
            var resp = await _api.SearchAsync(q, cursor: append ? _searchCursor : "", filter: _searchFilter, ct: ct);
            if (ct.IsCancellationRequested) return;

            if (!append && resp.Items.Count == 0)
            {
                ShowHint($"没有找到与「{q}」相关的短剧");
                return;
            }

            EmptyHintText.Visibility = Visibility.Collapsed;
            _searchCursor = resp.Cursor;
            var cards = resp.Items.Select(item =>
                BuildDramaCard(item, item.EpisodeCount > 0 ? $"共 {item.EpisodeCount} 集" : "", resumeMode: false, onRemove: null)).ToList();

            SetCards(cards, append);
            LoadMoreBtn.Visibility = resp.HasMore && !string.IsNullOrEmpty(resp.Cursor) ? Visibility.Visible : Visibility.Collapsed;
            LoadMoreBtn.IsEnabled = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LoadMoreBtn.IsEnabled = true;
            if (!append) ShowHint($"搜索失败：{ex.Message}");
        }
    }

    private async Task LoadHotDiscoveryAsync()
    {
        if (_api is null) return;
        var ct = ResetLoadToken();
        ShowHint("正在加载热搜推荐...");

        var hot = await _api.GetHotSearchAsync(ct);
        if (ct.IsCancellationRequested || _tab != LibraryTab.Search || !string.IsNullOrWhiteSpace(SearchBox.Text))
            return;

        HotDiscoveryPanel.Children.Clear();
        if (hot is null)
        {
            ShowHint("输入关键词搜索在线短剧");
            return;
        }

        EmptyHintText.Visibility = Visibility.Collapsed;
        var headerStyle = (Style)Application.Current.Resources["Win11SectionHeaderStyle"];
        var pillStyle = (Style)Application.Current.Resources["CinemaPillButtonStyle"];

        // 1) 猜你想搜
        if (hot.Guesses.Count > 0)
        {
            HotDiscoveryPanel.Children.Add(new TextBlock { Text = "猜你想搜", Style = headerStyle, Margin = new Thickness(2, 0, 0, 2) });
            var wrap = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var h in hot.Guesses.Take(10))
            {
                if (string.IsNullOrWhiteSpace(h.Title)) continue;
                var captured = h;
                var btn = new Button
                {
                    Content = string.IsNullOrEmpty(h.Tag) ? h.Title : $"{h.Title} · {h.Tag}",
                    Style = pillStyle
                };
                btn.Click += (_, _) => OpenHotItem(captured);
                wrap.Children.Add(btn);
            }
            HotDiscoveryPanel.Children.Add(new ScrollViewer
            {
                Content = wrap,
                HorizontalScrollMode = ScrollMode.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollMode = ScrollMode.Disabled
            });
        }

        // 2) 热点话题
        var topics = hot.Boards.SelectMany(b => b.Topics).Where(t => !string.IsNullOrWhiteSpace(t.Title)).Take(10).ToList();
        if (topics.Count > 0)
        {
            HotDiscoveryPanel.Children.Add(new TextBlock { Text = "热点话题", Style = headerStyle, Margin = new Thickness(2, 6, 0, 2) });
            var topicRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var t in topics)
            {
                var q = !string.IsNullOrWhiteSpace(t.Query) ? t.Query : t.Title;
                var btn = new Button
                {
                    Content = string.IsNullOrEmpty(t.Heat) ? $"# {t.Title}" : $"# {t.Title} · {t.Heat}",
                    Style = pillStyle
                };
                btn.Click += (_, _) =>
                {
                    SearchBox.Text = q;
                    _ = RunSearchAsync(q, append: false);
                };
                topicRow.Children.Add(btn);
            }
            HotDiscoveryPanel.Children.Add(new ScrollViewer
            {
                Content = topicRow,
                HorizontalScrollMode = ScrollMode.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollMode = ScrollMode.Disabled
            });
        }

        // 3) 热搜榜单卡片直接铺进主网格
        var hotBoard = hot.Boards.FirstOrDefault(b => b.Items.Count > 0);
        if (hotBoard is not null)
        {
            HotDiscoveryPanel.Children.Add(new TextBlock { Text = hotBoard.Name, Style = headerStyle, Margin = new Thickness(2, 6, 0, 0) });
            var cards = hotBoard.Items.Select((h, idx) =>
            {
                var pos = h.Position > 0 ? h.Position : idx + 1;
                var meta = string.Join(" · ", new[] { h.SearchScore, h.Heat, h.EpisodeCount > 0 ? $"共 {h.EpisodeCount} 集" : "", h.Tag }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                var d = new DramaItem { Id = h.SeriesId, Title = h.Title, EpisodeCount = h.EpisodeCount, CoverUrl = h.CoverUrl };
                return BuildRankedDramaCard(pos, d, meta, changeText: "");
            }).ToList();
            SetCards(cards);
        }

        HotDiscoveryPanel.Visibility = HotDiscoveryPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenHotItem(HotItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.SeriesId))
        {
            DramaSelected?.Invoke(new DramaItem
            {
                Id = item.SeriesId,
                Title = item.Title,
                EpisodeCount = item.EpisodeCount,
                CoverUrl = item.CoverUrl
            }, true);
        }
        else
        {
            SearchBox.Text = item.Title;
            _ = RunSearchAsync(item.Title, append: false);
        }
    }

    // ==================== 2. 榜单 + 演员榜 ====================

    private void BuildRankContentChips()
    {
        RankContentPanel.Children.Clear();
        var activeBg = (Brush)Application.Current.Resources["CrabappleDeepBrush"];
        var idleBg = (Brush)Application.Current.Resources["Win11ControlFillBrush"];
        var style = (Style)Application.Current.Resources["CinemaPillButtonStyle"];

        foreach (var (id, label) in RankContentDefs)
        {
            var captured = id;
            var btn = new Button
            {
                Content = label,
                Style = style,
                Background = _rankContent == id ? activeBg : idleBg
            };
            btn.Click += (_, _) =>
            {
                if (_rankContent == captured) return;
                _rankContent = captured;
                _rankBoard = "";
                _rankCursor = "";
                BuildRankContentChips();
                _ = LoadRankAsync(append: false);
            };
            RankContentPanel.Children.Add(btn);
        }
    }

    private void BuildRankBoardChips(List<RankBoardItem> boards)
    {
        RankBoardPanel.Children.Clear();
        var activeBg = (Brush)Application.Current.Resources["Win11SubtleSelectedBrush"];
        var idleBg = new SolidColorBrush(Colors.Transparent);
        var style = (Style)Application.Current.Resources["CinemaPillButtonStyle"];
        var accentBrush = (Brush)Application.Current.Resources["CrabappleBrush"];
        var textPrimary = (Brush)Application.Current.Resources["Win11TextPrimaryBrush"];

        foreach (var b in boards)
        {
            var captured = b.Id;
            var isSelected = string.Equals(_rankBoard, b.Id, StringComparison.OrdinalIgnoreCase) || (string.IsNullOrEmpty(_rankBoard) && b.Selected);
            var btn = new Button
            {
                Content = b.Name,
                Style = style,
                Background = isSelected ? activeBg : idleBg,
                Foreground = isSelected ? accentBrush : textPrimary
            };
            btn.Click += (_, _) =>
            {
                if (_rankBoard == captured) return;
                _rankBoard = captured;
                _rankCursor = "";
                BuildRankBoardChips(boards);
                _ = LoadRankAsync(append: false);
            };
            RankBoardPanel.Children.Add(btn);
        }
    }

    private async Task LoadRankAsync(bool append)
    {
        if (_api is null) return;
        var ct = ResetLoadToken();

        if (!append)
        {
            _rankCursor = "";
            ClearCards();
            ShowHint("正在加载榜单...");
        }
        else
        {
            LoadMoreBtn.IsEnabled = false;
        }

        try
        {
            var resp = await _api.GetShortRankAsync(_rankContent, _rankBoard, append ? _rankCursor : "", ct);
            if (ct.IsCancellationRequested || _tab != LibraryTab.Rank) return;

            if (resp is null)
            {
                if (!append) ShowHint("暂未获取到榜单数据");
                return;
            }

            // 缓存并渲染子榜
            foreach (var c in resp.Contents)
            {
                if (c.Boards.Count > 0)
                    _rankBoardsCache[c.Id] = c.Boards;
            }
            if (!string.IsNullOrEmpty(resp.Board))
                _rankBoard = resp.Board;

            if (_rankBoardsCache.TryGetValue(_rankContent, out var boards))
                BuildRankBoardChips(boards);

            // 过滤掉服务端插入的推广项（Promoted == true）
            var validItems = resp.Items.Where(x => !x.Promoted).ToList();
            if (!append && validItems.Count == 0)
            {
                ShowHint("当前榜单暂无条目");
                return;
            }

            EmptyHintText.Visibility = Visibility.Collapsed;
            _rankCursor = resp.Cursor;

            var cards = new List<UIElement>(validItems.Count);
            foreach (var it in validItems)
            {
                var pos = it.Position > 0 ? it.Position : it.Rank;
                var changeText = FormatRankChange(it.Change);

                if (it.IsActor)
                {
                    cards.Add(BuildActorRankCard(pos, it, changeText));
                }
                else if (!string.IsNullOrEmpty(it.SeriesId))
                {
                    var d = new DramaItem
                    {
                        Id = it.SeriesId,
                        Title = it.Title,
                        CoverUrl = it.CoverUrl,
                        EpisodeCount = it.EpisodeCount
                    };
                    var meta = string.Join(" · ", new[] { it.Score, it.EpisodeCount > 0 ? $"共 {it.EpisodeCount} 集" : "" }
                        .Where(s => !string.IsNullOrWhiteSpace(s)));
                    cards.Add(BuildRankedDramaCard(pos, d, meta, changeText));
                }
            }

            SetCards(cards, append);
            LoadMoreBtn.Visibility = resp.HasMore && !string.IsNullOrEmpty(resp.Cursor) ? Visibility.Visible : Visibility.Collapsed;
            LoadMoreBtn.IsEnabled = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LoadMoreBtn.IsEnabled = true;
            if (!append) ShowHint($"榜单加载失败：{ex.Message}");
        }
    }

    private static string FormatRankChange(RankChangeInfo? change)
    {
        if (change is null) return "";
        return change.Kind switch
        {
            0 => "新上榜",
            1 when change.Places > 0 => $"↑{change.Places}",
            2 when change.Places > 0 => $"↓{change.Places}",
            _ => ""
        };
    }

    // ==================== 3. 演员主页 & 作品集 ====================

    private void OpenActorProfile(string userId, string fallbackName)
    {
        _activeActorUserId = userId;
        _actorWorksCursor = "";
        ActorNameText.Text = fallbackName;
        ActorStatsText.Text = "正在加载...";
        ActorBioText.Text = "";
        ActorAvatarImage.Source = null;
        ActorAvatarInitial.Text = string.IsNullOrEmpty(fallbackName) ? "演" : fallbackName[..1];
        RefreshTabView();
    }

    private async Task LoadActorProfileAsync(string userId, bool appendWorks)
    {
        if (_api is null) return;
        var ct = ResetLoadToken();

        if (!appendWorks)
        {
            ClearCards();
            ShowHint("正在加载演员作品...");
            var profile = await _api.GetPersonProfileAsync(userId, ct);
            if (ct.IsCancellationRequested) return;
            if (profile is not null)
            {
                ActorNameText.Text = profile.Name;
                var stats = new List<string>();
                if (profile.Tags.Count > 0) stats.Add(string.Join("/", profile.Tags));
                if (profile.Followers > 0) stats.Add($"{HgApiClient.FormatCount(profile.Followers)} 粉丝");
                if (profile.Likes > 0) stats.Add($"{HgApiClient.FormatCount(profile.Likes)} 获赞");
                ActorStatsText.Text = string.Join(" · ", stats);
                ActorBioText.Text = profile.Description;
                if (!string.IsNullOrEmpty(profile.Name)) ActorAvatarInitial.Text = profile.Name[..1];

                if (!string.IsNullOrWhiteSpace(profile.AvatarUrl))
                {
                    _ = LoadActorAvatarAsync(userId, profile.AvatarUrl, ct);
                }
            }
        }
        else
        {
            LoadMoreBtn.IsEnabled = false;
        }

        try
        {
            var works = await _api.GetPersonWorksAsync(userId, appendWorks ? _actorWorksCursor : "", ct);
            if (ct.IsCancellationRequested) return;

            if (!appendWorks && (works is null || works.Items.Count == 0))
            {
                ShowHint("暂未查询到该演员的公开短剧作品");
                return;
            }

            EmptyHintText.Visibility = Visibility.Collapsed;
            _actorWorksCursor = works?.Cursor ?? "";
            var cards = (works?.Items ?? []).Select(w =>
            {
                var d = new DramaItem
                {
                    Id = w.SeriesId,
                    Title = w.Title,
                    Description = w.Description,
                    CoverUrl = w.CoverUrl,
                    EpisodeCount = w.EpisodeCount
                };
                var metaParts = new List<string>();
                if (w.EpisodeCount > 0) metaParts.Add($"共 {w.EpisodeCount} 集");
                if (w.Heat > 0) metaParts.Add($"{HgApiClient.FormatCount(w.Heat)} 热度");
                if (w.Tags.Count > 0) metaParts.Add(string.Join(" / ", w.Tags.Take(2)));
                return BuildDramaCard(d, string.Join(" · ", metaParts), resumeMode: false, onRemove: null);
            }).ToList();

            SetCards(cards, appendWorks);
            LoadMoreBtn.Visibility = works is not null && works.HasMore && !string.IsNullOrEmpty(works.Cursor) ? Visibility.Visible : Visibility.Collapsed;
            LoadMoreBtn.IsEnabled = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LoadMoreBtn.IsEnabled = true;
            if (!appendWorks) ShowHint($"加载作品失败：{ex.Message}");
        }
    }

    private async Task LoadActorAvatarAsync(string userId, string url, CancellationToken ct)
    {
        if (_api is null) return;
        var local = await _api.DownloadImageToCacheAsync($"actor_{userId}", url, ct);
        if (ct.IsCancellationRequested || string.IsNullOrEmpty(local)) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_activeActorUserId == userId && Uri.TryCreate(local, UriKind.Absolute, out var uri))
                ActorAvatarImage.Source = new BitmapImage(uri);
        });
    }

    // ==================== 4. 多维片库筛选 ====================

    private async Task LoadFilterViewAsync(bool append)
    {
        if (_api is null) return;
        var ct = ResetLoadToken();

        if (!append)
        {
            _filterCursor = "";
            ClearCards();
            ShowHint("正在加载筛选片库...");
            try
            {
                var genre = _filterSelections.TryGetValue("genre", out var g) ? g : "";
                if (_filterRows.Count == 0 || FilterHeader.Children.Count == 0)
                {
                    _filterRows = await _api.GetFilterPanelAsync(genre, ct);
                    if (ct.IsCancellationRequested || _tab != LibraryTab.Filter) return;
                    RebuildFilterRowsUi();
                }
            }
            catch (OperationCanceledException) { return; }
            catch { }
        }
        else
        {
            LoadMoreBtn.IsEnabled = false;
        }

        try
        {
            var resp = await _api.FilterDramasAsync(_filterSelections, append ? _filterCursor : "", ct);
            if (ct.IsCancellationRequested || _tab != LibraryTab.Filter) return;

            if (!append && resp.Items.Count == 0)
            {
                ShowHint("该组合条件下暂无短剧，试试放宽筛选");
                return;
            }

            EmptyHintText.Visibility = Visibility.Collapsed;
            _filterCursor = resp.Cursor;
            var cards = resp.Items.Select(item =>
                BuildDramaCard(item, item.EpisodeCount > 0 ? $"共 {item.EpisodeCount} 集" : "", resumeMode: false, onRemove: null)).ToList();

            SetCards(cards, append);
            LoadMoreBtn.Visibility = resp.HasMore && !string.IsNullOrEmpty(resp.Cursor) ? Visibility.Visible : Visibility.Collapsed;
            LoadMoreBtn.IsEnabled = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LoadMoreBtn.IsEnabled = true;
            if (!append) ShowHint($"片库加载失败：{ex.Message}");
        }
    }

    private void RebuildFilterRowsUi()
    {
        FilterHeader.Children.Clear();
        var activeBg = (Brush)Application.Current.Resources["CrabappleDeepBrush"];
        var idleBg = (Brush)Application.Current.Resources["Win11ControlFillBrush"];
        var style = (Style)Application.Current.Resources["CinemaPillButtonStyle"];

        // 展示前 4 个核心筛选维度，保持界面清爽紧凑
        foreach (var row in _filterRows.Take(4))
        {
            if (row.Options.Count == 0) continue;
            var rowPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var curVal = _filterSelections.TryGetValue(row.Key, out var sel) ? sel : "";

            // 「全部」重置项
            var rowKey = row.Key;
            var allBtn = new Button
            {
                Content = string.IsNullOrEmpty(row.Name) ? "全部" : row.Name,
                Style = style,
                Background = string.IsNullOrEmpty(curVal) ? activeBg : idleBg
            };
            allBtn.Click += async (_, _) =>
            {
                _filterSelections.Remove(rowKey);
                if (rowKey == "genre") _filterRows = [];
                RebuildFilterRowsUi();
                await LoadFilterViewAsync(append: false);
            };
            rowPanel.Children.Add(allBtn);

            foreach (var opt in row.Options.Take(16))
            {
                var optVal = opt.Value;
                var btn = new Button
                {
                    Content = opt.Name,
                    Style = style,
                    Background = curVal == optVal ? activeBg : idleBg
                };
                btn.Click += async (_, _) =>
                {
                    _filterSelections[rowKey] = optVal;
                    if (rowKey == "genre")
                    {
                        _filterSelections.Clear();
                        _filterSelections["genre"] = optVal;
                        _filterRows = [];
                    }
                    RebuildFilterRowsUi();
                    await LoadFilterViewAsync(append: false);
                };
                rowPanel.Children.Add(btn);
            }

            FilterHeader.Children.Add(new ScrollViewer
            {
                Content = rowPanel,
                HorizontalScrollMode = ScrollMode.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollMode = ScrollMode.Disabled
            });
        }
    }

    // ==================== 5. 上新日历 ====================

    private async Task LoadCalendarAsync(bool append)
    {
        if (_api is null) return;
        var ct = ResetLoadToken();

        if (!append)
        {
            _calendarCursor = "";
            ClearCards();
            ShowHint("正在加载上新日历...");
        }
        else
        {
            LoadMoreBtn.IsEnabled = false;
        }

        try
        {
            var resp = await _api.GetNewReleasesAsync(_calendarDate, append ? _calendarCursor : "", ct);
            if (ct.IsCancellationRequested || _tab != LibraryTab.Calendar) return;

            if (resp is null)
            {
                if (!append) ShowHint("暂未获取到上新日历");
                return;
            }

            if (string.IsNullOrEmpty(_calendarDate) && !string.IsNullOrEmpty(resp.Date))
                _calendarDate = resp.Date;
            if (resp.Dates.Count > 0)
            {
                _calendarDates = resp.Dates;
                BuildCalendarDatesUi();
            }

            if (!append && resp.Items.Count == 0)
            {
                ShowHint("当日暂无上新剧目");
                return;
            }

            EmptyHintText.Visibility = Visibility.Collapsed;
            _calendarCursor = resp.Cursor;

            var cards = resp.Items.Select(nr =>
            {
                var status = nr.Online ? "已上线" : "待上线";
                var cats = nr.Categories.Count > 0 ? string.Join("/", nr.Categories.Take(2)) : "";
                var meta = string.Join(" · ", new[] { status, nr.Heat, nr.Note, cats, nr.EpisodeCount > 0 ? $"共 {nr.EpisodeCount} 集" : "" }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                var d = new DramaItem
                {
                    Id = nr.SeriesId,
                    Title = nr.Title,
                    Description = nr.Description,
                    CoverUrl = nr.CoverUrl,
                    EpisodeCount = nr.EpisodeCount
                };
                return BuildDramaCard(d, meta, resumeMode: false, onRemove: null, clickable: nr.Online);
            }).ToList();

            SetCards(cards, append);
            LoadMoreBtn.Visibility = resp.HasMore && !string.IsNullOrEmpty(resp.Cursor) ? Visibility.Visible : Visibility.Collapsed;
            LoadMoreBtn.IsEnabled = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LoadMoreBtn.IsEnabled = true;
            if (!append) ShowHint($"加载日历失败：{ex.Message}");
        }
    }

    private void BuildCalendarDatesUi()
    {
        CalendarDatesPanel.Children.Clear();
        var today = DateTime.Now.ToString("yyyyMMdd");
        var activeBg = (Brush)Application.Current.Resources["CrabappleDeepBrush"];
        var idleBg = (Brush)Application.Current.Resources["Win11ControlFillBrush"];
        var style = (Style)Application.Current.Resources["CinemaPillButtonStyle"];

        foreach (var dt in _calendarDates)
        {
            var captured = dt;
            var label = dt == today
                ? "今天"
                : (dt.Length == 8 ? $"{dt[4..6]}-{dt[6..8]}" : dt);
            var btn = new Button
            {
                Content = label,
                Style = style,
                Background = _calendarDate == dt ? activeBg : idleBg
            };
            btn.Click += (_, _) =>
            {
                if (_calendarDate == captured) return;
                _calendarDate = captured;
                _calendarCursor = "";
                BuildCalendarDatesUi();
                _ = LoadCalendarAsync(append: false);
            };
            CalendarDatesPanel.Children.Add(btn);
        }
    }

    // ==================== 6. 观看历史 & 收藏夹 ====================

    private void PopulateHistory()
    {
        if (_settings is null) return;
        ResetLoadToken();
        var list = _settings.GetHistoryList();
        if (list.Count == 0)
        {
            ShowHint("还没有观看历史");
            return;
        }

        var cards = new List<UIElement>(list.Count);
        foreach (var (id, p) in list)
        {
            var drama = new DramaItem
            {
                Id = id,
                Title = string.IsNullOrWhiteSpace(p.Title) ? $"剧目 {id}" : p.Title,
                EpisodeCount = p.Total,
                Description = p.Description,
                CoverUrl = p.CoverUrl
            };
            var sub = $"看到第 {p.EpisodeIndex + 1} 集" + (p.Total > 0 ? $" / 共 {p.Total} 集" : "") + " · 点开续播";
            cards.Add(BuildDramaCard(drama, sub, resumeMode: true, onRemove: null));
        }
        SetCards(cards);
    }

    private void PopulateFavorites()
    {
        if (_settings is null) return;
        ResetLoadToken();
        if (_settings.State.Favorites.Count == 0)
        {
            ShowHint("还没有收藏的短剧，播放时点星标即可收藏");
            return;
        }

        var cards = new List<UIElement>(_settings.State.Favorites.Count);
        foreach (var fav in _settings.State.Favorites.ToList())
        {
            var drama = new DramaItem
            {
                Id = fav.Id,
                Title = string.IsNullOrWhiteSpace(fav.Title) ? $"剧目 {fav.Id}" : fav.Title,
                EpisodeCount = fav.Total,
                Description = fav.Description,
                CoverUrl = fav.CoverUrl
            };
            var prog = _settings.GetProgress(fav.Id);
            var sub = prog is not null
                ? $"看到第 {prog.EpisodeIndex + 1} 集 · 点开续播"
                : (fav.Total > 0 ? $"共 {fav.Total} 集 · 点开播放" : "点开播放");

            cards.Add(BuildDramaCard(drama, sub, resumeMode: true, onRemove: () =>
            {
                _settings.ToggleFavorite(drama);
                RefreshTabView();
            }));
        }
        SetCards(cards);
    }

    // ==================== 卡片构建器（Win11 Fluent 风格） ====================

    private UIElement BuildDramaCard(DramaItem drama, string metaLine, bool resumeMode, Action? onRemove, bool clickable = true)
    {
        var cardBg = (Brush)Application.Current.Resources["Win11CardBrush"];
        var cardBorder = (Brush)Application.Current.Resources["Win11CardBorderBrush"];
        var textPrimary = (Brush)Application.Current.Resources["Win11TextPrimaryBrush"];
        var textSecondary = (Brush)Application.Current.Resources["Win11TextSecondaryBrush"];
        var crabappleBrush = (Brush)Application.Current.Resources["CrabappleBrush"];
        var uiMed = (FontFamily)Application.Current.Resources["UiMediumFont"];
        var uiFont = (FontFamily)Application.Current.Resources["UiFont"];

        var cardGrid = new Grid { ColumnSpacing = 12, Padding = new Thickness(10, 10, 12, 10) };
        cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) });
        cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (onRemove is not null)
            cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var coverBox = BuildPosterBox(54, 76, drama, uiMed);
        Grid.SetColumn(coverBox, 0);
        cardGrid.Children.Add(coverBox);

        var info = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = drama.Title,
            FontFamily = uiMed,
            FontSize = 14,
            Foreground = textPrimary,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (!string.IsNullOrWhiteSpace(metaLine))
        {
            info.Children.Add(new TextBlock
            {
                Text = metaLine,
                FontFamily = uiFont,
                FontSize = 12,
                Foreground = resumeMode ? crabappleBrush : textSecondary,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
        if (!string.IsNullOrWhiteSpace(drama.Description))
        {
            info.Children.Add(new TextBlock
            {
                Text = drama.Description,
                FontFamily = uiFont,
                FontSize = 12,
                Foreground = textSecondary,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
        Grid.SetColumn(info, 1);
        cardGrid.Children.Add(info);

        if (onRemove is not null)
        {
            var rmBtn = new Button
            {
                Style = (Style)Application.Current.Resources["CinemaIconButtonStyle"],
                Content = "\uE74D",
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(rmBtn, "取消收藏");
            rmBtn.Click += (_, _) => onRemove();
            Grid.SetColumn(rmBtn, 2);
            cardGrid.Children.Add(rmBtn);
        }

        var btn = new Button
        {
            Content = cardGrid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0),
            Background = cardBg,
            BorderBrush = cardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            IsEnabled = clickable
        };
        if (clickable)
            btn.Click += (_, _) => DramaSelected?.Invoke(drama, true);
        return btn;
    }

    private UIElement BuildRankedDramaCard(int pos, DramaItem drama, string metaLine, string changeText)
    {
        var cardBg = (Brush)Application.Current.Resources["Win11CardBrush"];
        var cardBorder = (Brush)Application.Current.Resources["Win11CardBorderBrush"];
        var textPrimary = (Brush)Application.Current.Resources["Win11TextPrimaryBrush"];
        var textSecondary = (Brush)Application.Current.Resources["Win11TextSecondaryBrush"];
        var uiBold = (FontFamily)Application.Current.Resources["UiBoldFont"];
        var uiMed = (FontFamily)Application.Current.Resources["UiMediumFont"];

        var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(10, 8, 12, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var badge = BuildRankNumberBadge(pos, uiBold);
        Grid.SetColumn(badge, 0);
        grid.Children.Add(badge);

        var poster = BuildPosterBox(46, 64, drama, uiMed);
        Grid.SetColumn(poster, 1);
        grid.Children.Add(poster);

        var info = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = drama.Title,
            FontFamily = uiMed,
            FontSize = 14,
            Foreground = textPrimary,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (!string.IsNullOrWhiteSpace(metaLine))
        {
            info.Children.Add(new TextBlock
            {
                Text = metaLine,
                FontSize = 12,
                Foreground = textSecondary,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
        Grid.SetColumn(info, 2);
        grid.Children.Add(info);

        if (!string.IsNullOrWhiteSpace(changeText))
        {
            var tagColor = changeText.StartsWith('↓')
                ? Windows.UI.Color.FromArgb(0xFF, 0x8E, 0x99, 0xA8)
                : Windows.UI.Color.FromArgb(0xFF, 0xE8, 0x43, 0x6A);
            var tag = new Border
            {
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x22, tagColor.R, tagColor.G, tagColor.B)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = changeText,
                    FontSize = 11,
                    FontFamily = uiMed,
                    Foreground = new SolidColorBrush(tagColor)
                }
            };
            Grid.SetColumn(tag, 3);
            grid.Children.Add(tag);
        }

        var btn = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0),
            Background = cardBg,
            BorderBrush = cardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6)
        };
        btn.Click += (_, _) => DramaSelected?.Invoke(drama, true);
        return btn;
    }

    private UIElement BuildActorRankCard(int pos, RankEntry entry, string changeText)
    {
        var cardBg = (Brush)Application.Current.Resources["Win11CardBrush"];
        var cardBorder = (Brush)Application.Current.Resources["Win11CardBorderBrush"];
        var textPrimary = (Brush)Application.Current.Resources["Win11TextPrimaryBrush"];
        var textSecondary = (Brush)Application.Current.Resources["Win11TextSecondaryBrush"];
        var uiBold = (FontFamily)Application.Current.Resources["UiBoldFont"];
        var uiMed = (FontFamily)Application.Current.Resources["UiMediumFont"];

        var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(12, 10, 12, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var badge = BuildRankNumberBadge(pos, uiBold);
        Grid.SetColumn(badge, 0);
        grid.Children.Add(badge);

        var avatarBorder = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(22),
            Background = (Brush)Application.Current.Resources["ProsceniumBrush"],
            VerticalAlignment = VerticalAlignment.Center
        };
        var avatarGrid = new Grid();
        avatarGrid.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(entry.Actor) ? "演" : entry.Actor[..1],
            FontFamily = uiBold,
            FontSize = 15,
            Foreground = textPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        var avatarImg = new Image { Stretch = Stretch.UniformToFill };
        avatarGrid.Children.Add(avatarImg);
        if (!string.IsNullOrWhiteSpace(entry.AvatarUrl))
        {
            AttachImageAsync(avatarImg, $"actor_{entry.UserId}", entry.AvatarUrl, null);
        }
        avatarBorder.Child = avatarGrid;
        Grid.SetColumn(avatarBorder, 1);
        grid.Children.Add(avatarBorder);

        var info = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = entry.Actor,
            FontFamily = uiMed,
            FontSize = 14,
            Foreground = textPrimary
        });
        var subParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(entry.Score)) subParts.Add(entry.Score);
        if (entry.Details.Count > 0) subParts.Add(string.Join(" · ", entry.Details.Take(2)));
        if (!string.IsNullOrWhiteSpace(entry.Intro)) subParts.Add(entry.Intro);
        info.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", subParts),
            FontSize = 12,
            Foreground = textSecondary,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(info, 2);
        grid.Children.Add(info);

        var arrow = new TextBlock
        {
            Text = string.IsNullOrEmpty(changeText) ? "\uE76C" : changeText,
            FontFamily = string.IsNullOrEmpty(changeText)
                ? (FontFamily)Application.Current.Resources["IconFont"]
                : uiMed,
            FontSize = 12,
            Foreground = textSecondary,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(arrow, 3);
        grid.Children.Add(arrow);

        var btn = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0),
            Background = cardBg,
            BorderBrush = cardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6)
        };
        btn.Click += (_, _) => OpenActorProfile(entry.UserId, entry.Actor);
        return btn;
    }

    private Grid BuildPosterBox(double width, double height, DramaItem drama, FontFamily uiMed)
    {
        var coverBox = new Grid
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(5),
            Background = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(1, 1),
                GradientStops =
                {
                    new GradientStop { Color = ParseColor(drama.FallbackGradientStart), Offset = 0 },
                    new GradientStop { Color = ParseColor(drama.FallbackGradientEnd), Offset = 1 }
                }
            }
        };
        coverBox.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(drama.Title) ? "剧" : drama.Title[..1],
            FontFamily = uiMed,
            FontSize = Math.Max(14, width * 0.34),
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0x75, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        var img = new Image { Stretch = Stretch.UniformToFill };
        coverBox.Children.Add(img);
        if (!string.IsNullOrWhiteSpace(drama.Id))
        {
            AttachImageAsync(img, drama.Id, drama.CoverUrl, drama.Id);
        }
        return coverBox;
    }

    private void AttachImageAsync(Image target, string cacheKey, string? coverUrl, string? seriesIdForFallback)
    {
        if (_api is null) return;
        var cached = _api.TryGetCachedPosterUri(cacheKey);
        if (!string.IsNullOrEmpty(cached) && Uri.TryCreate(cached, UriKind.Absolute, out var cachedUri))
        {
            target.Source = new BitmapImage(cachedUri);
            return;
        }

        var token = _loadCts?.Token ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            var resolved = await _api.ResolvePosterAsync(cacheKey, coverUrl, seriesIdForFallback, token);
            if (string.IsNullOrEmpty(resolved) || token.IsCancellationRequested) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!token.IsCancellationRequested && Uri.TryCreate(resolved, UriKind.Absolute, out var uri))
                    target.Source = new BitmapImage(uri);
            });
        });
    }

    private static Border BuildRankNumberBadge(int pos, FontFamily boldFont)
    {
        var color = pos switch
        {
            1 => Windows.UI.Color.FromArgb(0xFF, 0xE8, 0xA8, 0x38),
            2 => Windows.UI.Color.FromArgb(0xFF, 0xB8, 0xC4, 0xD2),
            3 => Windows.UI.Color.FromArgb(0xFF, 0xC9, 0x7D, 0x4E),
            _ => Windows.UI.Color.FromArgb(0xFF, 0x8F, 0x8F, 0x8F)
        };
        return new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(6),
            Background = pos <= 3
                ? new SolidColorBrush(Windows.UI.Color.FromArgb(0x28, color.R, color.G, color.B))
                : new SolidColorBrush(Colors.Transparent),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new TextBlock
            {
                Text = pos > 0 ? pos.ToString() : "-",
                FontFamily = boldFont,
                FontSize = pos <= 3 ? 14 : 13,
                Foreground = new SolidColorBrush(color),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private void ShowHint(string message)
    {
        EmptyHintText.Text = message;
        EmptyHintText.Visibility = Visibility.Visible;
    }

    private static Windows.UI.Color ParseColor(string hex)
    {
        try
        {
            hex = hex.TrimStart('#');
            var r = Convert.ToByte(hex[0..2], 16);
            var g = Convert.ToByte(hex[2..4], 16);
            var b = Convert.ToByte(hex[4..6], 16);
            return Windows.UI.Color.FromArgb(255, r, g, b);
        }
        catch
        {
            return Colors.DarkSlateGray;
        }
    }

    private async void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_api is null || _tab != LibraryTab.Search) return;
        var text = SearchBox.Text.Trim();
        _suggestCts?.Cancel();
        if (string.IsNullOrEmpty(text))
        {
            SuggestScroller.Visibility = Visibility.Collapsed;
            ClearCards();
            _ = LoadHotDiscoveryAsync();
            return;
        }

        _suggestCts = new CancellationTokenSource();
        var ct = _suggestCts.Token;
        try
        {
            await Task.Delay(220, ct);
            var list = await _api.SuggestAsync(text, ct);
            if (ct.IsCancellationRequested) return;
            SuggestPanel.Children.Clear();
            var pillStyle = (Style)Application.Current.Resources["CinemaPillButtonStyle"];
            foreach (var s in list.Take(8))
            {
                var kw = s.DisplayText;
                if (string.IsNullOrWhiteSpace(kw)) continue;
                var btn = new Button { Content = kw, Style = pillStyle };
                btn.Click += (_, _) =>
                {
                    SearchBox.Text = kw;
                    _ = RunSearchAsync(kw, append: false);
                };
                SuggestPanel.Children.Add(btn);
            }
            SuggestScroller.Visibility = SuggestPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
    }

    private void OnLoadMoreClicked(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_activeActorUserId))
        {
            _ = LoadActorProfileAsync(_activeActorUserId, appendWorks: true);
            return;
        }
        switch (_tab)
        {
            case LibraryTab.Search:
                _ = RunSearchAsync(_lastSearchQuery, append: true);
                break;
            case LibraryTab.Rank:
                _ = LoadRankAsync(append: true);
                break;
            case LibraryTab.Filter:
                _ = LoadFilterViewAsync(append: true);
                break;
            case LibraryTab.Calendar:
                _ = LoadCalendarAsync(append: true);
                break;
        }
    }

    private void OnActorBackToRankClicked(object sender, RoutedEventArgs e)
    {
        _activeActorUserId = null;
        RefreshTabView();
    }

    private void OnBackClicked(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_activeActorUserId))
        {
            _activeActorUserId = null;
            RefreshTabView();
            return;
        }
        CloseRequested?.Invoke();
    }

    private void OnTabSearchClicked(object sender, RoutedEventArgs e) { _activeActorUserId = null; _tab = LibraryTab.Search; RefreshTabView(); }
    private void OnTabRankClicked(object sender, RoutedEventArgs e) { _activeActorUserId = null; _tab = LibraryTab.Rank; RefreshTabView(); }
    private void OnTabFilterClicked(object sender, RoutedEventArgs e) { _activeActorUserId = null; _tab = LibraryTab.Filter; RefreshTabView(); }
    private void OnTabCalendarClicked(object sender, RoutedEventArgs e) { _activeActorUserId = null; _tab = LibraryTab.Calendar; RefreshTabView(); }
    private void OnTabHistoryClicked(object sender, RoutedEventArgs e) { _activeActorUserId = null; _tab = LibraryTab.History; RefreshTabView(); }
    private void OnTabFavoritesClicked(object sender, RoutedEventArgs e) { _activeActorUserId = null; _tab = LibraryTab.Favorites; RefreshTabView(); }
    private void OnSearchSubmitClicked(object sender, RoutedEventArgs e) => _ = RunSearchAsync(SearchBox.Text, append: false);
    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            _ = RunSearchAsync(SearchBox.Text, append: false);
        }
    }
}
