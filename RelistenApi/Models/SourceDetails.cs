using System.Text.Json;

namespace Relisten.Api.Models;

public sealed record RecordingCitation(string source, int line, string quote);

public sealed record RecordingValue(string value, RecordingCitation evidence);

public sealed record SourceIssue(string kind, string description, RecordingCitation evidence);

public sealed record SourceDetails(
    RecordingValue? equipment,
    RecordingValue? mic_position,
    RecordingValue? mix,
    SourceIssue[]? issues
)
{
    public static SourceDetails? Read(string? json) =>
        json == null ? null : JsonSerializer.Deserialize<SourceDetails>(json);
}
