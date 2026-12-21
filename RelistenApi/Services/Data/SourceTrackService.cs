using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Relisten.Api.Models;

namespace Relisten.Data
{
    public class SourceTrackService : RelistenDataServiceBase
    {
        public SourceTrackService(DbService db)
            : base(db) { }

        public async Task<SourceTrack?> ForId(int id)
        {
            return (await ForIds(new[] { id })).FirstOrDefault();
        }

        public Task<IEnumerable<SourceTrack>> ForIds(IList<int> ids)
        {
            return db.WithConnection(con =>
                con.QueryAsync<SourceTrack>(
                    @"
                SELECT
                    t.*
                FROM
                    source_tracks t
                WHERE
                    t.id = ANY(@trackIds)
            ",
                    new { trackIds = ids }
                )
            );
        }

        public async Task<SourceTrack?> ForUUID(Guid uuid)
        {
            return (await ForUUIDs(new[] { uuid })).FirstOrDefault();
        }

        public Task<IEnumerable<SourceTrack>> ForUUIDs(IList<Guid> uuids)
        {
            return db.WithConnection(con =>
                con.QueryAsync<SourceTrack>(
                    @"
                SELECT
                    t.*
                FROM
                    source_tracks t
                WHERE
                    t.uuid = ANY(@trackUUIDs)
            ",
                    new { trackUUIDs = uuids }
                )
            );
        }

        public Task<IEnumerable<SourceTrack>> InsertAll(
            Source source,
            IEnumerable<SourceTrack> tracks
        ) => InsertAll(source, tracks, matchUpstreamIdentifier: false);

        /// <summary>Upserts provider tracks by their stable identifier within the recording.</summary>
        public Task<IEnumerable<SourceTrack>> InsertAllByUpstreamIdentifier(
            Source source,
            IEnumerable<SourceTrack> tracks
        ) => InsertAll(source, tracks, matchUpstreamIdentifier: true);

        private async Task<IEnumerable<SourceTrack>> InsertAll(
            Source source,
            IEnumerable<SourceTrack> tracks,
            bool matchUpstreamIdentifier
        )
        {
            var trackList = tracks.ToList();
            if (trackList.Count == 0)
            {
                return Enumerable.Empty<SourceTrack>();
            }

            if (
                matchUpstreamIdentifier
                && trackList.Any(track => string.IsNullOrEmpty(track.upstream_identifier))
            )
            {
                throw new InvalidOperationException("A track is missing its upstream identifier.");
            }

            // The insert value only applies to new rows. Neither conflict path rewrites UUIDs.
            var uuidForNewTrack = matchUpstreamIdentifier
                ? "md5(@sourceUuid::text || '::upstream-track::' || t.upstream_identifier)::uuid"
                : "md5(t.artist_id || '::track::' || t.mp3_url)::uuid";
            // Defaults are evaluated before ON CONFLICT. Reuse the existing reservation
            // so routine reimports don't consume another six-character link per file.
            var existingTrack = matchUpstreamIdentifier
                ? "old.source_id=t.source_id AND old.upstream_identifier=t.upstream_identifier AND old.upstream_identifier IS NOT NULL"
                : $"old.uuid={uuidForNewTrack}";
            var conflictTarget = matchUpstreamIdentifier
                ? "(source_id, upstream_identifier) WHERE upstream_identifier IS NOT NULL"
                : "ON CONSTRAINT source_tracks_uuid_key";

            return await db.WithWriteConnection(async con =>
            {
                // A legacy worker could have inserted a track after the backfill. Fail the show
                // before a new URL can cause that row to be orphaned and lose its playable identity.
                if (
                    matchUpstreamIdentifier
                    && await con.ExecuteScalarAsync<bool>(
                        """
                        SELECT EXISTS (
                            SELECT 1 FROM source_tracks
                            WHERE source_id = @sourceId AND NOT is_orphaned AND upstream_identifier IS NULL
                        )
                        """,
                        new { sourceId = source.id }
                    )
                )
                {
                    throw new InvalidOperationException(
                        $"Source {source.id} has active tracks without upstream identifiers. Run the Phish.in track backfill before retrying."
                    );
                }

                // Batch insert using UNNEST for all tracks at once
                var inserted = (
                    await con.QueryAsync<SourceTrack>(
                        $@"
                    INSERT INTO
                        source_tracks
                        (
                            source_id,
                            source_set_id,
                            track_position,
                            duration,
                            title,
                            upstream_title,
                            slug,
                            mp3_url,
                            mp3_md5,
                            flac_url,
                            flac_md5,
                            updated_at,
                            artist_id,
                            upstream_identifier,
                            short_id,
                            uuid
                        )
                    SELECT
                        source_id,
                        source_set_id,
                        track_position,
                        duration,
                        title,
                        upstream_title,
                        slug,
                        mp3_url,
                        mp3_md5,
                        flac_url,
                        flac_md5,
                        updated_at,
                        artist_id,
                        upstream_identifier,
                        COALESCE(
                            (SELECT old.short_id FROM source_tracks old WHERE {existingTrack}),
                            nextval('public.track_short_id_seq')
                        ),
                        {uuidForNewTrack}
                    FROM UNNEST(
                        @source_ids::int[],
                        @source_set_ids::int[],
                        @track_positions::int[],
                        @durations::int[],
                        @titles::text[],
                        @upstream_titles::text[],
                        @slugs::text[],
                        @mp3_urls::text[],
                        @mp3_md5s::text[],
                        @flac_urls::text[],
                        @flac_md5s::text[],
                        @updated_ats::timestamp with time zone[],
                        @artist_ids::int[],
                        @upstream_identifiers::text[]
                    ) AS t(source_id, source_set_id, track_position, duration, title, upstream_title, slug, mp3_url, mp3_md5, flac_url, flac_md5, updated_at, artist_id, upstream_identifier)
                    ON CONFLICT {conflictTarget}
                    DO
                        UPDATE SET
                            is_orphaned = FALSE,
                            source_id = EXCLUDED.source_id,
                            source_set_id = EXCLUDED.source_set_id,
                            track_position = EXCLUDED.track_position,
                            duration = EXCLUDED.duration,
                            title = EXCLUDED.title,
                            upstream_title = EXCLUDED.upstream_title,
                            short_id = COALESCE(source_tracks.short_id, EXCLUDED.short_id),
                            slug = EXCLUDED.slug,
                            mp3_url = EXCLUDED.mp3_url,
                            mp3_md5 = EXCLUDED.mp3_md5,
                            flac_url = EXCLUDED.flac_url,
                            flac_md5 = EXCLUDED.flac_md5,
                            updated_at = EXCLUDED.updated_at,
                            artist_id = EXCLUDED.artist_id
                    RETURNING *
                ",
                        new
                        {
                            sourceUuid = source.uuid,
                            source_ids = trackList.Select(t => t.source_id).ToArray(),
                            source_set_ids = trackList.Select(t => t.source_set_id).ToArray(),
                            track_positions = trackList.Select(t => t.track_position).ToArray(),
                            durations = trackList.Select(t => t.duration).ToArray(),
                            titles = trackList.Select(t => t.title).ToArray(),
                            upstream_titles = trackList.Select(t => t.upstream_title).ToArray(),
                            slugs = trackList.Select(t => t.slug).ToArray(),
                            mp3_urls = trackList.Select(t => t.mp3_url).ToArray(),
                            mp3_md5s = trackList.Select(t => t.mp3_md5).ToArray(),
                            flac_urls = trackList.Select(t => t.flac_url).ToArray(),
                            flac_md5s = trackList.Select(t => t.flac_md5).ToArray(),
                            updated_ats = trackList.Select(t => t.updated_at).ToArray(),
                            artist_ids = trackList.Select(t => t.artist_id).ToArray(),
                            upstream_identifiers = trackList
                                .Select(t => t.upstream_identifier)
                                .ToArray(),
                        }
                    )
                ).ToList();

                // mark these as orphaned
                await con.ExecuteAsync(
                    @"
                    UPDATE
                        source_tracks
                    SET
                        is_orphaned = TRUE
                    WHERE
                        source_id = @sourceId
                        AND NOT(mp3_url = ANY(@mp3Urls))
                ",
                    new
                    {
                        sourceId = source.id,
                        mp3Urls = trackList.Select(t => t.mp3_url).ToList(),
                    }
                );

                return inserted;
            });
        }
    }
}
