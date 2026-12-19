-- Pass the selected source UUIDs as a PostgreSQL array in the psql variable
-- sources. Choose one recording per archive.org identifier for compare.
-- Read the same ordered files and edit history as the portable preview.
\if :{?production}
\else
  \set production false
\endif
\set review_sources :sources
\ir catalog.sql
\unset review_sources
