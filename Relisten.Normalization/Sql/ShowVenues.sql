-- One vote per tape, before any join that could multiply it. A public venue
-- belongs to one artist. Only mapped rows of opted-in artists share a vote
-- across different names. Follow mergers just as the normalized show does.
WITH RECURSIVE survivors AS (
    SELECT id AS original, id, merged_into, 0 AS depth FROM norm.venues
    UNION ALL
    SELECT s.original, v.id, v.merged_into, s.depth + 1
    FROM survivors s JOIN norm.venues v ON v.id = s.merged_into
    WHERE s.depth < 20
), candidates AS (
    SELECT s.artist_id, s.display_date, s.venue_id,
           CASE WHEN EXISTS (
               SELECT FROM links l WHERE l.source_id = s.id AND l.upstream_source_id IN (SELECT id FROM upstream_sources WHERE name='phish.in')
           ) THEN 2 ELSE 0 END AS authority
    FROM sources s WHERE s.artist_id = ANY(@venueArtists)
    UNION ALL
    SELECT artist_id, to_char(date, 'YYYY-MM-DD'), venue_id, 1
    FROM setlist_shows WHERE artist_id = ANY(@venueArtists) AND venue_id IS NOT NULL
), places AS (
    SELECT c.*, lower(trim(coalesce(v.name, ''))) AS name,
           lower(trim(coalesce(v.location, ''))) AS town,
           resolved.id AS canonical, h.venue_id AS current_id, ruling.venue_id AS ruling
    FROM candidates c
    LEFT JOIN venues v ON v.id = c.venue_id
    LEFT JOIN features f ON f.artist_id = c.artist_id
    LEFT JOIN norm.venue_evidence e ON f.norm_venues AND e.legacy_venue_uuid = v.uuid
    LEFT JOIN survivors resolved ON resolved.original = e.venue_id AND resolved.merged_into IS NULL
    LEFT JOIN shows h ON h.artist_id = c.artist_id AND h.display_date = c.display_date
    LEFT JOIN norm.show_venues ruling ON ruling.show_uuid = h.uuid AND ruling.basis = 'ruling'
), votes AS (
    SELECT *, name NOT IN ('', 'unknown venue') AND name <> town AS named,
           town NOT IN ('', 'unknown location') AS located,
           count(*) FILTER (WHERE authority <> 1) OVER (
               PARTITION BY artist_id, display_date, canonical,
                            CASE WHEN canonical IS NULL THEN name END,
                            CASE WHEN canonical IS NULL THEN town END
           ) AS tapes
    FROM places
)
SELECT DISTINCT ON (artist_id, display_date) artist_id, display_date, venue_id
FROM votes
ORDER BY artist_id, display_date,
         coalesce(canonical = ruling, false) DESC,
         named DESC, authority DESC, tapes DESC, located DESC,
         (venue_id = current_id) DESC NULLS LAST, venue_id
