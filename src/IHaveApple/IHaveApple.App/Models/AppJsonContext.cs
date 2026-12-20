using System.Text.Json.Serialization;
using IHaveApple.Models;
using IHaveApple.Services;

namespace IHaveApple.Models;

/// <summary>
/// System.Text.Json 编译期源生成上下文：
/// 1) 零反射开销，冷启动序列化更快；
/// 2) 100% 兼容 .NET 9 IL Trimming，避免发布裁剪时误删 DTO 属性。
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    WriteIndented = true)]
[JsonSerializable(typeof(FeedResponse))]
[JsonSerializable(typeof(SearchResponse))]
[JsonSerializable(typeof(EpisodesResponse))]
[JsonSerializable(typeof(List<EpisodeItem>))]
[JsonSerializable(typeof(PlayResponse))]
[JsonSerializable(typeof(PrewarmResponse))]
[JsonSerializable(typeof(DanmakuPageResponse))]
[JsonSerializable(typeof(List<DanmakuItem>))]
[JsonSerializable(typeof(List<SuggestionItem>))]
[JsonSerializable(typeof(HotSearchResponse))]
[JsonSerializable(typeof(AlbumResponse))]
[JsonSerializable(typeof(List<SeasonItem>))]
[JsonSerializable(typeof(SeriesDetailResponse))]
[JsonSerializable(typeof(RecommendResponse))]
[JsonSerializable(typeof(ShortRankingResponse))]
[JsonSerializable(typeof(List<FilterRowItem>))]
[JsonSerializable(typeof(ShortFilterResponse))]
[JsonSerializable(typeof(NewReleasePageResponse))]
[JsonSerializable(typeof(PersonProfile))]
[JsonSerializable(typeof(PersonWorkPageResponse))]
[JsonSerializable(typeof(List<DramaItem>))]
[JsonSerializable(typeof(PersistedState))]
public partial class AppJsonContext : JsonSerializerContext
{
}
