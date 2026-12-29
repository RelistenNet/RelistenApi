-- Collection IDs are defined in the catalog. Keep the timestamp even when
-- all plays have aged out so a late refresh cannot restore an old score.
CREATE TABLE collection_popularity (
    uuid uuid PRIMARY KEY,
    generated_at timestamptz NOT NULL,
    popularity jsonb
);
