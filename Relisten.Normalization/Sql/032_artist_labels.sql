ALTER TABLE norm.review_items
    DROP CONSTRAINT review_items_subject_check,
    ADD CONSTRAINT review_items_subject_check CHECK (subject IN ('song', 'venue', 'artist')),
    ADD CONSTRAINT review_items_artist_requires_key CHECK (subject <> 'artist' OR key IS NOT NULL);

-- A resolved label keeps its place in the queue's history, including after dismissal.
CREATE UNIQUE INDEX review_items_artist_key ON norm.review_items (key)
    WHERE subject = 'artist';

CREATE TABLE norm.artist_label_decisions (
    uuid             uuid PRIMARY KEY,
    review_item_uuid uuid NOT NULL REFERENCES norm.review_items (uuid),
    normalized_label text NOT NULL,
    label            text NOT NULL,
    action           text NOT NULL CHECK (action IN ('artist', 'new_artist', 'not_a_performer')),
    artist_uuid      uuid,
    new_artist_name  text,
    promote          boolean NOT NULL DEFAULT false,
    created_at       timestamptz NOT NULL DEFAULT now(),
    ended_at         timestamptz,
    author_type      text NOT NULL,
    author_ref       text NOT NULL,
    confidence       real CHECK (confidence BETWEEN 0 AND 1),
    run_uuid         uuid NOT NULL,
    CHECK ((action = 'artist') = (artist_uuid IS NOT NULL)),
    CHECK ((action = 'new_artist') = (new_artist_name IS NOT NULL)),
    CHECK (action <> 'not_a_performer' OR NOT promote),
    FOREIGN KEY (run_uuid, author_type, author_ref) REFERENCES norm.runs (uuid, author_type, author_ref)
);

CREATE UNIQUE INDEX artist_label_decisions_active_key ON norm.artist_label_decisions (normalized_label)
    WHERE ended_at IS NULL;

CREATE TRIGGER artist_label_decisions_guard BEFORE UPDATE OR DELETE ON norm.artist_label_decisions
    FOR EACH ROW EXECUTE FUNCTION norm.guard_people();

CREATE TRIGGER artist_label_decisions_log AFTER INSERT OR UPDATE OR DELETE ON norm.artist_label_decisions
    FOR EACH ROW EXECUTE FUNCTION norm.log_change('uuid');
