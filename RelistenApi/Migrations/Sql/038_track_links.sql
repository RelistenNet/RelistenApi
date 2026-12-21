-- A link is independent of the catalog's internal row ID. Never recycle
-- a published value, even after a hard delete. Six base32 digits hold 30 bits.
CREATE SEQUENCE IF NOT EXISTS public.track_short_id_seq AS integer MAXVALUE 1073741823 NO CYCLE;

-- Set the default separately so adding the column does not rewrite existing
-- recordings under the DDL lock. Backfill those rows in short transactions.
ALTER TABLE public.source_tracks ADD COLUMN IF NOT EXISTS short_id integer,
    ADD COLUMN IF NOT EXISTS upstream_title text;
ALTER SEQUENCE public.track_short_id_seq OWNED BY public.source_tracks.short_id;
ALTER TABLE public.source_tracks ALTER COLUMN short_id SET DEFAULT nextval('public.track_short_id_seq');
