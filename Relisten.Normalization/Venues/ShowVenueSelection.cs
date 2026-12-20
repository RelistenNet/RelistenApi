using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Npgsql;

namespace Relisten.Normalization.Venues;

public static class ShowVenueSelection
{
    public static string Sql { get; } = NormalizationSql.Read("ShowVenues.sql");

    // Rebuild runs before venue matching. A new mapping can unite two spellings
    // and change the majority. Settle that vote before deriving norm.show_venues.
    internal static async Task RefreshAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        IReadOnlyCollection<Guid>? artists
    )
    {
        var venueArtists = (
            await connection.QueryAsync<int>(
                """
                SELECT a.id FROM artists a JOIN features f ON f.artist_id=a.id
                WHERE f.norm_venues AND (@all OR a.uuid=ANY(@artists))
                """,
                new { all = artists == null, artists = artists?.ToArray() ?? [] },
                tx
            )
        ).ToArray();
        if (venueArtists.Length == 0)
        {
            return;
        }

        await connection.ExecuteAsync(
            $"""
            WITH picked AS ({Sql})
            UPDATE shows h SET venue_id=p.venue_id, updated_at=greatest(h.updated_at, statement_timestamp())
            FROM picked p WHERE h.artist_id=p.artist_id AND h.display_date=p.display_date
              AND h.venue_id IS DISTINCT FROM p.venue_id
            """,
            new { venueArtists },
            tx
        );
    }
}
