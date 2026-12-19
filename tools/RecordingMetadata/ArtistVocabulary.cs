using System.Data;
using System.Text.Json;
using Dapper;
using Npgsql;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;
using Relisten.Persistence;

namespace Relisten.RecordingMetadata;

internal static class ArtistVocabulary
{
    public static async Task ExportAsync(CancellationToken cancellation)
    {
        if (Environment.GetEnvironmentVariable("DATABASE_URL") is not { Length: > 0 } url)
        {
            throw new ArgumentException("Set DATABASE_URL to export the artist vocabulary.");
        }

        await using var connection = new NpgsqlConnection(PostgresConnectionString.Normalize(url));
        await connection.OpenAsync(cancellation);
        await using var tx = await connection.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellation
        );
        await connection.ExecuteAsync("SET TRANSACTION READ ONLY", transaction: tx);
        var artists = await connection.QueryAsync<Guid>(
            """
            SELECT a.uuid FROM artists a
            WHERE EXISTS (SELECT FROM norm.songs s WHERE s.artist_uuid = a.uuid)
            ORDER BY a.id
            """,
            transaction: tx
        );
        foreach (var artist in artists)
        {
            cancellation.ThrowIfCancellationRequested();
            var names = await SongVocabulary.LoadAsync(connection, tx, artist);
            Console.WriteLine(JsonSerializer.Serialize(names, Program.Json));
        }

        await tx.CommitAsync(cancellation);
    }
}
