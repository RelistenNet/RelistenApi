using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Relisten;
using Relisten.Api.Models;
using Relisten.Data;
using ArtistListingMigration = Migrations.ArtistListing;

namespace RelistenApiTests.Services;

[TestFixture, NonParallelizable, Category("LocalIngestion")]
public sealed class TestArtistListingMigration
{
    [Test]
    public async Task ExistingArtistsPredateTheLongTail()
    {
        MigratedTestDatabase.RequireLocalDatabase();
        await using var database =
            await MigrationTestDatabase.CreateBeforeAsync<ArtistListingMigration>();
        var connection = database.Connection;
        await connection.ExecuteAsync(
            """
            INSERT INTO artists (name, slug, updated_at, uuid)
            VALUES ('First', 'first', now(), gen_random_uuid()),
                   ('Second', 'second', now(), gen_random_uuid())
            """
        );

        database.ApplyMigration();

        var existing = await connection.QueryAsync<(bool PredatesLongTail, bool Listed)>(
            "SELECT predates_long_tail, listed FROM artists ORDER BY slug"
        );
        existing.Should().Equal((true, false), (true, false));

        var previousPrimary = DbService.ConnStr;
        var previousReplica = DbService.ReadOnlyConnStr;
        try
        {
            var db = new DbService(
                new UriBuilder(LocalTestDatabase.DatabaseUrl)
                {
                    Path = connection.Database,
                }.Uri.ToString(),
                null,
                null,
                Host.CreateApplicationBuilder().Environment,
                NullLogger<DbService>.Instance
            );
            var artist = await new ArtistService(db, null!).Save(
                new SlimArtistWithFeatures
                {
                    name = "Third",
                    slug = "third",
                    features = new(),
                }
            );

            var added = await connection.QuerySingleAsync<(bool PredatesLongTail, bool Listed)>(
                "SELECT predates_long_tail, listed FROM artists WHERE id = @id",
                new { artist.id }
            );
            added.Should().Be((false, false));
        }
        finally
        {
            DbService.ConnStr = previousPrimary;
            DbService.ReadOnlyConnStr = previousReplica;
        }
    }
}
