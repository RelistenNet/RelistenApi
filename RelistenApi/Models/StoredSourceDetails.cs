using System.Text.Json;

namespace Relisten.Api.Models;

internal sealed record RecordingCitation(string source, int line, string quote);

internal sealed record RecordingValue(string value, RecordingCitation evidence);

internal sealed record SourceIssue(string kind, string description, RecordingCitation evidence);

internal sealed record StoredSourceDetails(
    RecordingValue? equipment,
    RecordingValue? mic_position,
    RecordingValue? mix,
    SourceIssue[]? issues
)
{
    internal static StoredSourceDetails? Read(string? json) =>
        json == null ? null : JsonSerializer.Deserialize<StoredSourceDetails>(json);
}
