using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Hangfire.Console;
using Hangfire.Server;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Relisten.Api.Models;
using Relisten.Data;
using Relisten.Import.PhishNet;
using Relisten.Ingestion;

namespace Relisten.Import
{
    public partial class PhishNetImporter : ImporterBase
    {
        readonly LinkService linkService;
        readonly string? phishNetApiKey;
        PhishNetApiClient phishNetApiClient;

        public PhishNetImporter(
            CatalogRebuildService catalog,
            SourceService sourceService,
            SourceReviewService sourceReviewService,
            LinkService linkService,
            IConfiguration configuration,
            ILogger<PhishNetImporter> log
        )
            : base(catalog, log)
        {
            this.linkService = linkService;
            _sourceService = sourceService;
            _log = log;
            _sourceReviewService = sourceReviewService;
            http = new PhishNetHttpClientFactory().HttpClient;
            phishNetApiKey = PhishNetApiClient.ApiKeyFrom(configuration);
            phishNetApiClient = new PhishNetApiClient(http, phishNetApiKey);
        }

        protected SourceService _sourceService { get; set; }
        protected SourceReviewService _sourceReviewService { get; set; }
        protected ILogger<PhishNetImporter> _log { get; set; }

        public override UpstreamProvider Provider => UpstreamProvider.PhishNet;

        public override ImportableData ImportableDataForArtist(Artist artist)
        {
            return ImportableData.SourceRatings
                | ImportableData.SourceReviews
                | ImportableData.Sources;
        }

        public override async Task<ImportStats> ImportDataForArtist(
            Artist artist,
            ArtistUpstreamSource src,
            PerformContext? ctx
        )
        {
            var stats = new ImportStats();

            var allSources = (
                await _sourceService.AllForArtistWithLinkFrom(
                    artist,
                    UpstreamProvider.Phishin.ToValue()
                )
            )
                .OrderBy(s => s.display_date)
                .ToList();

            var sources = CurrentImportOptions.IsThinScrape
                ? allSources
                    .Where(s =>
                        s.display_date.StartsWith(CurrentImportOptions.OnlyYear.ToString()!)
                    )
                    .ToList()
                : allSources;

            var prog = ctx?.WriteProgressBar();

            ImportProgress.WriteLine(
                log,
                ctx,
                $"Processing {sources.Count} recordings{(CurrentImportOptions.IsThinScrape ? $" (filtered to year {CurrentImportOptions.OnlyYear}, {allSources.Count} total)" : "")}"
            );

            var phishNetApiShows = await phishNetApiClient.Shows(ctx);

            if (prog == null)
            {
                foreach (var dbSource in sources)
                {
                    stats += await ProcessSource(artist, src, dbSource, phishNetApiShows, ctx);
                }
            }
            else
            {
                await sources.ForEachAsync(
                    async dbSource =>
                    {
                        stats += await ProcessSource(artist, src, dbSource, phishNetApiShows, ctx);
                    },
                    prog,
                    10
                );
            }

            ImportProgress.WriteLine(log, ctx, "Rebuilding...");

            await RebuildShows(artist);
            await RebuildYears(artist);

            return stats;
        }

        public override Task<ImportStats> ImportSpecificShowDataForArtist(
            Artist artist,
            ArtistUpstreamSource src,
            string? showIdentifier,
            PerformContext? ctx
        )
        {
            return Task.FromResult(new ImportStats());
        }

        private async Task<PhishNetScrapeResults> ScrapePhishNetForSource(
            Source dbSource,
            PerformContext? ctx
        )
        {
            var ratingScraper = new PhishNetRatingsScraper(http, dbSource.display_date);
            ImportProgress.WriteLine(
                log,
                ctx,
                $"Requesting {PhishNetRatingsScraper.PhishNetUrlForSource(dbSource.display_date)}"
            );

            return await ratingScraper.ScrapeRatings();
        }

        private async Task<ImportStats> ProcessSource(
            Artist artist,
            ArtistUpstreamSource src,
            Source dbSource,
            IList<PhishNetApiShow> phishNetApiShows,
            PerformContext? ctx,
            PhishNetScrapeResults? stagedRatings = null,
            IEnumerable<PhishNetApiReview>? stagedReviews = null
        )
        {
            var stats = new ImportStats();

            var ratings = stagedRatings ?? await ScrapePhishNetForSource(dbSource, ctx);
            var dirty = false;

            if (!ratings.RatingMatched)
            {
                ImportProgress.WriteLine(
                    log,
                    ctx,
                    $"{dbSource.display_date} skipping — failed to scrape ratings from phish.net"
                );
            }
            else
            {
                var newAvgRating = decimal.ToDouble(ratings.RatingAverage * 2.0m);

                if (
                    dbSource.num_ratings != ratings.RatingVotesCast
                    || Math.Abs(dbSource.avg_rating - newAvgRating) > 0.001
                )
                {
                    ImportProgress.WriteLine(
                        log,
                        ctx,
                        $"{dbSource.display_date} ratings changed: num_ratings {dbSource.num_ratings} → {ratings.RatingVotesCast}, avg_rating {dbSource.avg_rating} → {newAvgRating}"
                    );
                    dbSource.num_ratings = ratings.RatingVotesCast;
                    dbSource.avg_rating = newAvgRating;

                    dirty = true;
                }

                if (dbSource.num_reviews != ratings.NumberOfReviewsWritten)
                {
                    ImportProgress.WriteLine(
                        log,
                        ctx,
                        $"{dbSource.display_date} reviews changed: {dbSource.num_reviews} → {ratings.NumberOfReviewsWritten}"
                    );
                    var reviews =
                        stagedReviews
                        ?? await phishNetApiClient.Reviews(dbSource.display_date, ctx);

                    var dbReviews = reviews
                        .Select(rev => new SourceReview
                        {
                            rating = null,
                            title = null,
                            review = rev.review_text,
                            author = rev.username,
                            updated_at = rev.posted_at,
                        })
                        .ToList();

                    dbSource.num_reviews = dbReviews.Count;

                    dirty = true;

                    await ReplaceSourceReviews(stats, dbSource, dbReviews);
                }
            }

            var phishNetApiShow = phishNetApiShows.FirstOrDefault(pnetShow =>
                pnetShow.showdate == dbSource.display_date
            );

            if (
                phishNetApiShow?.setlist_notes is { } notes
                && !dbSource.description.Contains(notes)
            )
            {
                ImportProgress.WriteLine(
                    log,
                    ctx,
                    $"{dbSource.display_date} setlist_notes changed: [{dbSource.description.Length} chars] → [{phishNetApiShow.setlist_notes.Length} chars]"
                );
                dbSource.description = phishNetApiShow.setlist_notes;

                dirty = true;
            }

            if (dirty)
            {
                ImportProgress.WriteLine(log, ctx, $"{dbSource.display_date} changed!");
                await _sourceService.Save(dbSource);
                stats.Updated++;
            }

            stats.Created += (
                await linkService.AddLinksForSource(
                    dbSource,
                    [
                        new Link
                        {
                            source_id = dbSource.id,
                            for_ratings = true,
                            for_source = false,
                            for_reviews = true,
                            upstream_source_id = src.upstream_source_id,
                            url = PhishNetRatingsScraper.PhishNetUrlForSource(
                                dbSource.display_date
                            ),
                            label = "View on phish.net",
                        },
                    ]
                )
            ).Count();

            return stats;
        }

        private async Task<IEnumerable<SourceReview>> ReplaceSourceReviews(
            ImportStats stats,
            Source source,
            IList<SourceReview> reviews
        )
        {
            foreach (var review in reviews)
            {
                review.source_id = source.id;
            }

            var res = await _sourceReviewService.UpdateAll(source, reviews);

            stats.Created += res.Count();

            return res;
        }
    }
}
