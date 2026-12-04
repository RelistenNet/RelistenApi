using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Relisten;
using Relisten.Api.Models;
using Relisten.Data;

namespace RelistenApiTests.Services;

[TestFixture, NonParallelizable, Category("LocalIngestion")]
public sealed class TestArtistListing
{
    private CatalogRebuildService rebuild = null!;
    private NpgsqlConnection connection = null!;
    private string? previousPrimary;
    private string? previousReplica;

    [OneTimeSetUp]
    public async Task Start()
    {
        MigratedTestDatabase.RequireLocalDatabase();
        connection = await MigratedTestDatabase.OpenAsync();
        previousPrimary = DbService.ConnStr;
        previousReplica = DbService.ReadOnlyConnStr;
        var db = new DbService(
            LocalTestDatabase.DatabaseUrl,
            null,
            null,
            new HostingEnvironment { EnvironmentName = Environments.Production },
            NullLogger<DbService>.Instance
        );
        rebuild = new CatalogRebuildService(
            db,
            null!,
            null!,
            NullLogger<CatalogRebuildService>.Instance
        );
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        if (connection is not null)
        {
            await connection.DisposeAsync();
            DbService.ConnStr = previousPrimary!;
            DbService.ReadOnlyConnStr = previousReplica!;
        }
    }

    [Test]
    public async Task NewArtistIsListedAtTwentyShows()
    {
        var artist = await AddArtist();
        await AddRecordings(artist, 1, 19);
        await rebuild.RebuildShows(artist);
        (await ListingState(artist)).Should().Be((19, false));

        await AddRecordings(artist, 20, 20);
        await rebuild.RebuildShows(artist);

        (await ListingState(artist)).Should().Be((20, true));
    }

    [Test]
    public async Task ExistingArtistIsNeverListedByShowCount()
    {
        var artist = await AddArtist(predatesLongTail: true);
        await AddRecordings(artist, 1, 300);

        await rebuild.RebuildShows(artist);

        (await ListingState(artist)).Should().Be((300, false));
    }

    [Test]
    public async Task UnlistedArtistStaysUnlistedAboveTwenty()
    {
        var artist = await AddArtist();
        await AddRecordings(artist, 1, 25);
        await rebuild.RebuildShows(artist);
        await Unlist(artist);

        await AddRecordings(artist, 26, 26);
        await rebuild.RebuildShows(artist);

        (await ListingState(artist)).Should().Be((26, false));
    }

    [Test]
    public async Task ListingSurvivesARetryAfterCommit()
    {
        var artist = await AddArtist();
        await AddRecordings(artist, 1, 19);
        await rebuild.RebuildShows(artist);
        await AddRecordings(artist, 20, 20);

        // The derived-count refresh starts after the show transaction commits.
        await connection.ExecuteAsync(
            $"""
            CREATE FUNCTION fail_listing_fixture_refresh() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN RAISE EXCEPTION 'listing fixture: post-commit refresh failed'; END; $$;
            CREATE TRIGGER fail_listing_fixture_refresh BEFORE INSERT ON show_source_information
            FOR EACH ROW WHEN (NEW.artist_id = {artist.id}) EXECUTE FUNCTION fail_listing_fixture_refresh();
            """
        );
        (int Shows, bool Listed) committed;
        try
        {
            var rebuildAttempt = () => rebuild.RebuildShows(artist);
            var failure = await rebuildAttempt.Should().ThrowAsync<Exception>();
            failure
                .Which.InnerException.Should()
                .BeOfType<PostgresException>()
                .Which.MessageText.Should()
                .Contain("listing fixture: post-commit refresh failed");
            committed = await ListingState(artist);
        }
        finally
        {
            await connection.ExecuteAsync(
                """
                DROP TRIGGER fail_listing_fixture_refresh ON show_source_information;
                DROP FUNCTION fail_listing_fixture_refresh();
                """
            );
        }

        await rebuild.RebuildShows(artist);
        (await ListingState(artist)).Should().Be((20, true));
        committed.Should().Be((20, true));

        await Unlist(artist);
        await rebuild.RebuildShows(artist);
        (await ListingState(artist)).Should().Be((20, false));
    }

    private async Task<Artist> AddArtist(bool predatesLongTail = false)
    {
        var id = await connection.ExecuteScalarAsync<int>(
            """
            INSERT INTO artists (name, slug, uuid, updated_at, featured, predates_long_tail)
            VALUES ('Listing fixture', @slug, gen_random_uuid(), now(), 2, @predatesLongTail)
            RETURNING id
            """,
            new { slug = $"listing-{Guid.NewGuid():N}", predatesLongTail }
        );
        return new Artist { id = id, features = new Features() };
    }

    private Task AddRecordings(Artist artist, int firstDay, int lastDay) =>
        connection.ExecuteAsync(
            """
            WITH recordings AS (
                INSERT INTO sources (artist_id, upstream_identifier, display_date, uuid,
                    updated_at, is_soundboard, is_remaster, has_jamcharts)
                SELECT @id, date::text, date::text, gen_random_uuid(), now(), false, false, false
                FROM generate_series(@firstDay, @lastDay) n
                CROSS JOIN LATERAL (SELECT DATE '2000-01-01' + n AS date) dates
                RETURNING id, artist_id
            )
            INSERT INTO source_tracks (source_id, artist_id, uuid, track_position,
                title, slug, duration, mp3_url, updated_at)
            SELECT id, artist_id, gen_random_uuid(), 1, 'Track', 'track', 120,
                'https://example.test/audio/' || id, now()
            FROM recordings
            """,
            new
            {
                artist.id,
                firstDay,
                lastDay,
            }
        );

    private Task<(int Shows, bool Listed)> ListingState(Artist artist) =>
        connection.QuerySingleAsync<(int Shows, bool Listed)>(
            """
            SELECT (SELECT count(*)::int FROM shows WHERE artist_id = a.id), a.listed
            FROM artists a WHERE a.id = @id
            """,
            new { artist.id }
        );

    private Task Unlist(Artist artist) =>
        connection.ExecuteAsync(
            "UPDATE artists SET listed = false WHERE id = @id",
            new { artist.id }
        );
}
