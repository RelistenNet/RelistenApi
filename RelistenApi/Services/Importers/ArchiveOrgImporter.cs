using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Transactions;
using Hangfire.Console;
using Hangfire.Server;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Relisten.Api.Models;
using Relisten.Data;
using Relisten.Ingestion;
using Relisten.Services.Notifications;
using Relisten.Vendor;
using Relisten.Vendor.ArchiveOrg;
using Relisten.Vendor.ArchiveOrg.Metadata;
using Sentry;
using InvalidDataException = System.IO.InvalidDataException;

namespace Relisten.Import
{
    public partial class ArchiveOrgImporter : ImporterBase
    {
        private const int MaxSourcesDeletedPerSync = RefreshArchiveArtist.DefaultDeletionLimit;

        private static readonly ActivitySource ActivitySource = new("Relisten.Import");

        private readonly LinkService linkService;
        private readonly IDiscordWebhookNotifier discordWebhookNotifier;
        private readonly DbService db;
        private readonly RecordingIngestor recordings;

        private IDictionary<string, SourceReviewInformation?> existingSourceReviewInformation =
            new Dictionary<string, SourceReviewInformation?>();

        private IDictionary<string, Source?> existingSources = new Dictionary<string, Source?>();

        public ArchiveOrgImporter(
            CatalogRebuildService catalog,
            Microsoft.Extensions.Logging.ILogger<ArchiveOrgImporter> log,
            VenueService venueService,
            TourService tourService,
            SourceService sourceService,
            SourceSetService sourceSetService,
            SourceReviewService sourceReviewService,
            LinkService linkService,
            SourceTrackService sourceTrackService,
            IDiscordWebhookNotifier discordWebhookNotifier,
            DbService db,
            RecordingIngestor recordings
        )
            : base(catalog, log)
        {
            this.linkService = linkService;
            this.discordWebhookNotifier = discordWebhookNotifier;
            this.db = db;
            this.recordings = recordings;
            _sourceService = sourceService;
            _venueService = venueService;
            _tourService = tourService;

            _sourceReviewService = sourceReviewService;
            _sourceTrackService = sourceTrackService;
            _sourceSetService = sourceSetService;
        }

        protected SourceService _sourceService { get; set; }
        protected SourceSetService _sourceSetService { get; set; }
        protected SourceReviewService _sourceReviewService { get; set; }
        protected SourceTrackService _sourceTrackService { get; set; }
        protected VenueService _venueService { get; set; }
        protected TourService _tourService { get; set; }

        public override UpstreamProvider Provider => UpstreamProvider.ArchiveOrg;

        public override ImportableData ImportableDataForArtist(Artist artist)
        {
            var r =
                ImportableData.Sources
                | ImportableData.SourceReviews
                | ImportableData.SourceRatings;

            if (artist.features.per_source_venues)
            {
                r |= ImportableData.Venues;
            }

            return r;
        }

        public override async Task<ImportStats> ImportDataForArtist(
            Artist artist,
            ArtistUpstreamSource src,
            PerformContext? ctx
        )
        {
            return await ImportSpecificShowDataForArtist(artist, src, null, ctx);
        }

        public override async Task<ImportStats> ImportSpecificShowDataForArtist(
            Artist artist,
            ArtistUpstreamSource src,
            string? showIdentifier,
            PerformContext? ctx
        )
        {
            await PreloadData(artist);

            // Require a complete upstream result before importing or reconciling any sources.
            var docs = await new ArchiveOrgSearchClient(http).FetchAllAsync(
                src.upstream_identifier,
                CurrentImportOptions.OnlyYear,
                message => ImportProgress.WriteLine(log, ctx, message)
            );

            return await ProcessIdentifiers(artist, docs, src, showIdentifier, ctx);
        }

        private static string DetailsUrlForIdentifier(string identifier)
        {
            return $"https://archive.org/metadata/{Uri.EscapeDataString(identifier)}";
        }

        private async Task<ImportStats> ProcessIdentifiers(
            Artist artist,
            IList<SearchDoc> docs,
            ArtistUpstreamSource src,
            string? showIdentifier,
            PerformContext? ctx
        )
        {
            using var artistActivity = ActivitySource.StartActivity($"import-artist:{artist.slug}");
            artistActivity?.SetTag("artist.id", artist.id);
            artistActivity?.SetTag("artist.name", artist.name);

            var stats = new ImportStats();

            artistActivity?.SetTag("source_count", docs.Count);
            ImportProgress.WriteLine(log, ctx, $"Checking {docs.Count} archive.org results");

            var prog = ctx?.WriteProgressBar();

            var identifiersWithoutMP3s = new HashSet<string>();

            async Task ProcessDocument(SearchDoc doc)
            {
                try
                {
                    var source = existingSources.GetValue(doc.identifier);
                    var reason = ImportReason(
                        artist,
                        doc,
                        source,
                        existingSourceReviewInformation.GetValue(doc.identifier),
                        showIdentifier
                    );
                    if (reason == null)
                    {
                        return;
                    }

                    var metadata = await FetchItemMetadata(artist, doc, reason, ctx);
                    if (metadata == null)
                    {
                        return;
                    }

                    using var scope = new TransactionScope(
                        TransactionScopeOption.Required,
                        new TransactionOptions { IsolationLevel = IsolationLevel.RepeatableRead },
                        TransactionScopeAsyncFlowOption.Enabled
                    );
                    try
                    {
                        stats += await ImportSingleIdentifier(
                            artist,
                            source,
                            doc,
                            metadata.Details,
                            src,
                            metadata.DisplayDate,
                            metadata.Recording,
                            ctx
                        );
                    }
                    catch (NoVBRMp3FilesException)
                    {
                        identifiersWithoutMP3s.Add(doc.identifier);
                    }

                    scope.Complete();
                }
                catch (Exception error)
                {
                    ImportProgress.WriteLine(log, ctx, $"Error processing {doc.identifier}:");
                    ImportProgress.LogException(log, ctx, error);
                    error.Data["artist"] = artist.name;
                    error.Data["archive_org_identifier"] = doc.identifier;
                    SentrySdk.CaptureException(error);
                }
            }

            if (prog == null)
            {
                foreach (var doc in docs)
                {
                    await ProcessDocument(doc);
                }
            }
            else
            {
                await docs.AsyncForEachWithProgress(prog, ProcessDocument);
            }

            if (showIdentifier == null && !CurrentImportOptions.IsThinScrape)
            {
                var verification = await CheckRemovalsAsync(
                    artist,
                    docs.Select(d => d.identifier),
                    identifiersWithoutMP3s,
                    ctx
                );
                if (verification.Identifiers.Count > 0)
                {
                    ImportProgress.WriteLine(
                        log,
                        ctx,
                        $"Removing {verification.Identifiers.Count} sources "
                            + $"confirmed deleted upstream or without VBR MP3 files: "
                            + string.Join(',', verification.Identifiers)
                    );
                    stats.Removed += await _sourceService.RemoveArchiveSources(
                        artist.id,
                        verification.Identifiers
                    );
                }
            }

            ImportProgress.WriteLine(log, ctx, $"Import stats: {stats}");

            if (stats.Created > 0 || stats.Updated > 0 || stats.Removed > 0)
            {
                ImportProgress.WriteLine(log, ctx, "Rebuilding shows...");
                await RebuildShows(artist);

                ImportProgress.WriteLine(log, ctx, "--> rebuilt shows!");
                ImportProgress.WriteLine(log, ctx, "Rebuilding years...");

                await RebuildYears(artist);

                ImportProgress.WriteLine(log, ctx, "--> rebuilt years!");
            }
            else
            {
                ImportProgress.WriteLine(
                    log,
                    ctx,
                    "No changes detected, skipping show/year rebuild."
                );
            }

            return stats;
        }

        private async Task<ArchiveDeletionVerification> CheckRemovalsAsync(
            Artist artist,
            IEnumerable<string> observed,
            ISet<string> noMp3,
            PerformContext? ctx,
            int deletionLimit = MaxSourcesDeletedPerSync
        )
        {
            var existing = await _sourceService.ArchiveIdentifiers(artist.id);
            var keep = observed.Except(noMp3);
            var candidates = existing.Except(keep).ToArray();
            var result = await VerifyDeletionCandidatesAsync(
                candidates,
                noMp3,
                http,
                message => ImportProgress.WriteLine(log, ctx, message),
                deletionLimit
            );

            if (result.SkippedChecks > 0)
            {
                log.LogWarning(
                    "Skipping archive.org cleanup for {ArtistSlug}. Search omitted {MissingCount} recordings",
                    artist.slug,
                    result.SkippedChecks
                );
                await SendGuardAlert(
                    $"archive.org search omitted {result.SkippedChecks} recordings for {artist.name} ({artist.slug}). "
                        + $"Skipped all verification and cleanup because the check limit is {MaxMissingItemChecks}. No sources were deleted.",
                    ctx
                );
            }
            else if (result.Guarded)
            {
                await ReportDeletionGuard(artist, result.VerifiedRemovals, ctx, deletionLimit);
            }

            return result;
        }

        // A broken listing can omit thousands of live recordings. Bound the work separately
        // from the deletion limit. Ten batches at the 20s timeout fit a five-minute activity.
        private const int MaxMissingItemChecks = 50;
        private const int ChecksPerBatch = 5;

        internal static async Task<ArchiveDeletionVerification> VerifyDeletionCandidatesAsync(
            IReadOnlyCollection<string> candidates,
            ISet<string> identifiersWithoutMP3s,
            HttpClient httpClient,
            Action<string> log,
            int deletionLimit = MaxSourcesDeletedPerSync
        )
        {
            var missing = candidates.Count(id => !identifiersWithoutMP3s.Contains(id));
            if (missing > MaxMissingItemChecks)
            {
                return new([], deletionLimit, missing);
            }

            var metadataClient = new ArchiveOrgMetadataClient(httpClient);
            async Task<DeletionDecision> CheckAsync(string identifier)
            {
                if (identifiersWithoutMP3s.Contains(identifier))
                {
                    return new(
                        identifier,
                        "Ineligible",
                        "Metadata contains no VBR MP3 files",
                        true
                    );
                }

                var result = await metadataClient.CheckAsync(identifier);
                return new(
                    identifier,
                    result.Status.ToString(),
                    result.Reason,
                    result.Status is ArchiveOrgItemStatus.Deleted or ArchiveOrgItemStatus.Dark
                );
            }

            var decisions = new List<DeletionDecision>();
            foreach (
                var batch in candidates
                    .OrderBy(identifiersWithoutMP3s.Contains)
                    .Chunk(ChecksPerBatch)
            )
            {
                foreach (var decision in await Task.WhenAll(batch.Select(CheckAsync)))
                {
                    decisions.Add(decision);
                    log(
                        $"Archive.org deletion check {decision.Identifier}: {decision.Status} ({decision.Reason})"
                    );
                }
            }

            return new(decisions.ToArray(), deletionLimit);
        }

        internal record ArchiveDeletionVerification(
            DeletionDecision[] Decisions,
            int DeletionLimit,
            int SkippedChecks = 0
        )
        {
            internal List<string> VerifiedRemovals { get; } =
                Decisions
                    .Where(decision => decision.Delete)
                    .Select(decision => decision.Identifier)
                    .ToList();

            internal bool Guarded =>
                SkippedChecks > 0 || ExceedsDeletionLimit(VerifiedRemovals.Count, DeletionLimit);
            internal List<string> Identifiers => Guarded ? [] : VerifiedRemovals;
        }

        internal static bool HasNoVbrMp3Files(RootObject details)
        {
            if (details.files == null)
            {
                throw new InvalidDataException(
                    "Archive.org item metadata is missing its files array."
                );
            }

            return !details.files.Any(file => file?.format == "VBR MP3");
        }

        internal static bool ExceedsDeletionLimit(
            int sourceCount,
            int deletionLimit = MaxSourcesDeletedPerSync
        )
        {
            return sourceCount > deletionLimit;
        }

        private async Task<ImportStats> ImportSingleIdentifier(
            Artist artist,
            Source? dbSource,
            SearchDoc searchDoc,
            RootObject detailsRoot,
            ArtistUpstreamSource upstreamSrc,
            string properDisplayDate,
            PreparedRecording? recording,
            PerformContext? ctx,
            bool fromIntake = false
        )
        {
            var stats = new ImportStats();

            var upstream_identifier = searchDoc.identifier;
            // A curator may have edited the recording since discovery.
            if (dbSource != null)
            {
                dbSource = await _sourceService.ForArtistAndIdForUpdate(artist, dbSource.id);
            }
            var previous = dbSource;
            var isUpdate = dbSource != null;

            var meta = detailsRoot.metadata!;
            var files = detailsRoot.files?.AsEnumerable();
            if (
                fromIntake
                || upstreamSrc.upstream_identifier == ArchiveItemScrapeClient.TapersSection
            )
            {
                // Malformed files must not poison the name lookup for playable tracks.
                files = files?.Where(file => file?.name != null);
            }

            if (HasNoVbrMp3Files(detailsRoot))
            {
                ImportProgress.WriteLine(
                    log,
                    ctx,
                    "\tNo VBR MP3 files found for {0}",
                    searchDoc.identifier
                );

                throw new NoVBRMp3FilesException();
            }

            var dbReviews =
                detailsRoot.reviews == null
                    ? new List<SourceReview>()
                    : detailsRoot
                        .reviews.Select(rev =>
                        {
                            return new SourceReview
                            {
                                rating = rev.stars * 2, // scale to out of 10
                                title = rev.reviewtitle,
                                review = rev.reviewbody?.Replace("Â", "") ?? "",
                                author = rev.reviewer,
                                updated_at = rev.reviewdate,
                            };
                        })
                        .ToList();

            var playback = ArchivePlayback.InOrder(files!).ToArray();
            var provider = ProviderRecording.FromArchive(
                detailsRoot,
                playback,
                artist.features.per_source_venues,
                recordings.Policy.Extract
            );
            var saved = await RecordingStore.ImportAsync(
                db,
                previous,
                provider,
                recording,
                recordings.Policy,
                log,
                effective =>
                    SaveRecordingAsync(
                        artist,
                        detailsRoot,
                        searchDoc,
                        properDisplayDate,
                        previous,
                        effective
                    )
            );
            dbSource = saved.Source;
            if (isUpdate)
            {
                stats.Updated++;
            }
            else
            {
                stats.Created++;
                existingSources[dbSource.upstream_identifier] = dbSource;
            }

            stats.Created += (await ReplaceSourceReviews(dbSource, dbReviews)).Count();

            stats.Created += (
                await linkService.AddLinksForSource(
                    dbSource,
                    LinksForSource(artist, dbSource, upstreamSrc)
                )
            ).Count();

            stats.Created += await SavePlaybackAsync(artist, dbSource, meta, playback, saved.Edits);

            // A cached placement without its verified sheet can borrow the wrong
            // definition from the description. Preserve the last reading during
            // download retries. Title changes invalidate their own ranges.
            var missingOriginals =
                previous != null
                && provider.Attachments is { Length: > 0 }
                && saved.Edits.Sheets == null;
            if (!saved.Edits.PreserveExisting && !missingOriginals)
            {
                await TrackFootnoteStore.RefreshAsync(
                    db,
                    dbSource,
                    saved.Edits.Printed ?? [],
                    log,
                    sheets: saved.Edits.Sheets
                );
            }
            return stats;
        }

        private async Task<Source> SaveRecordingAsync(
            Artist artist,
            RootObject details,
            SearchDoc doc,
            string date,
            Source? previous,
            EffectiveRecording effective
        )
        {
            Venue? venue = null;
            if (effective.Place is { } place)
            {
                venue =
                    await _venueService.ForUpstreamIdentifier(artist, place.UpstreamId)
                    ?? await _venueService.Save(
                        new Venue
                        {
                            artist_id = artist.id,
                            name = place.Name,
                            location = place.Location,
                            upstream_identifier = place.UpstreamId,
                            slug = Slugify(place.Name),
                            updated_at = doc.max_updated_at,
                        }
                    );
            }
            var source = CreateSourceForMetadata(artist, details, doc, date, venue, effective);
            if (previous != null)
            {
                source.id = previous.id;
                // Rebuild owns reassociation after an upstream date correction.
                if (previous.display_date == date)
                {
                    source.show_id = previous.show_id;
                }
                if (SameArchiveSource(previous, source))
                {
                    return previous;
                }
            }
            return await _sourceService.Save(source);
        }

        private static bool SameArchiveSource(Source existing, Source incoming) =>
            existing.updated_at == incoming.updated_at
            && existing.display_date == incoming.display_date
            && existing.show_id == incoming.show_id
            && existing.venue_id == incoming.venue_id
            && existing.is_soundboard == incoming.is_soundboard
            && existing.is_remaster == incoming.is_remaster
            && existing.flac_type == incoming.flac_type
            && existing.description == incoming.description
            && existing.taper_notes == incoming.taper_notes
            && RecordingFields.For(incoming) == RecordingFields.For(existing)
            && (
                incoming.upstream_collections == null
                || incoming.upstream_collections.SequenceEqual(existing.upstream_collections ?? [])
            );

        private async Task<int> SavePlaybackAsync(
            Artist artist,
            Source dbSource,
            Metadata meta,
            ArchivePlayback[] playback,
            ArchiveEdits edits
        )
        {
            var sets =
                edits.Sets.Length == 0
                    ? new[] { CreateSetForSource(dbSource) }
                    : edits
                        .Sets.Select(
                            (start, index) =>
                                new SourceSet
                                {
                                    source_id = dbSource.id,
                                    index = index,
                                    name = start.Label,
                                    is_encore = start.Label.Contains(
                                        "encore",
                                        StringComparison.OrdinalIgnoreCase
                                    ),
                                    updated_at = dbSource.updated_at,
                                }
                        )
                        .ToArray();
            var current = await ArchivePlaybackState.ReadAsync(db, dbSource.id);
            var titles = current.ResolveTitles(meta.identifier, playback, edits);
            if (current.Matches(playback, sets, edits, titles))
            {
                return 0;
            }
            var saved = (
                await _sourceSetService.UpdateAll(dbSource, sets, SourceSetUuidVersion.V1)
            ).ToDictionary(set => set.index);

            var dbTracks = playback.Select(track =>
            {
                var index = Math.Max(
                    0,
                    Array.FindLastIndex(edits.Sets, s => s.StartTrack <= track.Position)
                );

                var display = titles.GetValueOrDefault(track.Position, track.Title);
                var row = CreateSourceTrackForFile(
                    artist,
                    dbSource,
                    meta,
                    track with
                    {
                        Title = display,
                    },
                    saved[index]
                );
                row.upstream_title = display == track.Title ? null : track.Title;
                return row;
            });

            var inserted = await _sourceTrackService.InsertAll(dbSource, dbTracks);
            ResetTrackSlugCounts();
            return saved.Count + inserted.Count();
        }

        private IEnumerable<Link> LinksForSource(
            Artist artist,
            Source dbSource,
            ArtistUpstreamSource src
        )
        {
            var links = new List<Link>
            {
                new()
                {
                    source_id = dbSource.id,
                    for_ratings = true,
                    for_source = true,
                    for_reviews = true,
                    upstream_source_id = src.upstream_source_id,
                    url = "https://archive.org/details/" + dbSource.upstream_identifier,
                    label = "View on archive.org",
                },
            };

            if (
                artist.upstream_sources.Any(s =>
                    s.upstream_source_id == 6 /* setlist.fm */
                )
            )
            {
                links.Add(
                    new Link
                    {
                        source_id = dbSource.id,
                        for_ratings = false,
                        for_source = false,
                        for_reviews = false,
                        upstream_source_id =
                            6 /* setlist.fm */
                        ,
                        url = "https://www.setlist.fm/",
                        label = "Setlist Information from setlist.fm",
                    }
                );
            }

            return links;
        }

        private async Task<IEnumerable<SourceReview>> ReplaceSourceReviews(
            Source source,
            IEnumerable<SourceReview> reviews
        )
        {
            foreach (var review in reviews)
            {
                review.source_id = source.id;
            }

            return await _sourceReviewService.UpdateAll(source, reviews);
        }

        private SourceSet CreateSetForSource(Source source)
        {
            return new SourceSet
            {
                source_id = source.id,
                index = 0,
                is_encore = false,
                name = "Set",
                updated_at = source.updated_at,
            };
        }

        private static Source CreateSourceForMetadata(
            Artist artist,
            RootObject detailsRoot,
            SearchDoc searchDoc,
            string properDisplayDate,
            Venue? dbVenue,
            EffectiveRecording effective
        )
        {
            var meta = detailsRoot.metadata;
            var remaster =
                meta.identifier.EmptyIfNull().ContainsInsensitive("remast")
                || meta.title.EmptyIfNull().ContainsInsensitive("remast")
                || meta.source.EmptyIfNull().ContainsInsensitive("remast")
                || meta.lineage.EmptyIfNull().ContainsInsensitive("remast");

            var flac_type = FlacType.NoFlac;

            if (detailsRoot.files?.Any(f => f.format == "24bit Flac") ?? false)
            {
                flac_type = FlacType.Flac24Bit;
            }
            else if (detailsRoot.files?.Any(f => f.format == "Flac") ?? false)
            {
                flac_type = FlacType.Flac16Bit;
            }

            var source = new Source
            {
                artist_id = artist.id,
                is_remaster = remaster,
                has_jamcharts = false,
                avg_rating = 0, // dbReviews.Average(rev => 1.0 * rev.rating),
                num_reviews = 0, // dbReviews.Count,
                upstream_identifier = meta.identifier,
                upstream_collections = meta.CollectionNames(),
                description = meta.description.EmptyIfNull(),
                taper_notes = meta.notes.EmptyIfNull(),
                updated_at = searchDoc.max_updated_at,
                venue_id = dbVenue?.id,
                display_date = properDisplayDate,
                flac_type = flac_type,
            };
            effective.ApplyTo(source);
            return source;
        }

        private SourceTrack CreateSourceTrackForFile(
            Artist artist,
            Source dbSource,
            Metadata meta,
            ArchivePlayback track,
            SourceSet set
        )
        {
            var file = track.Mp3;
            var flac = track.Flac;
            return new SourceTrack
            {
                title = track.Title,
                track_position = track.Position,
                source_set_id = set?.id ?? -1,
                source_id = dbSource.id,
                duration = track.Seconds,
                slug = SlugifyTrack(track.Title),
                mp3_url = track.Url(meta.identifier),
                mp3_md5 = file.md5,
                flac_url =
                    flac == null
                        ? null
                        : $"https://archive.org/download/{meta.identifier}/{flac.name}",
                flac_md5 = flac?.md5,
                updated_at = dbSource.updated_at,
                artist_id = artist.id,
            };
        }

        private HashSet<int> retryRecordings = [];

        private async Task PreloadData(Artist artist)
        {
            // Use primary database methods to ensure read-after-write consistency.
            // This is important when content has been deleted before import (full refresh),
            // as the read replica may have replication lag.
            existingSources = (await _sourceService.AllForArtistFromPrimary(artist))
                .GroupBy(source => source.upstream_identifier)
                .ToDictionary(grp => grp.Key, grp => (Source?)grp.First());

            if (recordings.Enabled)
            {
                retryRecordings = await RecordingStore.RetriesAsync(db, artist.id, log);
            }
            existingSourceReviewInformation = (
                await _sourceService.AllSourceReviewInformationForArtistFromPrimary(artist)
            )
                .GroupBy(source => source.upstream_identifier)
                .ToDictionary(grp => grp.Key, grp => (SourceReviewInformation?)grp.First());
        }

        private class NoVBRMp3FilesException : Exception { }
    }
}
