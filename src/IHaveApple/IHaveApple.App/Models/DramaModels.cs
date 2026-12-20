using System.Text.Json.Serialization;

namespace IHaveApple.Models;

public sealed class DramaItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("description")]
    public string Description { get; set; } = "";

    [JsonPropertyName("cover_url")]
    public string CoverUrl { get; set; } = "";

    [JsonPropertyName("episode_count")]
    public int EpisodeCount { get; set; }

    /// <summary>本地解析出的封面路径或 URL（优先第一集 JPEG 或已缓存本地图）</summary>
    [JsonIgnore]
    public string? LocalCoverPath { get; set; }

    [JsonIgnore]
    public string FallbackGradientStart { get; set; } = "#5B2333";

    [JsonIgnore]
    public string FallbackGradientEnd { get; set; } = "#C2595E";
}

public sealed class FeedResponse
{
    [JsonPropertyName("items")]
    public List<DramaItem> Items { get; set; } = [];

    [JsonPropertyName("cursor")]
    public string Cursor { get; set; } = "";

    [JsonPropertyName("has_more")]
    public bool HasMore { get; set; }

    [JsonPropertyName("channel")]
    public string Channel { get; set; } = "";
}

public sealed class SearchResponse
{
    [JsonPropertyName("query")]
    public string Query { get; set; } = "";

    [JsonPropertyName("items")]
    public List<DramaItem> Items { get; set; } = [];

    [JsonPropertyName("cursor")]
    public string Cursor { get; set; } = "";

    [JsonPropertyName("has_more")]
    public bool HasMore { get; set; }
}

public sealed class EpisodeItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("series_id")]
    public string SeriesId { get; set; } = "";

    [JsonPropertyName("number")]
    public int Number { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("duration_seconds")]
    public double DurationSeconds { get; set; }

    [JsonPropertyName("playable")]
    public bool Playable { get; set; } = true;

    [JsonPropertyName("vertical")]
    public bool Vertical { get; set; } = true;

    [JsonPropertyName("cover_url")]
    public string CoverUrl { get; set; } = "";
}

public sealed class EpisodesResponse
{
    [JsonPropertyName("series_id")]
    public string SeriesId { get; set; } = "";

    [JsonPropertyName("items")]
    public List<EpisodeItem> Items { get; set; } = [];

    [JsonPropertyName("cursor")]
    public string Cursor { get; set; } = "";

    [JsonPropertyName("has_more")]
    public bool HasMore { get; set; }
}

public sealed class QualityItem
{
    [JsonPropertyName("definition")]
    public string Definition { get; set; } = "";

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("bitrate")]
    public long Bitrate { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("codec")]
    public string Codec { get; set; } = "";

    [JsonPropertyName("encryption")]
    public string Encryption { get; set; } = "";
}

public sealed class PlayResponse
{
    [JsonPropertyName("episode_id")]
    public string EpisodeId { get; set; } = "";

    [JsonPropertyName("series_id")]
    public string SeriesId { get; set; } = "";

    [JsonPropertyName("duration_seconds")]
    public double DurationSeconds { get; set; }

    [JsonPropertyName("protected")]
    public bool Protected { get; set; }

    [JsonPropertyName("expires_at")]
    public long ExpiresAt { get; set; }

    [JsonPropertyName("definition")]
    public string Definition { get; set; } = "";

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("stream_url")]
    public string StreamUrl { get; set; } = "";

    [JsonPropertyName("cached")]
    public bool Cached { get; set; }

    [JsonPropertyName("qualities")]
    public List<QualityItem> Qualities { get; set; } = [];
}

public sealed class PrewarmResponse
{
    [JsonPropertyName("episode_id")]
    public string EpisodeId { get; set; } = "";

    [JsonPropertyName("definition")]
    public string Definition { get; set; } = "";

    [JsonPropertyName("state")]
    public string State { get; set; } = "";

    [JsonPropertyName("duration_seconds")]
    public double DurationSeconds { get; set; }
}

public sealed class DanmakuItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    [JsonPropertyName("offset_ms")]
    public long OffsetMs { get; set; }

    [JsonPropertyName("likes")]
    public int Likes { get; set; }
}

public sealed class DanmakuPageResponse
{
    [JsonPropertyName("items")]
    public List<DanmakuRawItem> Items { get; set; } = [];

    [JsonPropertyName("cursor")]
    public string Cursor { get; set; } = "";

    [JsonPropertyName("has_more")]
    public bool HasMore { get; set; }
}

public sealed class DanmakuRawItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("content")]
    public string Content { get; set; } = "";

    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    [JsonPropertyName("offset_ms")]
    public long OffsetMs { get; set; }

    [JsonPropertyName("time_ms")]
    public long TimeMs { get; set; }

    [JsonPropertyName("likes")]
    public int Likes { get; set; }

    [JsonPropertyName("digg_count")]
    public int DiggCount { get; set; }

    public DanmakuItem Normalize() => new()
    {
        Id = Id,
        Text = !string.IsNullOrEmpty(Content) ? Content : Text,
        OffsetMs = OffsetMs > 0 ? OffsetMs : TimeMs,
        Likes = Likes > 0 ? Likes : DiggCount
    };
}

public sealed class WatchProgress
{
    public int EpisodeIndex { get; set; }
    public double Position { get; set; }
    public double Duration { get; set; }
    public long UpdatedAt { get; set; }
    public string Title { get; set; } = "";
    public int Total { get; set; }
    public string Description { get; set; } = "";
    public string CoverUrl { get; set; } = "";
    public bool Listed { get; set; }
}

public sealed class FavoriteEntry
{
    public string Id { get; set; } = "";
    public long AddedAt { get; set; }
    public string Title { get; set; } = "";
    public int Total { get; set; }
    public string Description { get; set; } = "";
    public string CoverUrl { get; set; } = "";
}

public sealed class SuggestionItem
{
    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    [JsonPropertyName("keyword")]
    public string Keyword { get; set; } = "";

    public string DisplayText => !string.IsNullOrWhiteSpace(Text) ? Text : Keyword;
}

public sealed class HotItem
{
    [JsonPropertyName("position")]
    public int Position { get; set; }

    [JsonPropertyName("series_id")]
    public string SeriesId { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("cover_url")]
    public string CoverUrl { get; set; } = "";

    [JsonPropertyName("episode_count")]
    public int EpisodeCount { get; set; }

    [JsonPropertyName("search_score")]
    public string SearchScore { get; set; } = "";

    [JsonPropertyName("heat")]
    public string Heat { get; set; } = "";

    [JsonPropertyName("tag")]
    public string Tag { get; set; } = "";
}

public sealed class HotBoard
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("items")]
    public List<HotItem> Items { get; set; } = [];
}

public sealed class HotSearchResponse
{
    [JsonPropertyName("guesses")]
    public List<HotItem> Guesses { get; set; } = [];

    [JsonPropertyName("boards")]
    public List<HotBoard> Boards { get; set; } = [];
}

public sealed class SeasonItem
{
    [JsonPropertyName("series_id")]
    public string SeriesId { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("cover_url")]
    public string CoverUrl { get; set; } = "";

    [JsonPropertyName("episode_count")]
    public int EpisodeCount { get; set; }
}
