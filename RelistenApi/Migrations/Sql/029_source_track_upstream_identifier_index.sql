CREATE UNIQUE INDEX CONCURRENTLY IF NOT EXISTS source_tracks_source_upstream_identifier_idx
    ON public.source_tracks (source_id, upstream_identifier)
    WHERE upstream_identifier IS NOT NULL;
