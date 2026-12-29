using System.Text.Json;
using Dapper;
using FluentAssertions;
using Npgsql;
using Relisten.Ingestion.Intake;
using Relisten.Normalization;
using Relisten.Vendor.ArchiveOrg;

namespace RelistenApiTests.Ingestion.Intake;

[TestFixture]
[Category("LocalIngestion")]
public class TestIntakeScan
{
    private NpgsqlConnection db = null!;
    private NpgsqlTransaction tx = null!;

    [SetUp]
    public async Task Open()
    {
        MigratedTestDatabase.RequireLocalDatabase();
        db = await MigratedTestDatabase.OpenAsync();
        tx = await db.BeginTransactionAsync();
    }

    [TearDown]
    public async Task Close()
    {
        if (db != null)
        {
            await tx.DisposeAsync();
            await db.DisposeAsync();
        }
    }

    [Test]
    public async Task ScanReconcilesEveryArchiveCopyWithoutChangingOtherProvidersOrCollections()
    {
        var artists = new[]
        {
            await AddArtist("One"),
            await AddArtist("Two"),
            await AddArtist("Three"),
        };
        await db.ExecuteAsync(
            """
            INSERT INTO upstream_sources(id,name) VALUES (1,'archive.org'), (2,'phish.in') ON CONFLICT DO NOTHING;
            WITH added AS (
                INSERT INTO sources(artist_id,uuid,upstream_identifier,display_date,updated_at,
                                    is_soundboard,is_remaster,has_jamcharts,upstream_collections)
                SELECT owner_id,gen_random_uuid(),item,'2000-01-01',now(),false,false,false,ARRAY['Mekons','taperssection']
                FROM unnest(@artists) AS a(owner_id) CROSS JOIN (VALUES ('shared'), ('removed')) AS items(item)
                WHERE item='shared' OR owner_id=(@artists)[1]
                RETURNING id,artist_id
            )
            INSERT INTO links(source_id,upstream_source_id,url,label,for_source,for_ratings,for_reviews)
            SELECT id,CASE WHEN artist_id=(@artists)[3] THEN 2 ELSE 1 END,
                   'https://example.invalid','fixture',true,false,false FROM added
            """,
            new { artists },
            tx
        );

        var added = Tape("shared", "Other Performer", collection: "aadamjacobs");
        var shared = Tape("shared", "Other Performer", collection: "NYCTaper");
        await Scan(added, shared);
        await Scan(added, shared);

        var tags = await db.QueryAsync<string>(
            "SELECT array_to_string(upstream_collections,',') FROM sources WHERE artist_id=ANY(@artists) ORDER BY upstream_identifier DESC,artist_id",
            new { artists },
            tx
        );
        tags.Should()
            .Equal(
                "Mekons,NYCTaper,aadamjacobs",
                "Mekons,NYCTaper,aadamjacobs",
                "Mekons,taperssection",
                "Mekons"
            );
    }

    [Test]
    public async Task UndecidedLabelsBecomeOneReviewItemEach()
    {
        var result = await Scan(
            Tape("third", "Tyler Childers", 3),
            Tape("third", "Tyler Childers", 3, collection: "NYCTaper"),
            Tape("first", "The Tyler Childers", 1),
            Tape("second", "tyler childers.", 2),
            Tape("fourth", "The Food Stamps"),
            Tape("fifth", "Food Stamps")
        );
        var reviews = await Reviews();

        result.Listed.Should().Be(5);
        result.Waiting.Should().Be(5);
        result.Labels.Should().Be(2);
        reviews["tyler childers"].Shows.Should().Be(3);
        reviews["food stamps"].Shows.Should().Be(2);
        using var evidence = JsonDocument.Parse(reviews["tyler childers"].Refs);
        var items = evidence.RootElement.GetProperty("items").EnumerateArray().ToArray();
        items
            .Select(item => item.GetProperty("identifier").GetString())
            .Should()
            .Equal("first", "second", "third");
        items
            .SelectMany(item => item.EnumerateObject().Select(field => field.Name))
            .Should()
            .NotContain("uploader");
    }

    [TestCase("taperssection", TestName = "DecidedLabelOpensNothingAndRecordsItsCreator")]
    [TestCase("aadamjacobs", TestName = "LabelDecisionCoversTheOtherCollection")]
    public async Task ActiveDecisionCoversAnIncomingTape(string collection)
    {
        await Scan(Tape("original", "Tyler Childers"));
        var artist = await AddArtist("Tyler Childers");
        var run = await Moderator();
        var review = (await Reviews())["tyler childers"];
        await run.AnswerReviewItemAsync(review.Uuid, new() { ["action"] = "artist" });
        await db.ExecuteAsync(
            """
            WITH decision AS (
                INSERT INTO norm.artist_label_decisions
                    (uuid, review_item_uuid, normalized_label, label, action, artist_uuid, run_uuid, author_type, author_ref)
                SELECT @decision, @review, 'tyler childers', 'Tyler Childers', 'artist', a.uuid, @run, @authorType, @authorRef
                FROM artists a WHERE id = @artist
                RETURNING uuid
            )
            INSERT INTO intake_labels(normalized_label, artist_id, decision_uuid, creators)
            SELECT 'tyler childers', @artist, uuid, ARRAY['Tyler Childers'] FROM decision
            """,
            new
            {
                decision = Guid.NewGuid(),
                review = review.Uuid,
                artist,
                run.Run,
                run.AuthorType,
                run.AuthorRef,
            },
            tx
        );
        var result = await Scan(Tape("new-item", "The Tyler Childers", collection: collection));

        result.Waiting.Should().Be(0);
        (await Reviews())["tyler childers"].Open.Should().BeFalse();
        (
            await db.QuerySingleAsync<string[]>(
                "SELECT creators FROM intake_labels WHERE normalized_label = 'tyler childers'",
                transaction: tx
            )
        )
            .Should()
            .BeEquivalentTo("Tyler Childers", "The Tyler Childers");
    }

    [Test]
    public async Task ArchiveArtistLabelIsSkipped()
    {
        var artist = await AddArtist("The Grateful Dead");
        await db.ExecuteAsync(
            """
            INSERT INTO upstream_sources(id, name) VALUES (1, 'archive.org') ON CONFLICT DO NOTHING;
            INSERT INTO artists_upstream_sources(artist_id, upstream_source_id, upstream_identifier)
            VALUES (@artist, 1, 'GratefulDead')
            """,
            new { artist },
            tx
        );

        (await Scan(Tape("live-set", "Grateful Dead."))).Waiting.Should().Be(0);
        (await Reviews()).Should().NotContainKey("grateful dead");
    }

    [Test]
    public async Task ImportedTapeIsSkipped()
    {
        var artist = await AddArtist("Other Performer");
        await db.ExecuteAsync(
            """
            INSERT INTO sources(artist_id, uuid, upstream_identifier, display_date, updated_at,
                                is_soundboard, is_remaster, has_jamcharts)
            VALUES (@artist, @uuid, 'already-imported', '2000-01-01', now(), false, false, false)
            """,
            new { artist, uuid = Guid.NewGuid() },
            tx
        );

        (await Scan(Tape("already-imported", "Unreviewed"))).Waiting.Should().Be(0);
        (await Reviews()).Should().NotContainKey("unreviewed");
    }

    [Test]
    public async Task DismissedLabelStaysDismissed()
    {
        await Scan(Tape("1", "Various"), Tape("2", "Various"));
        var before = (await Reviews())["various"];
        await (await Moderator()).AnswerReviewItemAsync(
            before.Uuid,
            new() { ["action"] = "dismiss" }
        );

        await Scan(Enumerable.Range(1, 5).Select(n => Tape(n.ToString(), "Various")).ToArray());

        var after = (await Reviews())["various"];
        after.Uuid.Should().Be(before.Uuid);
        after.Open.Should().BeFalse();
        after.Resolution.Should().Be("dismiss");
        after.Shows.Should().Be(2);
    }

    [Test]
    public async Task ModeratorReopenedItemIsLeftAlone()
    {
        await Scan(Tape("1", "Various"));
        var before = (await Reviews())["various"];
        var run = await Moderator();
        await run.AnswerReviewItemAsync(before.Uuid, new() { ["action"] = "dismiss" });
        await db.ExecuteAsync(
            """
            UPDATE norm.review_items SET resolved_at = NULL, resolved_by = NULL, resolution = NULL, answer = NULL
            WHERE uuid = @uuid
            """,
            new { uuid = before.Uuid },
            tx
        );

        var result = await Scan(Tape("2", "Various"), Tape("3", "Various"));

        result.SkippedModeratorOwned.Should().Be(1);
        var after = (await Reviews())["various"];
        after.Open.Should().BeTrue();
        after.Refs.Should().Be(before.Refs);
        after.Shows.Should().Be(1);
    }

    [Test]
    public async Task ScanReopensItsOwnSupersededItem()
    {
        await Scan(Tape("old", "Various"));
        var before = (await Reviews())["various"];

        await Scan();
        (await Reviews())["various"].Resolution.Should().Be("superseded");

        await Scan(Tape("back", "The Various"));
        var after = (await Reviews())["various"];
        after.Uuid.Should().Be(before.Uuid);
        after.Open.Should().BeTrue();
        after.Refs.Should().Contain("back");
    }

    private static IntakeItem Tape(
        string identifier,
        string creator,
        int day = 1,
        string collection = "taperssection"
    ) => new(collection, identifier, [creator], new DateOnly(2000, 1, day), null, null, null);

    private Task<IntakeScanResult> Scan(params IntakeItem[] items) =>
        IntakeScan.ApplyAsync(db, tx, items, CancellationToken.None);

    private Task<NormStore> Moderator() =>
        NormStore.BeginAsync(db, tx, AuthorTypes.Moderator, "fixture-moderator");

    private Task<int> AddArtist(string name) =>
        db.QuerySingleAsync<int>(
            "INSERT INTO artists(uuid, name, slug, updated_at) VALUES (@uuid, @name, @slug, now()) RETURNING id",
            new
            {
                uuid = Guid.NewGuid(),
                name,
                slug = Guid.NewGuid().ToString(),
            },
            tx
        );

    private async Task<
        Dictionary<
            string,
            (Guid Uuid, string Key, int Shows, string Refs, string? Resolution, bool Open)
        >
    > Reviews() =>
        (
            await db.QueryAsync<(
                Guid Uuid,
                string Key,
                int Shows,
                string Refs,
                string? Resolution,
                bool Open
            )>(
                "SELECT uuid, key, shows, refs::text, resolution, resolved_at IS NULL FROM norm.review_items WHERE subject = 'artist'",
                transaction: tx
            )
        ).ToDictionary(row => row.Key);
}
