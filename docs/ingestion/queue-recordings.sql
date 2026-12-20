-- Run in psql after configuring the workers. Set artist to a slug or *.
-- A source can have several links. Queue its provider recording only once.
INSERT INTO source_recording_metadata (source_uuid, retry_at)
SELECT s.uuid, now()
FROM sources s
JOIN artists a ON a.id = s.artist_id
WHERE (:'artist' = '*' OR a.slug = :'artist')
  AND EXISTS (
      SELECT FROM links l
      JOIN upstream_sources u ON u.id = l.upstream_source_id
      WHERE l.source_id = s.id AND l.for_source
        AND u.name IN ('archive.org', 'phish.in')
  )
ORDER BY s.uuid
ON CONFLICT (source_uuid) DO UPDATE SET retry_at = excluded.retry_at;
