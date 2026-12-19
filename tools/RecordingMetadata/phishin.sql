-- One source per row. Keep the export private. Notes may include contact details.
SELECT json_build_object(
    'sourceUuid', s.uuid,
    'identifier', s.upstream_identifier,
    'date', s.display_date,
    'notes', s.taper_notes,
    'soundboard', s.is_soundboard,
    'remastered', s.is_remaster,
    'taper', s.taper,
    'transfer', s.transferrer,
    'source', s.source,
    'lineage', s.lineage
)
FROM sources s
WHERE EXISTS (
    SELECT FROM links l JOIN upstream_sources u ON u.id = l.upstream_source_id
    WHERE l.source_id = s.id AND u.name = 'phish.in'
)
ORDER BY s.uuid;
