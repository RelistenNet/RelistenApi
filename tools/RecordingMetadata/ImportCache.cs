using System.IO.Compression;
using System.Text.Json;
using Dapper;
using Npgsql;
using Relisten.Persistence;

namespace Relisten.RecordingMetadata;

/// Seed a trusted offline extraction before the first refresh. Publication receipts,
/// retry history and database identifiers belong to the destination catalog.
internal static class ImportCache
{
    private sealed record Entry(
        string Artist,
        string Provider,
        string Identifier,
        string? Fingerprint,
        JsonElement? Result,
        string? RequestKey,
        string? Reply
    )
    {
        public void Validate()
        {
            if (
                string.IsNullOrWhiteSpace(Artist)
                || string.IsNullOrWhiteSpace(Identifier)
                || Provider is not ("archive.org" or "phish.in")
                || (Fingerprint == null) != (Result == null)
                || (RequestKey == null) != (Reply == null)
                || (Reply == null && Result == null)
                || (Fingerprint != null && !IsKey(Fingerprint))
                || (RequestKey != null && !IsKey(RequestKey))
            )
            {
                throw new InvalidDataException($"Invalid cache entry for {Artist}/{Identifier}.");
            }

            if (Result is { } result && !CompleteProposal(result))
            {
                throw new InvalidDataException($"Incomplete proposal for {Artist}/{Identifier}.");
            }
        }

        // The worker consumes these collections without null checks. Fail
        // the transfer here rather than leaving a broken proposal on every retry.
        private static bool CompleteProposal(JsonElement result)
        {
            var recording = result.GetProperty("Recording");
            return result.GetProperty("Complete").GetBoolean()
                && !result.GetProperty("RetryModel").GetBoolean()
                && result.GetProperty("Titles").ValueKind == JsonValueKind.Array
                && result.GetProperty("Sets").ValueKind == JsonValueKind.Array
                && result.GetProperty("Setlist").ValueKind == JsonValueKind.Array
                && result.GetProperty("Review").ValueKind == JsonValueKind.Array
                && recording.GetProperty("Credits").ValueKind == JsonValueKind.Array
                && recording.GetProperty("Issues").ValueKind == JsonValueKind.Array
                && recording.GetProperty("Evidence").ValueKind == JsonValueKind.Object;
        }

        private static bool IsKey(string value) =>
            value.Length == 64 && value.All(char.IsAsciiHexDigit);
    }

    public static async Task RunAsync(string path, CancellationToken token)
    {
        var url =
            Environment.GetEnvironmentVariable("DATABASE_URL")
            ?? throw new ArgumentException("Set DATABASE_URL.");
        await using var db = new NpgsqlConnection(PostgresConnectionString.Normalize(url));
        await db.OpenAsync(token);
        await using var stream = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        using var input = new StreamReader(stream);

        await LoadAsync(db, input, token);
    }

    private static async Task<
        Dictionary<(string Artist, string Provider, string Identifier), Guid>
    > DestinationsAsync(NpgsqlConnection db, CancellationToken token)
    {
        var sources = await db.QueryAsync<(
            string Artist,
            string Provider,
            string Identifier,
            Guid Uuid
        )>(
            new CommandDefinition(
                """
                SELECT a.slug, u.name, s.upstream_identifier, s.uuid
                FROM sources s JOIN artists a ON a.id = s.artist_id
                JOIN links l ON l.source_id = s.id AND l.for_source
                JOIN upstream_sources u ON u.id = l.upstream_source_id
                WHERE u.name IN ('archive.org','phish.in')
                """,
                cancellationToken: token
            )
        );
        return sources.ToDictionary(s => (s.Artist, s.Provider, s.Identifier), s => s.Uuid);
    }

    internal static async Task LoadAsync(
        NpgsqlConnection db,
        TextReader input,
        CancellationToken token
    )
    {
        var destination = await DestinationsAsync(db, token);
        var batch = new List<(Guid Id, Entry Row)>();
        int read = 0,
            matched = 0,
            written = 0;
        while (await input.ReadLineAsync(token) is { } line)
        {
            var entry =
                JsonSerializer.Deserialize<Entry>(line)
                ?? throw new InvalidDataException($"Missing cache entry on line {read + 1}.");
            read++;
            entry.Validate();
            if (
                !destination.TryGetValue(
                    (entry.Artist, entry.Provider, entry.Identifier),
                    out var id
                )
            )
            {
                continue;
            }

            matched++;
            batch.Add((id, entry));
            if (batch.Count == 500)
            {
                written += await WriteAsync(db, batch, token);
                batch.Clear();
            }
        }

        if (batch.Count > 0)
        {
            written += await WriteAsync(db, batch, token);
        }
        Console.WriteLine(
            $"Read {read}, matched {matched} of {destination.Count} destination recordings, seeded {written}, preserved {matched - written} existing entries."
        );
    }

    // Commit one batch at a time. A restart fills gaps, including a reply-only
    // row if the answer also matches. One request can produce different answers.
    private static Task<int> WriteAsync(
        NpgsqlConnection db,
        List<(Guid Id, Entry Row)> batch,
        CancellationToken token
    ) =>
        db.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO source_recording_metadata AS m (source_uuid,fingerprint,result,request_key,reply)
                SELECT id, fingerprint, result::jsonb, request_key, reply
                FROM unnest(@ids::uuid[],@fingerprints::text[],@results::text[],@keys::text[],@replies::text[])
                    AS batch(id,fingerprint,result,request_key,reply)
                ON CONFLICT (source_uuid) DO UPDATE
                SET fingerprint=excluded.fingerprint, result=excluded.result,
                    request_key=excluded.request_key, reply=excluded.reply
                WHERE m.result IS NULL AND m.applied IS NULL AND m.failure IS NULL
                  AND (m.request_key IS NULL OR
                       (m.request_key=excluded.request_key AND m.reply=excluded.reply AND excluded.result IS NOT NULL))
                """,
                new
                {
                    ids = batch.Select(x => x.Id).ToArray(),
                    fingerprints = batch.Select(x => x.Row.Fingerprint).ToArray(),
                    results = batch.Select(x => x.Row.Result?.GetRawText()).ToArray(),
                    keys = batch.Select(x => x.Row.RequestKey).ToArray(),
                    replies = batch.Select(x => x.Row.Reply).ToArray(),
                },
                cancellationToken: token
            )
        );
}
