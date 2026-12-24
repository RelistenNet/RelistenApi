using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Relisten.Api.Models;
using Relisten.Import.Archive;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;
using Relisten.Vendor.ArchiveOrg.Metadata;

namespace Relisten.Import;

// Null Place and Playback mean the provider owns those fields (Phish.in).
internal sealed record ProviderRecording(
    RecordingFields Credits,
    bool Soundboard,
    ArchivePlace? Place = null,
    ArchivePlayback[]? Playback = null,
    string? InputKey = null,
    string? Identifier = null,
    string? Description = null,
    string? Notes = null,
    ArchiveTextFile[]? Attachments = null
)
{
    public string[] PlaybackUrls => Playback?.Select(t => t.Url(Identifier!)).ToArray() ?? [];

    public string VisibleNotes =>
        ArchiveRecording.PlainText(Description) + "\n" + ArchiveRecording.PlainText(Notes);

    private static bool ProviderSoundboard(Metadata meta) =>
        RecordingEvidence.MentionsSoundboard(meta.identifier)
        || RecordingEvidence.MentionsSoundboard(meta.title)
        || RecordingEvidence.MentionsSoundboard(meta.source)
        || RecordingEvidence.MentionsSoundboard(meta.lineage);

    public static ProviderRecording FromArchive(
        RootObject item,
        ArchivePlayback[] playback,
        bool usePlace,
        bool extract
    )
    {
        var meta = item.metadata!;
        // Include the effective file order and the text manifest. A regenerated
        // checksum listing alone cannot invalidate a good reading on timeout.
        var attachments = ArchiveRecording.TextFiles(item);
        var key = extract
            ? RecordingIngestor.Stamp(
                new
                {
                    meta.identifier,
                    meta.date,
                    meta.title,
                    meta.description,
                    meta.notes,
                    meta.venue,
                    meta.coverage,
                    meta.taper,
                    meta.transferer,
                    meta.source,
                    meta.lineage,
                    playback,
                    attachments,
                }
            )
            : null;
        return new(
            new(meta.taper ?? "", meta.transferer ?? "", meta.source ?? "", meta.lineage ?? ""),
            ProviderSoundboard(meta),
            usePlace ? new(meta.venue, meta.coverage) : null,
            playback,
            key,
            meta.identifier,
            meta.description,
            meta.notes,
            attachments
        );
    }
}

// The importer always rebuilds from upstream values. Remember what we wrote
// only to distinguish a later edit from a fill on the next import.
internal sealed record RecordingReceipt(
    RecordingFields Native,
    RecordingFields Credits,
    ArchivePlace? UpstreamPlace,
    bool UpstreamSoundboard,
    Dictionary<int, string> TitleStamps,
    bool Sets,
    string? Revision,
    string? InputKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? Placement = null
);

internal sealed record EffectiveRecording(
    RecordingFields Credits,
    bool Soundboard,
    ArchivePlace? Place,
    string Type,
    StoredSourceDetails? Details,
    ArchiveEdits Edits,
    RecordingFields Baseline
)
{
    public void ApplyTo(Source source)
    {
        source.taper = Credits.Taper!;
        source.transferrer = Credits.Transfer!;
        source.source = Credits.Source!;
        source.lineage = Credits.Lineage!;
        source.is_soundboard = Soundboard;
        source.recording_type = Type;
        source.recording_details = Details == null ? null : JsonSerializer.Serialize(Details);
    }

    public RecordingReceipt? Receipt(ProviderRecording input, string? revision)
    {
        if (
            Credits == Baseline
            && Soundboard == input.Soundboard
            && Place == input.Place
            && Type == "unknown"
            && Details == null
            && Edits.Titles.Length == 0
            && Edits.Sets.Length == 0
        )
        {
            return null;
        }

        return new(
            input.Credits,
            Credits.Without(Baseline),
            input.Place,
            input.Soundboard,
            Edits.Titles.ToDictionary(t => t.Position, t => RecordingIngestor.Stamp(t.Title)),
            Edits.Sets.Length > 0,
            revision,
            input.InputKey,
            Edits.Placement
        );
    }
}

internal static class RecordingEnrichment
{
    public static EffectiveRecording Resolve(
        ProviderRecording input,
        RecordingProposal? proposal,
        RecordingPolicy policy,
        Source? current = null,
        RecordingReceipt? prior = null,
        SongVocabulary? vocabulary = null
    )
    {
        var fields = input.Credits;
        if (current != null)
        {
            var existing = RecordingFields.For(current);
            fields =
                prior == null
                    ? fields.Fill(existing)
                    : existing.Without(prior.Credits).Without(prior.Native).Fill(fields);
        }

        var baseline = fields;
        var facts = proposal is { Complete: true } ? proposal : null;
        var credits = facts?.Fields();
        if (credits != null)
        {
            fields = fields.Fill(
                new(
                    policy.Publishes("Taper") ? credits.Taper : null,
                    policy.Publishes("Transfer") ? credits.Transfer : null,
                    policy.Publishes("Source") ? credits.Source : null,
                    policy.Publishes("Lineage") ? credits.Lineage : null
                )
            );
        }

        var place = input.Place;
        if (place != null && facts != null)
        {
            place = place.Fill(policy, facts);
        }

        var publishTitles = policy.Publishes("Titles");
        var edits =
            input.Playback != null && facts != null
                ? facts.Edits(
                    input.Playback,
                    vocabulary,
                    publishTitles ? input.VisibleNotes : "",
                    publishTitles
                )
                : ArchiveEdits.None;
        var (type, board) =
            facts == null
                ? (null, null)
                : RecordingEvidence.Audio(
                    facts.Recording,
                    facts.Review,
                    taperNotes: input.Playback == null ? input.Notes : null,
                    soundboardTag: input.Playback == null && input.Soundboard
                );
        return new(
            fields,
            policy.Publishes("Soundboard") ? board ?? input.Soundboard : input.Soundboard,
            place,
            policy.Publishes("RecordingType") ? type ?? "unknown" : "unknown",
            facts == null ? null : RecordingDetailsProjection.Read(policy, facts.Recording),
            edits with
            {
                Sets = policy.Publishes("Sets") ? edits.Sets : [],
                PreviousTitles = prior?.TitleStamps,
            },
            baseline
        );
    }
}
