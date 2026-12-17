using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Relisten;
using Relisten.Api.Models;
using Relisten.Data;
using Relisten.Normalization;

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
    public async Task PromotedNewArtistIsListedAtFiveShows()
    {
        var promoted = await AddArtist();
        var ordinary = await AddArtist();
        await Promote(promoted, newArtist: true);
        await AddRecordings(promoted, 1, 4);
        await rebuild.RebuildShows(promoted);
        (await ListingState(promoted)).Should().Be((4, false));

        await AddRecordings(promoted, 5, 5);
        await AddRecordings(ordinary, 1, 5);
        await rebuild.RebuildShows(promoted);
        await rebuild.RebuildShows(ordinary);

        (await ListingState(promoted)).Should().Be((5, true));
        (await ListingState(ordinary)).Should().Be((5, false));

        await AddRecordings(promoted, 6, 6);
        await rebuild.RebuildShows(promoted);
        await Unlist(promoted);
        await AddRecordings(promoted, 7, 7);
        await rebuild.RebuildShows(promoted);
        (await ListingState(promoted)).Should().Be((7, false));
    }

    [TestCase(ArtistFeaturedFlags.AutoCreated)]
    [TestCase(ArtistFeaturedFlags.None)]
    public async Task PromotedExistingArtistIsListedAtFiveShows(ArtistFeaturedFlags featured)
    {
        var artist = await AddArtist(predatesLongTail: true, featured: featured);
        await Promote(artist, newArtist: false);
        await AddRecordings(artist, 1, 5);

        await rebuild.RebuildShows(artist);

        (await ListingState(artist)).Should().Be((5, true));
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

    private async Task<Artist> AddArtist(
        bool predatesLongTail = false,
        ArtistFeaturedFlags featured = ArtistFeaturedFlags.AutoCreated
    )
    {
        var id = await connection.ExecuteScalarAsync<int>(
            """
            INSERT INTO artists (name, slug, uuid, updated_at, featured, predates_long_tail)
            VALUES ('Listing fixture', @slug, gen_random_uuid(), now(), @featured, @predatesLongTail)
            RETURNING id
            """,
            new
            {
                slug = $"listing-{Guid.NewGuid():N}",
                predatesLongTail,
                featured = (int)featured,
            }
        );
        return new Artist { id = id, features = new Features() };
    }

    private async Task Promote(Artist artist, bool newArtist)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        var run = await NormStore.BeginAsync(
            connection,
            transaction,
            AuthorTypes.Moderator,
            "listing-reviewer"
        );
        var label = $"listing fixture {artist.id}";
        await run.WriteReviewItemsAsync([
            new(
                null,
                label,
                Key: label,
                Subject: ReviewSubjects.Artist,
                Question: ReviewQuestions.Label
            ),
        ]);
        var decision = await connection.QuerySingleAsync<Guid>(
            """
            INSERT INTO norm.artist_label_decisions
                (uuid, review_item_uuid, normalized_label, label, action,
                 artist_uuid, new_artist_name, promote, run_uuid, author_type, author_ref)
            SELECT gen_random_uuid(), item.uuid, @label, @label,
                   CASE WHEN @newArtist THEN 'new_artist' ELSE 'artist' END,
                   CASE WHEN NOT @newArtist THEN a.uuid END, CASE WHEN @newArtist THEN a.name END,
                   true, @run, @authorType, @authorRef
            FROM norm.review_items item CROSS JOIN artists a
            WHERE item.subject = 'artist' AND item.key = @label AND a.id = @id
            RETURNING uuid
            """,
            new
            {
                artist.id,
                label,
                newArtist,
                run.Run,
                run.AuthorType,
                run.AuthorRef,
            },
            transaction
        );
        if (newArtist)
        {
            await connection.ExecuteAsync(
                "INSERT INTO intake_labels(normalized_label, artist_id, decision_uuid, creators) VALUES (@label, @id, @decision, ARRAY[@label])",
                new
                {
                    artist.id,
                    label,
                    decision,
                },
                transaction
            );
        }
        await run.FinishAsync();
        await transaction.CommitAsync();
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
