using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Migrations;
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

    [Test]
    public async Task ListingPassListsPopularAndPromotedArtists()
    {
        MigratedTestDatabase.RequireLocalDatabase();
        await using var database =
            await MigrationTestDatabase.CreateBeforeAsync<ArtistListingPass>();
        var connection = database.Connection;
        await connection.ExecuteAsync(
            """
            INSERT INTO artists (name, slug, updated_at, uuid, featured, predates_long_tail)
            SELECT slug, slug, now(), gen_random_uuid(), 2, predates
            FROM (VALUES ('listing-popular', true), ('listing-under', true), ('12-rods', true),
                         ('alice-donut', true), ('listing-no-plays', true),
                         ('listing-new', false)) artists_to_seed(slug, predates);

            INSERT INTO artist_popularity (uuid, plays_1y, generated_at,
                plays_30d, hours_30d, hot_score_30d, plays_7d, hours_7d, hot_score_7d,
                plays_48h, hours_48h, hot_score_48h, trend_ratio)
            SELECT a.uuid, p.plays, now(), 0, 0, 0, 0, 0, 0, 0, 0, 0, 0
            FROM artists a JOIN (VALUES ('listing-popular', 150), ('listing-under', 99),
                ('12-rods', 40), ('listing-new', 150)) p(slug, plays) USING (slug);
            """
        );

        database.ApplyMigration();

        var listed = await connection.QueryAsync<string>("SELECT slug FROM artists WHERE listed");
        listed.Should().BeEquivalentTo("listing-popular", "12-rods", "alice-donut");
    }
}
