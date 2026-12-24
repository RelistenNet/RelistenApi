-- Run with psql -X -v ON_ERROR_STOP=1 -f against an empty disposable database.
-- Everything rolls back. These minimal tables model query costs, not migrations.
BEGIN;
SET LOCAL work_mem = '4MB';
SET LOCAL jit = off;
SET LOCAL max_parallel_workers_per_gather = 0;
SET LOCAL statement_timeout = '45s';
CREATE SCHEMA norm;
CREATE TABLE artists AS SELECT 1 id, md5('artist')::uuid uuid;
CREATE TABLE shows AS SELECT i id, 1 artist_id, md5('show'||i)::uuid uuid,
    date '1985-01-01'+i*7 AS date FROM generate_series(1,1930) i;
CREATE TABLE sources AS SELECT i id, 1 artist_id, md5('source'||i)::uuid uuid,
    1+(i-1)%1930 show_id FROM generate_series(1,13030) i;
CREATE TABLE source_sets AS SELECT id, id source_id FROM sources;
CREATE TABLE norm.songs AS SELECT 's'||i id, NULL::text merged_into,
    a.uuid artist_uuid FROM artists a CROSS JOIN generate_series(0,499) i;
-- Every tape covers 20 files. The last file returns to the first song.
CREATE TABLE source_tracks AS SELECT md5(s.id||'/'||p)::uuid uuid, s.id source_id,
    s.id source_set_id, 1 artist_id, p track_position, false is_orphaned,
    150+(s.show_id*71+p*53)%1250+s.id%11 duration,
    's'||((s.show_id*37+(p-1)%19*11)%500) song
    FROM sources s CROSS JOIN generate_series(1,20) p;
CREATE TABLE norm.track_songs AS SELECT uuid track_uuid, song song_id,
    true resolved, 1 part FROM source_tracks;
CREATE UNIQUE INDEX ON shows(id);
CREATE UNIQUE INDEX ON shows(uuid);
CREATE UNIQUE INDEX ON sources(id);
CREATE INDEX ON sources(show_id);
CREATE UNIQUE INDEX ON source_sets(id);
CREATE UNIQUE INDEX ON source_tracks(uuid);
CREATE INDEX ON source_tracks(source_id);
CREATE UNIQUE INDEX ON norm.songs(id);
CREATE INDEX ON norm.track_songs(song_id);
CREATE UNIQUE INDEX ON norm.track_songs(track_uuid,part);
ANALYZE artists, shows, sources, source_sets, source_tracks, norm.songs, norm.track_songs;
\ir ../../Relisten.Normalization/Sql/027_song_recording_match_history.sql

-- Synthetic files each carry one resolved song. Restrict this comparison to
-- counts and standalone times. Source visibility, set logic and joins to
-- popularity and the final show resources would be additional work.
CREATE FUNCTION observations(ids text[]) RETURNS TABLE
    (show_id uuid, song text, tape uuid, n bigint, longest int, total bigint)
LANGUAGE sql STABLE AS $$
    SELECT m.show_uuid, m.song_id, m.source_uuid, count(*), max(t.duration), sum(t.duration)
    FROM norm.song_recording_matches(md5('artist')::uuid,ids,NULL::uuid[]) m
    JOIN source_tracks t ON t.uuid=m.track_uuid
    GROUP BY 1,2,3
$$;
CREATE TEMP TABLE per_tape AS SELECT * FROM observations(NULL);
CREATE INDEX ON per_tape(song,show_id);
ANALYZE per_tape;
CREATE TEMP VIEW tape_medians AS
    SELECT show_id,song,percentile_cont(.5) WITHIN GROUP (ORDER BY longest) AS seconds
    FROM per_tape GROUP BY 1,2;
CREATE TEMP TABLE stored_medians AS TABLE tape_medians;
CREATE INDEX ON stored_medians(song,show_id);
ANALYZE stored_medians;
CREATE TEMP VIEW live_medians AS
    SELECT show_id,song,percentile_cont(.5) WITHIN GROUP (ORDER BY longest) AS seconds
    FROM observations(NULL) GROUP BY 1,2;
CREATE TEMP VIEW one_song AS
    SELECT show_id,song,percentile_cont(.5) WITHIN GROUP (ORDER BY longest) AS seconds
    FROM observations(ARRAY['s1']) GROUP BY 1,2;
-- Compare entire result sets, including sort values, before timing.
DO $$
BEGIN
 IF EXISTS ((TABLE live_medians EXCEPT ALL TABLE stored_medians)
     UNION ALL (TABLE stored_medians EXCEPT ALL TABLE live_medians)) THEN
   RAISE EXCEPTION 'Unequal medians';
 END IF;
END $$;
-- Time the first 25 IDs and total count after warmup. No API or network time.
\pset tuples_only on
\pset format unaligned
SELECT format('EXPLAIN (ANALYZE, BUFFERS, TIMING OFF)
 SELECT show_id, count(*) AS hits, count(*) OVER() AS total
 FROM %I WHERE seconds >= 1200 GROUP BY show_id HAVING count(*) >= 2
 ORDER BY hits DESC, show_id LIMIT 25', v)
FROM generate_series(1,6) run CROSS JOIN
 (VALUES ('live_medians'),('tape_medians'),('stored_medians')) t(v)
ORDER BY run,v
\gexec
SELECT format('EXPLAIN (ANALYZE, BUFFERS, TIMING OFF)
 SELECT show_id,seconds,count(*) OVER() AS total FROM %I WHERE song=''s1''
 ORDER BY seconds DESC,show_id LIMIT 25', v)
FROM generate_series(1,6) run CROSS JOIN
 (VALUES ('one_song'),('tape_medians'),('stored_medians')) t(v)
ORDER BY run,v
\gexec
ROLLBACK;
