using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Relisten.Accounts.Contracts.Playlists;
using Relisten.Identifiers;
using RelistenUserService.Persistence;

namespace RelistenUserService.Playlists;

/// <summary>
/// Reads the catalog facts <see cref="PlaylistCatalogIndex"/> keeps for owned playlists, so
/// owner summaries show the same duration and artists as the public listing.
/// </summary>
/// <remarks>
/// The facts are read from the playlist row at request time. They are not stored in
/// library change envelopes, which older servers read strictly during a rollout, so the
/// change feed adds them as it reads each summary.
/// <para>
/// Facts change with a revision, and every revision writes a library summary change, so a
/// synced client normally receives new facts with that change. The exception is
/// <see cref="PlaylistCatalogIndexSweep"/>: it rebuilds lagging facts (rows from before the
/// index, or edited by an older build mid-rollout) without a revision or library change, so
/// a synced client sees the rebuilt values only at the playlist's next summary change or
/// its next snapshot.
/// </para>
/// </remarks>
internal sealed record PlaylistCatalogFacts(int DurationSeconds, IReadOnlyList<string> ArtistIds)
{
    /// <summary>
    /// The artist UUIDs of the row aliased <c>playlist</c>, most tracks first; the UUID
    /// breaks ties so the order is stable. Owner summaries and the public listing share it.
    /// </summary>
    internal const string ArtistUuidsSql = """
        ARRAY(
            SELECT artist.artist_uuid FROM user_data.playlist_artists AS artist
            WHERE artist.playlist_id = playlist.id
            ORDER BY artist.track_count DESC, artist.artist_uuid
        )
        """;

    public static async Task<Dictionary<string, PlaylistCatalogFacts>> ReadAsync(
        AccountsDbContext database,
        IEnumerable<PlaylistId> playlists,
        CancellationToken ct
    )
    {
        var ids = playlists.Select(id => id.Value).Distinct().ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        // One statement for the whole set, whatever its size.
        var rows = await database
            .Database.SqlQueryRaw<FactsRow>(
                $"""
                SELECT playlist.id AS "PlaylistId",
                       playlist.catalog_duration_seconds AS "DurationSeconds",
                       {ArtistUuidsSql} AS "ArtistUuids"
                FROM user_data.playlists AS playlist
                WHERE playlist.id = ANY(@ids)
                """,
                new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = ids }
            )
            .ToArrayAsync(ct);

        return rows.ToDictionary(
            row => row.PlaylistId,
            row => new PlaylistCatalogFacts(
                row.DurationSeconds,
                row.ArtistUuids.Select(uuid => new ArtistId(uuid).ToString()).ToArray()
            )
        );
    }

    /// <summary>
    /// Adds the facts to a summary. The API never deletes playlist rows, but an account purge
    /// does; a summary without a row keeps the empty defaults rather than failing the read.
    /// </summary>
    public static PlaylistSummary Apply(
        PlaylistSummary summary,
        IReadOnlyDictionary<string, PlaylistCatalogFacts> facts
    ) =>
        facts.TryGetValue(summary.PlaylistId.Value, out var found)
            ? summary with
            {
                DurationSeconds = found.DurationSeconds,
                ArtistIds = found.ArtistIds,
            }
            : summary;

    private sealed class FactsRow
    {
        public string PlaylistId { get; init; } = "";
        public int DurationSeconds { get; init; }
        public Guid[] ArtistUuids { get; init; } = [];
    }
}
