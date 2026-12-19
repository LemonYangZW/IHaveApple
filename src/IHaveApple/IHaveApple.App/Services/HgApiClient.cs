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
    private CancellationTokenSource? _preloadCts;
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

    public async Task<SearchResponse> SearchAsync(string query, string cursor = "", int pageSize = 20, CancellationToken ct = default)
    {
        await EnsureReadyAsync(ct);
        var url = $"{OhgdProcessHost.BaseUrl}/v1/search?q={Uri.EscapeDataString(query)}&page_size={pageSize}";
        if (!string.IsNullOrEmpty(cursor))
            url += $"&cursor={Uri.EscapeDataString(cursor)}";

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
                        _ = Task.Run(() => RefreshEpisodesFromNetworkAsync(seriesId, diskPath, CancellationToken.None));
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

    public bool IsEpisodeCachedLocally(string seriesId, int epIndex)
    {
        if (!_episodeCache.TryGetValue(seriesId, out var eps) || epIndex < 0 || epIndex >= eps.Count)
            return false;
        return TryFindLocalCachedMp4(eps[epIndex].Id, _settings.Prefs.DefinitionParam, strict: false) is not null;
    }

    private static bool IsCompleteLocalFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists && fi.Length > 32 * 1024;
        }
        catch
        {
            return false;
        }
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

    public async Task<bool> WaitForCachedAsync(string episodeId, string definition, int timeoutSeconds = 35, CancellationToken ct = default)
    {
        if (TryFindLocalCachedMp4(episodeId, definition, strict: false) is not null)
            return true;

        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        var url = $"{OhgdProcessHost.BaseUrl}/v1/cache/prewarm/{Uri.EscapeDataString(episodeId)}";
        if (!string.IsNullOrEmpty(definition))
            url += $"?definition={Uri.EscapeDataString(definition)}";

        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            try
            {
                var resp = await _http.GetFromJsonAsync(url, AppJsonContext.Default.PrewarmResponse, ct);
                if (resp is not null && string.Equals(resp.State, "ready", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch
            {
                return false;
            }
            await Task.Delay(700, ct);
        }
        return false;
    }

    /// <summary>
    /// 后台顺序预载接下来 N 个节目（自动跳过已缓存集，不抢占当前播放带宽）。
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
                foreach (var (dramaId, epIdx) in targets)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    var eps = await GetEpisodesAsync(dramaId, cts.Token);
                    if (epIdx < 0 || epIdx >= eps.Count) continue;

                    var epId = eps[epIdx].Id;
                    // 已在本地则零开销直接跳过，瞬间推进到下一集
                    if (TryFindLocalCachedMp4(epId, definition, strict: !string.IsNullOrEmpty(definition)) is not null)
                        continue;

                    var prewarmUrl = $"{OhgdProcessHost.BaseUrl}/v1/cache/prewarm/{Uri.EscapeDataString(epId)}";
                    if (!string.IsNullOrEmpty(definition))
                        prewarmUrl += $"?definition={Uri.EscapeDataString(definition)}";

                    await _http.GetAsync(prewarmUrl, cts.Token);
                    await WaitForCachedAsync(epId, definition, 30, cts.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Debug.WriteLine($"[preload] 预载暂停: {ex.Message}");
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
        _http.Dispose();
    }
}
