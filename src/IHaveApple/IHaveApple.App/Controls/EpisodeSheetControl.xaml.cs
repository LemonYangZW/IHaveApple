using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace IHaveApple.Controls;

public sealed partial class EpisodeSheetControl : UserControl
{
    private const int PageSize = 30;
    private int _columns = 6;

    private int _totalEpisodes;
    private int _currentEpisode;
    private int _currentPage;
    private double _progressFraction;
    private Border? _activeProgressBar;
    private HashSet<int> _cachedIndices = [];
    private HashSet<int> _hotIndices = [];
    private HashSet<int> _newIndices = [];

    public bool IsOpen => RootGrid.Visibility == Visibility.Visible;

    public event Action<int>? EpisodePicked;
    public event Action? BatchCacheRequested;
    public event Action? CloseRequested;

    public EpisodeSheetControl()
    {
        InitializeComponent();
    }

    public void Open(
        int totalEpisodes,
        int currentEpisode,
        double progressFraction,
        HashSet<int>? cachedIndices = null,
        HashSet<int>? hotIndices = null,
        HashSet<int>? newIndices = null)
    {
        _totalEpisodes = Math.Max(0, totalEpisodes);
        _currentEpisode = Math.Clamp(currentEpisode, 0, Math.Max(0, _totalEpisodes - 1));
        _progressFraction = Math.Clamp(progressFraction, 0, 1);
        _currentPage = _currentEpisode / PageSize;
        _cachedIndices = cachedIndices ?? [];
        _hotIndices = hotIndices ?? [];
        _newIndices = newIndices ?? [];

        TotalText.Text = _totalEpisodes > 0 ? $"共 {_totalEpisodes} 集" : "";
        RootGrid.Visibility = Visibility.Visible;
        RebuildTabs();
        RebuildGrid();
    }

    public void UpdateCachedIndices(HashSet<int> cachedIndices)
    {
        _cachedIndices = cachedIndices;
        if (IsOpen) RebuildGrid();
    }

    public void SetBatchCacheStatus(string? text, bool busy)
    {
        BatchCacheBtn.Content = string.IsNullOrEmpty(text) ? "缓存后 20 集" : text;
        BatchCacheBtn.IsEnabled = !busy;
    }

    public void Close()
    {
        RootGrid.Visibility = Visibility.Collapsed;
    }

    public void UpdateLayoutMetrics(int columns, double maxHeight, double maxWidth)
    {
        var clampedCols = Math.Clamp(columns, 4, 10);
        RootGrid.MaxWidth = maxWidth;
        GridScroller.MaxHeight = Math.Max(84, maxHeight - 104);
        if (clampedCols != _columns)
        {
            _columns = clampedCols;
            if (IsOpen) RebuildGrid();
        }
    }

    public void UpdateActiveEpisode(int currentEpisode, double progressFraction)
    {
        var page = Math.Max(0, currentEpisode) / PageSize;
        _currentEpisode = currentEpisode;
        _progressFraction = Math.Clamp(progressFraction, 0, 1);

        if (!IsOpen) return;

        if (page != _currentPage)
        {
            _currentPage = page;
            RebuildTabs();
            RebuildGrid();
        }
        else
        {
            RebuildGrid();
        }
    }

    public void UpdateLiveProgress(double fraction)
    {
        _progressFraction = Math.Clamp(fraction, 0, 1);
        if (_activeProgressBar is not null && _activeProgressBar.Parent is Grid parent && parent.ActualWidth > 0)
        {
            _activeProgressBar.Width = parent.ActualWidth * _progressFraction;
        }
    }

    private void RebuildTabs()
    {
        PageTabsPanel.Children.Clear();
        if (_totalEpisodes <= PageSize)
        {
            PageScroller.Visibility = Visibility.Collapsed;
            return;
        }
        PageScroller.Visibility = Visibility.Visible;

        var pageCount = (_totalEpisodes + PageSize - 1) / PageSize;
        var activeBg = (Brush)Application.Current.Resources["CrabappleDeepBrush"];
        var idleBg = (Brush)Application.Current.Resources["Subtitle08Brush"];
        var subtitleBrush = (Brush)Application.Current.Resources["SubtitleBrush"];
        var asideBrush = (Brush)Application.Current.Resources["AsideBrush"];
        var uiMedium = (FontFamily)Application.Current.Resources["UiMediumFont"];

        for (var p = 0; p < pageCount; p++)
        {
            var start = p * PageSize + 1;
            var end = Math.Min(_totalEpisodes, (p + 1) * PageSize);
            var pageIdx = p;
            var isCurrent = p == _currentPage;

            var btn = new Button
            {
                Content = $"{start}-{end}",
                Height = 28,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(0),
                Background = isCurrent ? activeBg : idleBg,
                Foreground = isCurrent ? subtitleBrush : asideBrush,
                FontFamily = uiMedium,
                FontSize = 12
            };
            btn.Click += (_, _) =>
            {
                _currentPage = pageIdx;
                RebuildTabs();
                RebuildGrid();
            };
            PageTabsPanel.Children.Add(btn);
        }
    }

    private void RebuildGrid()
    {
        EpisodeGridPanel.Children.Clear();
        EpisodeGridPanel.RowDefinitions.Clear();
        EpisodeGridPanel.ColumnDefinitions.Clear();
        _activeProgressBar = null;

        if (_totalEpisodes <= 0) return;

        for (var c = 0; c < _columns; c++)
            EpisodeGridPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var start = _currentPage * PageSize;
        var count = Math.Min(PageSize, _totalEpisodes - start);
        var rows = (count + _columns - 1) / _columns;
        for (var r = 0; r < rows; r++)
            EpisodeGridPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40) });

        var displayFont = (FontFamily)Application.Current.Resources["DisplayFont"];
        var crabapple = (Brush)Application.Current.Resources["CrabappleBrush"];
        var cellBg = (Brush)Application.Current.Resources["Subtitle08Brush"];
        var subtitle = (Brush)Application.Current.Resources["SubtitleBrush"];
        var aside = (Brush)Application.Current.Resources["AsideBrush"];
        var white25 = (Brush)Application.Current.Resources["Subtitle25Brush"];

        for (var i = 0; i < count; i++)
        {
            var epIdx = start + i;
            var isCurrent = epIdx == _currentEpisode;
            var isWatched = epIdx < _currentEpisode;

            var cellGrid = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };

            var numText = new TextBlock
            {
                Text = (epIdx + 1).ToString(),
                FontFamily = displayFont,
                FontSize = 18,
                Foreground = isCurrent ? subtitle : (isWatched ? aside : subtitle),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            cellGrid.Children.Add(numText);

            // 高能集（点赞前 10%）或新更集微型角标
            if (!isCurrent && (_newIndices.Contains(epIdx) || _hotIndices.Contains(epIdx)))
            {
                var isNew = _newIndices.Contains(epIdx);
                var badgeColor = isNew
                    ? Windows.UI.Color.FromArgb(0xFF, 0x3D, 0xC9, 0x8A)
                    : Windows.UI.Color.FromArgb(0xFF, 0xF0, 0xA8, 0x3E);
                cellGrid.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x30, badgeColor.R, badgeColor.G, badgeColor.B)),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(3, 0, 3, 0),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(3, 3, 0, 0),
                    Child = new TextBlock
                    {
                        Text = isNew ? "新" : "热",
                        FontSize = 9,
                        Foreground = new SolidColorBrush(badgeColor)
                    }
                });
            }

            // 本地已缓存小圆点（离线/弱网下可一眼辨别 0ms 秒开分集）
            if (_cachedIndices.Contains(epIdx) && !isCurrent)
            {
                cellGrid.Children.Add(new Border
                {
                    Width = 5,
                    Height = 5,
                    CornerRadius = new CornerRadius(2.5),
                    Background = crabapple,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 5, 5, 0)
                });
            }

            if (isCurrent)
            {
                var track = new Grid
                {
                    Height = 3,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Background = white25
                };
                var fill = new Border
                {
                    Height = 3,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Background = new SolidColorBrush(Colors.White),
                    Width = 0
                };
                track.SizeChanged += (_, args) => fill.Width = args.NewSize.Width * _progressFraction;
                track.Children.Add(fill);
                cellGrid.Children.Add(track);
                _activeProgressBar = fill;
            }

            var btn = new Button
            {
                Content = cellGrid,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Background = isCurrent ? crabapple : cellBg
            };
            var captured = epIdx;
            btn.Click += (_, _) => EpisodePicked?.Invoke(captured);

            Grid.SetRow(btn, i / _columns);
            Grid.SetColumn(btn, i % _columns);
            EpisodeGridPanel.Children.Add(btn);
        }
    }

    private void OnBatchCacheClicked(object sender, RoutedEventArgs e) => BatchCacheRequested?.Invoke();
    private void OnCloseClicked(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
