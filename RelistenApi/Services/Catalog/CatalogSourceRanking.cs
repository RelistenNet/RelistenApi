namespace Relisten.Catalog;

/// <summary>
/// The "best source first" order clients use to pick a show's default recording, mirrored
/// from relisten-web's <c>sortSources</c> (src/lib/sortSources.ts): complete recordings
/// before partial ones, then soundboards, then Charlie Miller (GD) / Peter Costello (JRAD)
/// transfers, then the higher etree ID, then the higher weighted rating. A recording under
/// <see cref="CompleteFraction"/> of the length of its show's longest is partial: a set, an
/// FM fragment or a partial upgrade, which otherwise led many shows (often as the newest
/// etree upload). relisten-mobile ranks favorited or downloaded sources first,
/// which is per-listener state the server cannot see, and skips the etree step.
/// </summary>
public static class CatalogSourceRanking
{
    /// <summary>The share of the show's longest recording below which a recording is partial.</summary>
    public const double CompleteFraction = 0.75;

    /// <summary>
    /// ORDER BY terms for a <c>sources</c> row aliased <paramref name="alias"/>. The etree ID
    /// is the last all-digit dot segment of the upstream identifier. Web compares a missing
    /// ID as equal to any ID, which is not a total order, so missing IDs rank last here.
    /// Like web, an unrated source counts as a zero rating. UUID makes the order total.
    /// </summary>
    public static string OrderBy(string alias) =>
        $"""
            COALESCE({alias}.duration,0) >= {CompleteFraction.ToString(
                System.Globalization.CultureInfo.InvariantCulture
            )} * COALESCE(
                (SELECT max(whole.duration) FROM sources whole WHERE whole.show_id={alias}.show_id),0) DESC,
            {alias}.is_soundboard DESC,
            concat({alias}.taper,{alias}.transferrer,{alias}.source) ~* '(charlie miller)|(peter costello)' DESC,
            (SELECT segment::numeric FROM unnest(string_to_array({alias}.upstream_identifier,'.'))
                 WITH ORDINALITY etree(segment,position)
             WHERE segment ~ '^[0-9]+$' ORDER BY position DESC LIMIT 1) DESC NULLS LAST,
            COALESCE({alias}.avg_rating_weighted,0) DESC,
            {alias}.uuid
            """;
}
