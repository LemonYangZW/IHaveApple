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

public enum LibraryTab { Search, History, Favorites }

public sealed partial class LibraryOverlay : UserControl
{
    private HgApiClient? _api;
    private SettingsStore? _settings;
    private LibraryTab _tab = LibraryTab.Search;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _suggestCts;
    private int _columns = 1;
    private readonly List<UIElement> _currentCards = [];

    public bool IsOpen => RootGrid.Visibility == Visibility.Visible;

    public event Action<DramaItem, bool>? DramaSelected; // (drama, resumeFullSeries)
    public event Action? CloseRequested;

    public LibraryOverlay()
    {
        InitializeComponent();
    }

    public void Bind(HgApiClient api, SettingsStore settings)
    {
        _api = api;
        _settings = settings;
    }

    public void Open(LibraryTab tab)
    {
        _tab = tab;
        RootGrid.Visibility = Visibility.Visible;
        RefreshTabView();
        if (tab == LibraryTab.Search)
        {
            SearchBox.Focus(FocusState.Programmatic);
        }
    }

    public void Close()
    {
        _searchCts?.Cancel();
        _suggestCts?.Cancel();
        RootGrid.Visibility = Visibility.Collapsed;
    }

    public void UpdateLayoutColumns(int columns)
    {
        var c = Math.Clamp(columns, 1, 3);
        if (c == _columns) return;
        _columns = c;
        RelayoutCards();
    }

    private void ClearCards()
    {
        _currentCards.Clear();
        ItemsGrid.Children.Clear();
        ItemsGrid.RowDefinitions.Clear();
        ItemsGrid.ColumnDefinitions.Clear();
    }

    private void SetCards(List<UIElement> cards)
    {
        _currentCards.Clear();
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
        var idleBg = (Brush)Application.Current.Resources["Subtitle08Brush"];

        TabSearchBtn.Background = _tab == LibraryTab.Search ? activeBg : idleBg;
        TabHistoryBtn.Background = _tab == LibraryTab.History ? activeBg : idleBg;
        TabFavoritesBtn.Background = _tab == LibraryTab.Favorites ? activeBg : idleBg;

        SearchHeader.Visibility = _tab == LibraryTab.Search ? Visibility.Visible : Visibility.Collapsed;
        ClearCards();
        EmptyHintText.Visibility = Visibility.Collapsed;

        switch (_tab)
        {
            case LibraryTab.Search:
                BuildRecentChips();
                if (!string.IsNullOrWhiteSpace(SearchBox.Text))
                {
                    HotSearchSection.Visibility = Visibility.Collapsed;
                    _ = RunSearchAsync(SearchBox.Text);
                }
                else
                {
                    SuggestScroller.Visibility = Visibility.Collapsed;
                    ShowHint("输入关键词搜索在线短剧，或点击上方热搜词");
                    _ = LoadHotSearchAsync();
                }
                break;

            case LibraryTab.History:
                PopulateHistory();
                break;

            case LibraryTab.Favorites:
                PopulateFavorites();
                break;
        }
    }

    private void BuildRecentChips()
    {
        RecentChipsPanel.Children.Clear();
        if (_settings is null) return;
        foreach (var term in _settings.State.RecentSearches)
        {
            var captured = term;
            var btn = new Button
            {
                Content = term,
                Style = (Style)Application.Current.Resources["CinemaPillButtonStyle"]
            };
            btn.Click += (_, _) =>
            {
                SearchBox.Text = captured;
                _ = RunSearchAsync(captured);
            };
            RecentChipsPanel.Children.Add(btn);
        }
    }

    private async Task RunSearchAsync(string query)
    {
        var q = query.Trim();
        if (string.IsNullOrEmpty(q) || _api is null || _settings is null) return;

        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var ct = _searchCts.Token;

        _settings.AddSearchTerm(q);
        BuildRecentChips();

        ClearCards();
        ShowHint("正在搜索...");

        try
        {
            var resp = await _api.SearchAsync(q, ct: ct);
            if (ct.IsCancellationRequested) return;
            ClearCards();

            if (resp.Items.Count == 0)
            {
                ShowHint($"没有找到与「{q}」相关的短剧");
                return;
            }

            EmptyHintText.Visibility = Visibility.Collapsed;
            HotSearchSection.Visibility = Visibility.Collapsed;
            SuggestScroller.Visibility = Visibility.Collapsed;
            var cards = new List<UIElement>(resp.Items.Count);
            foreach (var item in resp.Items)
            {
                var subtitle = item.EpisodeCount > 0 ? $"共 {item.EpisodeCount} 集" : "";
                cards.Add(BuildDramaCard(item, subtitle, resumeMode: false, onRemove: null));
            }
            SetCards(cards);

            // 后台批量拉取 JPEG 封面并缓存落盘，完成后无感刷新
            _ = EnrichAndRefreshAsync(resp.Items, resumeMode: false, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ShowHint($"搜索失败：{ex.Message}");
        }
    }

    private void PopulateHistory()
    {
        if (_settings is null) return;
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

    private UIElement BuildDramaCard(DramaItem drama, string metaLine, bool resumeMode, Action? onRemove)
    {
        var wing = (Brush)Application.Current.Resources["WingBrush"];
        var subtitleBrush = (Brush)Application.Current.Resources["SubtitleBrush"];
        var asideBrush = (Brush)Application.Current.Resources["AsideBrush"];
        var crabappleBrush = (Brush)Application.Current.Resources["CrabappleBrush"];
        var uiMed = (FontFamily)Application.Current.Resources["UiMediumFont"];
        var uiFont = (FontFamily)Application.Current.Resources["UiFont"];

        var cardGrid = new Grid
        {
            ColumnSpacing = 12,
            Padding = new Thickness(10)
        };
        cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) });
        cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (onRemove is not null)
            cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 封面缩略图（含渐变占位）
        var coverBox = new Grid
        {
            Width = 54,
            Height = 72,
            CornerRadius = new CornerRadius(6),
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
        var coverSrc = drama.LocalCoverPath ?? drama.CoverUrl;
        if (!string.IsNullOrWhiteSpace(coverSrc) && Uri.TryCreate(coverSrc, UriKind.Absolute, out var uri))
        {
            coverBox.Children.Add(new Image
            {
                Source = new BitmapImage(uri),
                Stretch = Stretch.UniformToFill
            });
        }
        Grid.SetColumn(coverBox, 0);
        cardGrid.Children.Add(coverBox);

        // 文本信息
        var info = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = drama.Title,
            FontFamily = uiMed,
            FontSize = 14,
            Foreground = subtitleBrush,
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
                Foreground = resumeMode ? crabappleBrush : asideBrush
            });
        }
        if (!string.IsNullOrWhiteSpace(drama.Description))
        {
            info.Children.Add(new TextBlock
            {
                Text = drama.Description,
                FontFamily = uiFont,
                FontSize = 12,
                Foreground = asideBrush,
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
            rmBtn.Click += (_, e) =>
            {
                onRemove();
            };
            Grid.SetColumn(rmBtn, 2);
            cardGrid.Children.Add(rmBtn);
        }

        var btn = new Button
        {
            Content = cardGrid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0),
            Background = wing,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(10)
        };
        btn.Click += (_, _) => DramaSelected?.Invoke(drama, resumeMode);
        return btn;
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

    private async Task LoadHotSearchAsync()
    {
        if (_api is null) return;
        var hot = await _api.GetHotSearchAsync();
        if (hot is null || _tab != LibraryTab.Search || !string.IsNullOrWhiteSpace(SearchBox.Text))
            return;

        HotChipsPanel.Children.Clear();
        var items = hot.Guesses.Count > 0
            ? hot.Guesses
            : hot.Boards.SelectMany(b => b.Items).Take(12).ToList();

        if (items.Count == 0)
        {
            HotSearchSection.Visibility = Visibility.Collapsed;
            return;
        }

        foreach (var h in items.Take(12))
        {
            if (string.IsNullOrWhiteSpace(h.Title)) continue;
            var captured = h;
            var btn = new Button
            {
                Content = string.IsNullOrEmpty(h.Tag) ? h.Title : $"{h.Title} · {h.Tag}",
                Style = (Style)Application.Current.Resources["CinemaPillButtonStyle"]
            };
            btn.Click += (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(captured.SeriesId))
                {
                    DramaSelected?.Invoke(new DramaItem
                    {
                        Id = captured.SeriesId,
                        Title = captured.Title,
                        EpisodeCount = captured.EpisodeCount,
                        CoverUrl = captured.CoverUrl
                    }, false);
                }
                else
                {
                    SearchBox.Text = captured.Title;
                    _ = RunSearchAsync(captured.Title);
                }
            };
            HotChipsPanel.Children.Add(btn);
        }
        HotSearchSection.Visibility = HotChipsPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task EnrichAndRefreshAsync(List<DramaItem> items, bool resumeMode, CancellationToken ct)
    {
        if (_api is null) return;
        await _api.EnrichCoversAsync(items, ct);
        if (ct.IsCancellationRequested || !IsOpen) return;

        var cards = new List<UIElement>(items.Count);
        foreach (var item in items)
        {
            var subtitle = item.EpisodeCount > 0 ? $"共 {item.EpisodeCount} 集" : "";
            cards.Add(BuildDramaCard(item, subtitle, resumeMode, onRemove: null));
        }
        SetCards(cards);
    }

    private async void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_api is null || _tab != LibraryTab.Search) return;
        var text = SearchBox.Text.Trim();
        _suggestCts?.Cancel();
        if (string.IsNullOrEmpty(text))
        {
            SuggestScroller.Visibility = Visibility.Collapsed;
            _ = LoadHotSearchAsync();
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
            foreach (var s in list.Take(8))
            {
                var kw = s.DisplayText;
                if (string.IsNullOrWhiteSpace(kw)) continue;
                var btn = new Button
                {
                    Content = kw,
                    Style = (Style)Application.Current.Resources["CinemaPillButtonStyle"]
                };
                btn.Click += (_, _) =>
                {
                    SearchBox.Text = kw;
                    _ = RunSearchAsync(kw);
                };
                SuggestPanel.Children.Add(btn);
            }
            SuggestScroller.Visibility = SuggestPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
    }

    private void OnBackClicked(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
    private void OnTabSearchClicked(object sender, RoutedEventArgs e) { _tab = LibraryTab.Search; RefreshTabView(); }
    private void OnTabHistoryClicked(object sender, RoutedEventArgs e) { _tab = LibraryTab.History; RefreshTabView(); }
    private void OnTabFavoritesClicked(object sender, RoutedEventArgs e) { _tab = LibraryTab.Favorites; RefreshTabView(); }
    private void OnSearchSubmitClicked(object sender, RoutedEventArgs e) => _ = RunSearchAsync(SearchBox.Text);
    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            _ = RunSearchAsync(SearchBox.Text);
        }
    }
}
