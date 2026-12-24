-- Caller resolves the surviving venue first. Keep the complete discovery alias list
-- independent of this display rule, including entirely undated official names.
CREATE FUNCTION norm.venue_name_periods(ids text[])
RETURNS TABLE (venue_id text, name text, valid_from date, valid_to date)
LANGUAGE sql STABLE AS $$
    WITH RECURSIVE lineage AS (
        SELECT id AS root, id, 0 AS depth, ARRAY[id] AS path
        FROM norm.venues WHERE id = ANY(ids)
        UNION ALL
        SELECT l.root, v.id, l.depth + 1, l.path || v.id
        FROM lineage l JOIN norm.venues v ON v.merged_into = l.id
        WHERE l.depth < 20 AND NOT v.id = ANY(l.path)
    ), dated AS (
        SELECT l.root, l.depth, n.name, n.valid_from AS start_at,
               coalesce(n.valid_to, 'infinity'::date) AS end_at
        FROM lineage l JOIN norm.venue_names n ON n.venue_id = l.id
        WHERE n.kind = 'official'
          AND (n.valid_from > '-infinity' OR n.valid_to IS NOT NULL)
    ), boundaries AS (
        SELECT root, start_at AS at_date FROM dated
        UNION
        SELECT root, end_at FROM dated
    ), ranked AS (
        SELECT b.root, b.at_date, d.name,
               dense_rank() OVER (PARTITION BY b.root, b.at_date ORDER BY d.depth, d.start_at DESC) AS priority
        FROM boundaries b LEFT JOIN dated d
          ON d.root = b.root AND d.start_at <= b.at_date AND b.at_date < d.end_at
    ), winners AS (
        -- Retain gaps and disputed spans until after computing the next transition.
        SELECT root, at_date, CASE WHEN min(name) = max(name) THEN min(name) END AS label
        FROM ranked WHERE priority = 1 GROUP BY root, at_date
    ), transitions AS (
        SELECT *, lag(label) OVER (PARTITION BY root ORDER BY at_date) AS previous
        FROM winners
    ), periods AS (
        SELECT root, label, at_date,
               lead(at_date) OVER (PARTITION BY root ORDER BY at_date) AS until_date
        FROM transitions WHERE label IS DISTINCT FROM previous
    )
    SELECT root, label, nullif(at_date, '-infinity'::date), nullif(until_date, 'infinity'::date)
    FROM periods WHERE label IS NOT NULL
$$;

CREATE OR REPLACE FUNCTION norm.venue_name_on(venue text, on_date date)
RETURNS text LANGUAGE sql STABLE AS $$
    SELECT coalesce(
        (SELECT p.name FROM norm.venue_name_periods(ARRAY[venue]) p
         WHERE on_date IS NOT NULL AND (p.valid_from IS NULL OR p.valid_from <= on_date)
           AND (p.valid_to IS NULL OR on_date < p.valid_to)),
        (SELECT v.name FROM norm.venues v WHERE v.id = venue))
$$;

-- The admin lookup runs with the caller's privileges.
DO $$
DECLARE grantee_name text;
BEGIN
    FOR grantee_name IN
        SELECT DISTINCT a.grantee::regrole::text
        FROM pg_proc p, aclexplode(p.proacl) a
        WHERE p.oid = 'norm.venue_name_on(text, date)'::regprocedure
          AND a.privilege_type = 'EXECUTE' AND a.grantee <> 0 AND a.grantee <> p.proowner
    LOOP
        EXECUTE format('GRANT EXECUTE ON FUNCTION norm.venue_name_periods(text[]) TO %s', grantee_name);
    END LOOP;
END $$;
