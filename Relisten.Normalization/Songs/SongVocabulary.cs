using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Npgsql;

namespace Relisten.Normalization.Songs;

/// One artist's canonical song names and aliases, independent of any
/// recordings or set lists. Both catalogue normalization and offline
/// recording reviews resolve merged songs to the same surviving ID.
public sealed record SongVocabulary(
    int ArtistId,
    string Name,
    string Slug,
    IReadOnlyList<CatalogueSong> Songs,
    IReadOnlyDictionary<string, SongId> Aliases,
    HashSet<string>? ExactOnlyAliases = null
)
{
    internal const string ReviewedAliasAuthor = "reviewed-song-aliases@1";

    public static async Task<SongVocabulary> LoadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? tx,
        Guid artistUuid
    )
    {
        var artist = await connection.QuerySingleAsync<(int Id, string Name, string Slug)>(
            "SELECT id, name, slug FROM artists WHERE uuid = @artistUuid",
            new { artistUuid },
            tx
        );

        var songs = await connection.QueryAsync<CatalogueSong>(
            """
            SELECT id, name, kind FROM norm.songs
            WHERE artist_uuid = @artistUuid AND merged_into IS NULL ORDER BY name, id
            """,
            new { artistUuid },
            tx
        );

        // An alias of a merged song names its survivor (readers follow merged_into).
        var aliases = await connection.QueryAsync<(string Normalized, SongId Song, bool ExactOnly)>(
            """
            WITH RECURSIVE survivor AS (
                SELECT id AS song, id, merged_into, 0 AS depth FROM norm.songs WHERE artist_uuid = @artistUuid
                UNION ALL
                SELECT s.song, m.id, m.merged_into, s.depth + 1
                FROM survivor s JOIN norm.songs m ON m.id = s.merged_into
                WHERE s.depth < 20
            )
            SELECT a.normalized, v.id, a.author_ref = @reviewed
            FROM norm.song_aliases a JOIN survivor v ON v.song = a.song_id AND v.merged_into IS NULL
            WHERE a.artist_uuid = @artistUuid ORDER BY a.normalized
            """,
            new { artistUuid, reviewed = ReviewedAliasAuthor },
            tx
        );

        return new(
            artist.Id,
            artist.Name,
            artist.Slug,
            songs.ToList(),
            aliases.ToDictionary(a => a.Normalized, a => a.Song),
            aliases.Where(a => a.ExactOnly).Select(a => a.Normalized).ToHashSet()
        );
    }
}
