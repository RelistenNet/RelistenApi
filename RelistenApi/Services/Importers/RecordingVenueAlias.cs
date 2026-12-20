using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Relisten.Normalization.Venues;

namespace Relisten.Import;

// Only exact, active catalogue names in the same town qualify. A retired
// name can still describe a historical recording, but a merged ID cannot win.
internal sealed record RecordingVenueAlias(
    string Key,
    string Canonical,
    string City,
    string? Region,
    string? Country
)
{
    public static async Task<IReadOnlyList<RecordingVenueAlias>> ReadAsync(
        IDbConnection connection,
        string? name
    )
    {
        if (VenueNormalizer.Key(name) is not { } key)
        {
            return [];
        }
        return (
            await connection.QueryAsync<RecordingVenueAlias>(
                """
                SELECT n.normalized AS key, v.id AS canonical, v.city, v.region, v.country
                FROM norm.venue_names n JOIN norm.venues v ON v.id=n.venue_id
                WHERE n.normalized=@key AND v.merged_into IS NULL AND v.city IS NOT NULL
                """,
                new { key }
            )
        ).AsList();
    }

    public static bool Confirms(
        IReadOnlyList<RecordingVenueAlias>? aliases,
        string key,
        Locality place,
        string canonical
    ) =>
        aliases != null
        && aliases
            .Where(a => a.Key == key && new Locality(a.City, a.Region, a.Country).Key == place.Key)
            .Select(a => a.Canonical)
            .Distinct()
            .SequenceEqual([canonical]);
}
