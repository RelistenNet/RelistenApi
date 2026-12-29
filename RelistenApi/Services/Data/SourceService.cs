using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Relisten.Api.Models;

namespace Relisten.Data
{
    public class EntityOneToManyMapper<TP, TC, TPk>
        where TPk : notnull
    {
        private readonly IDictionary<TPk, TP> _lookup = new Dictionary<TPk, TP>();

        public Action<TP, TC> AddChildAction { get; set; } = null!;

        public Func<TP, TPk> ParentKey { get; set; } = null!;

        public virtual TP Map(TP parent, TC child)
        {
            var found = true;
            var primaryKey = ParentKey(parent);

            if (!_lookup.TryGetValue(primaryKey, out var entity))
            {
                _lookup.Add(primaryKey, parent);
                entity = parent;
                found = false;
            }

            AddChildAction(entity, child);

            return !found ? entity : default!;
        }
    }

    public class SourceService : RelistenDataServiceBase
    {
        public SourceService(DbService db, SourceSetService sourceSetService)
            : base(db)
        {
            _sourceSetService = sourceSetService;
        }

        private SourceSetService _sourceSetService { get; }

        /// <summary>Reads the current recording inside an import transaction, avoiding replica lag.</summary>
        public Task<Source?> ForUpstreamIdentifierFromPrimary(Artist artist, string identifier) =>
            db.WithWriteConnection(connection =>
                connection.QuerySingleOrDefaultAsync<Source>(
                    "SELECT * FROM sources WHERE artist_id=@artistId AND upstream_identifier=@identifier",
                    new { artistId = artist.id, identifier }
                )
            );

        /// <summary>Loads the selected recording from the primary, scoped to its artist.</summary>
        public Task<Source> ForArtistFromPrimary(Artist artist, long sourceId) =>
            db.WithWriteConnection(connection =>
                connection.QuerySingleAsync<Source>(
                    "SELECT * FROM sources WHERE artist_id=@artistId AND id=@sourceId",
                    new { artistId = artist.id, sourceId }
                )
            );

        /// <summary>
        /// Reads and locks one recording for compound updates to its reviews and metadata.
        /// Call inside a transaction; PostgreSQL releases the row lock when it finishes.
        /// </summary>
        public Task<Source> ForArtistAndIdForUpdate(Artist artist, long sourceId) =>
            db.WithWriteConnection(connection =>
                connection.QuerySingleAsync<Source>(
                    "SELECT * FROM sources WHERE artist_id=@artistId AND id=@sourceId FOR UPDATE",
                    new { artistId = artist.id, sourceId }
                )
            );

        public async Task<Source?> ForUpstreamIdentifier(Artist artist, string upstreamId)
        {
            return await db.WithConnection(con =>
                con.QueryFirstOrDefaultAsync<Source>(
                    @"
                SELECT
                    src.*
                FROM
                    sources src
                WHERE
                    src.artist_id = @artistId
                    AND src.upstream_identifier = @upstreamId
            ",
                    new { artistId = artist.id, upstreamId }
                )
            );
        }

        public Task<IEnumerable<SourceFull>> FullSourcesForShow(Artist artist, Show show)
        {
            return FullSourcesGeneric(
                "s.artist_id = @artistId AND s.show_id = @showId",
                new { showId = show.id, artistId = artist.id }
            );
        }

        public async Task<IEnumerable<SourceFull>> FullSourcesGeneric(string where, object param)
        {
            var LinkMapper = new EntityOneToManyMapper<SourceFull, Link, int>
            {
                AddChildAction = (source, link) =>
                {
                    if (source.links == null)
                    {
                        source.links = new List<Link>();
                    }

                    if (link != null)
                    {
                        source.links.Add(link);
                    }
                },
                ParentKey = source => source.id,
            };

            var TrackMapper = new EntityOneToManyMapper<SourceSet, SourceTrack, int>
            {
                AddChildAction = (set, track) =>
                {
                    if (set.tracks == null)
                    {
                        set.tracks = new List<SourceTrack>();
                    }

                    if (track != null)
                    {
                        set.tracks.Add(track);
                    }
                },
                ParentKey = set => set.id,
            };

            return await db.WithConnection(async con =>
            {
                var t_srcsWithReviews = await con.QueryAsync<SourceFull, Link, SourceFull>(
                    $@"
	                SELECT
	                    s.*
						, a.uuid as artist_uuid
						, v.uuid as venue_uuid
                        , sh.uuid as show_uuid
						, COALESCE(review_counts.source_review_count, 0) as review_count
						, l.*
	                FROM
	                    sources s
						JOIN artists a ON a.id = s.artist_id
						LEFT JOIN venues v ON v.id = s.venue_id
						LEFT JOIN shows sh ON sh.id = s.show_id
						LEFT JOIN links l ON l.source_id = s.id

						LEFT JOIN source_review_counts review_counts ON review_counts.source_id = s.id
	                WHERE
	                    {where}
                    ORDER BY
                        s.avg_rating_weighted DESC
	            ",
                    LinkMapper.Map,
                    param
                );

                var t_setsWithTracks = await con.QueryAsync<SourceSet, SourceTrack, SourceSet>(
                    $@"
	                SELECT
	                    sets.*, a.uuid as artist_uuid, s.uuid as source_uuid
                        , t.*, s.uuid as source_uuid, sets.uuid as source_set_uuid, a.uuid as artist_uuid, sh.uuid as show_uuid
	                FROM
	                    source_sets sets
	                    JOIN sources s ON s.id = sets.source_id
						JOIN artists a ON a.id = s.artist_id
	                    JOIN source_tracks t ON t.source_set_id = sets.id
	                    JOIN shows sh ON sh.id = s.show_id
	                WHERE 1=1
	                    AND t.is_orphaned = false
	                    AND {where}
					ORDER BY
						sets.index ASC, t.track_position ASC
	            ",
                    TrackMapper.Map,
                    param
                );

                var setsWithTracks = t_setsWithTracks
                    .Where(s => s != null)
                    .GroupBy(s => s.source_id)
                    .ToDictionary(grp => grp.Key, grp => grp.AsList());

                var sources = t_srcsWithReviews.Where(s => s != null).ToList();

                foreach (var src in sources)
                {
                    src.sets = setsWithTracks[src.id];
                }

                return sources;
            });
        }

        public Task<IEnumerable<SourceReview>> ReviewsForSource(
            int? sourceId,
            Guid? sourceUuid = null
        )
        {
            return db.WithConnection(conn =>
                conn.QueryAsync<SourceReview>(
                    @"
				SELECT
					r.*
				FROM
					source_reviews r
				    JOIN sources s on s.id = r.source_id
				WHERE
					(s.id = @sourceId OR s.uuid = @sourceUuid)
				ORDER BY
					r.updated_at DESC
			",
                    new { sourceId, sourceUuid }
                )
            );
        }

        public Task<
            IEnumerable<SlimSourceWithShowVenueAndArtist>
        > SlimSourceWithShowAndArtistForIds(IList<int> ids)
        {
            return db.WithConnection(con =>
                con.QueryAsync<
                    SlimSourceWithShowVenueAndArtist,
                    SlimArtistWithFeatures,
                    Features,
                    Show,
                    VenueWithShowCount,
                    Venue,
                    SlimSourceWithShowVenueAndArtist
                >(
                    @"
				SELECT
					s.*, a.*, f.*, sh.*, shVenue.*, shVenue_counts.shows_at_venue, sVenue.*
				FROM
					sources s
					JOIN artists a ON s.artist_id = a.id
					JOIN features f ON f.artist_id = a.id
					JOIN shows sh ON sh.id = s.show_id
                    LEFT JOIN venues shVenue ON shVenue.id = sh.venue_id
                    LEFT JOIN venues sVenue ON sVenue.id = sh.venue_id
                    LEFT JOIN venue_show_counts shVenue_counts ON shVenue_counts.id = sh.venue_id
				WHERE
					s.id = ANY(@ids)
			",
                    (s, a, f, sh, shVenue, sVenue) =>
                    {
                        sh.venue = shVenue;
                        s.venue = sVenue;

                        a.features = f;

                        s.artist = a;
                        s.show = sh;

                        return s;
                    },
                    new { ids }
                )
            );
        }

        public Task<IEnumerable<Source>> AllForArtist(Artist artist) =>
            ReadArtistSources(artist, readOnly: true);

        /// <summary>Reads the primary so imports see recordings committed by earlier steps.</summary>
        public Task<IEnumerable<Source>> AllForArtistFromPrimary(Artist artist) =>
            ReadArtistSources(artist, readOnly: false);

        public Task<IEnumerable<Source>> AllForArtistWithLinkFrom(
            Artist artist,
            string providerName
        ) => ReadArtistSources(artist, readOnly: true, providerName);

        public Task<IEnumerable<Source>> AllForArtistWithLinkFromPrimary(
            Artist artist,
            string providerName
        ) => ReadArtistSources(artist, readOnly: false, providerName);

        private Task<IEnumerable<Source>> ReadArtistSources(
            Artist artist,
            bool readOnly,
            string? providerName = null
        ) =>
            db.WithConnection(
                con =>
                    con.QueryAsync<Source>(
                        """
                        SELECT s.*
                        FROM sources s
                        WHERE s.artist_id = @id
                          AND (@providerName::text IS NULL OR EXISTS (
                              SELECT 1
                              FROM links l
                              JOIN upstream_sources u ON u.id = l.upstream_source_id
                              WHERE l.source_id = s.id AND u.name = @providerName
                          ))
                        """,
                        new { artist.id, providerName }
                    ),
                readOnly: readOnly
            );

        /// <summary>
        /// Same as AllSourceReviewInformationForArtist but reads from the primary database.
        /// </summary>
        public async Task<
            IEnumerable<SourceReviewInformation>
        > AllSourceReviewInformationForArtistFromPrimary(Artist artist)
        {
            return await db.WithWriteConnection(con =>
                con.QueryAsync<SourceReviewInformation>(
                    @"
                SELECT
                    r.source_id
                    , s.upstream_identifier
                    , r.source_review_max_updated_at as review_max_updated_at
                    , r.source_review_count as review_count
                FROM
                    sources s
                    JOIN source_review_counts r ON s.id = r.source_id
                WHERE
                    s.artist_id = @id
            ",
                    new { artist.id }
                )
            );
        }

        public async Task<IEnumerable<SourceReviewInformation>> AllSourceReviewInformationForArtist(
            Artist artist
        )
        {
            return await db.WithConnection(con =>
                con.QueryAsync<SourceReviewInformation>(
                    @"
                SELECT
                    r.source_id
                    , s.upstream_identifier
                    , r.source_review_max_updated_at as review_max_updated_at
                    , r.source_review_count as review_count
                FROM
                    sources s
                    JOIN source_review_counts r ON s.id = r.source_id
                WHERE
                    s.artist_id = @id
            ",
                    new { artist.id }
                )
            );
        }

        // Recheck ownership when applying a saved plan. Another provider can have
        // a recording on this artist, even under the same upstream identifier.
        private const string ArchiveSources = """
            FROM sources s
            WHERE s.artist_id = @artistId AND EXISTS (
                SELECT FROM links l JOIN upstream_sources u ON u.id = l.upstream_source_id
                WHERE l.source_id = s.id AND l.for_source AND u.name = 'archive.org'
            )
            """;

        internal Task<IEnumerable<string>> ArchiveIdentifiers(int artistId) =>
            db.WithWriteConnection(con =>
                con.QueryAsync<string>(
                    $"SELECT s.upstream_identifier {ArchiveSources}",
                    new { artistId }
                )
            );

        // Catalog cleanup deliberately retains source_tracks and source_track_plays.
        // Foreign keys detach tracks from deleted sources/sets; a restored upstream
        // item can reattach those same track identities on import.
        internal Task<int> RemoveArchiveSources(int artistId, List<string> identifiers) =>
            db.WithWriteConnection(con =>
                con.ExecuteAsync(
                    $"""
                    WITH source_ids AS MATERIALIZED (
                        SELECT s.id {ArchiveSources}
                        AND s.upstream_identifier = ANY(@identifiers)
                    ), deleted_review_counts AS (
                        DELETE FROM source_review_counts
                        WHERE source_id IN (SELECT id FROM source_ids)
                    )
                    DELETE FROM sources
                    WHERE id IN (SELECT id FROM source_ids)
                    """,
                    new { artistId, identifiers }
                )
            );

        /// <summary>
        /// Save a known soundboard in the caller's import transaction. The filter flag
        /// also covers some matrices, so ordinary Save cannot infer the recording type.
        /// </summary>
        internal async Task<Source> SaveSoundboard(Source source)
        {
            source.is_soundboard = true;
            var saved = await Save(source);
            if (saved.recording_type != "SBD")
            {
                await db.WithWriteConnection(connection =>
                    connection.ExecuteAsync(
                        "UPDATE sources SET recording_type='SBD' WHERE id=@id",
                        new { saved.id }
                    )
                );
                saved.recording_type = "SBD";
            }

            return saved;
        }

        public async Task<Source> Save(Source source)
        {
            var p = new
            {
                scannedCollections = Vendor.ArchiveOrg.ArchiveItemScrapeClient.IntakeCollections,
                source.id,
                source.artist_id,
                source.show_id,
                source.is_soundboard,
                source.is_remaster,
                source.avg_rating,
                source.num_reviews,
                source.upstream_identifier,
                source.upstream_collections,
                source.has_jamcharts,
                source.description,
                source.taper_notes,
                source.source,
                source.taper,
                source.transferrer,
                source.lineage,
                source.updated_at,
                source.display_date,
                source.venue_id,
                source.num_ratings,
                source.flac_type,
            };

            return await db.WithWriteConnection(con =>
                con.QuerySingleAsync<Source>(
                    @"
                INSERT INTO
                    sources
                    (
                        artist_id,
                        show_id,
                        is_soundboard,
                        is_remaster,
                        avg_rating,
                        num_reviews,
                        upstream_identifier,
                        upstream_collections,
                        has_jamcharts,
                        description,
                        taper_notes,
                        source,
                        taper,
                        transferrer,
                        lineage,
                        updated_at,
                        display_date,
                        venue_id,
                        num_ratings,
                        flac_type,
                        uuid
                    )
                VALUES
                    (
                        @artist_id,
                        @show_id,
                        @is_soundboard,
                        @is_remaster,
                        @avg_rating,
                        @num_reviews,
                        @upstream_identifier,
                        @upstream_collections,
                        @has_jamcharts,
                        @description,
                        @taper_notes,
                        @source,
                        @taper,
                        @transferrer,
                        @lineage,
                        @updated_at,
                        @display_date,
                        @venue_id,
                        @num_ratings,
                        @flac_type,
                        md5(@artist_id || '::source::' || @upstream_identifier)::uuid
                    )
                ON CONFLICT ON CONSTRAINT sources_uuid_key
                DO
                    UPDATE SET
                        artist_id = EXCLUDED.artist_id,
                        show_id = EXCLUDED.show_id,
                        is_soundboard = EXCLUDED.is_soundboard,
                        is_remaster = EXCLUDED.is_remaster,
                        avg_rating = EXCLUDED.avg_rating,
                        num_reviews = EXCLUDED.num_reviews,
                        upstream_identifier = EXCLUDED.upstream_identifier,
                        -- IntakeScan owns these memberships after insertion, even when a retry
                        -- fetched older metadata before the scan committed.
                        upstream_collections = CASE WHEN EXCLUDED.upstream_collections IS NULL
                            THEN sources.upstream_collections
                            ELSE ARRAY(
                                SELECT name FROM unnest(sources.upstream_collections) name
                                WHERE name = ANY(@scannedCollections)
                                UNION
                                SELECT name FROM unnest(EXCLUDED.upstream_collections) name
                                WHERE name <> ALL(@scannedCollections)
                                ORDER BY 1
                            ) END,
                        has_jamcharts = EXCLUDED.has_jamcharts,
                        description = EXCLUDED.description,
                        taper_notes = EXCLUDED.taper_notes,
                        source = EXCLUDED.source,
                        taper = EXCLUDED.taper,
                        transferrer = EXCLUDED.transferrer,
                        lineage = EXCLUDED.lineage,
                        updated_at = EXCLUDED.updated_at,
                        display_date = EXCLUDED.display_date,
                        venue_id = EXCLUDED.venue_id,
                        num_ratings = EXCLUDED.num_ratings,
                        flac_type = EXCLUDED.flac_type

                RETURNING *
            ",
                    p
                )
            );
        }
    }
}
