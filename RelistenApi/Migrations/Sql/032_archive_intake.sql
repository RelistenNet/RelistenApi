-- Materialized by intake sync from active decisions. The scan adds observed creator variants.
CREATE TABLE public.intake_labels (
    normalized_label text PRIMARY KEY,
    artist_id        integer NOT NULL REFERENCES public.artists (id) ON DELETE CASCADE,
    decision_uuid    uuid NOT NULL,
    creators         text[] NOT NULL
);

CREATE INDEX intake_labels_artist_id ON public.intake_labels (artist_id);
