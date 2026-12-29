using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire.Console;
using Hangfire.Server;
using Microsoft.Extensions.Logging;
using Relisten.Api.Models;
using Relisten.Ingestion.Providers.Archive;
using Relisten.Vendor;
using Relisten.Vendor.ArchiveOrg;
using Relisten.Vendor.ArchiveOrg.Metadata;
using Sentry;
using InvalidDataException = System.IO.InvalidDataException;

namespace Relisten.Import;

// Both ingestion engines use these selection, metadata-validation, and diagnostic
// rules. Hangfire owns its loop; Temporal owns activity retries and typed item results.
public partial class ArchiveOrgImporter
{
    private record ItemMetadata(
        RootObject Details,
        string DisplayDate,
        PreparedRecording? Recording
    );

    private string? ImportReason(
        Artist artist,
        SearchDoc doc,
        Source? source,
        SourceReviewInformation? review,
        string? targetedIdentifier
    )
    {
        if (targetedIdentifier != null && targetedIdentifier != doc.identifier)
        {
            return null;
        }

        if (source == null)
        {
            return "new_source";
        }

        if (retryRecordings.Contains(source.id))
        {
            return "recording_due";
        }

        if (review != null)
        {
            // Archive sometimes omits every review freshness timestamp. Fetch the
            // item conservatively; one incomplete listing entry must not abort
            // discovery of the other recordings in the collection.
            if (doc.addeddate == null && doc.publicdate == null && doc.reviewdate == null)
            {
                return "review_timestamp_missing";
            }

            if (doc.max_review_date > review.review_max_updated_at)
            {
                return "reviews_updated";
            }
        }

        var date = ResolveArchiveDate(
            artist,
            doc.raw_display_date,
            doc.identifier,
            source.description
        );
        if (date != null && source.display_date != date)
        {
            return "date_updated";
        }

        if (
            CurrentImportOptions.RescrapeRecentDays is { } days
            && doc.addeddate > DateTime.UtcNow.AddDays(-days)
        )
        {
            return "recently_added";
        }

        return targetedIdentifier == doc.identifier ? "targeted_show" : null;
    }

    private async Task<ItemMetadata?> FetchItemMetadata(
        Artist artist,
        SearchDoc doc,
        string reason,
        PerformContext? ctx,
        CancellationToken cancellationToken = default,
        Action<ArchiveSkipReason, string>? skipped = null
    )
    {
        using var sourceActivity = ActivitySource.StartActivity($"import-source:{doc.identifier}");
        sourceActivity?.SetTag("import.reason", reason);
        sourceActivity?.SetTag("archive.identifier because", doc.identifier);

        log.LogInformation(
            ImportEvents.ArchiveItemSelected,
            "Fetching Archive item {ItemIdentifier} because {Reason}",
            doc.identifier,
            reason
        );
        ctx?.WriteLine(
            "Pulling https://archive.org/metadata/{0} because '{1}'",
            doc.identifier,
            reason
        );

        using var detailRes = await http.GetAsync(
            DetailsUrlForIdentifier(doc.identifier),
            cancellationToken
        );
        detailRes.EnsureSuccessStatusCode();
        var detailsJson = await detailRes.Content.ReadAsStringAsync(cancellationToken);
        var detailsRoot = RootObject.Read(detailsJson);

        if (detailsRoot.is_dark ?? false)
        {
            log.LogInformation(
                ImportEvents.ArchiveItemSkipped,
                "Skipping Archive item {ItemIdentifier}: {Reason}",
                doc.identifier,
                "dark"
            );
            ImportProgress.WriteLine(log, ctx, "\tis_dark == true, skipping...");
            skipped?.Invoke(ArchiveSkipReason.DarkItem, "dark");
            return null;
        }

        if (!string.IsNullOrEmpty(detailsRoot.error) || detailsRoot.errcode.HasValue)
        {
            throw new InvalidDataException("Archive.org returned an item metadata error.");
        }

        if (detailsRoot.metadata?.identifier != doc.identifier)
        {
            throw new InvalidDataException(
                "Archive.org returned missing or mismatched item metadata."
            );
        }

        var originalDate = detailsRoot.metadata.date;
        var properDate =
            originalDate == null
                ? ReviewedArchiveDates.For(doc.identifier, null)
                : ResolveArchiveDate(
                    artist,
                    originalDate,
                    doc.identifier,
                    detailsRoot.metadata.description
                );

        if (originalDate == null && properDate == null)
        {
            log.LogWarning(
                ImportEvents.ArchiveItemSkipped,
                "Skipping Archive item {ItemIdentifier}: {Reason}",
                doc.identifier,
                "missing_date"
            );
            ImportProgress.WriteLine(
                log,
                ctx,
                "\tSkipping {0} because it has an invalid, unrecoverable metadata (e.g. date missing): {1}",
                doc.identifier,
                detailsRoot.metadata
            );

            var e = new ArgumentException("Invalid, unrecoverable metadata")
            {
                Data =
                {
                    ["artist"] = artist.name,
                    ["archive_identifier"] = doc.identifier,
                    ["background_job_id"] = ctx?.BackgroundJob.Id,
                },
            };

            SentrySdk.CaptureException(e);
            skipped?.Invoke(ArchiveSkipReason.MissingOrInvalidMetadata, "missing_date");

            return null;
        }

        if (properDate != null && originalDate != null && properDate != originalDate)
        {
            log.LogInformation(
                ImportEvents.ArchiveDateRemapped,
                "Remapped date for {ItemIdentifier}: {OriginalDate} to {DisplayDate}",
                doc.identifier,
                originalDate,
                properDate
            );
            ImportProgress.WriteLine(
                log,
                ctx,
                $"[REMAP_DATE] {doc.identifier}: '{originalDate}' → '{properDate}'"
            );
        }

        if (properDate == null)
        {
            log.LogWarning(
                ImportEvents.ArchiveItemSkipped,
                "Skipping Archive item {ItemIdentifier}: {Reason}",
                doc.identifier,
                "invalid_date"
            );
            ImportProgress.WriteLine(
                log,
                ctx,
                "\tSkipping {0} because it has an invalid, unrecoverable date: {1}",
                doc.identifier,
                detailsRoot.metadata?.date
            );

            var e = new ArgumentException(
                "Skipping doc because it has an invalid, unrecoverable date"
            )
            {
                Data =
                {
                    ["artist"] = artist.name,
                    ["archive_identifier"] = doc.identifier,
                    ["date"] = detailsRoot.metadata?.date,
                },
            };

            SentrySdk.CaptureException(e);
            skipped?.Invoke(ArchiveSkipReason.UnrepairedDate, "invalid_date");

            return null;
        }

        return new ItemMetadata(
            detailsRoot,
            properDate,
            await recordings.ArchiveAsync(artist, doc.identifier, detailsJson, cancellationToken)
        );
    }

    // Selection uses the same evidence saved by import, so a corrected tape isn't
    // fetched on every refresh just because the listing still has the old date.
    private static string? ResolveArchiveDate(
        Artist artist,
        string? date,
        string identifier,
        string? description
    )
    {
        var displayDate = ArchiveOrgImporterUtils.FixDisplayDate(date, identifier);
        return artist.slug == "phish"
            ? PhishArchiveDate.CorroboratedDate(displayDate, identifier, description) ?? displayDate
            : displayDate;
    }

    private async Task ReportDeletionGuard(
        Artist artist,
        IReadOnlyCollection<string> candidates,
        PerformContext? ctx,
        int deletionLimit = MaxSourcesDeletedPerSync
    )
    {
        foreach (var identifier in candidates)
        {
            log.LogWarning(
                "Archive.org deletion guard: would have deleted source "
                    + "{Identifier} (https://archive.org/details/{Identifier}) for {ArtistName} ({ArtistSlug})",
                identifier,
                identifier,
                artist.name,
                artist.slug
            );
        }

        var message = BuildDeletionGuardMessage(
            artist,
            candidates,
            ctx?.BackgroundJob.Id,
            deletionLimit
        );

        log.LogWarning(
            ImportEvents.ArchiveDeletionGuard,
            "Archive.org deletion guard blocked {SourceDeletionCount} source deletions for "
                + "{ArtistName} ({ArtistSlug}); threshold is {DeletionThreshold}",
            candidates.Count,
            artist.name,
            artist.slug,
            deletionLimit
        );
        await SendGuardAlert(message, ctx);
    }

    private async Task SendGuardAlert(string message, PerformContext? ctx)
    {
        ImportProgress.WriteLine(log, ctx, message);
        try
        {
            await discordWebhookNotifier.SendAsync(message);
        }
        catch (Exception error)
        {
            log.LogWarning(error, "Could not send Archive deletion guard notification.");
        }
    }

    // Discord rejects webhook content over 2000 characters. A small guard trip is worth
    // eyeballing source by source; a mass trip (e.g. an upstream search outage) is not, so
    // only a sample is listed and the per-identifier warnings above carry the full set.
    internal const int MaxDeletionGuardSourcesListed = 10;
    private const int DeletionGuardMessageBudget = 1900;

    internal static string BuildDeletionGuardMessage(
        Artist artist,
        IReadOnlyCollection<string> candidates,
        string? hangfireJobId,
        int deletionLimit = MaxSourcesDeletedPerSync
    )
    {
        var summary =
            $"🛑 Archive.org deletion guard blocked {candidates.Count} source "
            + $"deletions for {artist.name} ({artist.slug}); threshold is "
            + $"{deletionLimit}. No sources were deleted.";

        var footer =
            hangfireJobId == null
                ? ""
                : $"\n\nHangfire job: /relisten-admin/hangfire/jobs/details/{hangfireJobId}";

        var lines = new List<string>();
        var length = summary.Length + footer.Length;
        foreach (var identifier in candidates.Order(StringComparer.Ordinal))
        {
            // Angle brackets keep Discord from unfurling an embed per link.
            var line = $"\n- [{identifier}](<https://archive.org/details/{identifier}>)";
            if (
                lines.Count == MaxDeletionGuardSourcesListed
                || length + line.Length > DeletionGuardMessageBudget
            )
            {
                break;
            }

            lines.Add(line);
            length += line.Length;
        }

        var listing = lines.Count == 0 ? "" : "\n" + string.Concat(lines);
        var remaining = candidates.Count - lines.Count;
        if (lines.Count > 0 && remaining > 0)
        {
            listing += $"\n…and {remaining} more (see worker logs for the full list)";
        }

        return summary + listing + footer;
    }
}
