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

    [JsonPropertyName("is_new")]
    public bool IsNew { get; set; }

    [JsonPropertyName("digg_count")]
    public long DiggCount { get; set; }

    [JsonPropertyName("comment_count")]
    public long CommentCount { get; set; }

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

    [JsonPropertyName("plus_ones")]
    public int PlusOnes { get; set; }
}

public sealed class DanmakuPageResponse
{
    [JsonPropertyName("items")]
    public List<DanmakuRawItem> Items { get; set; } = [];

    [JsonPropertyName("total")]
    public long Total { get; set; }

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

    [JsonPropertyName("plus_ones")]
    public int PlusOnes { get; set; }

    public DanmakuItem Normalize() => new()
    {
        Id = Id,
        Text = !string.IsNullOrEmpty(Content) ? Content : Text,
        OffsetMs = OffsetMs > 0 ? OffsetMs : TimeMs,
        Likes = Likes > 0 ? Likes : DiggCount,
        PlusOnes = PlusOnes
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

public sealed class HotTopic
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("query")]
    public string Query { get; set; } = "";

    [JsonPropertyName("heat")]
    public string Heat { get; set; } = "";
}

public sealed class HotBoard
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("items")]
    public List<HotItem> Items { get; set; } = [];

    [JsonPropertyName("topics")]
    public List<HotTopic> Topics { get; set; } = [];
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

public sealed class AlbumResponse
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("season_count")]
    public int SeasonCount { get; set; }

    [JsonPropertyName("seasons")]
    public List<SeasonItem> Seasons { get; set; } = [];
}

public sealed class SeriesInfoRow
{
    [JsonPropertyName("kind")]
    public int Kind { get; set; }

    [JsonPropertyName("text")]
    public string Text { get; set; } = "";
}

public sealed class SeriesNovel
{
    [JsonPropertyName("book_id")]
    public string BookId { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = [];

    [JsonPropertyName("reads")]
    public long Reads { get; set; }
}

public sealed class SeriesDetailResponse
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

    [JsonPropertyName("heat")]
    public long Heat { get; set; }

    [JsonPropertyName("play_count")]
    public long PlayCount { get; set; }

    [JsonPropertyName("follow_count")]
    public long FollowCount { get; set; }

    [JsonPropertyName("digg_count")]
    public long DiggCount { get; set; }

    [JsonPropertyName("right_text")]
    public string RightText { get; set; } = "";

    [JsonPropertyName("subtitles")]
    public List<string> Subtitles { get; set; } = [];

    [JsonPropertyName("novel")]
    public SeriesNovel? Novel { get; set; }

    [JsonPropertyName("rows")]
    public List<SeriesInfoRow> Rows { get; set; } = [];
}

public sealed class RecommendResponse
{
    [JsonPropertyName("cell_title")]
    public string CellTitle { get; set; } = "";

    [JsonPropertyName("items")]
    public List<DramaItem> Items { get; set; } = [];
}

public sealed class RankBoardItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("selected")]
    public bool Selected { get; set; }
}

public sealed class RankContentItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("selected")]
    public bool Selected { get; set; }

    [JsonPropertyName("boards")]
    public List<RankBoardItem> Boards { get; set; } = [];
}

public sealed class RankChangeInfo
{
    [JsonPropertyName("kind")]
    public int Kind { get; set; }

    [JsonPropertyName("places")]
    public int Places { get; set; }
}

public sealed class RankEntry
{
    [JsonPropertyName("rank")]
    public int Rank { get; set; }

    [JsonPropertyName("position")]
    public int Position { get; set; }

    [JsonPropertyName("series_id")]
    public string SeriesId { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("cover_url")]
    public string CoverUrl { get; set; } = "";

    [JsonPropertyName("score")]
    public string Score { get; set; } = "";

    [JsonPropertyName("episode_count")]
    public int EpisodeCount { get; set; }

    [JsonPropertyName("promoted")]
    public bool Promoted { get; set; }

    [JsonPropertyName("actor")]
    public string Actor { get; set; } = "";

    [JsonPropertyName("actor_id")]
    public string ActorId { get; set; } = "";

    [JsonPropertyName("user_id")]
    public string UserId { get; set; } = "";

    [JsonPropertyName("avatar_url")]
    public string AvatarUrl { get; set; } = "";

    [JsonPropertyName("intro")]
    public string Intro { get; set; } = "";

    [JsonPropertyName("details")]
    public List<string> Details { get; set; } = [];

    [JsonPropertyName("change")]
    public RankChangeInfo? Change { get; set; }

    [JsonIgnore]
    public bool IsActor => !string.IsNullOrEmpty(UserId) && string.IsNullOrEmpty(SeriesId);
}

public sealed class ShortRankingResponse
{
    [JsonPropertyName("contents")]
    public List<RankContentItem> Contents { get; set; } = [];

    [JsonPropertyName("content")]
    public string Content { get; set; } = "";

    [JsonPropertyName("board")]
    public string Board { get; set; } = "";

    [JsonPropertyName("items")]
    public List<RankEntry> Items { get; set; } = [];

    [JsonPropertyName("has_more")]
    public bool HasMore { get; set; }

    [JsonPropertyName("cursor")]
    public string Cursor { get; set; } = "";
}

public sealed class FilterOptionItem
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("value")]
    public string Value { get; set; } = "";
}

public sealed class FilterRowItem
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("options")]
    public List<FilterOptionItem> Options { get; set; } = [];
}

public sealed class ShortFilterResponse
{
    [JsonPropertyName("items")]
    public List<DramaItem> Items { get; set; } = [];

    [JsonPropertyName("has_more")]
    public bool HasMore { get; set; }

    [JsonPropertyName("cursor")]
    public string Cursor { get; set; } = "";
}

public sealed class NewReleaseItem
{
    [JsonPropertyName("series_id")]
    public string SeriesId { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("description")]
    public string Description { get; set; } = "";

    [JsonPropertyName("cover_url")]
    public string CoverUrl { get; set; } = "";

    [JsonPropertyName("episode_count")]
    public int EpisodeCount { get; set; }

    [JsonPropertyName("online")]
    public bool Online { get; set; }

    [JsonPropertyName("categories")]
    public List<string> Categories { get; set; } = [];

    [JsonPropertyName("heat")]
    public string Heat { get; set; } = "";

    [JsonPropertyName("note")]
    public string Note { get; set; } = "";
}

public sealed class NewReleasePageResponse
{
    [JsonPropertyName("date")]
    public string Date { get; set; } = "";

    [JsonPropertyName("dates")]
    public List<string> Dates { get; set; } = [];

    [JsonPropertyName("items")]
    public List<NewReleaseItem> Items { get; set; } = [];

    [JsonPropertyName("has_more")]
    public bool HasMore { get; set; }

    [JsonPropertyName("cursor")]
    public string Cursor { get; set; } = "";
}

public sealed class PersonProfile
{
    [JsonPropertyName("user_id")]
    public string UserId { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("description")]
    public string Description { get; set; } = "";

    [JsonPropertyName("avatar_url")]
    public string AvatarUrl { get; set; } = "";

    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = [];

    [JsonPropertyName("labels")]
    public List<string> Labels { get; set; } = [];

    [JsonPropertyName("followers")]
    public long Followers { get; set; }

    [JsonPropertyName("likes")]
    public long Likes { get; set; }
}

public sealed class PersonWorkItem
{
    [JsonPropertyName("series_id")]
    public string SeriesId { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("description")]
    public string Description { get; set; } = "";

    [JsonPropertyName("cover_url")]
    public string CoverUrl { get; set; } = "";

    [JsonPropertyName("episode_count")]
    public int EpisodeCount { get; set; }

    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = [];

    [JsonPropertyName("heat")]
    public long Heat { get; set; }

    [JsonPropertyName("plays")]
    public long Plays { get; set; }
}

public sealed class PersonWorkPageResponse
{
    [JsonPropertyName("items")]
    public List<PersonWorkItem> Items { get; set; } = [];

    [JsonPropertyName("has_more")]
    public bool HasMore { get; set; }

    [JsonPropertyName("cursor")]
    public string Cursor { get; set; } = "";
}
