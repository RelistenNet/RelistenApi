\set ON_ERROR_STOP on
\set QUIET on
\set FETCH_COUNT 512
\pset format unaligned
\pset tuples_only on
\if :{?identifiers}
\else
  \set identifiers '{}'
\endif
\if :{?buckets}
\else
  \set buckets 1
\endif
\if :{?bucket}
\else
  \set bucket 0
\endif

-- Use a single snapshot of the target catalog. A bucket contains whole shows.
-- The source digest covers fields that can change without changing the files.
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL TIME ZONE 'UTC';
\if :{?review_sources}
SET LOCAL statement_timeout = '60s';
SELECT json_build_object(
    'identifier', s.upstream_identifier,
    'artistId', s.artist_id,
    'showId', s.show_id,
    'catalog', json_build_object(
        'exportedAt', CURRENT_TIMESTAMP, 'production', :'production'::boolean,
        'perSourceVenues', f.per_source_venues,
        'setNames', (SELECT json_object_agg(ss.uuid, ss.name) FROM source_sets ss WHERE ss.source_id = s.id),
        'recording', json_build_object('venue', v.name, 'location', v.location),
        'show', json_build_object('venue', sv.name, 'location', sv.location),
        'normalized', CASE WHEN n.id IS NOT NULL THEN json_build_object(
            'venue', n.name,
            'locality', CASE WHEN nullif(n.city, '') IS NOT NULL THEN
                json_build_object('city', n.city, 'region', n.region, 'country', n.country)
            END,
            'aliases', (
                SELECT array_agg(DISTINCT x.name ORDER BY x.name)
                FROM norm.venue_names x
                WHERE x.venue_id = n.id
            )
        ) END,
        'soundboard', s.is_soundboard,
        'fields', json_build_object(
            'taper', s.taper, 'transfer', s.transferrer, 'source', s.source, 'lineage', s.lineage
        ),
        'playback', playback.item
    )
)
\else
SELECT playback.item
\endif
FROM sources s
JOIN artists a ON a.id = s.artist_id
LEFT JOIN shows sh ON sh.id = s.show_id
LEFT JOIN norm.show_venues nv ON nv.show_uuid = sh.uuid
\if :{?review_sources}
LEFT JOIN features f ON f.artist_id = s.artist_id
LEFT JOIN venues v ON v.id = s.venue_id
LEFT JOIN venues sv ON sv.id = sh.venue_id
LEFT JOIN norm.venues n ON n.id = nv.venue_id
\endif
-- Both commands must compare the exact same track order, edits and titles.
CROSS JOIN LATERAL (SELECT
    json_build_object(
        'sourceUuid', s.uuid, 'identifier', s.upstream_identifier,
        'artistId', s.artist_id, 'showId', s.show_id,
        'revision', encode(sha256(convert_to(jsonb_build_array(
            a.uuid, sh.uuid, s.updated_at, s.display_date, s.description, s.taper_notes,
            s.taper, s.transferrer, s.source, s.lineage, s.venue_id, sh.venue_id,
            nv.venue_id, nv.author_type, nv.updated_at,
            (SELECT jsonb_agg(jsonb_build_array(ss.uuid, ss.index, ss.name, ss.is_encore)
                              ORDER BY ss.index, ss.id)
               FROM source_sets ss WHERE ss.source_id = s.id)
        )::text, 'UTF8')), 'hex'),
        'tracks', COALESCE((
            SELECT json_agg(json_build_object(
                'uuid', t.uuid, 'title', t.title, 'seconds', t.duration, 'url', t.mp3_url,
                'md5', t.mp3_md5, 'setUuid', ss.uuid, 'position', t.track_position,
                'authors', (SELECT array_agg(DISTINCT ts.author_type ORDER BY ts.author_type)
                           FROM norm.track_songs ts WHERE ts.track_uuid = t.uuid)
            ) ORDER BY ss.index, t.track_position, t.id)
            FROM source_tracks t JOIN source_sets ss ON ss.id = t.source_set_id AND ss.source_id = s.id
            WHERE t.source_id = s.id AND NOT t.is_orphaned
        ), '[]'::json)
    ) AS item
) playback
WHERE EXISTS (SELECT FROM links l WHERE l.source_id = s.id AND l.upstream_source_id = 1)
\if :{?review_sources}
  AND s.uuid = ANY(:'review_sources'::uuid[])
\else
  AND COALESCE(s.show_id, 0) % :'buckets'::int = :'bucket'::int
  AND (cardinality(:'identifiers'::text[]) = 0 OR s.upstream_identifier = ANY(:'identifiers'::text[]))
\endif
ORDER BY s.artist_id, s.show_id NULLS FIRST, s.uuid;
COMMIT;
