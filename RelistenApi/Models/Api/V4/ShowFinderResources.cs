using Relisten.Identifiers;
using Relisten.Normalization;
using Relisten.Search;

namespace Relisten.Api.Models.Api.V4;

public sealed record ShowSearchPageResource(
    FinderItemResource[] Items,
    int Total,
    FinderYearResource[] Years,
    string? NextCursor
);

public sealed record FinderYearResource(int Year, int Count);

public sealed record FinderItemResource(
    ShowSummaryResource Show,
    MatchedSongResource[] MatchedSongs,
    FinderRecordingResource? Recommended,
    string? UnavailableReason
);

public sealed record FinderRecordingResource(SourceId SourceId);

public sealed record MatchedSongResource(
    string Key,
    SongId SongId,
    string Name,
    SourceStatisticsResource? OccurrenceCount,
    SourceStatisticsResource? LongestSeconds,
    SourceStatisticsResource? TotalSeconds,
    PopularityResource? Popularity,
    FinderOccurrenceResource[] Occurrences
);

public sealed record FinderOccurrenceResource(
    FinderSetLabelResource Set,
    FinderTrackResource Track,
    bool SharedFile,
    bool SelectedByDefault,
    bool IsLongest
);

public sealed record FinderSetLabelResource(string Name, int? Number, bool IsEncore);

public sealed record FinderTrackResource(
    TrackId Id,
    string Title,
    int TrackPosition,
    int? Duration
);
