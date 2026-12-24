using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using IHaveApple.Models;

namespace IHaveApple.Services;

public readonly record struct CacheStats(long TotalBytes, int CachedEpisodeCount);

/// <summary>
/// 弱网优先 / 零加载感客户端数据层：
/// - 频道、分集表、弹幕、视频全部持久化到统一缓存目录
/// - 0ms 本地直读快路径：已落盘的加密分集直接命中本地解密 .mp4，跳过 /v1/play 往返，断网照常秒开
/// - 后台自适应预载队列：自动跳过已缓存集，网络波动时支持恢复后自动续预载
/// </summary>
public sealed class HgApiClient : IDisposable
{
    public static readonly string[] Channels = ["真人剧", "漫剧", "推荐"];

    private static readonly (string Start, string End)[] CoverPalettes =
    [
        ("#5B2333", "#C2595E"),
        ("#3C2A4D", "#B27BA8"),
        ("#1E2B38", "#4F7A94"),
        ("#4A3420", "#C9965A"),
    ];

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private readonly OhgdProcessHost _host;
    private readonly SettingsStore _settings;
    private readonly ConcurrentDictionary<string, List<EpisodeItem>> _episodeCache = new();
    private readonly ConcurrentDictionary<string, List<DanmakuItem>> _danmakuCache = new();
    private readonly ConcurrentDictionary<string, long> _danmakuTotalCache = new();
    private readonly ConcurrentDictionary<string, List<SeasonItem>> _seasonCache = new();
    private readonly ConcurrentDictionary<string, SeriesDetailResponse> _seriesDetailCache = new();
    private readonly ConcurrentDictionary<string, RecommendResponse> _recommendCache = new();
    private readonly ConcurrentDictionary<string, List<FilterRowItem>> _filterPanelCache = new();
    private readonly ConcurrentDictionary<string, Task<string?>> _inflightPosters = new();
    private readonly SemaphoreSlim _coverSem = new(6, 6);
    private HotSearchResponse? _hotSearchCache;
    private DateTime _hotSearchCachedAt;
    private CancellationTokenSource? _preloadCts;
    private CancellationTokenSource? _batchCacheCts;
    private IReadOnlyList<(string DramaId, int EpisodeIndex)> _lastPreloadTargets = [];
    private string _lastPreloadDef = "";

    public string VideoCacheDir => Path.Combine(_settings.EffectiveCacheRoot, "video");
    public string FeedCacheDir => Path.Combine(_settings.EffectiveCacheRoot, "feeds");
    public string EpisodesCacheDir => Path.Combine(_settings.EffectiveCacheRoot, "episodes");
    public string CoverCacheDir => Path.Combine(_settings.EffectiveCacheRoot, "covers");
    public string DanmakuCacheDir => Path.Combine(_settings.EffectiveCacheRoot, "danmaku");

    public HgApiClient(OhgdProcessHost host, SettingsStore settings)
    {
        _host = host;
        _settings = settings;
        EnsureCacheDirs();
    }

    public void EnsureCacheDirs()
    {
        Directory.CreateDirectory(VideoCacheDir);
        Directory.CreateDirectory(FeedCacheDir);
        Directory.CreateDirectory(EpisodesCacheDir);
        Directory.CreateDirectory(CoverCacheDir);
        Directory.CreateDirectory(DanmakuCacheDir);
    }

    public Task<bool> EnsureReadyAsync(CancellationToken ct = default)
        => _host.EnsureRunningAsync(VideoCacheDir, _settings.Prefs.MaxCacheMB, ct);

    public async Task<FeedResponse?> LoadFeedCacheAsync(string channel)
    {
        var path = Path.Combine(FeedCacheDir, $"{SanitizeFileName(channel)}.json");
        if (!File.Exists(path)) return null;
        try
        {
            await using var fs = File.OpenRead(path);
            var feed = await JsonSerializer.DeserializeAsync(fs, AppJsonContext.Default.FeedResponse);
            if (feed?.Items is not null) DecorateDramas(feed.Items);
            return feed;
        }
        catch
        {
            return null;
        }
    }

    public async Task<FeedResponse> FetchFeedAsync(string channel, string cursor = "", CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        var url = $"{OhgdProcessHost.BaseUrl}/v1/feed?channel={Uri.EscapeDataString(channel)}";
        if (!string.IsNullOrEmpty(cursor))
            url += $"&cursor={Uri.EscapeDataString(cursor)}";

        var feed = await _http.GetFromJsonAsync(url, AppJsonContext.Default.FeedResponse, ct) ?? new FeedResponse { Channel = channel };
        DecorateDramas(feed.Items);

        if (string.IsNullOrEmpty(cursor) && feed.Items.Count > 0)
        {
            _ = SaveFeedCacheAsync(channel, feed);
        }
        return feed;
    }

    public async Task<SearchResponse> SearchAsync(string query, string cursor = "", int pageSize = 20, string filter = "", CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        var url = $"{OhgdProcessHost.BaseUrl}/v1/search?q={Uri.EscapeDataString(query)}&page_size={pageSize}";
        if (!string.IsNullOrEmpty(cursor))
            url += $"&cursor={Uri.EscapeDataString(cursor)}";
        if (!string.IsNullOrEmpty(filter))
            url += $"&filter={Uri.EscapeDataString(filter)}";

        var resp = await _http.GetFromJsonAsync(url, AppJsonContext.Default.SearchResponse, ct) ?? new SearchResponse { Query = query };
        DecorateDramas(resp.Items);
        return resp;
    }

    /// <summary>
    /// 离线优先读取分集表：内存 → 磁盘 cache/episodes/{seriesId}.json（0ms，断网可用）→ 线上刷新。
    /// </summary>
    public async Task<List<EpisodeItem>> GetEpisodesAsync(string seriesId, CancellationToken ct = default)
    {
        if (_episodeCache.TryGetValue(seriesId, out var cached) && cached.Count > 0)
            return cached;

        var diskPath = Path.Combine(EpisodesCacheDir, $"{SanitizeFileName(seriesId)}.json");
        if (File.Exists(diskPath))
        {
            try
            {
                await using var fs = File.OpenRead(diskPath);
                var disk = await JsonSerializer.DeserializeAsync(fs, AppJsonContext.Default.ListEpisodeItem, ct);
                if (disk is { Count: > 0 })
                {
                    _episodeCache[seriesId] = disk;
                    // 若磁盘分集表超过 12 小时，后台静默更新不阻塞秒开
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(diskPath) > TimeSpan.FromHours(12))
                    {
                        _ = Task.Run(async () =>
                        {
                            // 后台静默刷新：失败（断网 / 上游 502）只记一笔，不能变成没人接的任务异常
                            try { await RefreshEpisodesFromNetworkAsync(seriesId, diskPath, CancellationToken.None); }
                            catch (Exception ex) { AppLogger.Warn($"[episodes] 后台刷新分集表失败 {seriesId}: {ex.Message}"); }
                        });
                    }
                    return disk;
                }
            }
            catch { }
        }

        return await RefreshEpisodesFromNetworkAsync(seriesId, diskPath, ct);
    }

    private async Task<List<EpisodeItem>> RefreshEpisodesFromNetworkAsync(string seriesId, string diskPath, CancellationToken ct)
    {
        await EnsureReadyAsync(ct);
        var all = new List<EpisodeItem>();
        var cursor = "";
        for (var page = 0; page < 12; page++)
        {
            var url = $"{OhgdProcessHost.BaseUrl}/v1/episodes/{Uri.EscapeDataString(seriesId)}";
            if (!string.IsNullOrEmpty(cursor))
                url += $"?cursor={Uri.EscapeDataString(cursor)}";

            var resp = await _http.GetFromJsonAsync(url, AppJsonContext.Default.EpisodesResponse, ct);
            if (resp?.Items is null || resp.Items.Count == 0) break;

            all.AddRange(resp.Items);
            if (!resp.HasMore || string.IsNullOrEmpty(resp.Cursor) || all.Count >= 800) break;
            cursor = resp.Cursor;
        }

        all.Sort((a, b) => a.Number.CompareTo(b.Number));
        if (all.Count > 0)
        {
            _episodeCache[seriesId] = all;
            try
            {
                Directory.CreateDirectory(EpisodesCacheDir);
                await File.WriteAllTextAsync(diskPath, JsonSerializer.Serialize(all, AppJsonContext.Default.ListEpisodeItem), ct);
            }
            catch { }
        }
        return all;
    }

    public double GetKnownDuration(string seriesId, int epIndex)
    {
        if (_episodeCache.TryGetValue(seriesId, out var list) && epIndex >= 0 && epIndex < list.Count)
            return list[epIndex].DurationSeconds;
        return 0;
    }

    /// <summary>
    /// 查找本地已完整解密落盘的 MP4（>32KB 且非 .part），实现真正 0ms 零加载秒开。
    /// </summary>
    public (string Path, string Definition)? TryFindLocalCachedMp4(string episodeId, string requestedDefinition, bool strict)
    {
        if (string.IsNullOrEmpty(episodeId) || !Directory.Exists(VideoCacheDir))
            return null;

        // 1) 精确匹配指定清晰度
        if (!string.IsNullOrEmpty(requestedDefinition))
        {
            var exact = Path.Combine(VideoCacheDir, $"{episodeId}_{requestedDefinition}.mp4");
            if (IsCompleteLocalFile(exact))
                return (exact, requestedDefinition);

            // 这一集上游没有请求的那一档、实际落盘的是别的档（ohgd 记在别名文件里）：那就是这一档能拿到的全部
            if (TryReadDefinitionAlias(episodeId, requestedDefinition) is { } aliased)
            {
                var aliasedPath = Path.Combine(VideoCacheDir, $"{episodeId}_{aliased}.mp4");
                if (IsCompleteLocalFile(aliasedPath))
                    return (aliasedPath, aliased);
            }
            if (strict)
                return null;
        }

        // 2) 非 strict：按 1080p → 720p → 任意已缓存清晰度优先秒开
        string[] prefOrder = ["1080p", "720p", "480p"];
        foreach (var def in prefOrder)
        {
            var candidate = Path.Combine(VideoCacheDir, $"{episodeId}_{def}.mp4");
            if (IsCompleteLocalFile(candidate))
                return (candidate, def);
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(VideoCacheDir, $"{episodeId}_*.mp4"))
            {
                if (!IsCompleteLocalFile(file)) continue;
                var stem = Path.GetFileNameWithoutExtension(file);
                var idx = stem.IndexOf('_');
                var def = idx > 0 && idx + 1 < stem.Length ? stem[(idx + 1)..] : "";
                return (file, def);
            }
        }
        catch { }

        return null;
    }

    private static readonly TimeSpan DefinitionAliasTtl = TimeSpan.FromDays(7); // 与 ohgd 的 aliasTTL 保持一致

    /// <summary>
    /// 读取 ohgd 写下的清晰度别名（{episodeId}_{请求档}.alias，内容是实际落盘的档位）。
    /// 文件名片段和内容都只接受字母数字，过期或不合法一律当作没有。
    /// </summary>
    private string? TryReadDefinitionAlias(string episodeId, string requestedDefinition)
    {
        if (!IsSafeCacheToken(episodeId, 64) || !IsSafeCacheToken(requestedDefinition, 16))
            return null;
        try
        {
            var fi = new FileInfo(Path.Combine(VideoCacheDir, $"{episodeId}_{requestedDefinition.ToLowerInvariant()}.alias"));
            if (!fi.Exists || fi.Length > 16 || DateTime.UtcNow - fi.LastWriteTimeUtc > DefinitionAliasTtl)
                return null;
            var target = File.ReadAllText(fi.FullName).Trim();
            if (!IsSafeCacheToken(target, 16) || string.Equals(target, requestedDefinition, StringComparison.OrdinalIgnoreCase))
                return null;
            return target;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSafeCacheToken(string s, int maxLen)
    {
        if (string.IsNullOrEmpty(s) || s.Length > maxLen) return false;
        foreach (var c in s)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-')) return false;
        }
        return true;
    }

    /// <summary>
    /// 把本地缓存文件标记为「刚播过」。ohgd 按修改时间淘汰缓存，而本地秒开是播放器直接读文件、不经过 ohgd，
    /// 不在这里刷新的话，正在追的剧会因为「下载得早」先被清掉。10 分钟内不重复写。
    /// </summary>
    private static void TouchCachedFile(string path)
    {
        try
        {
            var now = DateTime.UtcNow;
            if (now - File.GetLastWriteTimeUtc(path) > TimeSpan.FromMinutes(10))
                File.SetLastWriteTimeUtc(path, now);
        }
        catch { }
    }

    public bool IsEpisodeCachedLocally(string seriesId, int epIndex)
    {
        if (!_episodeCache.TryGetValue(seriesId, out var eps) || epIndex < 0 || epIndex >= eps.Count)
            return false;
        var def = _settings.Prefs.DefinitionParam;
        return TryFindLocalCachedMp4(eps[epIndex].Id, def, strict: !string.IsNullOrEmpty(def)) is not null;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<int>> _cachedIndexSnapshots = new();

    /// <summary>
    /// 上一次扫描得到的已缓存分集集合（没扫过则为空）。纯内存读取，供选集面板打开的瞬间先画上，
    /// 随后用 <see cref="GetCachedEpisodeIndicesAsync"/> 的结果校正。
    /// </summary>
    public HashSet<int> GetCachedEpisodeIndicesSnapshot(string seriesId)
        => _cachedIndexSnapshots.TryGetValue(seriesId, out var snap) ? new HashSet<int>(snap) : [];

    /// <summary>
    /// 返回当前剧本地已缓存的所有分集索引集合（0-based），用于选集面板已缓存标识。
    /// 在线程池上把缓存目录整个列一遍（一次目录枚举，大小随目录项一起拿到），
    /// 而不是在界面线程上对每一集做几次文件探测再开文件读编码：上百集的剧打开选集面板不再卡一下。
    /// 这里只读不删；不可解码的旧缓存仍由真正起播时的检查负责清理。
    /// </summary>
    public Task<HashSet<int>> GetCachedEpisodeIndicesAsync(string seriesId)
    {
        if (!_episodeCache.TryGetValue(seriesId, out var eps) || eps.Count == 0)
            return Task.FromResult(new HashSet<int>());

        var dir = VideoCacheDir;
        return Task.Run(() =>
        {
            var cachedIds = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var info = new DirectoryInfo(dir);
                if (info.Exists)
                {
                    foreach (var file in info.EnumerateFiles("*.mp4"))
                    {
                        if (file.Length <= 32 * 1024) continue;
                        var name = file.Name;
                        var sep = name.IndexOf('_');
                        if (sep > 0) cachedIds.Add(name[..sep]);
                    }
                }
            }
            catch { }

            var set = new HashSet<int>();
            for (var i = 0; i < eps.Count; i++)
            {
                if (cachedIds.Contains(eps[i].Id)) set.Add(i);
            }
            _cachedIndexSnapshots[seriesId] = set;
            return new HashSet<int>(set);
        });
    }

    public async Task<List<SuggestionItem>> SuggestAsync(string prefix, CancellationToken ct = default)
    {
        var q = prefix.Trim();
        if (string.IsNullOrEmpty(q)) return [];
        try
        {
            await EnsureReadyAsync(ct);
            var url = $"{OhgdProcessHost.BaseUrl}/v1/suggest?prefix={Uri.EscapeDataString(q)}";
            return await _http.GetFromJsonAsync(url, AppJsonContext.Default.ListSuggestionItem, ct) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public async Task<HotSearchResponse?> GetHotSearchAsync(CancellationToken ct = default)
    {
        if (_hotSearchCache is not null && DateTime.UtcNow - _hotSearchCachedAt < TimeSpan.FromMinutes(10))
            return _hotSearchCache;
        try
        {
            await EnsureReadyAsync(ct);
            var url = $"{OhgdProcessHost.BaseUrl}/v1/hot-search";
            var resp = await _http.GetFromJsonAsync(url, AppJsonContext.Default.HotSearchResponse, ct);
            if (resp is not null)
            {
                _hotSearchCache = resp;
                _hotSearchCachedAt = DateTime.UtcNow;
            }
            return resp;
        }
        catch
        {
            return _hotSearchCache;
        }
    }

    /// <summary>返回当前剧的高能集索引集合（点赞显著高于中位数的前 10%）与新更集索引集合（0-based）。</summary>
    public (HashSet<int> HotIndices, HashSet<int> NewIndices) GetEpisodeBadges(string seriesId)
    {
        var hot = new HashSet<int>();
        var newly = new HashSet<int>();
        if (!_episodeCache.TryGetValue(seriesId, out var eps) || eps.Count == 0)
            return (hot, newly);

        var diggs = new List<long>(eps.Count);
        for (var i = 0; i < eps.Count; i++)
        {
            if (eps[i].IsNew) newly.Add(i);
            if (eps[i].DiggCount > 0) diggs.Add(eps[i].DiggCount);
        }

        if (diggs.Count >= 4)
        {
            diggs.Sort();
            var median = diggs[diggs.Count / 2];
            var p90 = diggs[(int)Math.Min(diggs.Count - 1, Math.Floor(diggs.Count * 0.88))];
            var threshold = Math.Max(2000L, Math.Max((long)(median * 1.6), p90));
            for (var i = 0; i < eps.Count; i++)
            {
                if (eps[i].DiggCount >= threshold)
                    hot.Add(i);
            }
        }
        return (hot, newly);
    }

    public long GetKnownDanmakuTotal(string seriesId, int epIndex)
    {
        var key = $"{seriesId}_{epIndex}";
        return _danmakuTotalCache.TryGetValue(key, out var total) ? total : 0;
    }

    public async Task<List<SeasonItem>> GetSeasonsAsync(string seriesId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(seriesId)) return [];
        if (_seasonCache.TryGetValue(seriesId, out var cached)) return cached;
        try
        {
            await EnsureReadyAsync(ct);
            var url = $"{OhgdProcessHost.BaseUrl}/v1/seasons/{Uri.EscapeDataString(seriesId)}";
            var album = await _http.GetFromJsonAsync(url, AppJsonContext.Default.AlbumResponse, ct);
            var list = album?.Seasons ?? [];
            _seasonCache[seriesId] = list;
            return list;
        }
        catch
        {
            return [];
        }
    }

    public async Task<SeriesDetailResponse?> GetSeriesDetailAsync(string seriesId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(seriesId)) return null;
        if (_seriesDetailCache.TryGetValue(seriesId, out var cached)) return cached;
        try
        {
            await EnsureReadyAsync(ct);
            var url = $"{OhgdProcessHost.BaseUrl}/v1/series/{Uri.EscapeDataString(seriesId)}";
            var detail = await _http.GetFromJsonAsync(url, AppJsonContext.Default.SeriesDetailResponse, ct);
            if (detail is not null) _seriesDetailCache[seriesId] = detail;
            return detail;
        }
        catch
        {
            return null;
        }
    }

    public async Task<RecommendResponse?> GetRecommendAsync(string seriesId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(seriesId)) return null;
        if (_recommendCache.TryGetValue(seriesId, out var cached)) return cached;
        try
        {
            await EnsureReadyAsync(ct);
            var url = $"{OhgdProcessHost.BaseUrl}/v1/recommend/{Uri.EscapeDataString(seriesId)}";
            var rec = await _http.GetFromJsonAsync(url, AppJsonContext.Default.RecommendResponse, ct);
            if (rec?.Items is not null)
            {
                DecorateDramas(rec.Items);
                _recommendCache[seriesId] = rec;
            }
            return rec;
        }
        catch
        {
            return null;
        }
    }

    public async Task<ShortRankingResponse?> GetShortRankAsync(string content = "", string board = "", string cursor = "", CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        var q = new List<string>();
        if (!string.IsNullOrEmpty(content)) q.Add($"content={Uri.EscapeDataString(content)}");
        if (!string.IsNullOrEmpty(board)) q.Add($"board={Uri.EscapeDataString(board)}");
        if (!string.IsNullOrEmpty(cursor)) q.Add($"cursor={Uri.EscapeDataString(cursor)}");
        var url = $"{OhgdProcessHost.BaseUrl}/v1/rank" + (q.Count > 0 ? "?" + string.Join("&", q) : "");
        return await _http.GetFromJsonAsync(url, AppJsonContext.Default.ShortRankingResponse, ct);
    }

    public async Task<List<FilterRowItem>> GetFilterPanelAsync(string genre = "", CancellationToken ct = default)
    {
        var cacheKey = genre ?? "";
        if (_filterPanelCache.TryGetValue(cacheKey, out var cached)) return cached;
        await EnsureReadyAsync(ct);
        var url = $"{OhgdProcessHost.BaseUrl}/v1/filter/panel";
        if (!string.IsNullOrEmpty(genre)) url += $"?genre={Uri.EscapeDataString(genre)}";
        var rows = await _http.GetFromJsonAsync(url, AppJsonContext.Default.ListFilterRowItem, ct) ?? [];
        if (rows.Count > 0) _filterPanelCache[cacheKey] = rows;
        return rows;
    }

    public async Task<ShortFilterResponse> FilterDramasAsync(IReadOnlyDictionary<string, string> selections, string cursor = "", CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        var q = new List<string>();
        if (selections.Count > 0)
        {
            var sel = string.Join(",", selections.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).Select(kv => $"{kv.Key}:{kv.Value}"));
            if (!string.IsNullOrEmpty(sel)) q.Add($"sel={Uri.EscapeDataString(sel)}");
        }
        if (!string.IsNullOrEmpty(cursor)) q.Add($"cursor={Uri.EscapeDataString(cursor)}");
        var url = $"{OhgdProcessHost.BaseUrl}/v1/filter" + (q.Count > 0 ? "?" + string.Join("&", q) : "");
        var resp = await _http.GetFromJsonAsync(url, AppJsonContext.Default.ShortFilterResponse, ct) ?? new ShortFilterResponse();
        DecorateDramas(resp.Items);
        return resp;
    }

    public async Task<NewReleasePageResponse?> GetNewReleasesAsync(string date = "", string cursor = "", CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        var q = new List<string>();
        if (!string.IsNullOrEmpty(date)) q.Add($"date={Uri.EscapeDataString(date)}");
        if (!string.IsNullOrEmpty(cursor)) q.Add($"cursor={Uri.EscapeDataString(cursor)}");
        var url = $"{OhgdProcessHost.BaseUrl}/v1/new-releases" + (q.Count > 0 ? "?" + string.Join("&", q) : "");
        return await _http.GetFromJsonAsync(url, AppJsonContext.Default.NewReleasePageResponse, ct);
    }

    public async Task<PersonProfile?> GetPersonProfileAsync(string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return null;
        await EnsureReadyAsync(ct);
        var url = $"{OhgdProcessHost.BaseUrl}/v1/person/{Uri.EscapeDataString(userId)}";
        return await _http.GetFromJsonAsync(url, AppJsonContext.Default.PersonProfile, ct);
    }

    public async Task<PersonWorkPageResponse?> GetPersonWorksAsync(string userId, string cursor = "", CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return null;
        await EnsureReadyAsync(ct);
        var url = $"{OhgdProcessHost.BaseUrl}/v1/person/{Uri.EscapeDataString(userId)}/works";
        if (!string.IsNullOrEmpty(cursor)) url += $"?cursor={Uri.EscapeDataString(cursor)}";
        return await _http.GetFromJsonAsync(url, AppJsonContext.Default.PersonWorkPageResponse, ct);
    }

    /// <summary>0ms 同步检查本地已解码的海报缓存路径。</summary>
    public string? TryGetCachedPosterUri(string cacheKey)
    {
        if (string.IsNullOrWhiteSpace(cacheKey)) return null;
        var jpg = Path.Combine(CoverCacheDir, $"{SanitizeFileName(cacheKey)}.jpg");
        if (File.Exists(jpg) && new FileInfo(jpg).Length > 512)
            return new Uri(jpg).AbsoluteUri;
        return null;
    }

    /// <summary>
    /// 高可用海报解析与本地缓存：
    /// 1) 命中本地 cache/covers/{key}.jpg 直接 0ms 返回；
    /// 2) 若缺失 coverUrl 且提供了 seriesId，自动查 /v1/series/{id} 补齐官方海报链接；
    /// 3) 下载后经 CoverImageDecoder 自动把 HEIC 转码为标准 JPEG 并落盘（同 key 并发去重）。
    /// </summary>
    public Task<string?> ResolvePosterAsync(string cacheKey, string? coverUrl, string? seriesIdForFallback = null, CancellationToken ct = default)
    {
        var existing = TryGetCachedPosterUri(cacheKey);
        if (existing is not null)
            return Task.FromResult<string?>(existing);

        return _inflightPosters.GetOrAdd(cacheKey, _ => ResolvePosterCoreAsync(cacheKey, coverUrl, seriesIdForFallback));
    }

    private async Task<string?> ResolvePosterCoreAsync(string cacheKey, string? coverUrl, string? seriesIdForFallback)
    {
        try
        {
            var url = coverUrl?.Trim() ?? "";
            if (string.IsNullOrEmpty(url) && !string.IsNullOrWhiteSpace(seriesIdForFallback))
            {
                var detail = await GetSeriesDetailAsync(seriesIdForFallback);
                if (!string.IsNullOrWhiteSpace(detail?.CoverUrl))
                    url = detail.CoverUrl;
            }
            if (string.IsNullOrEmpty(url)) return null;

            await _coverSem.WaitAsync();
            try
            {
                var target = Path.Combine(CoverCacheDir, $"{SanitizeFileName(cacheKey)}.jpg");
                if (File.Exists(target) && new FileInfo(target).Length > 512)
                    return new Uri(target).AbsoluteUri;

                using var resp = await _http.GetAsync(url);
                if (!resp.IsSuccessStatusCode) return null;
                var bytes = await resp.Content.ReadAsByteArrayAsync();
                if (await CoverImageDecoder.SaveAsDecodableImageAsync(bytes, target, CancellationToken.None))
                    return new Uri(target).AbsoluteUri;
                return null;
            }
            finally
            {
                _coverSem.Release();
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            _inflightPosters.TryRemove(cacheKey, out _);
        }
    }

    public Task<string?> DownloadImageToCacheAsync(string cacheKey, string url, CancellationToken ct = default)
        => ResolvePosterAsync(cacheKey, url, null, ct);

    public static string FormatCount(long count)
    {
        if (count >= 100_000_000) return $"{count / 100_000_000.0:0.0}亿";
        if (count >= 10_000) return $"{count / 10_000.0:0.#}万";
        return count.ToString();
    }

    /// <summary>
    /// 批量拉取并缓存剧集封面（优先读本地 cache/covers/{id}.img，缺失时经 /v1/series-batch 补齐并并发落盘）。
    /// </summary>
    public async Task EnrichCoversAsync(IReadOnlyList<DramaItem> dramas, CancellationToken ct = default)
    {
        if (dramas.Count == 0) return;
        Directory.CreateDirectory(CoverCacheDir);

        var needRefreshIds = new List<string>();
        foreach (var d in dramas)
        {
            var local = Path.Combine(CoverCacheDir, $"{SanitizeFileName(d.Id)}.img");
            if (File.Exists(local) && new FileInfo(local).Length > 1024)
            {
                d.LocalCoverPath = new Uri(local).AbsoluteUri;
                continue;
            }
            if (string.IsNullOrWhiteSpace(d.CoverUrl))
                needRefreshIds.Add(d.Id);
        }

        if (needRefreshIds.Count > 0)
        {
            try
            {
                await EnsureReadyAsync(ct);
                var idsParam = string.Join(",", needRefreshIds.Take(24));
                var url = $"{OhgdProcessHost.BaseUrl}/v1/series-batch?ids={Uri.EscapeDataString(idsParam)}";
                var details = await _http.GetFromJsonAsync(url, AppJsonContext.Default.ListDramaItem, ct);
                if (details is not null)
                {
                    var map = details.Where(x => !string.IsNullOrWhiteSpace(x.CoverUrl))
                                     .GroupBy(x => x.Id)
                                     .ToDictionary(g => g.Key, g => g.First().CoverUrl);
                    foreach (var d in dramas)
                        if (string.IsNullOrWhiteSpace(d.CoverUrl) && map.TryGetValue(d.Id, out var cu))
                            d.CoverUrl = cu;
                }
            }
            catch { }
        }

        var tasks = new List<Task>();
        foreach (var d in dramas)
        {
            if (!string.IsNullOrWhiteSpace(d.LocalCoverPath) || string.IsNullOrWhiteSpace(d.CoverUrl))
                continue;
            var captured = d;
            tasks.Add(Task.Run(async () =>
            {
                await _coverSem.WaitAsync(ct);
                try
                {
                    var local = Path.Combine(CoverCacheDir, $"{SanitizeFileName(captured.Id)}.img");
                    using var resp = await _http.GetAsync(captured.CoverUrl, ct);
                    if (!resp.IsSuccessStatusCode) return;
                    var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                    // 校验标准 JPEG/PNG/WebP 魔数，避免将无法直接解码的 HEIC 误存
                    if (IsStandardWebImage(bytes))
                    {
                        await File.WriteAllBytesAsync(local, bytes, ct);
                        captured.LocalCoverPath = new Uri(local).AbsoluteUri;
                    }
                }
                catch { }
                finally { _coverSem.Release(); }
            }, ct));
        }
        try { await Task.WhenAll(tasks); } catch { }
    }

    private static bool IsStandardWebImage(byte[] b)
    {
        if (b.Length < 12) return false;
        // JPEG (FF D8 FF), PNG (89 50 4E 47), WebP (RIFF....WEBP)
        if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return true;
        if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return true;
        if (b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') return true;
        return false;
    }

    /// <summary>
    /// 离线出行模式：一键后台批量缓存当前剧接下来 count 集（支持断点续传与进度回调）。
    /// </summary>
    public async Task<(int Cached, int Total)> CacheBatchEpisodesAsync(
        string seriesId, int startEpIndex, int count, IProgress<(int Done, int Total)>? progress, CancellationToken externalCt = default)
    {
        _batchCacheCts?.Cancel();
        _batchCacheCts?.Dispose();
        _batchCacheCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var ct = _batchCacheCts.Token;

        var eps = await GetEpisodesAsync(seriesId, ct);
        if (eps.Count == 0) return (0, 0);

        var start = Math.Clamp(startEpIndex, 0, eps.Count - 1);
        var end = Math.Min(eps.Count, start + Math.Max(1, count));
        var total = end - start;
        var done = 0;
        var def = _settings.Prefs.DefinitionParam;

        for (var i = start; i < end; i++)
        {
            ct.ThrowIfCancellationRequested();
            var epId = eps[i].Id;
            if (TryFindLocalCachedMp4(epId, def, strict: false) is null)
            {
                try
                {
                    var prewarmUrl = $"{OhgdProcessHost.BaseUrl}/v1/cache/prewarm/{Uri.EscapeDataString(epId)}";
                    if (!string.IsNullOrEmpty(def)) prewarmUrl += $"?definition={Uri.EscapeDataString(def)}";
                    using var resp = await _http.GetAsync(prewarmUrl, ct);
                    var waitDef = def;
                    var alreadyReady = false;
                    if (resp.IsSuccessStatusCode)
                    {
                        var prewarm = await resp.Content.ReadFromJsonAsync(AppJsonContext.Default.PrewarmResponse, ct);
                        if (prewarm is not null)
                        {
                            if (!string.IsNullOrEmpty(prewarm.Definition)) waitDef = prewarm.Definition;
                            alreadyReady = string.Equals(prewarm.State, "ready", StringComparison.OrdinalIgnoreCase);
                        }
                    }
                    if (!alreadyReady)
                        await WaitForCachedAsync(epId, waitDef, 45, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
            if (TryFindLocalCachedMp4(epId, def, strict: false) is not null)
                done++;
            progress?.Report((done, total));
        }

        return (done, total);
    }

    private static bool IsCompleteLocalFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= 32 * 1024)
                return false;
            if (HasUnplayableMp4Codec(path))
            {
                try { File.Delete(path); } catch { }
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 快速解析本地 MP4 的 moov/stsd 盒，检测常规 libmpv 无法解码的 ByteVC2（bvc2/vvc1/vvi1）轨道，
    /// 以及从未被解密的 encv / enca 轨道，防止命中旧版黑屏缓存文件（单文件 &lt; 0.1ms）。
    /// </summary>
    internal static bool HasUnplayableMp4Codec(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var fileLen = fs.Length;
            if (fileLen < 16) return false;

            Span<byte> hdr = stackalloc byte[16];
            long pos = 0;
            while (pos + 8 <= fileLen)
            {
                fs.Position = pos;
                if (fs.Read(hdr[..8]) < 8) return false;
                long boxSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
                long hdrSize = 8;
                if (boxSize == 1)
                {
                    if (pos + 16 > fileLen || fs.Read(hdr[8..16]) < 8) return false;
                    boxSize = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(hdr[8..16]);
                    hdrSize = 16;
                }
                else if (boxSize == 0)
                {
                    boxSize = fileLen - pos;
                }
                if (boxSize < hdrSize || pos + boxSize > fileLen) return false;

                if (hdr[4] == (byte)'m' && hdr[5] == (byte)'o' && hdr[6] == (byte)'o' && hdr[7] == (byte)'v')
                {
                    var payloadLen = boxSize - hdrSize;
                    if (payloadLen <= 0 || payloadLen > 8 * 1024 * 1024) return false;
                    var moov = new byte[payloadLen];
                    fs.Position = pos + hdrSize;
                    fs.ReadExactly(moov);
                    return MoovHasUnplayableCodec(moov);
                }
                pos += boxSize;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool MoovHasUnplayableCodec(ReadOnlySpan<byte> buf)
    {
        int pos = 0;
        while (pos + 8 <= buf.Length)
        {
            long boxSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(pos, 4));
            int hdrSize = 8;
            if (boxSize == 1)
            {
                if (pos + 16 > buf.Length) return false;
                boxSize = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(buf.Slice(pos + 8, 8));
                hdrSize = 16;
            }
            else if (boxSize == 0)
            {
                boxSize = buf.Length - pos;
            }
            if (boxSize < hdrSize || pos + boxSize > buf.Length) return false;

            var t = buf.Slice(pos + 4, 4);
            var payload = buf.Slice(pos + hdrSize, (int)(boxSize - hdrSize));
            if ((t[0] == 't' && t[1] == 'r' && t[2] == 'a' && t[3] == 'k') ||
                (t[0] == 'm' && t[1] == 'd' && t[2] == 'i' && t[3] == 'a') ||
                (t[0] == 'm' && t[1] == 'i' && t[2] == 'n' && t[3] == 'f') ||
                (t[0] == 's' && t[1] == 't' && t[2] == 'b' && t[3] == 'l'))
            {
                if (MoovHasUnplayableCodec(payload)) return true;
            }
            else if (t[0] == 's' && t[1] == 't' && t[2] == 's' && t[3] == 'd' && payload.Length >= 8)
            {
                if (StsdHasUnplayableCodec(payload[8..])) return true;
            }
            pos += (int)boxSize;
        }
        return false;
    }

    private static bool StsdHasUnplayableCodec(ReadOnlySpan<byte> entries)
    {
        int pos = 0;
        while (pos + 8 <= entries.Length)
        {
            long boxSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(entries.Slice(pos, 4));
            int hdrSize = 8;
            if (boxSize == 1)
            {
                if (pos + 16 > entries.Length) return false;
                boxSize = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(entries.Slice(pos + 8, 8));
                hdrSize = 16;
            }
            else if (boxSize == 0)
            {
                boxSize = entries.Length - pos;
            }
            if (boxSize < hdrSize || pos + boxSize > entries.Length) return false;

            var t = entries.Slice(pos + 4, 4);
            if (IsUnplayableFourCC(t)) return true;

            // 样本入口仍是 encv / enca：这个缓存文件从未被解密（旧版 ohgd 在"同一集只有部分档位加密"时
            // 会把密文原样落盘），播出来没有画面、且会瞬间"播完"跳到下一集。一律判为不可播，删除重拉。
            if (t[0] == 'e' && t[1] == 'n' && t[2] == 'c' && (t[3] == 'v' || t[3] == 'a'))
                return true;
            pos += (int)boxSize;
        }
        return false;
    }

    private static bool IsUnplayableFourCC(ReadOnlySpan<byte> t)
    {
        return (t[0] == 'b' && t[1] == 'v' && t[2] == 'c' && t[3] == '2') ||
               (t[0] == 'v' && t[1] == 'v' && t[2] == 'c' && t[3] == '1') ||
               (t[0] == 'v' && t[1] == 'v' && t[2] == 'i' && t[3] == '1');
    }

    public async Task<PlayResponse> ResolvePlayAsync(string seriesId, int epIndex, string definition = "", bool strict = false, CancellationToken ct = default)
    {
        var episodes = await GetEpisodesAsync(seriesId, ct);
        if (episodes.Count == 0)
            throw new InvalidOperationException("未获取到剧集列表");

        var idx = Math.Clamp(epIndex, 0, episodes.Count - 1);
        var ep = episodes[idx];

        // 0ms 本地已缓存 MP4 直读快路径（跳过网络与 /v1/play，断网亦可秒开任意 Seek）
        var local = TryFindLocalCachedMp4(ep.Id, definition, strict);
        if (local is not null)
        {
            TouchCachedFile(local.Value.Path);
            return new PlayResponse
            {
                EpisodeId = ep.Id,
                SeriesId = seriesId,
                DurationSeconds = ep.DurationSeconds,
                Definition = local.Value.Definition,
                StreamUrl = local.Value.Path,
                Cached = true
            };
        }

        // 未命中本地缓存：走 ohgd 解析并带弱网重试
        await EnsureReadyAsync(ct);
        var url = $"{OhgdProcessHost.BaseUrl}/v1/play/{Uri.EscapeDataString(ep.Id)}";
        var q = new List<string>();
        if (!string.IsNullOrEmpty(definition)) q.Add($"definition={Uri.EscapeDataString(definition)}");
        if (strict) q.Add("strict=1");
        if (q.Count > 0) url += "?" + string.Join("&", q);

        Exception? lastErr = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0) await Task.Delay(500 * attempt, ct);
            try
            {
                var resp = await _http.GetFromJsonAsync(url, AppJsonContext.Default.PlayResponse, ct)
                    ?? throw new InvalidOperationException("取流返回空响应");

                if (resp.DurationSeconds <= 0 && ep.DurationSeconds > 0)
                    resp.DurationSeconds = ep.DurationSeconds;
                return resp;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lastErr = ex;
            }
        }

        // 网络彻底失败时再兜底查一次任意清晰度本地缓存
        var fallback = TryFindLocalCachedMp4(ep.Id, "", strict: false);
        if (fallback is not null)
        {
            TouchCachedFile(fallback.Value.Path);
            return new PlayResponse
            {
                EpisodeId = ep.Id,
                SeriesId = seriesId,
                DurationSeconds = ep.DurationSeconds,
                Definition = fallback.Value.Definition,
                StreamUrl = fallback.Value.Path,
                Cached = true
            };
        }

        throw lastErr ?? new InvalidOperationException("取流失败");
    }

    /// <param name="foreground">
    /// true 表示用户正等着播这一集（续播定位 / 拖进度）：让 ohgd 把它从后台预热队列里提出来立刻下载，
    /// 否则当前集会排在预载的后几集后面。后台预载、批量离线缓存保持默认的 false。
    /// </param>
    public async Task<bool> WaitForCachedAsync(string episodeId, string definition, int timeoutSeconds = 35, CancellationToken ct = default, bool foreground = false)
    {
        var strictCheck = !string.IsNullOrEmpty(definition);
        if (TryFindLocalCachedMp4(episodeId, definition, strict: strictCheck) is not null)
            return true;

        string BuildPrewarmUrl(string def)
        {
            var q = new List<string>();
            if (!string.IsNullOrEmpty(def)) q.Add($"definition={Uri.EscapeDataString(def)}");
            if (foreground) q.Add("priority=1");
            var u = $"{OhgdProcessHost.BaseUrl}/v1/cache/prewarm/{Uri.EscapeDataString(episodeId)}";
            return q.Count > 0 ? $"{u}?{string.Join("&", q)}" : u;
        }

        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        var url = BuildPrewarmUrl(definition);

        var tick = 0;
        var consecutiveErrors = 0;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            // 优先 0ms 检测本地完整落盘文件，一旦 ohgd 完成解密重命名立刻返回
            if (TryFindLocalCachedMp4(episodeId, definition, strict: strictCheck) is not null)
                return true;

            // 每 2 秒向 ohgd 探询一次状态（配合具体 definition 不触发上游重复解析）
            if (tick % 5 == 0)
            {
                try
                {
                    var resp = await _http.GetFromJsonAsync(url, AppJsonContext.Default.PrewarmResponse, ct);
                    consecutiveErrors = 0;
                    if (resp is not null)
                    {
                        if (string.Equals(resp.State, "ready", StringComparison.OrdinalIgnoreCase))
                            return true;
                        if (!string.IsNullOrEmpty(resp.Definition) &&
                            !string.Equals(definition, resp.Definition, StringComparison.OrdinalIgnoreCase))
                        {
                            definition = resp.Definition;
                            strictCheck = true;
                            url = BuildPrewarmUrl(definition);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    if (++consecutiveErrors >= 3)
                        return false;
                }
            }

            tick++;
            await Task.Delay(400, ct);
        }
        return TryFindLocalCachedMp4(episodeId, definition, strict: strictCheck) is not null;
    }

    /// <summary>
    /// 后台顺序预载接下来 N 个节目（自动跳过已缓存集，不抢占当前播放带宽；单集失败不中断后续预载）。
    /// </summary>
    public void SchedulePreload(IReadOnlyList<(string DramaId, int EpisodeIndex)> targets, string definition)
    {
        _lastPreloadTargets = targets;
        _lastPreloadDef = definition;

        _preloadCts?.Cancel();
        _preloadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _preloadCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300, cts.Token);
                if (!await EnsureReadyAsync(cts.Token)) return;

                foreach (var (dramaId, epIdx) in targets)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    try
                    {
                        var eps = await GetEpisodesAsync(dramaId, cts.Token);
                        if (epIdx < 0 || epIdx >= eps.Count) continue;

                        var epId = eps[epIdx].Id;
                        // 已在本地则零开销直接跳过，瞬间推进到下一集
                        if (TryFindLocalCachedMp4(epId, definition, strict: !string.IsNullOrEmpty(definition)) is not null)
                            continue;

                        var prewarmUrl = $"{OhgdProcessHost.BaseUrl}/v1/cache/prewarm/{Uri.EscapeDataString(epId)}";
                        if (!string.IsNullOrEmpty(definition))
                            prewarmUrl += $"?definition={Uri.EscapeDataString(definition)}";

                        using var resp = await _http.GetAsync(prewarmUrl, cts.Token);
                        var waitDef = definition;
                        var alreadyReady = false;
                        if (resp.IsSuccessStatusCode)
                        {
                            try
                            {
                                var prewarm = await resp.Content.ReadFromJsonAsync(AppJsonContext.Default.PrewarmResponse, cts.Token);
                                if (prewarm is not null)
                                {
                                    if (!string.IsNullOrEmpty(prewarm.Definition)) waitDef = prewarm.Definition;
                                    alreadyReady = string.Equals(prewarm.State, "ready", StringComparison.OrdinalIgnoreCase);
                                }
                            }
                            catch (OperationCanceledException) { throw; }
                            catch { }
                        }

                        if (!alreadyReady)
                            await WaitForCachedAsync(epId, waitDef, 45, cts.Token);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        AppLogger.Warn($"[preload] 预载失败 drama={dramaId} ep={epIdx + 1}: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLogger.Warn($"[preload] 预载队列中止: {ex.Message}");
            }
        }, cts.Token);
    }

    /// <summary>网络恢复时自动重启未完成的预载队列。</summary>
    public void ResumePendingPreload()
    {
        if (_lastPreloadTargets.Count > 0)
            SchedulePreload(_lastPreloadTargets, _lastPreloadDef);
    }

    public async Task<List<DanmakuItem>> GetDanmakuAsync(string seriesId, int epIndex, CancellationToken ct = default)
    {
        var key = $"{seriesId}_{epIndex}";
        if (_danmakuCache.TryGetValue(key, out var mem))
            return mem;

        var diskPath = Path.Combine(DanmakuCacheDir, $"{SanitizeFileName(key)}.json");
        if (File.Exists(diskPath))
        {
            try
            {
                await using var fs = File.OpenRead(diskPath);
                var disk = await JsonSerializer.DeserializeAsync(fs, AppJsonContext.Default.ListDanmakuItem, ct);
                if (disk is not null)
                {
                    _danmakuCache[key] = disk;
                    return disk;
                }
            }
            catch { }
        }

        var episodes = await GetEpisodesAsync(seriesId, ct);
        if (epIndex < 0 || epIndex >= episodes.Count) return [];
        var epId = episodes[epIndex].Id;

        var result = new List<DanmakuItem>();
        var cursor = "";
        for (var page = 0; page < 20; page++)
        {
            ct.ThrowIfCancellationRequested();
            var url = $"{OhgdProcessHost.BaseUrl}/v1/danmaku/{Uri.EscapeDataString(seriesId)}/{Uri.EscapeDataString(epId)}";
            url += string.IsNullOrEmpty(cursor) ? "?start_ms=0" : $"?cursor={Uri.EscapeDataString(cursor)}";

            DanmakuPageResponse? resp;
            try
            {
                resp = await _http.GetFromJsonAsync(url, AppJsonContext.Default.DanmakuPageResponse, ct);
            }
            catch
            {
                break;
            }
            if (resp is null) break;
            if (resp.Total > 0)
                _danmakuTotalCache[key] = resp.Total;
            if (resp.Items is not null)
            {
                foreach (var raw in resp.Items)
                {
                    var norm = raw.Normalize();
                    if (!string.IsNullOrWhiteSpace(norm.Text))
                        result.Add(norm);
                }
            }
            if (!resp.HasMore || string.IsNullOrEmpty(resp.Cursor)) break;
            cursor = resp.Cursor;
        }

        result.Sort((a, b) => a.OffsetMs.CompareTo(b.OffsetMs));
        _danmakuCache[key] = result;
        try
        {
            await File.WriteAllTextAsync(diskPath, JsonSerializer.Serialize(result, AppJsonContext.Default.ListDanmakuItem), ct);
        }
        catch { }

        return result;
    }

    public async Task<CacheStats> ComputeCacheStatsAsync(CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            long total = 0;
            var epCount = 0;
            foreach (var dir in new[] { VideoCacheDir, FeedCacheDir, EpisodesCacheDir, CoverCacheDir, DanmakuCacheDir })
            {
                if (!Directory.Exists(dir)) continue;
                var isVideo = string.Equals(dir, VideoCacheDir, StringComparison.OrdinalIgnoreCase);
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    if (ct.IsCancellationRequested) break;
                    try
                    {
                        var len = new FileInfo(file).Length;
                        total += len;
                        if (isVideo && file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) && len > 32 * 1024)
                            epCount++;
                    }
                    catch { }
                }
            }
            return new CacheStats(total, epCount);
        }, ct);
    }

    public async Task ClearCacheAsync(CancellationToken ct = default)
    {
        _preloadCts?.Cancel();
        await Task.Run(() =>
        {
            foreach (var dir in new[] { VideoCacheDir, FeedCacheDir, EpisodesCacheDir, CoverCacheDir, DanmakuCacheDir })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }, ct);
        _episodeCache.Clear();
        _danmakuCache.Clear();
    }

    public async Task SwitchCacheDirAsync(string newRoot, CancellationToken ct = default)
    {
        _settings.Prefs.CacheDir = newRoot;
        _settings.Save();
        EnsureCacheDirs();
        await _host.RestartAsync(VideoCacheDir, _settings.Prefs.MaxCacheMB, ct);
    }

    public async Task ApplyCacheLimitAsync(CancellationToken ct = default)
    {
        await _host.RestartAsync(VideoCacheDir, _settings.Prefs.MaxCacheMB, ct);
    }

    public async Task ResetDeviceAsync(CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        using var resp = await _http.PostAsync($"{OhgdProcessHost.BaseUrl}/v1/device/reset", null, ct);
        resp.EnsureSuccessStatusCode();
    }

    public static string FormatBytes(long bytes)
    {
        double val = Math.Max(0, bytes);
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var i = 0;
        while (val >= 1024 && i < units.Length - 1)
        {
            val /= 1024;
            i++;
        }
        return i == 0 ? $"{val:0} {units[i]}" : $"{val:0.0} {units[i]}";
    }

    private async Task SaveFeedCacheAsync(string channel, FeedResponse feed)
    {
        try
        {
            Directory.CreateDirectory(FeedCacheDir);
            var path = Path.Combine(FeedCacheDir, $"{SanitizeFileName(channel)}.json");
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(feed, AppJsonContext.Default.FeedResponse));
        }
        catch { }
    }

    private static void DecorateDramas(IEnumerable<DramaItem> items)
    {
        foreach (var item in items)
        {
            var hash = Math.Abs(item.Id.GetHashCode(StringComparison.Ordinal));
            var pair = CoverPalettes[hash % CoverPalettes.Length];
            item.FallbackGradientStart = pair.Start;
            item.FallbackGradientEnd = pair.End;
        }
    }

    private static string SanitizeFileName(string raw)
    {
        foreach (var ch in Path.GetInvalidFileNameChars())
            raw = raw.Replace(ch, '_');
        return raw;
    }

    public void Dispose()
    {
        _preloadCts?.Cancel();
        _preloadCts?.Dispose();
        _batchCacheCts?.Cancel();
        _batchCacheCts?.Dispose();
        _coverSem.Dispose();
        _http.Dispose();
    }
}
