-- An explicit performer exception survives label changes and never moves a stored source.
CREATE TABLE norm.archive_item_decisions (
    uuid uuid PRIMARY KEY,
    archive_identifier text NOT NULL CHECK (btrim(archive_identifier) <> ''),
    artist_uuid uuid NOT NULL REFERENCES public.artists(uuid),
    new_artist_name text,
    -- The reviewer travels with the CSV. The run records who applied it here.
    reviewer_ref text NOT NULL,
    reason text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    ended_at timestamptz,
    -- norm.guard_people clears confidence when a moderator replaces a decision.
    confidence real,
    author_type text NOT NULL CHECK (author_type = 'moderator'),
    author_ref text NOT NULL,
    run_uuid uuid NOT NULL,
    FOREIGN KEY (run_uuid, author_type, author_ref) REFERENCES norm.runs(uuid, author_type, author_ref)
);
CREATE UNIQUE INDEX archive_item_active ON norm.archive_item_decisions(archive_identifier) WHERE ended_at IS NULL;
CREATE INDEX archive_item_artist ON norm.archive_item_decisions(artist_uuid) WHERE ended_at IS NULL;
CREATE TRIGGER archive_item_guard BEFORE UPDATE OR DELETE ON norm.archive_item_decisions
    FOR EACH ROW EXECUTE FUNCTION norm.guard_people();
CREATE TRIGGER archive_item_log AFTER INSERT OR UPDATE OR DELETE ON norm.archive_item_decisions
    FOR EACH ROW EXECUTE FUNCTION norm.log_change('uuid');
