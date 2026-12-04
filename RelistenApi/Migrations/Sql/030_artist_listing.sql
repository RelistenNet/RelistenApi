ALTER TABLE artists
    ADD COLUMN listed boolean NOT NULL DEFAULT false,
    ADD COLUMN predates_long_tail boolean NOT NULL DEFAULT false;

UPDATE artists SET predates_long_tail = true;
