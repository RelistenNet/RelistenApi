-- Venue text searches follow old names back through retired venues.
CREATE INDEX venues_merged_into ON norm.venues(merged_into) WHERE merged_into IS NOT NULL;

-- Neighbors are physical parts, including the unresolved gaps. Filtering out
-- those gaps before taking the neighbor would manufacture segues.
CREATE FUNCTION norm.song_segue_edges(file_uuid uuid, ordinals integer[])
RETURNS TABLE (
    ordinal integer, previous_song text, next_song text, segue_from boolean, segue_into boolean,
    previous_track uuid, previous_part integer, next_track uuid, next_part integer
)
LANGUAGE sql STABLE AS $$
    SELECT cur.part::integer, CASE WHEN prev.resolved THEN prev.song_id END,
           CASE WHEN nxt.resolved THEN nxt.song_id END, coalesce(prev.segue_after,false),
           cur.segue_after,prev.track_uuid,prev.part::integer,nxt.track_uuid,nxt.part::integer
    FROM public.source_tracks t
    JOIN norm.track_songs cur ON cur.track_uuid=t.uuid
    LEFT JOIN LATERAL (
        SELECT a.uuid FROM public.source_tracks a
        WHERE a.source_set_id=t.source_set_id AND a.source_id=t.source_id AND NOT a.is_orphaned
          AND (a.track_position,a.uuid)<(t.track_position,t.uuid)
        ORDER BY a.track_position DESC,a.uuid DESC LIMIT 1
    ) prior ON true
    LEFT JOIN LATERAL (
        SELECT a.uuid FROM public.source_tracks a
        WHERE a.source_set_id=t.source_set_id AND a.source_id=t.source_id AND NOT a.is_orphaned
          AND (a.track_position,a.uuid)>(t.track_position,t.uuid)
        ORDER BY a.track_position,a.uuid LIMIT 1
    ) following ON true
    LEFT JOIN LATERAL (
        SELECT p.* FROM norm.track_songs p
        WHERE (p.track_uuid=t.uuid AND p.part<cur.part) OR p.track_uuid=prior.uuid
        ORDER BY (p.track_uuid=t.uuid) DESC,p.part DESC LIMIT 1
    ) prev ON true
    LEFT JOIN LATERAL (
        SELECT p.* FROM norm.track_songs p
        WHERE (p.track_uuid=t.uuid AND p.part>cur.part) OR p.track_uuid=following.uuid
        ORDER BY (p.track_uuid=t.uuid) DESC,p.part LIMIT 1
    ) nxt ON true
    WHERE t.uuid=$1 AND cur.part=ANY($2)
$$;

-- The artist rebuild omits both filters. A page pairs each show UUID
-- with the recommended source UUID at the same array position.
-- Keep the complete song map through edge resolution, even for one-song searches.
CREATE FUNCTION norm.song_appearances(artist_uuid uuid, show_uuids uuid[], source_uuids uuid[] DEFAULT NULL)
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
        CROSS JOIN LATERAL norm.song_segue_edges(m.track_uuid,m.matching_part_ordinals) e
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

-- Group by the joint facts. Combining two independent arrays of segue
-- neighbors would let an opener borrow the outgoing edge of a later return.
CREATE TABLE norm.song_recording_stats (
    artist_uuid uuid NOT NULL,show_uuid uuid NOT NULL,source_uuid uuid NOT NULL,song_id text NOT NULL,
    source_rank integer NOT NULL,soundboard boolean NOT NULL,
    set_number integer,encore boolean NOT NULL,opener boolean NOT NULL,closer boolean NOT NULL,
    segued_from text,segued_into text,appearances integer,longest integer,total integer,playable boolean NOT NULL
);
CREATE INDEX recording_stats_song ON norm.song_recording_stats(artist_uuid,song_id,show_uuid);
CREATE INDEX recording_stats_show ON norm.song_recording_stats(artist_uuid,show_uuid);

-- Discovery has only two scopes. Index their medians so a low threshold
-- does not require transferring an artist's entire tape catalog to the API.
CREATE TABLE norm.show_song_lengths (
    artist_uuid uuid NOT NULL, show_uuid uuid NOT NULL, song_id text NOT NULL,
    soundboard_only boolean NOT NULL, median_longest double precision NOT NULL,
    PRIMARY KEY (artist_uuid, soundboard_only, show_uuid, song_id)
);

-- A completed empty catalog must be distinguishable from a missing first build.
CREATE TABLE norm.show_finder_artists (
    artist_uuid uuid PRIMARY KEY REFERENCES public.artists(uuid) ON DELETE CASCADE,
    refreshed_at timestamptz NOT NULL
);

CREATE FUNCTION norm.refresh_song_recording_stats(artist uuid) RETURNS void
LANGUAGE plpgsql SET search_path=pg_catalog,norm,public AS $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM public.artists a JOIN public.features f ON f.artist_id=a.id
        WHERE a.uuid=artist AND f.norm_catalogue
    ) THEN
        RETURN;
    END IF;
    PERFORM pg_advisory_xact_lock(hashtextextended('finder/'||artist::text,0));
    DELETE FROM norm.song_recording_stats WHERE artist_uuid=artist;
    INSERT INTO norm.song_recording_stats
    -- Rank once per source using CatalogSourceRanking.OrderBy. A subsequent
    -- edit or deletion must not silently substitute a different recording.
    WITH ranked AS MATERIALIZED (
        SELECT s.uuid, s.is_soundboard,
               row_number() OVER (PARTITION BY s.show_id ORDER BY {{source_order}})::integer AS source_rank
        FROM public.sources s JOIN public.artists a ON a.id=s.artist_id
        WHERE a.uuid=artist
    )
    SELECT artist,show_uuid,source_uuid,song_id,source_rank,is_soundboard,set_number,encore,opener,closer,segued_from,segued_into,
           CASE WHEN NOT bool_or(ambiguous) THEN count(*)::integer END,
           CASE WHEN bool_and(NOT ambiguous AND NOT shared_file AND coalesce(duration,0)>0) THEN max(duration) END,
           CASE WHEN bool_and(NOT ambiguous AND NOT shared_file AND coalesce(duration,0)>0) THEN sum(duration)::integer END,
           bool_and(playable)
    FROM norm.song_appearances(artist,NULL)
    JOIN ranked ON ranked.uuid=source_uuid
    GROUP BY show_uuid,source_uuid,song_id,source_rank,is_soundboard,set_number,encore,opener,closer,segued_from,segued_into;

    DELETE FROM norm.show_song_lengths WHERE artist_uuid=artist;
    INSERT INTO norm.show_song_lengths
    WITH tapes AS (
        SELECT show_uuid,song_id,source_uuid,soundboard,max(longest) AS seconds
        FROM norm.song_recording_stats WHERE artist_uuid=artist
        GROUP BY show_uuid,song_id,source_uuid,soundboard
        HAVING bool_and(longest IS NOT NULL)
    )
    SELECT artist,show_uuid,song_id,only_sbd,percentile_cont(0.5) WITHIN GROUP (ORDER BY seconds)
    FROM tapes CROSS JOIN (VALUES (false),(true)) scope(only_sbd)
    WHERE NOT only_sbd OR soundboard
    GROUP BY show_uuid,song_id,only_sbd;

    INSERT INTO norm.show_finder_artists VALUES (artist,clock_timestamp())
    ON CONFLICT (artist_uuid) DO UPDATE SET refreshed_at=excluded.refreshed_at;
END
$$;
