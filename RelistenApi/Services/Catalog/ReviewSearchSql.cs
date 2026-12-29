namespace Relisten.Catalog;

internal static class ReviewSearchSql
{
    // Must match the expression indexed by migration 22.
    private const string ReviewBody = "coalesce(r.title || ' — ', '') || r.review";

    // An excerpt starts this many characters before the match and is this long.
    private const int ExcerptLead = 80;
    private const int ExcerptLength = 300;

    private const string Reviews = $"""
        SELECT uuid, rating, source_id, {ReviewBody} AS body, length({ReviewBody}) AS body_length
        FROM source_reviews r
        """;

    private const string Rank = "r.rating DESC NULLS LAST, r.body_length DESC, r.uuid";

    private static string LeadingReviews(int size) =>
        $"""
            SELECT * FROM reviews r
            WHERE rating >= 10
            ORDER BY {Rank}
            LIMIT {size}
            """;

    internal static string Sample(int size) =>
        $"""
            WITH reviews AS NOT MATERIALIZED ({Reviews})
            SELECT sh.artist_id AS ArtistId, left(r.body, 16384) AS Body
            FROM ({LeadingReviews(size)}) r
            JOIN sources s ON s.id=r.source_id
            JOIN shows sh ON sh.id=s.show_id
            """;

    internal static string Page(CatalogReviewQuery query, int probeSize)
    {
        var filter =
            query.SongId != null ? "AND r.body ~* @pattern"
            : query.Text is not null ? "AND r.body ILIKE @literal ESCAPE '!'"
            : "";

        var page =
            probeSize > 0
                ? RankedPage(filter, probeSize)
                : MatchingReviews("reviews", filter) + " LIMIT @limit";

        return $"""
            WITH reviews AS NOT MATERIALIZED ({Reviews}),
            page AS MATERIALIZED (
                {page}
            ), excerpts AS (
                SELECT p.*,
                       CASE WHEN @pattern::text IS NOT NULL THEN regexp_instr(body,@pattern,1,1,0,'i')
                            WHEN @text::text IS NOT NULL THEN strpos(lower(body),lower(@text))
                            ELSE 1 END AS match_at
                FROM page p
            )
            SELECT r.uuid, r.show_uuid AS ShowUuid, s.uuid AS SourceUuid, a.slug AS ArtistSlug,
                   r.display_date AS DisplayDate, r.rating,
                   (CASE WHEN r.match_at>{ExcerptLead + 1} THEN '…' ELSE '' END) ||
                     substring(body,greatest(1,r.match_at-{ExcerptLead}),{ExcerptLength}) ||
                     (CASE WHEN body_length>=greatest(1,r.match_at-{ExcerptLead})+{ExcerptLength} THEN '…' ELSE '' END) AS Excerpt,
                   ARRAY(SELECT t.uuid FROM source_tracks t JOIN source_sets sets ON sets.id=t.source_set_id
                         WHERE t.source_id=s.id AND NOT t.is_orphaned AND (t.mp3_url IS NOT NULL OR t.flac_url IS NOT NULL)
                         ORDER BY sets.index,t.track_position,t.uuid LIMIT 100) AS TrackUuids
            FROM excerpts r JOIN sources s ON s.id=r.source_id JOIN artists a ON a.id=s.artist_id
            ORDER BY {Rank}
            """;
    }

    private static string RankedPage(string filter, int probeSize)
    {
        // The partial index from migration 45 starts at the top of the global
        // ordering. Filtering that prefix preserves an exact prefix of the
        // artist's matches, even when ratings or body lengths tie.
        var leading = $"({LeadingReviews(probeSize)})";

        // LIMIT 0 skips the full search entirely. Otherwise both reads use the
        // same snapshot and order, so skip exactly the matches already emitted.
        return $"""
            WITH first_matches AS MATERIALIZED (
                {MatchingReviews(leading, filter)}
                LIMIT @limit
            )
            SELECT * FROM first_matches
            UNION ALL
            (
                {MatchingReviews("reviews", filter)}
                LIMIT @limit - (SELECT count(*) FROM first_matches)
                OFFSET (SELECT count(*) FROM first_matches)
            )
            """;
    }

    private static string MatchingReviews(string reviews, string filter) =>
        $"""
            SELECT r.uuid, r.rating, r.source_id, sh.uuid AS show_uuid, sh.display_date, r.body, r.body_length
            FROM shows sh JOIN sources s ON s.show_id=sh.id
            JOIN {reviews} r ON r.source_id=s.id
            WHERE sh.artist_id=@artist AND (@showUuid::uuid IS NULL OR sh.uuid=@showUuid)
              AND (@years::int[] IS NULL OR extract(year from sh.date)::int=ANY(@years))
              {filter}
            ORDER BY {Rank}
            """;
}
