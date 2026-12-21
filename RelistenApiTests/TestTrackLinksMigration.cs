using Dapper;
using FluentAssertions;
using Migrations;

namespace RelistenApiTests;

[TestFixture, NonParallelizable, Category("LocalIngestion")]
public sealed class TestTrackLinksMigration
{
    [Test]
    public async Task Backfill_recovers_legacy_names_without_reassigning_new_or_existing_links()
    {
        MigratedTestDatabase.RequireLocalDatabase();
        await using var database = await MigrationTestDatabase.CreateBeforeAsync<TrackLinks>();
        var connection = database.Connection;
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        await connection.ExecuteAsync(
            await File.ReadAllTextAsync(Path.Combine(fixtures, "v4", "catalog.sql"))
        );
        database.ApplyMigration();
        await connection.ExecuteAsync(
            """
            UPDATE source_tracks SET mp3_url='https://archive.org/download/synthetic-review-4/' || track_position || '.mp3'
            WHERE source_id=910004;
            INSERT INTO source_recording_metadata(source_uuid, fingerprint, result, applied)
            SELECT uuid,'fixture',
                '{"Titles":[{"Position":1,"File":"1.mp3","OriginalTitle":"Original tag"},
                            {"Position":3,"File":"old.mp3","OriginalTitle":"Wrong file"}]}'::jsonb,
                '{"TitleStamps":{"1":"one","2":"two","3":"three"}}'::jsonb
            FROM sources WHERE id=910004;
            UPDATE source_tracks SET short_id=DEFAULT WHERE id IN (910001, 910004);
            """
        );
        var initial = await connection.QuerySingleAsync<int>(
            "SELECT short_id FROM source_tracks WHERE id=910001"
        );

        var script = await File.ReadAllTextAsync(
            Path.Combine(fixtures, "backfill-track-links.sql")
        );
        async Task<(int Id, string? Title)[]> Backfill()
        {
            // The anonymous block commits each batch and must run outside a driver batch.
            var start = script.IndexOf("DO $$", StringComparison.Ordinal);
            var end = script.LastIndexOf("DROP TABLE", StringComparison.Ordinal);
            await connection.ExecuteAsync(script[..start]);
            await connection.ExecuteAsync(script[start..end]);
            await connection.ExecuteAsync(script[end..]);
            return (
                await connection.QueryAsync<(int, string?)>(
                    "SELECT short_id, upstream_title FROM source_tracks ORDER BY id"
                )
            ).ToArray();
        }
        var links = await Backfill();
        links.First().Id.Should().Be(initial);
        links.Select(row => row.Id).Should().OnlyHaveUniqueItems().And.OnlyContain(id => id > 0);
        links
            .Skip(3)
            .Take(3)
            .Select(row => row.Title)
            .Should()
            .Equal("Original tag", "2.mp3", null);
        (await Backfill()).Should().Equal(links);
    }
}
