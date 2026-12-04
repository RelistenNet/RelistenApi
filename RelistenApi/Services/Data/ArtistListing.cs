using System.Data;
using System.Threading.Tasks;
using Dapper;
using Relisten.Api.Models;

namespace Relisten.Data;

public static class ArtistListing
{
    public const int ShowsToList = 20;
    public const int ShowsToListPromoted = 5;

    /// <summary>
    /// Lists a promoted or auto-created artist when its rebuilt show count crosses its threshold.
    /// Returns the threshold if it listed the artist. The caller holds the artist row lock.
    /// </summary>
    public static Task<int?> ApplyAutomaticListing(
        IDbConnection connection,
        IDbTransaction transaction,
        int artistId,
        int showCountBefore
    )
    {
        // A moderator can unlist an artist above the threshold. Only a new crossing lists it again.
        if (showCountBefore >= ShowsToList)
        {
            return Task.FromResult<int?>(null);
        }

        return connection.QuerySingleOrDefaultAsync<int?>(
            """
            WITH listing_policy AS (
                SELECT CASE
                    WHEN EXISTS (
                        SELECT 1 FROM norm.artist_label_decisions d
                        WHERE d.ended_at IS NULL AND d.promote
                          AND (d.artist_uuid = a.uuid OR EXISTS (
                              SELECT 1 FROM intake_labels l WHERE l.artist_id = a.id AND l.decision_uuid = d.uuid
                          ))
                    ) THEN @showsToListPromoted
                    WHEN NOT a.predates_long_tail AND a.featured = @autoCreated THEN @showsToList
                END AS threshold
                FROM artists a WHERE a.id = @artistId AND NOT a.listed
            )
            UPDATE artists a
            SET listed = true
            FROM listing_policy
            WHERE a.id = @artistId AND @showCountBefore < listing_policy.threshold
              AND (SELECT count(*) FROM shows s WHERE s.artist_id = a.id) >= listing_policy.threshold
            RETURNING listing_policy.threshold
            """,
            new
            {
                artistId,
                showCountBefore,
                autoCreated = (int)ArtistFeaturedFlags.AutoCreated,
                showsToList = ShowsToList,
                showsToListPromoted = ShowsToListPromoted,
            },
            transaction
        );
    }
}
