using System.Data;
using System.Threading.Tasks;
using Dapper;
using Relisten.Api.Models;

namespace Relisten.Data;

public static class ArtistListing
{
    public const int ShowsToList = 20;

    /// <summary>
    /// Lists a new auto-created artist when the rebuild takes it from fewer than
    /// twenty shows to twenty or more. The caller holds the artist row lock.
    /// </summary>
    public static async Task<bool> ApplyAutomaticListing(
        IDbConnection connection,
        IDbTransaction transaction,
        int artistId,
        int showCountBefore
    )
    {
        // A moderator can unlist an artist above the threshold. Only a new crossing lists it again.
        if (showCountBefore >= ShowsToList)
        {
            return false;
        }

        var changed = await connection.ExecuteAsync(
            """
            UPDATE artists a
            SET listed = true
            WHERE a.id = @artistId
              AND NOT a.predates_long_tail
              AND NOT a.listed
              AND a.featured = @autoCreated
              AND (SELECT count(*) FROM shows s WHERE s.artist_id = a.id) >= @showsToList
            """,
            new
            {
                artistId,
                autoCreated = (int)ArtistFeaturedFlags.AutoCreated,
                showsToList = ShowsToList,
            },
            transaction
        );
        return changed != 0;
    }
}
