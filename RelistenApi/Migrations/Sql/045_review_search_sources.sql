-- Artist-wide fallback searches need the source ID for every recording
-- on each show. Read it here instead of fetching the full recording row.
CREATE INDEX CONCURRENTLY IF NOT EXISTS sources_show_id_id_idx
ON public.sources (show_id, id);
