-- Run with psql -X -v ON_ERROR_STOP=1 after migration 38. Use autocommit.
-- Only reads local tables. Restart the script after interruption: assigned
-- IDs and titles are never replaced. The temporary table lasts one session.
CREATE TEMP TABLE original_titles AS
WITH changes AS MATERIALIZED (
    SELECT s.id, s.upstream_identifier, stamp.key::int AS position,
           entry->>'File' AS filename, entry->>'OriginalTitle' AS original
    FROM public.source_recording_metadata m
    JOIN public.sources s ON s.uuid=m.source_uuid
    CROSS JOIN LATERAL jsonb_object_keys(m.applied->'TitleStamps') AS stamp(key)
    LEFT JOIN LATERAL jsonb_array_elements(m.result->'Titles') AS p(entry)
        ON entry->>'Position'=stamp.key
    WHERE m.applied->'TitleStamps' <> '{}'::jsonb
)
-- Some filename cleanups have a publication receipt but no proposed title.
-- In those cases use the original MP3 filename as the best surviving alias.
SELECT t.id, t.mp3_url,
       COALESCE(NULLIF(c.original,''), substr(t.mp3_url,length(base.url)+1)) AS upstream_title
FROM changes c
JOIN public.source_tracks t ON t.source_id=c.id AND t.track_position=c.position
CROSS JOIN LATERAL (SELECT 'https://archive.org/download/' || c.upstream_identifier || '/' AS url) base
WHERE t.upstream_title IS NULL AND NOT t.is_orphaned AND starts_with(t.mp3_url, base.url)
  AND (c.filename IS NULL OR t.mp3_url=base.url || c.filename);
CREATE UNIQUE INDEX ON original_titles(id);
ANALYZE original_titles;

DO $$
DECLARE
    cursor_id bigint := -1;
    last_id bigint;
BEGIN
    LOOP
        WITH batch AS MATERIALIZED (
            SELECT id FROM public.source_tracks
            WHERE id > cursor_id ORDER BY id LIMIT 10000
        ), assigned AS (
            -- Older workers can insert after migration 38 and get an ID but no original.
            UPDATE public.source_tracks t SET
                short_id=COALESCE(t.short_id, nextval('public.track_short_id_seq')),
                upstream_title=COALESCE(t.upstream_title, CASE WHEN t.mp3_url=o.mp3_url THEN o.upstream_title END)
            FROM batch b LEFT JOIN original_titles o ON o.id=b.id
            WHERE t.id=b.id AND (t.short_id IS NULL OR
                (t.upstream_title IS NULL AND o.upstream_title IS NOT NULL AND t.mp3_url=o.mp3_url))
            RETURNING t.id
        )
        SELECT max(id) INTO last_id FROM batch;
        EXIT WHEN last_id IS NULL;
        cursor_id := last_id;
        COMMIT;
    END LOOP;
END
$$;
DROP TABLE original_titles;
