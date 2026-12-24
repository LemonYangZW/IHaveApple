using System.Text.Json;
using IHaveApple.Models;
using Microsoft.Win32;

namespace IHaveApple.Services;

public sealed class AppPreferences
{
    public bool PauseOnMinimize { get; set; } = true;
    public bool AutoNext { get; set; } = true;
    public bool TitleCard { get; set; } = true;
    public bool Danmaku { get; set; } = true;
    public double DanmakuOpacity { get; set; } = 0.84;        // 0.35 ~ 1.0
    public string DanmakuDensity { get; set; } = "normal";    // low | normal | high
    public string DanmakuArea { get; set; } = "top";          // top | half
    public bool DanmakuFilterEmojiTags { get; set; } = false; // 过滤 [捂脸] 等文本表情
    public bool KeepAwake { get; set; } = true;
    public string Quality { get; set; } = "自动";
    public string VideoPreset { get; set; } = "cinema"; // cinema | ultra | eco
    public double Speed { get; set; } = 1.0;
    public double Volume { get; set; } = 0.8;
    public bool FitWindow { get; set; } = true;
    public bool AlwaysOnTop { get; set; } = false;
    public string CloseAction { get; set; } = "quit"; // quit | tray
    public string WheelAction { get; set; } = "episode"; // episode | volume
    public int ControlsIdleMs { get; set; } = 2500;
    public int PrefetchLeadSeconds { get; set; } = 20;
    public int PreloadCount { get; set; } = 5;          // 后台无缝预载集数（3 / 5 / 8）
    public int MaxCacheMB { get; set; } = 2048;         // 视频本地缓存上限（MB）
    public bool AutoCheckUpdate { get; set; } = true;
    public string UpdateChannel { get; set; } = "official"; // official | ghfast
    public string Channel { get; set; } = "推荐";
    public string CacheDir { get; set; } = "";
    public string BossKey { get; set; } = "Alt+`";
    public Dictionary<string, string> Shortcuts { get; set; } = new();

    // 记忆上次摆放的窗口位置与尺寸（物理像素，跨屏拔屏时自动钳位回工作区）
    public int? WindowX { get; set; }
    public int? WindowY { get; set; }
    public int? WindowW { get; set; }
    public int? WindowH { get; set; }

    public string DefinitionParam => Quality == "自动" ? "" : Quality.ToLowerInvariant();
}

public sealed class PersistedState
{
    public AppPreferences Prefs { get; set; } = new();
    public Dictionary<string, WatchProgress> Progress { get; set; } = new();
    public List<FavoriteEntry> Favorites { get; set; } = [];
    public List<string> RecentSearches { get; set; } = [];
}

/// <summary>
/// 强类型本地配置与观影记录存储：
/// - 源生成 JSON 序列化 + .bak 双备份原子写入（断电不损）
/// - Save() 只在调用线程做内存快照，磁盘写入在后台合并执行；退出前由 Flush() 同步落盘
/// - 脏检查跳过无变化写盘（减少 SSD I/O）
/// - 首次启动自动从旧版 Qt (v0.1.x) Windows 注册表无损迁移观看历史、收藏夹与搜索词
/// </summary>
public sealed class SettingsStore
{
    public const int MaxHistory = 300;
    public const int MaxSearches = 10;

    public static readonly IReadOnlyDictionary<string, string> DefaultShortcuts = new Dictionary<string, string>
    {
        ["playPause"] = "Space",
        ["seekBack"] = "Left",
        ["seekForward"] = "Right",
        ["prevEpisode"] = "Up",
        ["nextEpisode"] = "Down",
        ["episodes"] = "E",
        ["fullscreen"] = "F",
        ["mute"] = "M",
        ["favorite"] = "S",
        ["danmaku"] = "D",
        ["speedDown"] = "[",
        ["speedUp"] = "]"
    };

    private readonly string _filePath;
    private readonly string _backupPath;
    private readonly bool _allowLegacyMigration;
    private readonly object _gate = new();

    // 写盘串行锁。加锁顺序固定为 _gate -> _ioGate，后台写线程只拿 _ioGate。
    private readonly object _ioGate = new();
    // 最新一份待写盘的快照；后写覆盖先写，所以连续多次 Save 只落最后一份
    private string? _pendingJson;
    private int _writerScheduled;
    private const int WriteCoalesceMs = 200;

    public PersistedState State { get; private set; } = new();
    public AppPreferences Prefs => State.Prefs;

    public SettingsStore(string? customPath = null)
    {
        _filePath = customPath ?? GetDefaultSettingsPath();
        _backupPath = _filePath + ".bak";
        _allowLegacyMigration = customPath is null;
        Load();
        // 兜底：不经过窗口关闭流程的退出（托盘退出、更新重启）也要把最后一份快照写下去
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
    }

    public static string GetDefaultSettingsPath()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(baseDir, "IHaveApple", "settings.json");
    }

    public static string GetDefaultCacheRoot()
    {
        var env = Environment.GetEnvironmentVariable("IHAVEAPPLE_CACHE");
        if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(baseDir, "IHaveApple", "cache");
    }

    public string EffectiveCacheRoot =>
        !string.IsNullOrWhiteSpace(Prefs.CacheDir) ? Path.GetFullPath(Prefs.CacheDir) : GetDefaultCacheRoot();

    public string GetShortcut(string action)
    {
        if (Prefs.Shortcuts.TryGetValue(action, out var custom) && !string.IsNullOrWhiteSpace(custom))
            return custom;
        return DefaultShortcuts.TryGetValue(action, out var def) ? def : "";
    }

    public void SetShortcut(string action, string keyName)
    {
        lock (_gate)
        {
            if (DefaultShortcuts.TryGetValue(action, out var def) &&
                string.Equals(def, keyName, StringComparison.OrdinalIgnoreCase))
            {
                Prefs.Shortcuts.Remove(action);
            }
            else
            {
                Prefs.Shortcuts[action] = keyName;
            }
        }
        Save();
    }

    public void ResetShortcuts()
    {
        lock (_gate)
        {
            Prefs.Shortcuts.Clear();
        }
        Save();
    }

    public void Load()
    {
        lock (_gate)
        {
            if (TryReadState(_filePath, out var primary))
            {
                State = primary;
                return;
            }
            if (TryReadState(_backupPath, out var backup))
            {
                State = backup;
                return;
            }

            State = new PersistedState();
            if (_allowLegacyMigration && TryMigrateLegacyQtRegistryLocked())
            {
                SaveLocked();
            }
        }
    }

    /// <summary>
    /// 从旧版 v0.1.x (Qt6 QSettings) 注册表 HKCU\Software\IHaveApple\IHaveApple\records 无损迁移历史/收藏/搜索词。
    /// </summary>
    private bool TryMigrateLegacyQtRegistryLocked()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\IHaveApple\IHaveApple\records");
            if (key is null) return false;
            var progJson = key.GetValue("progressJson") as string;
            var favJson = key.GetValue("favoritesJson") as string;
            var searchJson = key.GetValue("searchesJson") as string;
            return ImportLegacyQtRecordsJsonLocked(progJson, favJson, searchJson);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>解析旧版 Qt JSON 记录（可独立单元测试）。</summary>
    public bool ImportLegacyQtRecordsJson(string? progressJson, string? favoritesJson, string? searchesJson)
    {
        bool migrated;
        lock (_gate)
        {
            migrated = ImportLegacyQtRecordsJsonLocked(progressJson, favoritesJson, searchesJson);
        }
        if (migrated) Save();
        return migrated;
    }

    private bool ImportLegacyQtRecordsJsonLocked(string? progressJson, string? favoritesJson, string? searchesJson)
    {
        var importedAny = false;

        if (!string.IsNullOrWhiteSpace(progressJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(progressJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                        var v = prop.Value;
                        var ep = v.TryGetProperty("ep", out var eEl) && eEl.TryGetInt32(out var ei) ? ei : 0;
                        var pos = v.TryGetProperty("pos", out var pEl) && pEl.TryGetDouble(out var pd) ? pd : 0;
                        var dur = v.TryGetProperty("dur", out var dEl) && dEl.TryGetDouble(out var dd) ? dd : 0;
                        var at = v.TryGetProperty("at", out var aEl) && aEl.TryGetInt64(out var al) ? al : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        if (at > 1_000_000_000_000L) at /= 1000; // JS Date.now() 毫秒转秒
                        var title = v.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                        var total = v.TryGetProperty("total", out var totEl) && totEl.TryGetInt32(out var ti) ? ti : 0;
                        var desc = v.TryGetProperty("desc", out var dsEl) ? dsEl.GetString() ?? "" : "";
                        var listed = v.TryGetProperty("listed", out var lEl) && lEl.ValueKind == JsonValueKind.True;

                        State.Progress[prop.Name] = new WatchProgress
                        {
                            EpisodeIndex = Math.Max(0, ep),
                            Position = Math.Max(0, pos),
                            Duration = Math.Max(0, dur),
                            UpdatedAt = at,
                            Title = title,
                            Total = total,
                            Description = desc,
                            Listed = listed
                        };
                        importedAny = true;
                    }
                }
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(favoritesJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(favoritesJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.Object) continue;
                        var id = el.TryGetProperty("id", out var iEl) ? iEl.GetString() ?? "" : "";
                        if (string.IsNullOrWhiteSpace(id) || State.Favorites.Any(f => f.Id == id)) continue;
                        var at = el.TryGetProperty("at", out var aEl) && aEl.TryGetInt64(out var al) ? al : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        if (at > 1_000_000_000_000L) at /= 1000;
                        State.Favorites.Add(new FavoriteEntry
                        {
                            Id = id,
                            AddedAt = at,
                            Title = el.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "",
                            Total = el.TryGetProperty("total", out var totEl) && totEl.TryGetInt32(out var ti) ? ti : 0,
                            Description = el.TryGetProperty("desc", out var dsEl) ? dsEl.GetString() ?? "" : ""
                        });
                        importedAny = true;
                    }
                }
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(searchesJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(searchesJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        var s = el.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(s) && !State.RecentSearches.Contains(s, StringComparer.OrdinalIgnoreCase))
                        {
                            State.RecentSearches.Add(s);
                            importedAny = true;
                        }
                    }
                    if (State.RecentSearches.Count > MaxSearches)
                        State.RecentSearches.RemoveRange(MaxSearches, State.RecentSearches.Count - MaxSearches);
                }
            }
            catch { }
        }

        return importedAny;
    }

    private static bool TryReadState(string path, out PersistedState state)
    {
        state = new PersistedState();
        if (!File.Exists(path)) return false;
        try
        {
            var json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize(json, AppJsonContext.Default.PersistedState);
            if (parsed is null) return false;
            parsed.Prefs ??= new AppPreferences();
            parsed.Prefs.Shortcuts ??= new Dictionary<string, string>();
            parsed.Progress ??= new Dictionary<string, WatchProgress>();
            parsed.Favorites ??= [];
            parsed.RecentSearches ??= [];
            state = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 保存当前状态。调用线程（通常是界面线程）只做一次内存序列化，
    /// 写临时文件 / 备份 / 改名这三步磁盘操作放到后台，并把短时间内的多次保存合并成一次。
    /// 需要"现在就落盘"的场合（退出前）调用 <see cref="Flush"/>。
    /// </summary>
    public void Save()
    {
        string json;
        lock (_gate)
        {
            json = JsonSerializer.Serialize(State, AppJsonContext.Default.PersistedState);
        }
        Volatile.Write(ref _pendingJson, json);

        if (Interlocked.CompareExchange(ref _writerScheduled, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(WriteCoalesceMs).ConfigureAwait(false);
            }
            finally
            {
                // 先放开调度标记再写：此后到来的 Save 会另起一次写入，不会有快照被漏掉
                Volatile.Write(ref _writerScheduled, 0);
            }
            WritePending();
        });
    }

    /// <summary>把尚未落盘的快照立即同步写入磁盘；没有待写内容时什么都不做。</summary>
    public void Flush() => WritePending();

    private void WritePending()
    {
        lock (_ioGate)
        {
            var json = Interlocked.Exchange(ref _pendingJson, null);
            if (json is null) return;
            try
            {
                WriteFileLocked(json);
            }
            catch
            {
                // 磁盘暂时写不了（占用 / 空间不足）：把快照放回去，除非期间已经有更新的快照
                Interlocked.CompareExchange(ref _pendingJson, json, null);
            }
        }
    }

    /// <summary>同步落盘。调用方必须持有 _gate。</summary>
    private void SaveLocked()
    {
        var json = JsonSerializer.Serialize(State, AppJsonContext.Default.PersistedState);
        lock (_ioGate)
        {
            Volatile.Write(ref _pendingJson, null); // 这一份比任何待写快照都新
            WriteFileLocked(json);
        }
    }

    /// <summary>原子写入：临时文件 -> 备份旧文件 -> 改名覆盖。调用方必须持有 _ioGate。</summary>
    private void WriteFileLocked(string json)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var tmp = _filePath + ".tmp";
        File.WriteAllText(tmp, json);

        if (File.Exists(_filePath))
        {
            try { File.Copy(_filePath, _backupPath, overwrite: true); } catch { }
        }
        File.Move(tmp, _filePath, overwrite: true);
    }

    public WatchProgress? GetProgress(string dramaId)
    {
        lock (_gate)
        {
            return State.Progress.TryGetValue(dramaId, out var p) ? p : null;
        }
    }

    public void SaveProgress(DramaItem? drama, string dramaId, int epIndex, double pos, double dur, bool markListed = false)
    {
        if (string.IsNullOrWhiteSpace(dramaId)) return;
        bool changed;
        lock (_gate)
        {
            State.Progress.TryGetValue(dramaId, out var old);
            var newEp = Math.Max(0, epIndex);
            var newPos = Math.Max(0, pos);
            var newListed = markListed || (old?.Listed ?? false);
            var newDur = dur > 0 ? dur : (old?.Duration ?? 0);

            // 脏检查：同一集进度变化不足 1 秒且未新标记入历史时，跳过无意义磁盘写入
            if (old is not null &&
                old.EpisodeIndex == newEp &&
                old.Listed == newListed &&
                Math.Abs(old.Position - newPos) < 1.0 &&
                Math.Abs(old.Duration - newDur) < 1.0 &&
                (!string.IsNullOrEmpty(old.Title) || string.IsNullOrEmpty(drama?.Title)))
            {
                return;
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var entry = new WatchProgress
            {
                EpisodeIndex = newEp,
                Position = newPos,
                Duration = newDur,
                UpdatedAt = now,
                Title = !string.IsNullOrWhiteSpace(drama?.Title) ? drama.Title : (old?.Title ?? ""),
                Total = drama is { EpisodeCount: > 0 } ? drama.EpisodeCount : (old?.Total ?? 0),
                Description = !string.IsNullOrWhiteSpace(drama?.Description) ? drama.Description : (old?.Description ?? ""),
                CoverUrl = !string.IsNullOrWhiteSpace(drama?.LocalCoverPath ?? drama?.CoverUrl)
                    ? (drama?.LocalCoverPath ?? drama?.CoverUrl ?? "")
                    : (old?.CoverUrl ?? ""),
                Listed = newListed
            };
            State.Progress[dramaId] = entry;
            TrimProgressLocked();
            changed = true;
        }
        if (changed) Save();
    }

    public (int EpisodeIndex, double Position) ComputeResumePoint(string dramaId, int totalEpisodes)
    {
        var p = GetProgress(dramaId);
        if (p is null) return (0, 0);
        if (p.Duration > 0 && p.Position >= p.Duration * 0.95 && p.EpisodeIndex + 1 < totalEpisodes)
            return (p.EpisodeIndex + 1, 0);
        return (p.EpisodeIndex, p.Position);
    }

    public bool IsFavorite(string dramaId)
    {
        lock (_gate)
        {
            return State.Favorites.Any(f => f.Id == dramaId);
        }
    }

    public bool ToggleFavorite(DramaItem drama)
    {
        bool added;
        lock (_gate)
        {
            var idx = State.Favorites.FindIndex(f => f.Id == drama.Id);
            if (idx >= 0)
            {
                State.Favorites.RemoveAt(idx);
                added = false;
            }
            else
            {
                State.Favorites.Insert(0, new FavoriteEntry
                {
                    Id = drama.Id,
                    AddedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    Title = drama.Title,
                    Total = drama.EpisodeCount,
                    Description = drama.Description,
                    CoverUrl = drama.LocalCoverPath ?? drama.CoverUrl
                });
                added = true;
            }
        }
        Save();
        return added;
    }

    public void AddSearchTerm(string query)
    {
        var q = query.Trim();
        if (string.IsNullOrEmpty(q)) return;
        lock (_gate)
        {
            State.RecentSearches.RemoveAll(s => string.Equals(s, q, StringComparison.OrdinalIgnoreCase));
            State.RecentSearches.Insert(0, q);
            if (State.RecentSearches.Count > MaxSearches)
                State.RecentSearches.RemoveRange(MaxSearches, State.RecentSearches.Count - MaxSearches);
        }
        Save();
    }

    public void ClearHistory()
    {
        lock (_gate)
        {
            State.Progress.Clear();
        }
        Save();
    }

    public void ResetAll()
    {
        lock (_gate)
        {
            State = new PersistedState();
        }
        Save();
    }

    public List<(string DramaId, WatchProgress Progress)> GetHistoryList()
    {
        lock (_gate)
        {
            return State.Progress
                .Where(kv => kv.Value.Listed)
                .OrderByDescending(kv => kv.Value.UpdatedAt)
                .Select(kv => (kv.Key, kv.Value))
                .ToList();
        }
    }

    private void TrimProgressLocked()
    {
        if (State.Progress.Count <= MaxHistory) return;
        var favIds = State.Favorites.Select(f => f.Id).ToHashSet();
        var toRemove = State.Progress
            .OrderBy(kv => kv.Value.Listed || favIds.Contains(kv.Key) ? 1 : 0)
            .ThenBy(kv => kv.Value.UpdatedAt)
            .Take(State.Progress.Count - MaxHistory)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var k in toRemove) State.Progress.Remove(k);
    }
}
