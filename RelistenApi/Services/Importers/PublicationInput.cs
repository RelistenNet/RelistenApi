using System.Linq;
using Relisten.Api.Models;
using Relisten.Normalization.Recordings;

namespace Relisten.Import;

// Store only fills that this feature owns. A failed refresh must not replace
// the published receipt with its partial proposal.
internal sealed record PublishedRecording(
    string Revision,
    string? Playback,
    RecordingFields Credits,
    PlayableTrack[] Titles,
    SetStart[] Sets,
    RecordingFields? Native = null,
    string? Notes = null,
    VenueFill? Place = null,
    AudioFill? Audio = null,
    System.Collections.Generic.Dictionary<string, string>? Details = null
);

internal sealed record Publication(
    RecordingFields Fields,
    ArchiveEdits Edits,
    PublishedRecording? Receipt
);

internal sealed class PublicationInput(
    Source source,
    Source? previous,
    ArchivePlayback[]? playback,
    PublishedRecording? prior,
    RecordingFields? tags
)
{
    private readonly string? playbackKey =
        playback == null
            ? null
            : RecordingIngestor.Stamp(
                playback.Select(t => new
                {
                    t.Position,
                    t.Mp3.name,
                    t.Mp3.md5,
                    t.Seconds,
                    t.Title,
                })
            );
    public ArchiveEdits Retained =>
        prior != null && prior.Playback == playbackKey
            ? new(prior.Titles, prior.Sets)
            : ArchiveEdits.None;

    public Publication Resolve(RecordingPolicy policy, PreparedRecording? prepared, bool curated)
    {
        var baseline = UnpublishedFields();
        if (policy.Rollback)
        {
            return new(baseline, ArchiveEdits.None, null);
        }

        var notes = playback == null ? RecordingIngestor.Stamp(source.taper_notes ?? "") : null;
        var unchanged =
            prior?.Notes == notes
            && prior != null
            && (prepared?.Revision == null || prior.Revision == prepared.Revision);
        // Recheck file identity even when extraction is disabled.
        var retained = Retained;
        RecordingFields? proposed = null;
        if (prepared?.Proposal is { Complete: true } proposal && prepared.Revision != null)
        {
            var preserve = unchanged && proposal.RetryModel;
            if (!preserve)
            {
                proposed = proposal.Fields();
            }
            if (playback != null && !curated && !preserve)
            {
                var edits = proposal.Edits(playback);
                retained = new(
                    policy.Titles ? edits.Titles : retained.Titles,
                    policy.Sets ? edits.Sets : retained.Sets
                );
            }
        }
        var credits = ResolveCredits(policy, unchanged ? prior!.Credits : new(), proposed);
        if (policy.Mode("Titles") == PublicationMode.Withdraw)
        {
            retained = retained with { Titles = [] };
        }
        if (policy.Mode("Sets") == PublicationMode.Withdraw)
        {
            retained = retained with { Sets = [] };
        }
        var next = baseline.Fill(credits);
        var owned = next.Without(baseline);
        var receipt =
            owned == new RecordingFields()
            && retained.Titles.Length == 0
            && retained.Sets.Length == 0
            && (playback == null || prepared?.Revision == null && prior?.Native == null)
                ? null
                : new PublishedRecording(
                    prepared?.Revision ?? prior!.Revision,
                    playbackKey,
                    owned,
                    retained.Titles,
                    retained.Sets,
                    playback == null ? null : tags ?? RecordingFields.For(source),
                    notes
                );
        return new(next, retained, receipt);
    }

    private static RecordingFields ResolveCredits(
        RecordingPolicy policy,
        RecordingFields retained,
        RecordingFields? proposed
    )
    {
        string? Choose(string field, string? current, string? next) =>
            policy.Mode(field) switch
            {
                PublicationMode.Withdraw => null,
                PublicationMode.Publish when proposed != null => next,
                _ => current,
            };
        return new(
            Choose("Taper", retained.Taper, proposed?.Taper),
            Choose("Transfer", retained.Transfer, proposed?.Transfer),
            Choose("Source", retained.Source, proposed?.Source),
            Choose("Lineage", retained.Lineage, proposed?.Lineage)
        );
    }

    private RecordingFields UnpublishedFields()
    {
        var existing = RecordingFields.For(previous ?? source);
        var baseline = prior == null ? existing : existing.Without(prior.Credits);
        if (playback == null)
        {
            // Phish.in supplies notes but no structured credits.
            return baseline;
        }

        // A removed archive.org tag must not reappear as a manual edit.
        var native = tags ?? RecordingFields.For(source);
        if (prior?.Native == null)
        {
            return native.Fill(baseline);
        }
        return baseline.Without(prior.Native).Fill(native);
    }
}
