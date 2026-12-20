using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Dapper;
using Relisten.Api.Models;
using Relisten.Normalization.Recordings;

namespace Relisten.Import;

// Store hashes in the receipt instead of another copy of the quoted notes.
// A different value belongs to someone else, including on rollback.
internal sealed record PublishedDetails(SourceDetails? Value, Dictionary<string, string>? Owned)
{
    public static PublishedDetails Resolve(
        SourceDetails? current,
        Dictionary<string, string>? prior,
        RecordingPolicy policy,
        RecordingDetails? recording
    )
    {
        var owned = new Dictionary<string, string>();
        T? Pick<T>(string field, T? existing, T? proposed)
            where T : class
        {
            var mode = policy.Mode(field);
            if (
                existing != null
                && (
                    prior == null
                    || !prior.TryGetValue(field, out var stamp)
                    || stamp != RecordingIngestor.Stamp(existing)
                )
            )
            {
                return existing;
            }
            if (mode == PublicationMode.Withdraw)
            {
                return null;
            }
            var next = mode == PublicationMode.Publish && recording != null ? proposed : existing;
            if (next != null)
            {
                owned[field] = RecordingIngestor.Stamp(next);
            }
            return next;
        }

        static RecordingCitation Cite(Evidence e) => new(e.Source, e.Line, e.Quote);
        RecordingValue? Read(string key, string? value) =>
            !string.IsNullOrWhiteSpace(value)
            && recording!.Evidence.TryGetValue(key, out var evidence)
            && !string.IsNullOrWhiteSpace(evidence.Quote)
                ? new(value, Cite(evidence))
                : null;
        var issues = recording
            ?.Issues.Where(i => !string.IsNullOrWhiteSpace(i.Evidence?.Quote))
            .Select(i => new SourceIssue(i.Kind, i.Description, Cite(i.Evidence)))
            .ToArray();
        var result = new SourceDetails(
            Pick("Equipment", current?.equipment, Read("equipment", recording?.Equipment)),
            Pick("MicPosition", current?.mic_position, Read("position", recording?.Position)),
            Pick("Mix", current?.mix, Read("mix", recording?.Mix)),
            Pick("Issues", current?.issues, issues is { Length: > 0 } ? issues : null)
        );
        return new(
            result == new SourceDetails(null, null, null, null) ? null : result,
            owned.Count == 0 ? null : owned
        );
    }

    public static async Task<(Dictionary<string, string>? Owned, bool Changed)> ApplyAsync(
        IDbConnection c,
        Source source,
        RecordingPolicy policy,
        Dictionary<string, string>? prior,
        RecordingProposal? proposal
    )
    {
        var current = SourceDetails.Read(source.recording_details);
        var next = Resolve(
            current,
            prior,
            policy,
            proposal is { Complete: true, RetryModel: false } ? proposal.Recording : null
        );
        var json = next.Value == null ? null : JsonSerializer.Serialize(next.Value);
        if (json == (current == null ? null : JsonSerializer.Serialize(current)))
        {
            return (next.Owned, false);
        }
        await c.ExecuteAsync(
            "UPDATE sources SET recording_details=@json::jsonb WHERE id=@id",
            new { source.id, json }
        );
        return (next.Owned, true);
    }
}
