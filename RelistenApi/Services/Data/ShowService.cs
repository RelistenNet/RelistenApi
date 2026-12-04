using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Relisten.Api.Models;
using Relisten.Services.Popularity;

namespace Relisten.Data
{
    public class ShowService : RelistenDataServiceBase
    {
        public ShowService(
            DbService db,
            SourceService sourceService,
            Lazy<PopularityService> popularityService
        )
            : base(db)
        {
            _sourceService = sourceService;
            this.popularityService = popularityService;
        }

        private SourceService _sourceService { get; }

        // Ingestion uses catalog writes without constructing API-only background job dependencies.
        private readonly Lazy<PopularityService> popularityService;

        public async Task<IEnumerable<T>> ShowsForCriteriaGeneric<T>(
            Artist? artist,
            string where,
            object? parms,
            int? limit = null,
            string? orderBy = null,
            bool includeNestedObject = true
        )
            where T : Show
        {
            orderBy ??= "display_date ASC";
            var limitClause = limit == null ? "" : "LIMIT " + limit;

            var shows = (
                await db.WithConnection(con =>
                    con.QueryAsync<T, VenueWithShowCount, Tour, Era, Year, T>(
                        @"
                SELECT
                    s.*,
                    a.uuid as artist_uuid,
                    cnt.max_updated_at as most_recent_source_updated_at,
					cnt.source_count,
                    cnt.has_soundboard_source,
                    cnt.has_flac as has_streamable_flac_source,
                    v.uuid as venue_uuid,
                    t.uuid as tour_uuid,
                    y.uuid as year_uuid,
					v.*,
                    a.uuid as artist_uuid,
                    COALESCE(venue_counts.shows_at_venue, 0) as shows_at_venue,
					t.*,
                    a.uuid as artist_uuid,
					e.*,
                    a.uuid as artist_uuid,
                    y.*,
                    a.uuid as artist_uuid
                FROM
                    shows s
                    JOIN artists a ON s.artist_id = a.id
                    LEFT JOIN venues v ON s.venue_id = v.id
                    LEFT JOIN tours t ON s.tour_id = t.id
                    LEFT JOIN eras e ON s.era_id = e.id
                    LEFT JOIN years y ON s.year_id = y.id

                    INNER JOIN show_source_information cnt ON cnt.show_id = s.id
                    LEFT JOIN venue_show_counts venue_counts ON venue_counts.id = s.venue_id

                WHERE
                    "
                            + where
                            + @"
                ORDER BY
                    "
                            + orderBy
                            + @"
				"
                            + limitClause
                            + @"
            ",
                        (show, venue, tour, era, year) =>
                        {
                            if (!includeNestedObject)
                            {
                                return show;
                            }

                            show.venue = venue;

                            if (artist == null || artist.features.tours)
                            {
                                show.tour = tour;
                            }

                            if (artist == null || artist.features.eras)
                            {
                                show.era = era;
                            }

                            if (artist == null || artist.features.years)
                            {
                                show.year = year;
                            }

                            return show;
                        },
                        parms
                    )
                )
            ).ToList();

            await ApplyShowPopularity(shows, artist);
            return shows;
        }

        public async Task<IEnumerable<Show>> ShowsForCriteria(
            Artist? artist,
            string where,
            object? parms,
            int? limit = null,
            string? orderBy = null,
            bool includeNestedObject = true
        )
        {
            return await ShowsForCriteriaGeneric<Show>(
                artist,
                where,
                parms,
                limit,
                orderBy,
                includeNestedObject
            );
        }

        public async Task<IEnumerable<ShowWithArtist>> ShowsForCriteriaWithArtists(
            string where,
            object? parms,
            int? limit = null,
            string? orderBy = null,
            bool legacyArtistsOnly = false
        )
        {
            if (legacyArtistsOnly)
            {
                where = $"({where}) AND {LegacyArtistScope.Predicate}";
            }

            orderBy = orderBy == null ? "display_date ASC" : orderBy;
            var limitClause = limit == null ? "" : "LIMIT " + limit;

            var shows = (
                await db.WithConnection(con =>
                    con.QueryAsync<
                        ShowWithArtist,
                        VenueWithShowCount,
                        Tour,
                        Era,
                        Artist,
                        Features,
                        Year,
                        ShowWithArtist
                    >(
                        @"
                    SELECT
                        s.*,
                        a.uuid as artist_uuid,
                        cnt.max_updated_at as most_recent_source_updated_at,
						cnt.source_count,
						cnt.has_soundboard_source,
                        cnt.has_flac as has_streamable_flac_source,
                        v.uuid as venue_uuid,
                        t.uuid as tour_uuid,
                        y.uuid as year_uuid,
					    v.*,
                        a.uuid as artist_uuid,
                        COALESCE(venue_counts.shows_at_venue, 0) as shows_at_venue,
					    t.*,
                        a.uuid as artist_uuid,
					    e.*,
                        a.uuid as artist_uuid,
                        a.*,
                        y.*,
                        a.uuid as artist_uuid
                    FROM
                        shows s
                        LEFT JOIN venues v ON s.venue_id = v.id
                        LEFT JOIN tours t ON s.tour_id = t.id
                        LEFT JOIN eras e ON s.era_id = e.id
                        LEFT JOIN years y ON s.year_id = y.id
                        LEFT JOIN (
                        	SELECT
                        		arts.id as aid, arts.*, f.*
                        	FROM
                        		artists arts
                        		INNER JOIN features f ON f.artist_id = arts.id
                        ) a ON s.artist_id = a.aid

                        INNER JOIN show_source_information cnt ON cnt.show_id = s.id
                        LEFT JOIN venue_show_counts venue_counts ON venue_counts.id = s.venue_id
                    WHERE
                        "
                            + where
                            + @"
                    ORDER BY
                        "
                            + orderBy
                            + @"
                    "
                            + limitClause
                            + @"
                ",
                        (show, venue, tour, era, art, features, year) =>
                        {
                            art.features = features;
                            show.artist = art;
                            show.venue = venue;
                            show.year = year;

                            if (art.features.tours)
                            {
                                show.tour = tour;
                            }

                            if (art.features.eras)
                            {
                                show.era = era;
                            }

                            return show;
                        },
                        parms
                    )
                )
            ).ToList();

            await ApplyShowPopularity(shows, null);
            return shows;
        }

        public Task<IEnumerable<ShowWithArtist>> RecentlyPerformed(
            IReadOnlyList<Artist>? artists = null,
            int? shows = null,
            int? days = null,
            bool legacyArtistsOnly = false
        ) => RecentShows(artists, shows, days, "s.date", "s.display_date DESC", legacyArtistsOnly);

        public Task<IEnumerable<ShowWithArtist>> RecentlyUpdated(
            IReadOnlyList<Artist>? artists = null,
            int? shows = null,
            int? days = null,
            bool legacyArtistsOnly = false
        ) =>
            RecentShows(
                artists,
                shows,
                days,
                "s.updated_at",
                "s.updated_at DESC",
                legacyArtistsOnly
            );

        private Task<IEnumerable<ShowWithArtist>> RecentShows(
            IReadOnlyList<Artist>? artists,
            int? shows,
            int? days,
            string dateColumn,
            string orderBy,
            bool legacyArtistsOnly
        )
        {
            // Date-window requests have always ignored the show-count limit.
            int? limit = days.HasValue ? null : Math.Min(shows ?? 25, 250);
            var artistIds = artists?.Select(artist => artist.id).ToArray();
            // Auto-prepared queries need an unconditional artist predicate to use the index.
            var artistScope = artistIds is null ? "TRUE" : "s.artist_id = ANY(@artistIds)";
            var dateFilter = days.HasValue ? $" AND {dateColumn} > CURRENT_DATE - @days::int" : "";

            return ShowsForCriteriaWithArtists(
                artistScope + dateFilter,
                new { artistIds, days = days.HasValue ? Math.Min(days.Value, 90) : (int?)null },
                limit,
                orderBy,
                legacyArtistsOnly
            );
        }

        public Task<ShowWithSources?> ShowWithSourcesForArtistOnDate(
            Artist artist,
            string displayDate
        )
        {
            return ShowWithSourcesForGeneric(
                artist,
                "s.artist_id = @artistId AND s.display_date = @showDate",
                new { artistId = artist.id, showDate = displayDate }
            );
        }

        public Task<ShowWithSources?> ShowWithSourcesForUuid(Artist artist, Guid uuid)
        {
            return ShowWithSourcesForGeneric(
                artist,
                "s.artist_id = @artistId AND s.uuid = @uuid",
                new { artistId = artist.id, uuid }
            );
        }

        public async Task<ShowWithSources?> ShowWithSourcesForGeneric(
            Artist artist,
            string where,
            object param
        )
        {
            var shows = await ShowsForCriteriaGeneric<ShowWithSources>(artist, where, param);
            var show = shows.FirstOrDefault();

            if (show == null)
            {
                return null;
            }

            show.sources = await _sourceService.FullSourcesForShow(artist, show);

            return show;
        }

        private async Task ApplyShowPopularity<T>(IReadOnlyList<T> shows, Artist? artist)
            where T : Show
        {
            if (shows.Count == 0)
            {
                return;
            }

            if (artist != null)
            {
                var showPopularity = await popularityService.Value.GetShowPopularityMapForArtist(
                    artist.uuid
                );
                popularityService.Value.ApplyShowPopularity(shows, showPopularity);
                return;
            }

            foreach (var group in shows.GroupBy(show => show.artist_uuid))
            {
                var showPopularity = await popularityService.Value.GetShowPopularityMapForArtist(
                    group.Key
                );
                popularityService.Value.ApplyShowPopularity(group.ToList(), showPopularity);
            }
        }

        public async Task<IEnumerable<int>> ActiveArtistIds(int days)
        {
            return await db.WithConnection(con =>
                con.QueryAsync<int>(
                    $@"
                SELECT DISTINCT artist_id
                FROM shows
                WHERE date > CURRENT_DATE - INTERVAL '{days}' day
            "
                )
            );
        }

        public async Task<IEnumerable<Show>> AllSimpleForArtist(Artist artist)
        {
            return await db.WithConnection(con =>
                con.QueryAsync<Show>(
                    @"
                SELECT
                    id, created_at, updated_at, date
                FROM
                    setlist_shows
                WHERE
                    artist_id = @id
            ",
                    new { artist.id }
                )
            );
        }
    }
}
