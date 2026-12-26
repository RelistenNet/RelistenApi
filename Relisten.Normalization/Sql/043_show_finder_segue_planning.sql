-- The artist rebuild omits both filters. A page pairs each show UUID
-- with the recommended source UUID at the same array position.
-- Keep the complete song map through edge resolution, even for one-song searches.
CREATE OR REPLACE FUNCTION norm.song_appearances(artist_uuid uuid, show_uuids uuid[], source_uuids uuid[] DEFAULT NULL)
RETURNS TABLE (
    show_uuid uuid, source_uuid uuid, song_id text, set_name text, set_number integer,
    encore boolean, opener boolean, closer boolean, segued_from text, segued_into text,
    track_uuid uuid, position_in_show integer, ordinal integer, title text, duration integer,
    shared_file boolean, ambiguous boolean, playable boolean
)
LANGUAGE sql STABLE SET search_path=pg_catalog,norm AS $$
    WITH matches AS MATERIALIZED (
        -- A date correction can move a recording to another show on this page.
        SELECT m.* FROM norm.song_recording_matches($1,NULL,$2) m
        WHERE $3 IS NULL OR (m.show_uuid,m.source_uuid) IN (SELECT * FROM unnest($2,$3))
    ), parts AS MATERIALIZED (
        SELECT m.track_uuid,unnest(m.matching_part_ordinals) AS ordinal,m.song_id
        FROM matches m
    ), files AS (
        -- Only confirmed non-music can be skipped at a set boundary.
        -- Unknown files and unresolved parts still block an opener or closer.
        SELECT t.uuid,t.source_set_id,info.*,
               row_number() OVER w AS seq, count(*) OVER (PARTITION BY t.source_set_id) AS n
        FROM (SELECT DISTINCT source_uuid FROM matches) m
        JOIN public.sources s ON s.uuid=m.source_uuid
        JOIN public.source_tracks t ON t.source_id=s.id AND NOT t.is_orphaned
        CROSS JOIN LATERAL (
            SELECT min(p.part) FILTER (WHERE NOT p.resolved OR p.song_id IS NOT NULL) AS first_part,
                   max(p.part) FILTER (WHERE NOT p.resolved OR p.song_id IS NOT NULL) AS last_part,
                   array_agg(p.part::integer) FILTER (WHERE p.song_id IS NOT NULL) AS song_parts,
                   bool_or(NOT p.resolved) AS unresolved,
                   bool_and(p.resolved AND p.song_id IS NULL) AS noise
            FROM norm.track_songs p WHERE p.track_uuid=t.uuid
        ) info
        WHERE info.noise IS NOT TRUE
        WINDOW w AS (PARTITION BY t.source_set_id ORDER BY t.track_position,t.uuid)
    ), edges AS (
        SELECT m.*,e.ordinal,prev.song_id AS prior_song,nxt.song_id AS following_song,
               e.segue_from,e.segue_into,
               -- A return needs a different identified song in between.
               -- Segues still require physical adjacency.
               lag(m.song_id) OVER file_parts=m.song_id AS continuation,
               lead(m.song_id) OVER file_parts=m.song_id AS continues
        FROM matches m
        -- These ordinals already match this track. If PostgreSQL pulls the
        -- lookup into the outer query, it estimates almost no matching parts
        -- and rescans all appearances for every file. OFFSET 0 keeps the
        -- estimate local to one track without limiting multi-part results.
        CROSS JOIN LATERAL (
            SELECT * FROM norm.song_segue_edges(m.track_uuid,m.matching_part_ordinals)
            OFFSET 0
        ) e
        LEFT JOIN parts prev ON prev.track_uuid=e.previous_track AND prev.ordinal=e.previous_part
        LEFT JOIN parts nxt ON nxt.track_uuid=e.next_track AND nxt.ordinal=e.next_part
        WINDOW file_parts AS (PARTITION BY m.track_uuid ORDER BY e.ordinal)
    ), runs AS (
        SELECT e.*,count(*) FILTER (WHERE continuation IS NOT TRUE)
            OVER (PARTITION BY track_uuid ORDER BY ordinal) AS appearance
        FROM edges e
    ), appearances AS (
        SELECT track_uuid,song_id,show_uuid,source_uuid,track_position,matching_part_ordinals,
               min(ordinal) AS ordinal,max(ordinal) AS last_part,
               max(prior_song) FILTER (WHERE continuation IS NOT TRUE AND segue_from) AS incoming,
               max(following_song) FILTER (WHERE continues IS NOT TRUE AND segue_into) AS outgoing
        FROM runs
        GROUP BY track_uuid,song_id,show_uuid,source_uuid,track_position,matching_part_ordinals,appearance
    )
    SELECT a.show_uuid,a.source_uuid,a.song_id,ss.name,
           CASE WHEN NOT ss.is_encore THEN substring(trim(ss.name) FROM '(?i)^set[ ]+([0-9]{1,2})$')::integer END,
           coalesce(ss.is_encore,false),f.seq=1 AND a.ordinal=f.first_part,
           f.seq=f.n AND a.last_part=f.last_part,a.incoming,a.outgoing,
           t.uuid,t.track_position,a.ordinal,t.title,t.duration::integer,
           f.unresolved OR NOT f.song_parts <@ a.matching_part_ordinals,
           -- A trailing noise part can hide a split from physical segue neighbors.
           -- Compare identified appearances across adjacent files in this set.
           ((lag(a.song_id) OVER concert=a.song_id AND lag(f.seq) OVER concert=f.seq-1)
             OR (lead(a.song_id) OVER concert=a.song_id AND lead(f.seq) OVER concert=f.seq+1)) IS TRUE,
           nullif(t.mp3_url,'') IS NOT NULL
    FROM appearances a
    JOIN files f ON f.uuid=a.track_uuid
    JOIN public.source_tracks t ON t.uuid=a.track_uuid
    JOIN public.source_sets ss ON ss.id=t.source_set_id
    WHERE trim(coalesce(ss.name,'')) !~* '(sound[ -]?check|pre[ -]?show|^filler$)'
    WINDOW concert AS (PARTITION BY f.source_set_id ORDER BY f.seq,a.ordinal)
$$;
