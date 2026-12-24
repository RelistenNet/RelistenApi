using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace Relisten.Search;

// The API reads Newtonsoft JSON. MCP generates its input schema with System.Text.Json.
[JsonObject(
    NamingStrategyType = typeof(SnakeCaseNamingStrategy),
    MissingMemberHandling = MissingMemberHandling.Error
)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ShowSearchQuery
{
    [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public bool HasSongRules => Songs is { Length: > 0 } || LongJams != null;

    [Description("Inclusive year range with min and/or max.")]
    public FinderRange? Years { get; init; }

    [JsonPropertyName("date_from")]
    public string? DateFrom { get; init; }

    [JsonPropertyName("date_to")]
    public string? DateTo { get; init; }

    [Range(1, 12)]
    public int? Month { get; init; }

    [MaxLength(128)]
    public string? Q { get; init; }
    public string? City { get; init; }
    public string? Region { get; init; }
    public string? Country { get; init; }

    [JsonPropertyName("venue_id")]
    public string? VenueId { get; init; }

    [JsonPropertyName("tour_id")]
    public string? TourId { get; init; }

    [JsonPropertyName("soundboard_only")]
    public bool SoundboardOnly { get; init; }

    [MaxLength(8)]
    public FinderSong[] Songs { get; init; } = [];

    [JsonPropertyName("exclude_song_ids"), MaxLength(16)]
    public string[] ExcludeSongIds { get; init; } = [];

    [JsonPropertyName("long_jams")]
    public FinderJams? LongJams { get; init; }
    public FinderSort? Sort { get; init; }

    [MaxLength(100)]
    public string? Seed { get; init; }

    [Range(1, 50)]
    public int? Limit { get; init; }
    public string? Cursor { get; init; }
}

[JsonObject(
    NamingStrategyType = typeof(SnakeCaseNamingStrategy),
    MissingMemberHandling = MissingMemberHandling.Error
)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FinderSong
{
    public required string Key { get; init; }

    [JsonPropertyName("song_id")]
    public required string SongId { get; init; }

    [Description("Specify number or encore=true. Omit for the whole show.")]
    public FinderSet? Set { get; init; }
    public FinderRange? Occurrences { get; init; }
    public FinderDuration? Duration { get; init; }

    [Description("opener or closer of a set.")]
    public string? Position { get; init; }

    [JsonPropertyName("segued_from")]
    public string? SeguedFrom { get; init; }

    [JsonPropertyName("segued_into")]
    public string? SeguedInto { get; init; }
}

[JsonObject(
    NamingStrategyType = typeof(SnakeCaseNamingStrategy),
    MissingMemberHandling = MissingMemberHandling.Error
)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FinderRange(int? Min = null, int? Max = null);

[JsonObject(
    NamingStrategyType = typeof(SnakeCaseNamingStrategy),
    MissingMemberHandling = MissingMemberHandling.Error
)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FinderSet(int? Number = null, bool? Encore = null);

[JsonObject(
    NamingStrategyType = typeof(SnakeCaseNamingStrategy),
    MissingMemberHandling = MissingMemberHandling.Error
)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FinderDuration(
    [property: Description("longest for one appearance, total for all appearances in scope.")]
        string Measure,
    [property: JsonPropertyName("min_seconds")] int? MinSeconds = null,
    [property: JsonPropertyName("max_seconds")] int? MaxSeconds = null
);

[JsonObject(
    NamingStrategyType = typeof(SnakeCaseNamingStrategy),
    MissingMemberHandling = MissingMemberHandling.Error
)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FinderJams(
    [property: JsonPropertyName("min_songs")] int MinSongs,
    [property: JsonPropertyName("min_seconds")] int MinSeconds
);

[JsonObject(
    NamingStrategyType = typeof(SnakeCaseNamingStrategy),
    MissingMemberHandling = MissingMemberHandling.Error
)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FinderSort(
    [property: Description(
        "date, venue, duration, tapes, rating, review_count, plays_30d, trending, jam_count, random (requires seed), or a keyed song sort: occurrence_count, longest_seconds, total_seconds, song_plays_30d."
    )]
        string By,
    [property: Description("Rule key for song sorts only.")] string? Key = null,
    [property: Description("asc or desc (default).")] string? Direction = null
);
