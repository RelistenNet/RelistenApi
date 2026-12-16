using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Extensions.Logging;
using Relisten.Ingestion;
using Relisten.Ingestion.Providers.Archive;
using Relisten.Normalization.Artists;
using Relisten.Vendor;
using Relisten.Vendor.ArchiveOrg;
using Temporalio.Exceptions;

namespace Relisten.Import;

// Selection and deletion evidence remain fixed across retries; item HTTP responses may be fetched again.
public partial class ArchiveOrgImporter
{
    /// <summary>Freezes changed items and the complete collection membership used for deletion checks.</summary>
    public async Task<ArchiveSelection> DiscoverRecordingsAsync(ProviderContext context, int? year)
    {
        var search = new ArchiveOrgSearchClient(http);
        var intake = IsIntake(context);
        var labels = intake ? await ReadIntakeLabelsAsync(context.Artist.id) : [];
        var assignments = await AssignedIdentifiers(context.Artist.uuid);
        if (intake && labels.Length == 0 && assignments.Length == 0)
        {
            return new([], [], SkipDeletionCheck: true);
        }

        // An artist's own listing remains authoritative for its ordinary recordings.
        var native = intake
            ? []
            : await search.FetchAllAsync(context.Source.upstream_identifier, year);
        var creators = labels
            .SelectMany(label => label.Creators)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var extra = await search.FetchByCreatorsAsync(creators, year, assignments);
        var eligible = await FilterIntakeListingAsync(context.Artist.id, labels, extra);
        var nativeIds = native.Select(d => d.identifier).ToHashSet(StringComparer.Ordinal);
        var docs = native.Concat(eligible.Where(d => !nativeIds.Contains(d.identifier))).ToArray();

        await PreloadData(context.Artist);
        var selected = new List<DiscoveredItem<ArchiveItemId, ArchiveSelectedItem>>();

        foreach (var doc in docs)
        {
            var reason = ImportReason(
                doc,
                existingSources.GetValue(doc.identifier),
                existingSourceReviewInformation.GetValue(doc.identifier),
                null
            );
            if (reason != null)
            {
                selected.Add(
                    new(
                        new(doc.identifier),
                        new(doc, reason, FromIntake: !nativeIds.Contains(doc.identifier))
                    )
                );
            }
        }

        return new(
            selected.ToArray(),
            docs.Select(doc => new ArchiveItemId(doc.identifier)).ToArray()
        );
    }

    /// <summary>Fetches one item and applies valid recording metadata in a catalog transaction.</summary>
    public async Task<ArchiveItemResult> ImportArchiveItemAsync(
        ProviderContext context,
        ArchiveItemInput input
    )
    {
        var item = await ResolveSelectedItemAsync(context, input);

        ArchiveSkipReason? skip = null;
        string? diagnostic = null;
        var metadata = await FetchItemMetadata(
            context.Artist,
            item.Input.Document,
            item.Input.Reason,
            null,
            context.CancellationToken,
            (reason, detail) =>
            {
                skip = reason;
                diagnostic = detail;
            }
        );
        if (metadata == null)
        {
            return new(item.Id, ItemDisposition.Skipped, null, skip, diagnostic);
        }

        // Each retry may fetch new metadata. Read current catalog state inside the
        // transaction; the source upsert preserves identity if another attempt committed.
        return await context.CommitAsync(async () =>
        {
            var intake = IsIntake(context) || item.Input.FromIntake;
            var source = await _sourceService.ForUpstreamIdentifierFromPrimary(
                context.Artist,
                item.Id.Value
            );

            // Native and intake discovery can find the same new recording. Serialize both
            // writers, but keep existing native copies refreshable even for historical duplicates.
            if (
                (intake || source == null)
                && !await LockApprovedCreditAsync(context.Artist.id, item.Input.Document, intake)
            )
            {
                log.LogWarning(
                    "Archive credit changed or conflicts with an existing owner for {Identifier}, artist {ArtistId}",
                    item.Id.Value,
                    context.Artist.id
                );
                return new(
                    item.Id,
                    ItemDisposition.Skipped,
                    null,
                    ArchiveSkipReason.LabelNoLongerApproved,
                    "The credit changed or another artist owns this recording"
                );
            }

            if (HasNoVbrMp3Files(metadata.Details))
            {
                return new ArchiveItemResult(
                    item.Id,
                    ItemDisposition.Skipped,
                    source == null ? null : new CatalogSourceId(source.id),
                    ArchiveSkipReason.NoVbrMp3,
                    "Metadata contains no VBR MP3 files"
                );
            }

            if (
                intake
                && !metadata.Details.files!.Any(file =>
                    file?.format == "VBR MP3" && HasRequiredTrackFields(file)
                )
            )
            {
                log.LogInformation(
                    ImportEvents.ArchiveItemSkipped,
                    "Skipping Archive intake item {ItemIdentifier}: every VBR MP3 was filtered out",
                    item.Id.Value
                );
                return new(
                    item.Id,
                    ItemDisposition.Skipped,
                    null,
                    ArchiveSkipReason.NoPlayableTracks,
                    "All VBR MP3 files lack a name or duration"
                );
            }

            await ImportSingleIdentifier(
                context.Artist,
                source,
                item.Input.Document,
                metadata.Details,
                context.Source,
                metadata.DisplayDate,
                null,
                intake
            );

            var current =
                await _sourceService.ForUpstreamIdentifierFromPrimary(context.Artist, item.Id.Value)
                ?? throw new InvalidOperationException("Archive import did not produce a source.");

            return new ArchiveItemResult(
                item.Id,
                ItemDisposition.Applied,
                new CatalogSourceId(current.id)
            );
        });
    }

    /// <summary>Returns a bounded deletion plan supported by discovery and direct upstream evidence.</summary>
    public async Task<ArchiveDeletionPlan> VerifyDeletionsAsync(
        ProviderContext context,
        ArchiveSelection selection,
        ArchiveItemId[] noMp3,
        int deletionLimit = RefreshArchiveArtist.DefaultDeletionLimit
    )
    {
        if (selection.SkipDeletionCheck)
        {
            return new(ArchiveDeletionDisposition.NotApplicable, []);
        }

        var existing = await SourcesForDeletionAsync(context);
        var observed = selection.ObservedIdentifiers.Select(id => id.Value);
        var ineligible = noMp3.Select(id => id.Value).ToHashSet();
        var candidates = existing
            .Select(source => source.upstream_identifier)
            .Except(observed.Except(ineligible))
            .ToArray();

        // The guard limits stored recordings at risk, not skipped upstream items.
        // Candidates already include existing recordings that lost their MP3s.
        if (ExceedsDeletionLimit(candidates.Length, deletionLimit))
        {
            await ReportDeletionGuard(context.Artist, candidates, null, deletionLimit);
            return new(ArchiveDeletionDisposition.Guarded, []);
        }

        var verification = await VerifyDeletionCandidatesAsync(
            candidates,
            ineligible,
            http,
            message => ImportProgress.WriteLine(log, null, message),
            deletionLimit
        );

        return new(
            ArchiveDeletionDisposition.Allowed,
            verification
                .Decisions.Select(d => new ArchiveDeletionDecision(
                    new(d.Identifier),
                    d.Status == "Ineligible"
                        ? ArchiveDeletionEvidence.NoVbrMp3
                        : Enum.Parse<ArchiveDeletionEvidence>(d.Status),
                    d.Delete ? ArchiveDeletionAction.Delete : ArchiveDeletionAction.Keep,
                    d.Reason
                ))
                .ToArray()
        );
    }

    /// <summary>Applies only the fixed, verified deletions; a retry cannot add new candidates.</summary>
    public Task<ArchiveDeletionResult> ApplyDeletionsAsync(
        ProviderContext context,
        ArchiveDeletionPlan plan
    ) =>
        context.CommitAsync(async () =>
        {
            if (plan.Disposition != ArchiveDeletionDisposition.Allowed)
            {
                return new ArchiveDeletionResult(plan.Decisions, []);
            }

            // Never discover additional candidates here: retries may delete only
            // the identifiers approved by the workflow's fixed verification result.
            var approved = plan
                .Decisions.Where(d => d.Action == ArchiveDeletionAction.Delete)
                .Select(d => d.Item.Value)
                .ToList();
            if (approved.Count > 0)
            {
                await _sourceService.RemoveSourcesWithUpstreamIdentifiers(
                    context.Artist.id,
                    approved,
                    IsIntake(context) ? "archive.org" : null
                );
            }

            var current = (await SourcesForDeletionAsync(context))
                .Select(s => s.upstream_identifier)
                .ToHashSet();

            return new ArchiveDeletionResult(
                plan.Decisions,
                approved
                    .Where(id => !current.Contains(id))
                    .Select(id => new ArchiveItemId(id))
                    .ToArray()
            );
        });

    private async Task<DiscoveredItem<ArchiveItemId, ArchiveSelectedItem>> ResolveSelectedItemAsync(
        ProviderContext context,
        ArchiveItemInput input
    )
    {
        if (input is DiscoveredArchiveItem discovered)
        {
            return discovered.Item;
        }

        if (input is not RequestedArchiveItem requested)
        {
            throw new ArgumentException("Unknown Archive item input.", nameof(input));
        }

        // A shared intake collection alone does not establish a targeted tape's artist.
        var intake = IsIntake(context);
        var search = new ArchiveOrgSearchClient(http);
        var document = await search.FetchItemAsync(
            context.Source.upstream_identifier,
            requested.Item.Value,
            intake
        );
        if (
            !intake
            && document == null
            && (await AssignedIdentifiers(context.Artist.uuid)).Contains(requested.Item.Value)
        )
        {
            intake = true;
            document = await search.FetchItemAsync(
                context.Source.upstream_identifier,
                requested.Item.Value,
                intake
            );
        }
        if (document == null)
        {
            throw new ApplicationFailureException(
                "The requested Archive item was not found in its collection.",
                "ArchiveItemNotFound",
                nonRetryable: true
            );
        }

        if (intake)
        {
            var labels = IsIntake(context) ? await ReadIntakeLabelsAsync(context.Artist.id) : [];
            var eligible = await FilterIntakeListingAsync(context.Artist.id, labels, [document]);
            if (eligible.Count == 0)
            {
                throw new ApplicationFailureException(
                    "The Archive tape has no approved label for this artist or is already under another artist.",
                    "ArchiveIntakeItemIneligible",
                    nonRetryable: true
                );
            }
        }

        return new(requested.Item, new(document, "targeted_show", intake));
    }

    private static bool IsIntake(ProviderContext context) =>
        context.Source.upstream_identifier == ArchiveItemScrapeClient.TapersSection;

    private Task<IEnumerable<Relisten.Api.Models.Source>> SourcesForDeletionAsync(
        ProviderContext context
    ) =>
        IsIntake(context)
            ? _sourceService.AllForArtistWithLinkFromPrimary(context.Artist, "archive.org")
            : _sourceService.AllForArtistFromPrimary(context.Artist);

    private Task<IntakeLabel[]> ReadIntakeLabelsAsync(int artistId) =>
        db.WithWriteConnection(async connection =>
            (
                await connection.QueryAsync<IntakeLabel>(
                    "SELECT normalized_label AS label, creators FROM intake_labels WHERE artist_id = @artistId",
                    new { artistId }
                )
            ).ToArray()
        );

    private Task<string[]> AssignedIdentifiers(Guid artist) =>
        db.WithWriteConnection(async connection =>
            (
                await connection.QueryAsync<string>(
                    "SELECT archive_identifier FROM norm.archive_item_decisions WHERE artist_uuid=@artist AND ended_at IS NULL ORDER BY 1",
                    new { artist }
                )
            ).ToArray()
        );

    // A row lock alone cannot protect an absent exception. Assignment writers take
    // the same transaction lock before replacing a credit for this identifier.
    private Task<bool> LockApprovedCreditAsync(int artistId, SearchDoc doc, bool intake) =>
        db.WithWriteConnection(async connection =>
        {
            var key = new
            {
                artistId,
                id = doc.identifier,
                intake,
                intakeMapping = ArchiveItemScrapeClient.TapersSection,
                label = ArtistLabel.Normalize(doc.creator ?? []),
            };
            await connection.ExecuteAsync(
                "SELECT pg_advisory_xact_lock(hashtextextended(@id, 4821))",
                key
            );
            return await connection.QuerySingleAsync<bool>(
                """
                WITH credit AS (
                    SELECT a.id FROM norm.archive_item_decisions d JOIN artists a ON a.uuid=d.artist_uuid
                    WHERE d.archive_identifier=@id AND d.ended_at IS NULL
                )
                SELECT coalesce(
                    (SELECT id=@artistId FROM credit),
                    NOT @intake OR EXISTS(
                        SELECT FROM intake_labels WHERE artist_id=@artistId AND normalized_label=@label FOR SHARE
                    )
                ) AND NOT EXISTS (
                    -- Native collections can share a recording. Only intake or an explicit
                    -- credit requires a single owner across collections.
                    SELECT FROM sources s
                    WHERE s.upstream_identifier=@id AND s.artist_id<>@artistId
                      AND (@intake OR EXISTS(SELECT FROM credit) OR EXISTS(
                          SELECT FROM artists_upstream_sources m WHERE m.artist_id=s.artist_id
                          AND m.upstream_source_id=1 AND m.upstream_identifier=@intakeMapping
                      ))
                )
                """,
                key
            );
        });

    private async Task<IList<SearchDoc>> FilterIntakeListingAsync(
        int artistId,
        IntakeLabel[] labels,
        IList<SearchDoc> docs
    )
    {
        if (docs.Count == 0)
        {
            return [];
        }
        var ids = docs.Select(d => d.identifier).ToArray();
        var decisions = await db.WithWriteConnection(async connection =>
            (
                await connection.QueryAsync<(string Id, int Artist)>(
                    """
                    SELECT d.archive_identifier, a.id FROM norm.archive_item_decisions d
                    JOIN artists a ON a.uuid=d.artist_uuid
                    WHERE d.ended_at IS NULL AND d.archive_identifier=ANY(@ids)
                    """,
                    new { ids }
                )
            ).ToDictionary(x => x.Id, x => x.Artist)
        );
        var approved = labels.Select(l => l.Label).ToHashSet(StringComparer.Ordinal);
        var matching = docs.Where(doc =>
                decisions.TryGetValue(doc.identifier, out var owner)
                    ? owner == artistId
                    : approved.Contains(ArtistLabel.Normalize(doc.creator ?? []))
            )
            .ToArray();
        var alreadyOwned = (
            await _sourceService.IdentifiersUnderOtherArtists(
                artistId,
                matching.Select(doc => doc.identifier).ToArray()
            )
        ).ToHashSet(StringComparer.Ordinal);
        foreach (var id in alreadyOwned)
        {
            log.LogWarning(
                "Archive recording {Identifier} already belongs to another artist; skipping for {ArtistId}",
                id,
                artistId
            );
        }
        return matching.Where(doc => !alreadyOwned.Contains(doc.identifier)).ToArray();
    }

    private sealed class IntakeLabel
    {
        public string Label { get; init; } = null!;
        public string[] Creators { get; init; } = [];
    }
}

/// <summary>Evidence produced by the shared Archive deletion policy used by both ingestion engines.</summary>
public record DeletionDecision(string Identifier, string Status, string Reason, bool Delete);
