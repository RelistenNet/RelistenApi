DO $$
BEGIN
    -- An interrupted concurrent build can leave an invalid index that IF NOT EXISTS skips.
    IF NOT EXISTS (
        SELECT 1 FROM pg_index
        WHERE indexrelid = to_regclass('public.source_tracks_source_upstream_identifier_idx')
          AND indisvalid
    ) THEN
        RAISE EXCEPTION 'Track upstream identifier index is missing or invalid';
    END IF;

    -- Historical URL versions can share the suffix. Only the playable row owns the key.
    UPDATE public.source_tracks AS track
    SET upstream_identifier = substring(track.slug FROM '-([0-9]+)$')
    FROM public.links AS link
    JOIN public.upstream_sources AS provider ON provider.id = link.upstream_source_id
    WHERE track.source_id = link.source_id
      AND link.for_source
      AND provider.name = 'phish.in'
      AND NOT track.is_orphaned
      AND track.upstream_identifier IS NULL
      AND track.slug ~ '-[0-9]+$';

    IF EXISTS (
        SELECT 1
        FROM public.links AS link
        JOIN public.upstream_sources AS provider ON provider.id = link.upstream_source_id
        JOIN public.source_tracks AS track ON track.source_id = link.source_id
        WHERE link.for_source
          AND provider.name = 'phish.in'
          AND NOT track.is_orphaned
          AND track.upstream_identifier IS NULL
    ) THEN
        RAISE EXCEPTION 'An active Phish.in track is missing its numeric slug suffix';
    END IF;
END
$$;
