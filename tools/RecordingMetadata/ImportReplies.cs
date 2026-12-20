using System.Text.Json;
using Dapper;
using Npgsql;
using Relisten.Normalization.Songs;
using Relisten.Persistence;

namespace Relisten.RecordingMetadata;

// A reply is only a candidate until ingestion reproduces its exact request key.
// Never publish, overwrite a newer reply, or carry source UUIDs between catalogs.
internal static class ImportReplies
{
    private sealed record Entry(string Identifier, string? Key, string? RequestKey);

    public static async Task RunAsync(
        string provider,
        string directory,
        string[] manifests,
        CancellationToken token
    )
    {
        if (provider is not ("archive.org" or "phish.in") || manifests.Length == 0)
        {
            throw new ArgumentException(
                "Expected archive.org or phish.in and at least one backfill or preview manifest."
            );
        }
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var manifest in manifests)
        {
            foreach (var line in File.ReadLines(manifest))
            {
                var row = JsonSerializer.Deserialize<Entry>(line, Program.Json)!;
                if ((row.Key ?? row.RequestKey) is not { } key)
                {
                    continue;
                }
                if (key.Length != 64 || !key.All(char.IsAsciiHexDigit))
                {
                    throw new InvalidDataException("Invalid request key.");
                }
                keys[row.Identifier] = key;
            }
        }

        var url =
            Environment.GetEnvironmentVariable("DATABASE_URL")
            ?? throw new ArgumentException("Set DATABASE_URL.");
        await using var connection = new NpgsqlConnection(PostgresConnectionString.Normalize(url));
        await connection.OpenAsync(token);
        var sources = await connection.QueryAsync<(Guid Id, string Identifier, string? Key)>(
            new CommandDefinition(
                """
                SELECT s.uuid,s.upstream_identifier,m.request_key FROM sources s
                LEFT JOIN source_recording_metadata m ON m.source_uuid=s.uuid
                WHERE EXISTS (SELECT FROM links l JOIN upstream_sources u ON u.id=l.upstream_source_id
                              WHERE l.source_id=s.id AND u.name=@provider)
                """,
                new { provider },
                cancellationToken: token
            )
        );
        using var cache = new DiskCache(directory);
        int written = 0,
            matched = 0,
            missing = 0;
        foreach (
            var batch in sources
                .Where(s => s.Key == null && keys.ContainsKey(s.Identifier))
                .Chunk(500)
        )
        {
            var ids = new List<Guid>();
            var requests = new List<string>();
            var replies = new List<string>();
            foreach (var source in batch)
            {
                var key = keys[source.Identifier];
                var bytes = await cache.TryReadAsync(
                    "replies",
                    key + ".json",
                    4 * 1024 * 1024,
                    token
                );
                if (bytes == null)
                {
                    missing++;
                    continue;
                }
                var reply = JsonSerializer.Deserialize<ModelReply>(bytes);
                if (reply?.Json == null)
                {
                    throw new InvalidDataException($"Empty response for {key}");
                }
                ids.Add(source.Id);
                requests.Add(key);
                replies.Add(reply.Json);
            }
            matched += ids.Count;
            written += await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO source_recording_metadata AS m(source_uuid,request_key,reply)
                    SELECT * FROM unnest(@ids::uuid[],@requests::text[],@replies::text[])
                    ON CONFLICT(source_uuid) DO UPDATE SET request_key=excluded.request_key,reply=excluded.reply
                    WHERE m.request_key IS NULL
                    """,
                    new
                    {
                        ids = ids.ToArray(),
                        requests = requests.ToArray(),
                        replies = replies.ToArray(),
                    },
                    cancellationToken: token
                )
            );
        }
        var prior = sources.Count(s =>
            s.Key != null && keys.GetValueOrDefault(s.Identifier) == s.Key
        );
        Console.WriteLine(
            $"{provider} sources {sources.Count()}, mapped {sources.Count(s => keys.ContainsKey(s.Identifier))}, already matched {prior}, read {matched}, missing files {missing}, written {written}"
        );
    }
}
