using System;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Extensions.Logging;
using Npgsql;
using Relisten.Api.Models;
using Relisten.Controllers;
using Relisten.Normalization.Songs;
using Relisten.Normalization.Venues;

namespace Relisten.Data;

/// <summary>
/// Rebuilds derived show/year data and invalidates the artist cache. These SQL
/// operations own their transactions and must not run inside an item transaction.
/// </summary>
public sealed class CatalogRebuildService(
    DbService db,
    RedisService redisService,
    SongCounts songCounts,
    ILogger<CatalogRebuildService> logger
)
{
    private const string IncrementalShowVenueRefreshSql =
        @"
-- Incremental refresh of show source info for this artist
WITH changed_show_source_information AS (
INSERT INTO
	show_source_information
	(show_id, max_updated_at, max_created_at, source_count, artist_id, max_avg_rating_weighted, has_soundboard_source, has_flac)
SELECT
	src.show_id,
	max(src.updated_at) AS max_updated_at,
	max(src.created_at) AS max_created_at,
	count(*) AS source_count,
	src.artist_id,
	max(src.avg_rating_weighted) AS max_avg_rating_weighted,
	bool_or(src.is_soundboard) AS has_soundboard_source,
	bool_or((src.flac_type = 1) OR (src.flac_type = 2)) AS has_flac
FROM sources src
WHERE src.artist_id = @id
GROUP BY src.show_id, src.artist_id
ON CONFLICT (show_id) DO UPDATE SET
	max_updated_at = EXCLUDED.max_updated_at,
	max_created_at = EXCLUDED.max_created_at,
	source_count = EXCLUDED.source_count,
	max_avg_rating_weighted = EXCLUDED.max_avg_rating_weighted,
	has_soundboard_source = EXCLUDED.has_soundboard_source,
	has_flac = EXCLUDED.has_flac
WHERE
	(
		show_source_information.max_updated_at,
		show_source_information.max_created_at,
		show_source_information.source_count,
		show_source_information.max_avg_rating_weighted,
		show_source_information.has_soundboard_source,
		show_source_information.has_flac
	) IS DISTINCT FROM (
		EXCLUDED.max_updated_at,
		EXCLUDED.max_created_at,
		EXCLUDED.source_count,
		EXCLUDED.max_avg_rating_weighted,
		EXCLUDED.has_soundboard_source,
		EXCLUDED.has_flac
	)
RETURNING show_id
)
UPDATE shows sh
SET updated_at = GREATEST(sh.updated_at, statement_timestamp())
FROM changed_show_source_information changed
WHERE sh.id = changed.show_id
;

-- Incremental refresh of venue show counts for this artist
WITH source_shows AS (
	SELECT
		venue_id,
		count(DISTINCT show_id) AS source_show_count
	FROM sources
	WHERE artist_id = @id
	GROUP BY venue_id
), show_counts AS (
	SELECT
		venue_id,
		count(*) AS show_count
	FROM shows
	WHERE artist_id = @id
	GROUP BY venue_id
)
INSERT INTO venue_show_counts
	(id, shows_at_venue)
SELECT
	v.id,
	CASE
		WHEN coalesce(ss.source_show_count, 0) = 0 THEN coalesce(sc.show_count, 0)
		ELSE ss.source_show_count
	END AS shows_at_venue
FROM venues v
LEFT JOIN source_shows ss ON ss.venue_id = v.id
LEFT JOIN show_counts sc ON sc.venue_id = v.id
WHERE v.artist_id = @id OR v.artist_id IS NULL
ON CONFLICT (id) DO UPDATE SET
	shows_at_venue = EXCLUDED.shows_at_venue
WHERE
	venue_show_counts.shows_at_venue IS DISTINCT FROM EXCLUDED.shows_at_venue
;
";

    private const string IncrementalSourceReviewRefreshSql =
        @"
-- Incremental refresh of source review counts for this artist
INSERT INTO
	source_review_counts
	(source_id, source_review_max_updated_at, source_review_count)
SELECT
	r.source_id,
	max(r.updated_at) AS source_review_max_updated_at,
	count(r.id) AS source_review_count
FROM source_reviews r
JOIN sources s ON s.id = r.source_id
WHERE s.artist_id = @id
GROUP BY r.source_id
ON CONFLICT (source_id) DO UPDATE SET
	source_review_max_updated_at = EXCLUDED.source_review_max_updated_at,
	source_review_count = EXCLUDED.source_review_count
WHERE
	(
		source_review_counts.source_review_max_updated_at,
		source_review_counts.source_review_count
	) IS DISTINCT FROM (
		EXCLUDED.source_review_max_updated_at,
		EXCLUDED.source_review_count
	)
;
";

    /// <summary>Refreshes year aggregates after catalog writes.</summary>
    public async Task RebuildYears(Artist artist)
    {
        await db.WithWriteConnection(con =>
            con.ExecuteAsync(
                @"
BEGIN TRANSACTION;

-- Build Years
WITH year_sources AS (
	SELECT
		to_char(sh.date, 'YYYY') as year,
		COUNT(*) as source_count
	FROM
		shows sh
		JOIN sources s ON sh.id = s.show_id
	WHERE
		sh.artist_id = @id
	GROUP BY
		to_char(sh.date, 'YYYY')
)

INSERT INTO
	years

	(year, show_count, source_count, duration, avg_duration, avg_rating, artist_id, updated_at, uuid)

	SELECT
		to_char(s.date, 'YYYY') as year,
		COUNT(DISTINCT s.id) as show_count,
		COUNT(DISTINCT so.id) as source_count,
		SUM(so.duration) as duration,
		AVG(s.avg_duration) as avg_duration,
		AVG(s.avg_rating) as avg_rating,
		s.artist_id as artist_id,
		MAX(so.updated_at) as updated_at,
		md5(s.artist_id || '::year::' || to_char(s.date, 'YYYY'))::uuid as uuid
	FROM
		shows s
		JOIN sources so ON so.show_id = s.id
	WHERE
		s.artist_id = @id
	GROUP BY
		s.artist_id, to_char(s.date, 'YYYY')
ON CONFLICT ON CONSTRAINT years_uuid_key
DO
	UPDATE SET -- don't update artist_id or year since uuid is based on that
		show_count = EXCLUDED.show_count,
		source_count = EXCLUDED.source_count,
		duration = EXCLUDED.duration,
		avg_duration = EXCLUDED.avg_duration,
		avg_rating = EXCLUDED.avg_rating,
		updated_at = EXCLUDED.updated_at
WHERE
	(
		years.show_count,
		years.source_count,
		years.duration,
		years.avg_duration,
		years.avg_rating,
		years.updated_at
	) IS DISTINCT FROM (
		EXCLUDED.show_count,
		EXCLUDED.source_count,
		EXCLUDED.duration,
		EXCLUDED.avg_duration,
		EXCLUDED.avg_rating,
		EXCLUDED.updated_at
	)
;

-- Associate shows with years (must happen before the DELETE below)
UPDATE
	shows s
SET
	year_id = y.id,
	updated_at = GREATEST(s.updated_at, statement_timestamp())
FROM
	years y
WHERE
	y.year = to_char(s.date, 'YYYY')
    AND s.artist_id = @id
	AND y.artist_id = @id
	AND s.year_id IS DISTINCT FROM y.id
;

-- remove years that no longer have shows (e.g., deleted/removed sources)
DELETE FROM years y
WHERE
	y.artist_id = @id
	AND NOT EXISTS (
		SELECT 1
		FROM shows s
		WHERE s.artist_id = @id
			AND s.year_id = y.id
	);
COMMIT;

" + IncrementalShowVenueRefreshSql,
                new { artist.id }
            )
        );
    }

    /// <summary>Invalidates the artist cache and refreshes song counts after committed rebuilds.</summary>
    public async Task InvalidateArtistCache(
        Artist artist,
        CancellationToken cancellationToken = default
    )
    {
        await redisService.db.KeyDeleteAsync(ArtistsController.FullArtistCacheKey(artist));

        try
        {
            // Both legacy importers and Temporal rebuilds finish through this operation.
            // Counts commit separately; their failure must not undo completed source work.
            await songCounts.RefreshArtistsAsync([artist.uuid], cancellationToken);
        }
        catch (Exception exception)
            when (!cancellationToken.IsCancellationRequested
                && exception is NpgsqlException or TimeoutException
            )
        {
            logger.LogWarning(
                exception,
                "Song count refresh failed after rebuilding {Artist}; rerun the refresh explicitly",
                artist.uuid
            );
        }
    }

    /// <summary>Refreshes shows, recording aggregates, and derived counts for one artist.</summary>
    public async Task RebuildShows(Artist artist)
    {
        var rebuildSql = BuildShowRebuildSql(artist.features.reviews_have_ratings);
        await db.WithWriteConnection(async connection =>
        {
            int? listingThreshold;
            using (var transaction = connection.BeginTransaction())
            {
                // The admin takes this same lock before changing listing. Count in a
                // separate statement so a rebuild that waited sees the previous commit.
                await connection.ExecuteAsync(
                    "SELECT id FROM artists WHERE id = @id FOR UPDATE",
                    new { artist.id },
                    transaction
                );
                var showCountBefore = await connection.ExecuteScalarAsync<int>(
                    "SELECT count(*)::int FROM shows WHERE artist_id = @id",
                    new { artist.id },
                    transaction
                );

                await connection.ExecuteAsync(
                    rebuildSql,
                    new { artist.id, venueArtists = new[] { artist.id } },
                    transaction
                );
                listingThreshold = await ArtistListing.ApplyAutomaticListing(
                    connection,
                    transaction,
                    artist.id,
                    showCountBefore
                );
                transaction.Commit();
            }

            if (listingThreshold.HasValue)
            {
                logger.LogInformation(
                    "Artist {ArtistId} ({ArtistSlug}) listed at {ShowThreshold} shows (automatic threshold)",
                    artist.id,
                    artist.slug,
                    listingThreshold.Value
                );
            }

            // A retry after this refresh fails sees the committed show count, so it
            // can refresh the aggregates without repeating the listing crossing.
            await connection.ExecuteAsync(
                IncrementalShowVenueRefreshSql + IncrementalSourceReviewRefreshSql,
                new { artist.id }
            );
        });
    }

    private static string BuildShowRebuildSql(bool reviewsHaveRatings)
    {
        var sql =
            @"
-- Update durations
WITH durs AS (
	SELECT
		t.source_id,
		SUM(t.duration) as duration
	FROM
		source_tracks t
	WHERE
		t.artist_id = @id
        AND t.is_orphaned != true
	GROUP BY
		t.source_id
)
UPDATE
	sources s
SET
	duration = d.duration
FROM
	durs d
WHERE
	s.id = d.source_id
	AND s.artist_id =  @id
	AND s.duration IS DISTINCT FROM d.duration
;

-- Archive dates can contain XX (in either case) for an unknown month or day.
-- Preserve that display label and identity, using the first known year/month day
-- only for sorting. Invalid dates stay on their sources until an upstream fix;
-- they must not prevent the other recordings from rebuilding.
WITH picked AS ("
            + ShowVenueSelection.Sql
            + @"), source_dates AS (
    SELECT source.*,
        CASE
            WHEN UPPER(display_date) LIKE '____-XX-%' THEN LEFT(display_date, 4) || '-01-01'
            WHEN UPPER(display_date) LIKE '____-__-XX%' THEN LEFT(display_date, 7) || '-01'
            WHEN UPPER(display_date) LIKE '%X%' THEN LEFT(display_date, 4) || '-01-01'
            ELSE LEFT(display_date, 10)
        END AS sortable_date
    FROM sources source
    WHERE source.artist_id = @id
), dated_sources AS (
    SELECT source_dates.*,
        CASE
            WHEN sortable_date ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$'
                AND pg_input_is_valid(sortable_date, 'date') THEN sortable_date::date
        END AS catalog_date
    FROM source_dates
)
INSERT INTO
	shows

	(artist_id, date, display_date, updated_at, tour_id, era_id, venue_id, avg_duration, uuid)

	SELECT
		source.artist_id,
		COALESCE(setlist_show.date, source.catalog_date) as date,
		MIN(source.display_date) as display_date,
		-- Show.updated_at is catalog freshness. Upstream source freshness is retained
		-- separately in show_source_information.max_updated_at.
		statement_timestamp() as updated_at,
		MAX(setlist_show.tour_id) as tour_id,
		MAX(setlist_show.era_id) as era_id,
		picked.venue_id,
		MAX(source.duration) as avg_duration,
		md5(source.artist_id || '::show::' || source.display_date)::uuid
	FROM
		dated_sources source
        LEFT JOIN picked ON picked.artist_id = source.artist_id AND picked.display_date = source.display_date
		LEFT JOIN setlist_shows setlist_show ON to_char(setlist_show.date, 'YYYY-MM-DD') = source.display_date AND setlist_show.artist_id = @id
	WHERE
		(setlist_show.artist_id = @id OR setlist_show.artist_id IS NULL)
		AND source.catalog_date IS NOT NULL
	GROUP BY
		setlist_show.date, source.catalog_date, source.display_date, source.artist_id, picked.venue_id
	ORDER BY
		setlist_show.date
ON CONFLICT ON CONSTRAINT shows_uuid_key
DO
	UPDATE SET -- don't update artist_id or display_date since uuid is based on those
		date = EXCLUDED.date,
		updated_at = GREATEST(shows.updated_at, statement_timestamp()),
		tour_id = EXCLUDED.tour_id,
		era_id = EXCLUDED.era_id,
		venue_id = EXCLUDED.venue_id,
		avg_duration = EXCLUDED.avg_duration
WHERE
	(
		shows.date,
		shows.tour_id,
		shows.era_id,
		shows.venue_id,
		shows.avg_duration
	) IS DISTINCT FROM (
		EXCLUDED.date,
		EXCLUDED.tour_id,
		EXCLUDED.era_id,
		EXCLUDED.venue_id,
		EXCLUDED.avg_duration
	)
;

-- Associate sources with show
WITH show_assoc AS (
	SELECT
		src.id as source_id,
		sh.id as show_id
	FROM
		sources src
		JOIN shows sh ON src.display_date = sh.display_date AND sh.artist_id = @id
	WHERE
		src.artist_id = @id
)
UPDATE
	sources s
SET
	show_id = a.show_id
FROM
	show_assoc a
WHERE
	a.source_id = s.id
	AND s.artist_id = @id
	AND s.show_id IS DISTINCT FROM a.show_id
;
			";

        if (reviewsHaveRatings)
        {
            sql +=
                @"
	-- Update sources with calculated rating/review information
		WITH review_info AS (
		    SELECT
		        s.id as id,
		        COALESCE(AVG(NULLIF(r.rating, 0)), 0) as avg,
		        COUNT(r.id) as num_reviews
		    FROM
		        sources s
		        LEFT JOIN source_reviews r ON r.source_id = s.id
		WHERE
			s.artist_id = @id
	    GROUP BY
	        s.id
	    ORDER BY
	    	s.id
	)
	UPDATE
		sources s
	SET
		avg_rating = i.avg,
		num_reviews = i.num_reviews
	FROM
		review_info i
	WHERE
		s.id = i.id
		AND s.artist_id = @id
		AND (s.avg_rating, s.num_reviews) IS DISTINCT FROM (i.avg, i.num_reviews)
		;

	-- Calculate weighted averages for sources once we have average data and update sources
		WITH review_info AS (
		    SELECT
		        s.id as id,
		        COALESCE(AVG(NULLIF(r.rating, 0)), 0) as avg,
		        COUNT(r.id) as num_reviews
		    FROM
		        sources s
		        LEFT JOIN source_reviews r ON r.source_id = s.id
		WHERE
			s.artist_id = @id
	    GROUP BY
	        s.id
	    ORDER BY
	    	s.id
	), show_info AS (
		SELECT
			s.show_id,
			SUM(LN(s.num_reviews + 1)) as num_reviews,
			AVG(s.avg_rating) as avg
		FROM
			sources s
		WHERE
			s.artist_id = @id
		GROUP BY
			s.show_id
	), weighted_info AS (
	    SELECT
	        s.id as id,
	        i_show.show_id,
	        i.num_reviews,
	        i.avg,
	        i_show.num_reviews,
	        i_show.avg,
	        (i_show.num_reviews * i_show.avg + LN(i.num_reviews + 1) * i.avg) / (i_show.num_reviews + LN(i.num_reviews + 1) + 1) as avg_rating_weighted
	    FROM
	        sources s
			LEFT JOIN review_info i ON i.id = s.id
			LEFT JOIN show_info i_show ON i_show.show_id = s.show_id
		WHERE
			s.artist_id = @id
	    GROUP BY
	        s.id, i_show.show_id, i.num_reviews, i.avg, i_show.num_reviews, i_show.avg
	    ORDER BY
	    	s.id
	)

	UPDATE
		sources s
	SET
		avg_rating_weighted = i.avg_rating_weighted
	FROM
		weighted_info i
	WHERE
		i.id = s.id
		AND s.artist_id = @id
		AND s.avg_rating_weighted IS DISTINCT FROM i.avg_rating_weighted
	    ;
				";
        }
        else
        {
            sql +=
                @"
	-- used for things like Phish where ratings aren't attached to textual reviews
	-- Calculate weighted averages for sources once we have average data and update sources
	WITH show_info AS (
		SELECT
			s.show_id,
			SUM(LEAST(s.num_ratings, 500)) as num_reviews,
			AVG(s.avg_rating) as avg
		FROM
			sources s
		WHERE
			s.artist_id = @id
		GROUP BY
			s.show_id
	), weighted_info AS (
	    SELECT
	        s.id as id,
	        i_show.show_id,
	        s.num_ratings,
	        s.avg_rating,
	        i_show.num_reviews,
	        i_show.avg,
	        (i_show.num_reviews * i_show.avg + LEAST(s.num_ratings, 500) * s.avg_rating) / (i_show.num_reviews + LEAST(s.num_ratings, 500) + 1) as avg_rating_weighted
	    FROM
	        sources s
			LEFT JOIN show_info i_show ON i_show.show_id = s.show_id
		WHERE
			s.artist_id = @id
	    GROUP BY
	        s.id, i_show.show_id, s.num_ratings, s.avg_rating, i_show.num_reviews, i_show.avg
	    ORDER BY
	    	s.id
	)

	UPDATE
		sources s
	SET
		avg_rating_weighted = i.avg_rating_weighted
	FROM
		weighted_info i
	WHERE
		i.id = s.id
		AND s.artist_id = @id
		AND s.avg_rating_weighted IS DISTINCT FROM i.avg_rating_weighted
	    ;
				";
        }

        sql +=
            @"

-- Update shows with rating based on weighted averages
WITH rating_ranks AS (
	SELECT
		sh.id as show_id,
		s.avg_rating,
		s.num_reviews,
		s.avg_rating_weighted,
		RANK() OVER (PARTITION BY sh.id ORDER BY s.avg_rating_weighted DESC) as rank
	FROM
		sources s
		JOIN shows sh ON s.show_id = sh.id
	WHERE
		s.artist_id = @id
), max_rating AS (
	SELECT
		show_id,
		AVG(avg_rating)::real as avg_rating
	FROM
		rating_ranks
	WHERE
		rank = 1
	GROUP BY
		show_id
)

UPDATE
	shows s
SET
	avg_rating = r.avg_rating,
	-- A changed aggregate is a catalog change even when no upstream source timestamp moved.
	updated_at = GREATEST(s.updated_at, statement_timestamp())
FROM max_rating r
WHERE
	r.show_id = s.id
	AND s.artist_id = @id
	AND s.avg_rating IS DISTINCT FROM r.avg_rating
    ;

-- delete shows without
WITH shows_with_zero_sources AS (
    SELECT
        s.id as show_id
        , sum(case when src.id is not null then 1 else 0 end) as source_count
    FROM
        shows s
        LEFT JOIN sources src ON s.id = src.show_id
    WHERE
        s.artist_id = @id
    GROUP BY
        1
    HAVING
        sum(case when src.id is not null then 1 else 0 end) = 0
)
DELETE FROM shows
USING shows_with_zero_sources
WHERE shows.id = shows_with_zero_sources.show_id;

-- remove show_source_information rows for deleted shows
DELETE FROM show_source_information ssi
WHERE
	ssi.artist_id = @id
	AND NOT EXISTS (
		SELECT 1
		FROM shows s
		WHERE s.id = ssi.show_id
	);
";

        return sql;
    }
}
