using System.Text.Json;
using IHaveApple.Models;

namespace IHaveApple.Services;

public sealed class AppPreferences
{
    public bool PauseOnMinimize { get; set; } = true;
    public bool AutoNext { get; set; } = true;
    public bool TitleCard { get; set; } = true;
    public bool Danmaku { get; set; } = true;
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
/// 强类型本地配置与观影记录存储（源生成序列化 + .bak 双备份原子写入，断电/崩溃不丢历史与收藏）。
/// </summary>
public sealed class SettingsStore
{
    public const int MaxHistory = 300;
    public const int MaxSearches = 10;

    private readonly string _filePath;
    private readonly string _backupPath;
    private readonly object _gate = new();

    public PersistedState State { get; private set; } = new();
    public AppPreferences Prefs => State.Prefs;

    public SettingsStore(string? customPath = null)
    {
        _filePath = customPath ?? GetDefaultSettingsPath();
        _backupPath = _filePath + ".bak";
        Load();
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
        }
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

    public void Save()
    {
        lock (_gate)
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var tmp = _filePath + ".tmp";
            var json = JsonSerializer.Serialize(State, AppJsonContext.Default.PersistedState);
            File.WriteAllText(tmp, json);

            if (File.Exists(_filePath))
            {
                try { File.Copy(_filePath, _backupPath, overwrite: true); } catch { }
            }
            File.Move(tmp, _filePath, overwrite: true);
        }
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
        lock (_gate)
        {
            State.Progress.TryGetValue(dramaId, out var old);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var entry = new WatchProgress
            {
                EpisodeIndex = Math.Max(0, epIndex),
                Position = Math.Max(0, pos),
                Duration = dur > 0 ? dur : (old?.Duration ?? 0),
                UpdatedAt = now,
                Title = !string.IsNullOrWhiteSpace(drama?.Title) ? drama.Title : (old?.Title ?? ""),
                Total = drama is { EpisodeCount: > 0 } ? drama.EpisodeCount : (old?.Total ?? 0),
                Description = !string.IsNullOrWhiteSpace(drama?.Description) ? drama.Description : (old?.Description ?? ""),
                CoverUrl = !string.IsNullOrWhiteSpace(drama?.LocalCoverPath ?? drama?.CoverUrl)
                    ? (drama?.LocalCoverPath ?? drama?.CoverUrl ?? "")
                    : (old?.CoverUrl ?? ""),
                Listed = markListed || (old?.Listed ?? false)
            };
            State.Progress[dramaId] = entry;
            TrimProgressLocked();
        }
        Save();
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
