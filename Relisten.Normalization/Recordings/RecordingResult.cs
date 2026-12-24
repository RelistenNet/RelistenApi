using System.Collections.Generic;
using System.Text.Json.Serialization;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

/// A listener-facing result for one transfer. Every playable file appears exactly
/// once. Printed lists can also contain songs with no known file on this transfer.
public sealed record RecordingResult(
    string Identifier,
    string? Artist,
    string? Date,
    string? Venue,
    string? Location,
    RecordingDetails Recording,
    IReadOnlyList<SetStart> Sets,
    IReadOnlyList<PlayableTrack> Tracks,
    IReadOnlyList<PrintedSong> Setlist,
    IReadOnlyList<Conflict> Review
)
{
    // Older exports lack this field. Deserializing one must not upgrade it.
    public string? ExtractorVersion { get; init; }
}

public sealed record RecordingDetails(
    string? Source,
    string? Lineage,
    string? Kind,
    string? Mix,
    string? Equipment,
    string? Position,
    IReadOnlyList<Credit> Credits,
    IReadOnlyList<RecordingIssue> Issues,
    IReadOnlyDictionary<string, Evidence> Evidence
);

public sealed record Credit(string Role, string Name, Evidence? Evidence);

public sealed record RecordingIssue(string Kind, string Description, Evidence Evidence);

/// How the selected section was placed. Model identifies a validated citation
/// in the notes, including when the resolver adjusted the proposed file.
/// A tag alone does not establish a match to the notes.
[JsonConverter(typeof(JsonStringEnumConverter<HeadingMatch>))]
public enum HeadingMatch
{
    NumberedSequence,
    FileCode,
    Duration,
    ExistingTitle,
    Model,
}

public sealed record SetStart(
    string Label,
    int StartTrack,
    Support? Support,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        HeadingMatch? HeadingMatch = null
);

[JsonConverter(typeof(JsonStringEnumConverter<TitleAction>))]
public enum TitleAction
{
    Keep,
    LeaveUnnamed,
    ReadFilename,
    FillGap,
    ExpandMedley,
    CorrectShift,
}

public sealed record PlayableTrack(
    int Position,
    string File,
    int Seconds,
    string? Title,
    string OriginalTitle,
    TitleAction Action,
    IReadOnlyList<SongPart> Parts,
    Support? Support
)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HeadingMatch? Placement { get; init; }

    [JsonIgnore]
    public int? CopiedFrom { get; init; }

    [JsonIgnore]
    public bool IsLeadIn =>
        Title != null
        && RecordingTrack.IsLeadIn(
            RecordingTrack.TitleKey(TitleParser.Parse(Title)),
            Parts.Count == 0
        );
}

public sealed record SongPart(
    string Title,
    bool SegueAfter,
    IReadOnlyList<TrackQualifier> Qualifiers,
    SongId? SongId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<string>? Notes = null
);

public sealed record PrintedSong(string Title, int? Track, string? Section, Evidence Evidence)
{
    // A standalone heading has its own line. Once resolved, the set start
    // carries the citation and the printed song keeps its original line.
    internal Evidence? Heading { get; init; }
}

public sealed record Conflict(
    string Field,
    int? Track,
    string? Current,
    string Proposed,
    string Reason,
    Evidence Evidence,
    string? OtherIdentifier = null
)
{
    // Older conflicts kept only the proposed reading. Both citations are
    // needed when separate lines identify the sets covered by each feed.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Evidence? CurrentEvidence { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<Confidence>))]
public enum Confidence
{
    Exact,
    Likely,
}

public sealed record Support(
    Confidence Confidence,
    string Reason,
    Evidence Evidence,
    string? OtherIdentifier = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<int>? OtherTracks = null
);

/// Diagnostic data for evaluating the model independently of the evidence checks.
/// Proposals are untrusted. They are never part of the publishable RecordingResult.
public sealed record ModelTitle(int Position, string Title, string? WithheldReason);

/// For review only. Position is in playback order, even if the request
/// collapsed multiple encodings of the same recording.
public sealed record ModelSection(int Position, string Label, string? WithheldReason);

/// A supported reading before the resolver prefers a tag or merges credits.
/// MatchesArchive is null when there is no usable tag or the tag itself supplied the reading.
public sealed record FieldReading(
    string Field,
    string Value,
    Evidence Evidence,
    bool? MatchesArchive
);

public sealed record FieldReadings(
    IReadOnlyList<FieldReading> Parser,
    [property: JsonPropertyName("luna")] IReadOnlyList<FieldReading> Model
)
{
    /// Both readers have the same starting point when the source tag identifies the feed.
    public string? SourceKind { get; init; }
}

public sealed record RecordingComparison(
    RecordingResult Parser,
    [property: JsonPropertyName("luna")] RecordingResult Model,
    RecordingResult Combined,
    IReadOnlyList<ModelTitle> Proposals,
    IReadOnlyList<ModelSection> SectionProposals
)
{
    public FieldReadings Readings { get; init; } = new([], []);
}
