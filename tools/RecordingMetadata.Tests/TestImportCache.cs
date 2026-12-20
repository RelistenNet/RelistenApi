using System.Text.Json;
using Dapper;
using FluentAssertions;
using Npgsql;

namespace Relisten.RecordingMetadata.Tests;

[TestFixture]
public class TestImportCache
{
    [Test]
    public async Task RestartFillsOnlyMissingResultsForTheSameRecordingAndReply()
    {
        if (Environment.GetEnvironmentVariable("RELISTEN_LOCAL_INGESTION_TESTS") != "1")
        {
            Assert.Ignore("Requires local PostgreSQL.");
        }

        await using var db = new NpgsqlConnection(
            "Host=127.0.0.1;Port=15432;Database=postgres;Username=relisten;Password=local_dev_password;Search Path=pg_temp"
        );
        await db.OpenAsync();
        await db.ExecuteAsync(
            """
            CREATE TEMP TABLE artists AS SELECT 1 AS id, 'artist' AS slug;
            CREATE TEMP TABLE upstream_sources AS SELECT 1 AS id, 'archive.org' AS name;
            CREATE TEMP TABLE sources AS SELECT id, gen_random_uuid() AS uuid, 1 AS artist_id,
              id::text AS upstream_identifier FROM generate_series(1,3) id;
            CREATE TEMP TABLE links AS SELECT id AS source_id, 1 AS upstream_source_id, true AS for_source FROM sources;
            CREATE TEMP TABLE source_recording_metadata (
              source_uuid uuid PRIMARY KEY, fingerprint text, result jsonb, request_key text,
              reply text, applied jsonb, failure text
            );
            INSERT INTO source_recording_metadata(source_uuid, request_key, reply)
              SELECT uuid, repeat('a',64), CASE id WHEN 1 THEN 'original' ELSE 'other answer' END
              FROM sources WHERE id IN (1,2);
            """
        );

        string Row(string id, string reply, string provider = "archive.org") =>
            JsonSerializer.Serialize(
                new
                {
                    Artist = "artist",
                    Provider = provider,
                    Identifier = id,
                    RequestKey = new string('a', 64),
                    Reply = reply,
                    Fingerprint = new string('b', 64),
                    Result = new
                    {
                        Complete = true,
                        RetryModel = false,
                        Recording = new
                        {
                            Credits = Array.Empty<string>(),
                            Issues = Array.Empty<string>(),
                            Evidence = new { },
                        },
                        Titles = Array.Empty<string>(),
                        Sets = Array.Empty<string>(),
                        Setlist = Array.Empty<string>(),
                        Review = Array.Empty<string>(),
                    },
                }
            );

        var file = string.Join(
            '\n',
            Row("1", "original"),
            Row("2", "original"),
            Row("3", "wrong provider", "phish.in")
        );
        await ImportCache.LoadAsync(db, new StringReader(file), CancellationToken.None);
        var seeded = await db.QueryAsync<(string Reply, bool HasResult)>(
            "SELECT reply,result IS NOT NULL FROM source_recording_metadata ORDER BY reply"
        );
        seeded.Should().BeEquivalentTo(new[] { ("original", true), ("other answer", false) });

        await ImportCache.LoadAsync(
            db,
            new StringReader(Row("1", "replacement") + "\n" + Row("3", "new")),
            CancellationToken.None
        );
        var replies = await db.QueryAsync<string>("SELECT reply FROM source_recording_metadata");
        replies.Should().BeEquivalentTo("original", "other answer", "new");
    }
}
