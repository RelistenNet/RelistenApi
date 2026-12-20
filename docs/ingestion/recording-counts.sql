-- Run with psql -X --csv -f docs/ingestion/recording-counts.sql before queueing
-- and again after matching. Use -v artist=SLUG for a single artist.
-- Counts cover the artist's entire catalog, including sibling providers.
\set ON_ERROR_STOP on
\if :{?artist}
\else
\set artist '*'
\endif
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
WITH selected AS (
    SELECT id, slug FROM artists WHERE :'artist' = '*' OR slug = :'artist'
), recordings AS (
    SELECT s.artist_id, count(*) AS sources,
        count(*) FILTER (WHERE coalesce(nullif(trim(v.name),''),'Unknown Venue') = 'Unknown Venue') AS unknown_venue,
        count(*) FILTER (WHERE coalesce(nullif(trim(v.location),''),'Unknown Location') = 'Unknown Location') AS unknown_location,
        count(*) FILTER (WHERE s.is_soundboard) AS soundboards,
        count(nullif(trim(s.taper),'')) AS taper,
        count(nullif(trim(s.transferrer),'')) AS transfer,
        count(nullif(trim(s.source),'')) AS audio_source,
        count(nullif(trim(s.lineage),'')) AS lineage,
        count(*) FILTER (WHERE s.recording_type <> 'unknown') AS typed,
        count(s.recording_details->>'equipment') AS equipment,
        count(s.recording_details->>'mic_position') AS mic_position,
        count(s.recording_details->>'mix') AS mix,
        count(*) FILTER (WHERE jsonb_array_length(nullif(s.recording_details->'issues','null'::jsonb)) > 0) AS issues
    FROM sources s JOIN selected a ON a.id=s.artist_id
    LEFT JOIN venues v ON v.id=s.venue_id GROUP BY s.artist_id
), concerts AS (
    SELECT h.artist_id, count(*) AS shows,
        count(*) FILTER (WHERE coalesce(nullif(trim(v.name),''),'Unknown Venue') = 'Unknown Venue') AS shows_unknown_venue,
        count(*) FILTER (WHERE coalesce(nullif(trim(v.location),''),'Unknown Location') = 'Unknown Location') AS shows_unknown_location
    FROM shows h JOIN selected a ON a.id=h.artist_id
    LEFT JOIN venues v ON v.id=h.venue_id GROUP BY h.artist_id
), songs AS (
    SELECT t.artist_id, count(n.song_id) AS song_links,
        count(DISTINCT t.uuid) FILTER (WHERE n.song_id IS NOT NULL) AS linked_tracks,
        count(DISTINCT t.uuid) FILTER (WHERE n.author_type IN ('moderator','user')) AS ruled_tracks
    FROM norm.track_songs n JOIN source_tracks t ON t.uuid=n.track_uuid
    JOIN selected a ON a.id=t.artist_id
    WHERE NOT t.is_orphaned GROUP BY t.artist_id
)
SELECT a.slug,r.*,h.shows,h.shows_unknown_venue,h.shows_unknown_location,
       coalesce(n.song_links,0) AS song_links,coalesce(n.linked_tracks,0) AS linked_tracks,
       coalesce(n.ruled_tracks,0) AS ruled_tracks
FROM selected a JOIN recordings r ON r.artist_id=a.id
LEFT JOIN concerts h ON h.artist_id=a.id LEFT JOIN songs n ON n.artist_id=a.id
ORDER BY a.slug;
COMMIT;
