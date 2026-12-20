using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Relisten.Normalization.Recordings;

/// Inputs describe one transfer, in playback order. Positions are one-based. Sheet
/// line numbers refer to the decoded document, before blank lines are removed.
public sealed record RecordingInput(
    string Identifier,
    string? Artist,
    string? Date,
    string? Venue,
    string? Location,
    string? Source,
    string? Lineage,
    string? Taper,
    string? Transferer,
    IReadOnlyList<RecordingFile> Files,
    IReadOnlyList<RecordingText> Documents,
    string? Heading = null,
    string? ConflictingDate = null
)
{
    public static RecordingInput PhishIn(string identifier, string date, string text) =>
        new RecordingInput(
            identifier,
            "Phish",
            date,
            Venue: null,
            Location: null,
            Source: null,
            Lineage: null,
            Taper: null,
            Transferer: null,
            Files: [],
            Documents: [new RecordingText("taper_notes", text)]
        );
}

public sealed record RecordingFile(
    int Position,
    string Name,
    int Seconds,
    string Title,
    string? FilenameDate = null,
    int? TrackNumber = null,
    string? Md5 = null,
    OriginalAudio? Original = null
);

/// An earlier cut can have the same file numbers but different track boundaries.
/// Keep its labels and durations out of the playable track list.
public sealed record OriginalAudio(string Name, string Title, int Seconds);

/// Retain unrelated documents for inspection without feeding another show's
/// songs, place or credits to either extractor.
public sealed record RecordingText(
    string Name,
    string Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? ExcludedReason = null
)
{
    // Bound a single match even on a short, adversarial line from an attachment.
    internal const int MatchTimeoutMs = NormalizationRegex.MatchTimeoutMs;

    public const int MaxLineLength = 4096;
}

public sealed record Evidence(string Source, int Line, string Quote);
