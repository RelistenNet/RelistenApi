using System.Linq;
using Relisten.Api.Models;
using Relisten.Normalization.Recordings;

namespace Relisten.Import;

internal static class RecordingDetailsProjection
{
    public static StoredSourceDetails? Read(RecordingPolicy policy, RecordingDetails recording)
    {
        static RecordingCitation Cite(Evidence e) => new(e.Source, e.Line, e.Quote);
        RecordingValue? Read(string field, string key, string? value) =>
            policy.Publishes(field)
            && !string.IsNullOrWhiteSpace(value)
            && recording.Evidence.TryGetValue(key, out var evidence)
            && !string.IsNullOrWhiteSpace(evidence.Quote)
                ? new(value, Cite(evidence))
                : null;
        var issues = recording
            .Issues.Where(i => !string.IsNullOrWhiteSpace(i.Evidence?.Quote))
            .Select(i => new SourceIssue(i.Kind, i.Description, Cite(i.Evidence)))
            .ToArray();
        var result = new StoredSourceDetails(
            Read("Equipment", "equipment", recording.Equipment),
            Read("MicPosition", "position", recording.Position),
            Read("Mix", "mix", recording.Mix),
            policy.Publishes("Issues") && issues.Length > 0 ? issues : null
        );
        return result == new StoredSourceDetails(null, null, null, null) ? null : result;
    }
}
