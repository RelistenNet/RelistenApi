using Dapper;
using FluentAssertions;
using Npgsql;
using Relisten.Normalization;

namespace RelistenApiTests.Normalization;

[Category("LocalIngestion")]
public class TestNormStore
{
    private NpgsqlConnection db = null!;
    private NpgsqlTransaction tx = null!;
    private readonly Guid artist = Guid.NewGuid();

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
            await tx.RollbackAsync();
            await db.DisposeAsync();
        }
    }

    // Each store is its own run; a later one resets the transaction's author.
    private Task<NormStore> As(string authorType, string authorRef) =>
        NormStore.BeginAsync(db, tx, authorType, authorRef);

    private Task<string> NameOf(SongId song) =>
        db.QuerySingleAsync<string>(
            "SELECT name FROM norm.songs WHERE id = @song",
            new { song },
            tx
        );

    private Task<long> Changes() =>
        db.ExecuteScalarAsync<long>("SELECT count(*) FROM norm.changes", transaction: tx);

    [Test]
    public async Task ConcertHistoryLeavesAmbiguousDatesAndVenueIdentitiesAlone()
    {
        var a = VenueId.New();
        var b = VenueId.New();
        var store = await As(AuthorTypes.Llm, NormStore.ConcertHistoryAuthor);
        await store.CreateVenuesAsync([
            new VenueRecord(a, "Current", City: "Example", Country: "US", Confidence: 0.9f),
            new VenueRecord(b, "Other", City: "Example", Country: "US", Confidence: 0.9f),
        ]);
        var start = new DateOnly(1980, 1, 1);
        await store.WriteVenueNamesAsync([
            new VenueNameRecord(a, "Undated", VenueNameKind.Official, Confidence: 0.8f),
            new VenueNameRecord(
                a,
                "Shared",
                VenueNameKind.Official,
                start,
                start.AddYears(3),
                0.8f
            ),
            new VenueNameRecord(
                a,
                "Disputed",
                VenueNameKind.Official,
                start,
                start.AddYears(1),
                0.8f
            ),
            new VenueNameRecord(b, "Shared", VenueNameKind.Official, start, null, 0.8f),
        ]);

        await store.RefreshVenueNamesAsync();
        await store.MergeTwinVenuesAsync();
        var labels = await db.QueryAsync<string>(
            """
            SELECT norm.venue_name_on(@id,make_date(y,1,1))
            FROM generate_series(1979,1983) y ORDER BY y
            """,
            new { id = a.Value },
            tx
        );
        labels.Should().Equal("Current", "Current", "Shared", "Shared", "Current");
        (
            await db.QuerySingleAsync<string>(
                "SELECT name FROM norm.venues WHERE id=@id AND merged_into IS NULL",
                new { id = b.Value },
                tx
            )
        )
            .Should()
            .Be("Other");
        (
            await db.QuerySingleAsync<string>(
                "SELECT name FROM norm.venues WHERE id=@id AND merged_into IS NULL",
                new { id = a.Value },
                tx
            )
        )
            .Should()
            .Be("Current");
    }

    [Test]
    public async Task SongKindsRoundTripWithoutChangingStoredTokens()
    {
        var jam = SongId.New();
        var unknown = SongId.New();
        var bot = await As(AuthorTypes.Algorithm, "typed-song-kinds@1");
        await bot.WriteSongsAsync([
            new SongRecord(jam, artist, "Dark Star Jam", SongKind.Jam, Confidence: 0.95f),
            new SongRecord(unknown, artist, "Unidentified Song", Confidence: 0.95f),
        ]);

        (
            await db.QuerySingleAsync<string>(
                "SELECT kind FROM norm.songs WHERE id = @jam",
                new { jam },
                tx
            )
        )
            .Should()
            .Be("jam");
        var songs = (
            await db.QueryAsync<Relisten.Normalization.Songs.CatalogueSong>(
                "SELECT id, name, kind FROM norm.songs WHERE artist_uuid = @artist",
                new { artist },
                tx
            )
        ).ToList();
        songs.Single(s => s.Id == jam).Kind.Should().Be(SongKind.Jam);
        songs.Single(s => s.Id == unknown).Kind.Should().BeNull();
    }

    [Test]
    public async Task ReRunningABotChangesAndLogsNothing()
    {
        var song = SongId.New();
        var setlistSong = Guid.NewGuid();
        async Task<int> Bootstrap()
        {
            var bot = await As(AuthorTypes.Llm, "catalogue-llm@1+model");
            return await bot.WriteSongsAsync([
                    new SongRecord(song, artist, "One More Saturday Night", Confidence: 0.95f),
                ])
                + await bot.WriteAliasesAsync([new AliasRecord(artist, "OMSN", song, 0.95f)])
                + await bot.WriteEvidenceAsync([new EvidenceRecord(setlistSong, song, 0.95f)]);
        }

        (await Bootstrap()).Should().Be(3);
        var logged = await Changes();

        (await Bootstrap()).Should().Be(0);
        (await Changes()).Should().Be(logged);
    }

    [Test]
    public async Task AMachineLeavesAPersonsEditAlone()
    {
        var song = SongId.New();
        await (await As(AuthorTypes.Importer, "bootstrap@1")).WriteSongsAsync([
            new SongRecord(song, artist, "Sugaree", Confidence: 0.95f),
        ]);
        await (await As(AuthorTypes.User, "u1")).WriteSongsAsync([
            new SongRecord(song, artist, "Sugaree (Jam)", Confidence: 0.95f),
        ]);

        var written = await (await As(AuthorTypes.Algorithm, "matcher@1")).WriteSongsAsync([
            new SongRecord(song, artist, "Sugaree", Confidence: 0.99f),
        ]);

        written.Should().Be(0);
        (await NameOf(song)).Should().Be("Sugaree (Jam)");
    }

    [Test]
    public async Task TheTriggerRefusesAMachineThatBypassesTheStore()
    {
        var song = SongId.New();
        await (await As(AuthorTypes.User, "u1")).WriteSongsAsync([
            new SongRecord(song, artist, "Sugaree", Confidence: 0.95f),
        ]);
        await As(AuthorTypes.Algorithm, "matcher@1");

        var delete = () =>
            db.ExecuteAsync("DELETE FROM norm.songs WHERE id = @song", new { song }, tx);

        await delete.Should().ThrowAsync<PostgresException>().WithMessage("*set by a person*");
    }

    [Test]
    public async Task FillOnlyNeverChangesARow()
    {
        var song = SongId.New();
        await (await As(AuthorTypes.Llm, "catalogue-llm@1")).WriteSongsAsync([
            new SongRecord(song, artist, "Sugaree", Confidence: 0.95f),
        ]);

        var written = await (await As(AuthorTypes.Llm, "catalogue-llm@2")).WriteSongsAsync(
            [new SongRecord(song, artist, "Sugaree Jam", Confidence: 0.97f)],
            NormWriteMode.FillOnly
        );

        written.Should().Be(0);
        (await NameOf(song)).Should().Be("Sugaree");
    }

    [Test]
    public async Task SlugsAreUniquePerArtist()
    {
        var (a, b) = (SongId.New(), SongId.New());
        await (await As(AuthorTypes.Importer, "bootstrap@1")).WriteSongsAsync([
            new SongRecord(a, artist, "St. Stephen", Confidence: 0.95f),
            new SongRecord(b, artist, "Saint Stephen", Confidence: 0.95f),
        ]);

        (
            await db.QueryAsync<string>(
                "SELECT slug FROM norm.songs WHERE artist_uuid = @artist ORDER BY id",
                new { artist },
                tx
            )
        )
            .Should()
            .Equal("saint-stephen", "saint-stephen-2");
    }

    [Test]
    public async Task ATracksPartsAreReplacedTogetherAndLogged()
    {
        var (scarlet, fire, track) = (SongId.New(), SongId.New(), Guid.NewGuid());
        var bot = await As(AuthorTypes.Algorithm, "title-matcher@1");
        await bot.WriteSongsAsync([
            new SongRecord(scarlet, artist, "Scarlet Begonias", Confidence: 0.95f),
            new SongRecord(fire, artist, "Fire on the Mountain", Confidence: 0.95f),
        ]);
        await bot.WriteTrackSongsAsync([
            new TrackPartRecord(
                track,
                1,
                scarlet,
                "Scarlet Begonias",
                SegueAfter: true,
                Confidence: 0.95f
            ),
            new TrackPartRecord(
                track,
                2,
                fire,
                "Fire",
                Qualifiers: [TrackQualifier.Partial],
                Confidence: 0.95f
            ),
            new TrackPartRecord(track, 3, null, "crowd", Confidence: 0.95f),
        ]);

        await (await As(AuthorTypes.Algorithm, "title-matcher@2")).WriteTrackSongsAsync([
            new TrackPartRecord(
                track,
                1,
                scarlet,
                "Scarlet Begonias",
                SegueAfter: true,
                Confidence: 0.95f
            ),
            new TrackPartRecord(
                track,
                2,
                fire,
                "Fire",
                Qualifiers: [TrackQualifier.Partial],
                Confidence: 0.95f
            ),
        ]);

        (
            await db.QueryAsync<(int, string)>(
                "SELECT part, array_to_string(qualifiers, ',') FROM norm.track_songs WHERE track_uuid = @track ORDER BY part",
                new { track },
                tx
            )
        )
            .Should()
            .Equal((1, ""), (2, "partial"));
        (
            await db.QueryAsync<string>(
                "SELECT op FROM norm.changes WHERE table_name = 'track_songs' AND row_key ->> 'track_uuid' = @t ORDER BY id",
                new { t = track.ToString() },
                tx
            )
        )
            .Should()
            .Equal("insert", "insert", "insert", "delete");
    }

    [Test]
    public async Task APersonsTrackIsLeftToThem()
    {
        var (song, track) = (SongId.New(), Guid.NewGuid());
        await (await As(AuthorTypes.User, "u1")).WriteSongsAsync([
            new SongRecord(song, artist, "Dark Star", Confidence: 0.95f),
        ]);
        await (await As(AuthorTypes.User, "u1")).WriteTrackSongsAsync([
            new TrackPartRecord(track, 1, song, "Dark Star"),
        ]);

        var written = await (
            await As(AuthorTypes.Algorithm, "title-matcher@1")
        ).WriteTrackSongsAsync([
            new TrackPartRecord(track, 1, null, "Dark Star Jam", Confidence: 0.99f),
        ]);

        written.Should().Be(0);
    }

    [Test]
    public async Task APersonCanRevertARunExactly()
    {
        var (song, other) = (SongId.New(), SongId.New());
        await (await As(AuthorTypes.Importer, "bootstrap@1")).WriteSongsAsync([
            new SongRecord(song, artist, "Sugaree", Confidence: 0.95f),
        ]);
        var before = await Snapshot();

        var bad = await As(AuthorTypes.Llm, "catalogue-llm@1");
        await bad.WriteSongsAsync([
            new SongRecord(song, artist, "Sugar Magnolia", Confidence: 0.95f),
            new SongRecord(other, artist, "Deal", Confidence: 0.95f),
        ]);
        await bad.WriteAliasesAsync([new AliasRecord(artist, "Sugaree", song, 0.95f)]);

        var moderator = await As(AuthorTypes.Moderator, "m1");
        var (reverted, skipped) = await moderator.RevertRunAsync(bad.Run);

        (reverted, skipped).Should().Be((3, 0));
        (await Snapshot()).Should().Be(before);
        (
            await db.QueryAsync<string>(
                "SELECT DISTINCT author_ref FROM norm.changes WHERE run_uuid = @Run",
                new { moderator.Run },
                transaction: tx
            )
        )
            .Should()
            .Equal("m1");
    }

    [Test]
    public async Task ARevertSkipsASongLaterWorkDependsOn()
    {
        var song = SongId.New();
        var first = await As(AuthorTypes.Llm, "catalogue-llm@4");
        await first.WriteSongsAsync([new SongRecord(song, artist, "Sugaree", Confidence: 0.95f)]);
        await (await As(AuthorTypes.Llm, "catalogue-llm@5")).WriteAliasesAsync([
            new AliasRecord(artist, "Shugaree", song, 0.95f),
        ]);

        var (reverted, skipped) = await (await As(AuthorTypes.Moderator, "m1")).RevertRunAsync(
            first.Run
        );

        (reverted, skipped).Should().Be((0, 1));
    }

    [Test]
    public async Task ARevertRemovesASongWithItsDerivedTracks()
    {
        var (song, track) = (SongId.New(), Guid.NewGuid());
        var run = await As(AuthorTypes.Llm, "catalogue-llm@5");
        await run.WriteSongsAsync([new SongRecord(song, artist, "Sugaree", Confidence: 0.95f)]);
        await run.WriteTrackSongsAsync([
            new TrackPartRecord(
                track,
                1,
                song,
                "Sugaree",
                Confidence: 0.95f,
                Basis: TrackBasis.SongName
            ),
        ]);

        var (reverted, skipped) = await (await As(AuthorTypes.Moderator, "m1")).RevertRunAsync(
            run.Run
        );

        (reverted, skipped).Should().Be((1, 0));
        (
            await db.ExecuteScalarAsync<long>(
                "SELECT (SELECT count(*) FROM norm.songs WHERE id = @song) + (SELECT count(*) FROM norm.track_songs WHERE track_uuid = @track)",
                new { song, track },
                tx
            )
        )
            .Should()
            .Be(0);
    }

    [Test]
    public async Task ARevertRemovesAVenueWithItsDerivedShows()
    {
        var (venue, show) = (VenueId.New(), Guid.NewGuid());
        var run = await As(AuthorTypes.Algorithm, "venue-matcher@2");
        await run.WriteVenuesAsync([
            new VenueRecord(
                venue,
                "Red Rocks Amphitheatre",
                City: "Morrison",
                Region: "CO",
                Country: "US",
                Confidence: 0.95f
            ),
        ]);
        await run.WriteShowVenuesAsync([
            new ShowVenueRecord(show, venue, 0.95f, ShowVenueBasis.Evidence),
        ]);

        var (reverted, skipped) = await (await As(AuthorTypes.Moderator, "m1")).RevertRunAsync(
            run.Run
        );

        (reverted, skipped).Should().Be((1, 0));
        (
            await db.ExecuteScalarAsync<long>(
                "SELECT (SELECT count(*) FROM norm.venues WHERE id = @venue) + (SELECT count(*) FROM norm.show_venues WHERE show_uuid = @show)",
                new { venue, show },
                tx
            )
        )
            .Should()
            .Be(0);
    }

    [Test]
    public async Task ARevertSkipsARowWhoseSlugIsTakenSince()
    {
        var (song, later) = (SongId.New(), SongId.New());
        await (await As(AuthorTypes.Llm, "catalogue-llm@4")).WriteSongsAsync([
            new SongRecord(song, artist, "Deal", Confidence: 0.95f),
        ]);
        var rename = await As(AuthorTypes.Llm, "catalogue-llm@5");
        await rename.WriteSongsAsync([new SongRecord(song, artist, "Sugaree", Confidence: 0.95f)]);
        // A later song takes the slug the rename freed.
        await (await As(AuthorTypes.Llm, "catalogue-llm@5")).WriteSongsAsync([
            new SongRecord(later, artist, "Deal", Confidence: 0.95f),
        ]);

        var (reverted, skipped) = await (await As(AuthorTypes.Moderator, "m1")).RevertRunAsync(
            rename.Run
        );

        (reverted, skipped).Should().Be((0, 1));
    }

    [Test]
    public async Task AMintedIdThatIsTakenFailsInsteadOfOverwriting()
    {
        var (venue, song) = (VenueId.New(), SongId.New());
        var bot = await As(AuthorTypes.Llm, "venue-llm@11");
        await bot.CreateVenuesAsync([
            new VenueRecord(venue, "Red Rocks", City: "Morrison", Region: "CO", Confidence: 0.9f),
        ]);
        await bot.CreateSongsAsync([new SongRecord(song, artist, "Sugaree", Confidence: 0.9f)]);

        async Task ShouldCollide(Func<Task> write)
        {
            await tx.SaveAsync("collision");
            await FluentActions
                .Awaiting(write)
                .Should()
                .ThrowAsync<PostgresException>()
                .Where(e => e.SqlState == PostgresErrorCodes.UniqueViolation);
            await tx.RollbackAsync("collision");
        }

        await ShouldCollide(() =>
            bot.CreateVenuesAsync([
                new VenueRecord(venue, "Fillmore", City: "Denver", Region: "CO", Confidence: 0.9f),
            ])
        );
        await ShouldCollide(() =>
            bot.CreateSongsAsync([new SongRecord(song, artist, "Deal", Confidence: 0.9f)])
        );

        (
            await db.ExecuteScalarAsync<string>(
                "SELECT (SELECT name FROM norm.venues WHERE id = @venue) || '/' || (SELECT name FROM norm.songs WHERE id = @song)",
                new { venue, song },
                tx
            )
        )
            .Should()
            .Be("Red Rocks/Sugaree");
    }

    [Test]
    public async Task APrecisionCorrectionIsWritten()
    {
        var venue = VenueId.New();
        var bot = await As(AuthorTypes.Algorithm, "venue-matcher@2");
        await bot.WriteVenuesAsync([
            new VenueRecord(
                venue,
                "Red Rocks",
                City: "Morrison",
                Region: "CO",
                Country: "US",
                Latitude: 39.665,
                Longitude: -105.205,
                CoordinatePrecision: VenueCoordinatePrecision.City,
                Confidence: 0.95f
            ),
        ]);
        await (await As(AuthorTypes.Algorithm, "venue-matcher@2")).WriteVenuesAsync([
            new VenueRecord(
                venue,
                "Red Rocks",
                City: "Morrison",
                Region: "CO",
                Country: "US",
                Latitude: 39.665,
                Longitude: -105.205,
                CoordinatePrecision: VenueCoordinatePrecision.Venue,
                Confidence: 0.95f
            ),
        ]);

        (
            await db.ExecuteScalarAsync<string>(
                "SELECT coordinate_precision FROM norm.venues WHERE id = @venue",
                new { venue },
                tx
            )
        )
            .Should()
            .Be("venue");

        var stored = await db.QuerySingleAsync<(
            VenueKind Kind,
            VenueCoordinatePrecision Precision
        )>(
            "SELECT kind, coordinate_precision FROM norm.venues WHERE id = @venue",
            new { venue },
            tx
        );
        stored.Should().Be((VenueKind.Site, VenueCoordinatePrecision.Venue));
    }

    [Test]
    public async Task AMachinesSpellingLearnsItIsAnOfficialName()
    {
        var venue = VenueId.New();
        var bot = await As(AuthorTypes.Algorithm, "venue-matcher@2");
        await bot.WriteVenuesAsync([
            new VenueRecord(
                venue,
                "Spectrum",
                City: "Philadelphia",
                Region: "PA",
                Country: "US",
                Confidence: 0.95f
            ),
        ]);
        await bot.WriteVenueNamesAsync(
            [new VenueNameRecord(venue, "Spectrum", Confidence: 0.95f)],
            NormWriteMode.FillOnly
        );

        await (await As(AuthorTypes.Llm, "venue-llm@4")).WriteVenueNamesAsync(
            [
                new VenueNameRecord(
                    venue,
                    "The Spectrum",
                    VenueNameKind.Official,
                    ValidTo: new DateOnly(1994, 1, 1),
                    Confidence: 0.9f
                ),
                new VenueNameRecord(
                    venue,
                    "CoreStates Spectrum",
                    VenueNameKind.Official,
                    ValidFrom: new DateOnly(1994, 1, 1),
                    Confidence: 0.9f
                ),
            ],
            NormWriteMode.FillOnly
        );
        // A spelling never overwrites the official name it is.
        await (await As(AuthorTypes.Algorithm, "venue-matcher@2")).WriteVenueNamesAsync(
            [new VenueNameRecord(venue, "Spectrum", Confidence: 0.95f)],
            NormWriteMode.FillOnly
        );

        (
            await db.QueryAsync<string>(
                "SELECT name || ' ' || kind || ' ' || coalesce(valid_to::text, '-') FROM norm.venue_names WHERE venue_id = @venue ORDER BY valid_from",
                new { venue },
                tx
            )
        )
            .Should()
            .Equal("Spectrum official 1994-01-01", "CoreStates Spectrum official -");
        (
            await db.ExecuteScalarAsync<string>(
                "SELECT norm.venue_name_on(@venue, '1990-05-01')",
                new { venue },
                tx
            )
        )
            .Should()
            .Be("Spectrum");
    }

    [Test]
    public async Task MachineTwinsInOneTownMergeButAPersonsVenueStays()
    {
        VenueId Venue() => VenueId.New();
        var (comcast, xfinity, other, persons) = (Venue(), Venue(), Venue(), Venue());
        var bot = await As(AuthorTypes.Algorithm, "venue-matcher@2");
        VenueRecord At(VenueId id, string name, string city) =>
            new(id, name, City: city, Region: "MA", Country: "US", Confidence: 0.95f);
        await bot.WriteVenuesAsync([
            At(comcast, "Comcast Center", "Mansfield"),
            At(xfinity, "Xfinity Center", "Mansfield"),
            At(other, "Xfinity Center", "Worcester"),
        ]);
        await bot.WriteVenueNamesAsync([
            new VenueNameRecord(comcast, "Comcast Center", Confidence: 0.95f),
            new VenueNameRecord(xfinity, "Xfinity Center", Confidence: 0.95f),
            new VenueNameRecord(other, "Xfinity Center", Confidence: 0.95f),
        ]);
        await (await As(AuthorTypes.Llm, "venue-llm@5")).WriteVenueNamesAsync([
            new VenueNameRecord(
                comcast,
                "Xfinity Center",
                VenueNameKind.Official,
                ValidFrom: new DateOnly(2014, 1, 1),
                Confidence: 0.9f
            ),
        ]);
        await (await As(AuthorTypes.Llm, "venue-llm@5")).WriteVenueNamesAsync([
            new VenueNameRecord(
                xfinity,
                "Great Woods",
                VenueNameKind.Official,
                ValidTo: new DateOnly(2001, 1, 1),
                Confidence: 0.9f
            ),
        ]);
        await (await As(AuthorTypes.User, "expert")).WriteVenuesAsync([
            new VenueRecord(
                persons,
                "Xfinity Center",
                City: "Mansfield",
                Region: "MA",
                Country: "US"
            ),
        ]);

        (await (await As(AuthorTypes.Algorithm, "venue-matcher@2")).MergeTwinVenuesAsync())
            .Should()
            .Be(1);
        (
            await db.QueryAsync<VenueId>(
                "SELECT id FROM norm.venues WHERE merged_into = @comcast",
                new { comcast },
                tx
            )
        )
            .Should()
            .Equal(xfinity);
        // The merged venue's periods are the survivor's history.
        (
            await db.ExecuteScalarAsync<string>(
                "SELECT norm.venue_name_on(@comcast, '1995-06-01')",
                new { comcast },
                tx
            )
        )
            .Should()
            .Be("Great Woods");
    }

    [Test]
    public async Task OnlyAPersonAnswersAReviewItem()
    {
        var bot = await As(AuthorTypes.Llm, "venue-llm@8");
        await bot.WriteReviewItemsAsync([
            new ReviewRecord(
                null,
                "Pepsi Center - Denver, CO — unknown location",
                "pepsi center denver co@?",
                Subject: ReviewSubjects.Venue,
                Question: ReviewQuestions.Spelling
            ),
        ]);
        var item = await db.QuerySingleAsync<Guid>(
            "SELECT uuid FROM norm.review_items WHERE key = 'pepsi center denver co@?'",
            transaction: tx
        );
        var answer = new System.Text.Json.Nodes.JsonObject { ["action"] = "not_a_venue" };

        await FluentActions
            .Awaiting(() => bot.AnswerReviewItemAsync(item, answer))
            .Should()
            .ThrowAsync<InvalidOperationException>();
        await (await As(AuthorTypes.User, "expert")).AnswerReviewItemAsync(item, answer);

        (
            await db.QuerySingleAsync<string>(
                "SELECT question || ' ' || resolution || ' ' || (answer->>'action') FROM norm.review_items WHERE uuid = @item",
                new { item },
                tx
            )
        )
            .Should()
            .Be("spelling not_a_venue not_a_venue");
    }

    [Test]
    public async Task OnlyDatedOrSingleOfficialNamesNameAVenue()
    {
        var (spectrum, pavilion) = (VenueId.New(), VenueId.New());
        var bot = await As(AuthorTypes.Algorithm, "venue-matcher@2");
        await bot.WriteVenuesAsync([
            new VenueRecord(
                spectrum,
                "The Spectrum",
                City: "Philadelphia",
                Region: "PA",
                Country: "US",
                Confidence: 0.95f
            ),
            new VenueRecord(
                pavilion,
                "FleetBoston Pavilion",
                City: "Boston",
                Region: "MA",
                Country: "US",
                Confidence: 0.95f
            ),
        ]);
        var llm = await As(AuthorTypes.Llm, "venue-history@1");
        await llm.WriteVenueNamesAsync([
            new VenueNameRecord(
                spectrum,
                "The Spectrum",
                VenueNameKind.Official,
                new DateOnly(1967, 1, 1),
                new DateOnly(1994, 1, 1),
                0.9f
            ),
            new VenueNameRecord(
                spectrum,
                "Wachovia Spectrum",
                VenueNameKind.Official,
                new DateOnly(2003, 1, 1),
                new DateOnly(2009, 1, 1),
                0.9f
            ),
            new VenueNameRecord(
                pavilion,
                "Bank of America Pavilion",
                VenueNameKind.Official,
                Confidence: 0.9f
            ),
            new VenueNameRecord(
                pavilion,
                "Leader Bank Pavilion",
                VenueNameKind.Official,
                Confidence: 0.9f
            ),
        ]);
        await llm.RefreshVenueNamesAsync();

        // A closed venue shows its last name; undated names don't choose.
        (
            await db.QueryAsync<string>(
                "SELECT name FROM norm.venues WHERE id = ANY(@ids) ORDER BY city",
                new { ids = new[] { spectrum.Value, pavilion.Value } },
                tx
            )
        )
            .Should()
            .Equal("FleetBoston Pavilion", "Wachovia Spectrum");
    }

    [Test]
    public async Task RoomsOfMergedSitesAreTwinsToo()
    {
        VenueId Venue() => VenueId.New();
        var (site, twinSite, stage, twinStage) = (Venue(), Venue(), Venue(), Venue());
        var bot = await As(AuthorTypes.Algorithm, "venue-matcher@2");
        VenueRecord At(
            VenueId id,
            string name,
            VenueKind kind = VenueKind.Site,
            VenueId? parent = null
        ) => new(id, name, kind, parent, "Chillicothe", "IL", "US", Confidence: 0.95f);
        await bot.WriteVenuesAsync([
            At(site, "Three Sisters Park"),
            At(twinSite, "Three Sisters Park"),
        ]);
        await bot.WriteVenuesAsync([
            At(stage, "Main Stage", VenueKind.Room, site),
            At(twinStage, "Main Stage", VenueKind.Room, twinSite),
        ]);
        await bot.WriteVenueNamesAsync([
            new VenueNameRecord(site, "Three Sisters Park", Confidence: 0.95f),
            new VenueNameRecord(twinSite, "Three Sisters Park", Confidence: 0.95f),
            new VenueNameRecord(stage, "Main Stage", Confidence: 0.95f),
            new VenueNameRecord(twinStage, "Main Stage", Confidence: 0.95f),
        ]);

        // The sites merge first; their rooms are then rooms of one site, and twins.
        (await (await As(AuthorTypes.Algorithm, "venue-matcher@2")).MergeTwinVenuesAsync())
            .Should()
            .Be(1);
        (await (await As(AuthorTypes.Algorithm, "venue-matcher@2")).MergeTwinVenuesAsync())
            .Should()
            .Be(1);
    }

    [Test]
    public async Task ARevertLeavesRowsChangedSince()
    {
        var song = SongId.New();
        var bot = await As(AuthorTypes.Llm, "catalogue-llm@1");
        await bot.WriteSongsAsync([
            new SongRecord(song, artist, "Sugar Magnolia", Confidence: 0.95f),
        ]);
        await (await As(AuthorTypes.User, "u1")).WriteSongsAsync([
            new SongRecord(song, artist, "Sugaree", Confidence: 0.95f),
        ]);

        var (reverted, skipped) = await (await As(AuthorTypes.Moderator, "m1")).RevertRunAsync(
            bot.Run
        );

        (reverted, skipped).Should().Be((0, 1));
        (await NameOf(song)).Should().Be("Sugaree");
    }

    private Task<string> Snapshot() =>
        db.QuerySingleAsync<string>(
            """
            SELECT coalesce((SELECT string_agg(id || name, ',' ORDER BY id) FROM norm.songs WHERE artist_uuid = @artist), '')
                || '|' || coalesce((SELECT string_agg(normalized, ',') FROM norm.song_aliases WHERE artist_uuid = @artist), '')
            """,
            new { artist },
            tx
        );

    [Test]
    public async Task AReaskForgetsMachineDecisionsButKeepsPeoples()
    {
        var (song, track, kept) = (SongId.New(), Guid.NewGuid(), Guid.NewGuid());
        var bot = await As(AuthorTypes.Llm, "catalogue-llm@3");
        await bot.WriteSongsAsync([new SongRecord(song, artist, "Mellow Mood", Confidence: 0.95f)]);
        await bot.WriteAliasesAsync([new AliasRecord(artist, "Let Me Lie", song, 0.95f)]);
        await bot.WriteTrackSongsAsync([
            new TrackPartRecord(track, 1, song, "Let Me Lie", Confidence: 0.95f),
        ]);
        await (await As(AuthorTypes.User, "u1")).WriteTrackSongsAsync([
            new TrackPartRecord(kept, 1, song, "Let Me Lie"),
        ]);

        // The tracks aren't real source tracks here, so only the alias is found by artist.
        var forgotten = await (
            await As(AuthorTypes.Llm, "catalogue-llm@4")
        ).ForgetMachineDecisionsAsync(artist, ["Let Me Lie"]);

        forgotten.Aliases.Should().Be(1);
        (
            await db.ExecuteScalarAsync<long>(
                "SELECT count(*) FROM norm.track_songs WHERE track_uuid = @kept",
                new { kept },
                tx
            )
        )
            .Should()
            .Be(1);
    }

    [Test]
    public async Task AReaskOfANumberedSpellingForgetsTheSpellingItFoldsTo()
    {
        var song = SongId.New();
        var bot = await As(AuthorTypes.Llm, "catalogue-llm@3");
        await bot.WriteSongsAsync([new SongRecord(song, artist, "Mellow Mood", Confidence: 0.95f)]);
        await bot.WriteAliasesAsync([new AliasRecord(artist, "Let Me Lie", song, 0.95f)]);

        var forgotten = await (
            await As(AuthorTypes.Llm, "catalogue-llm@4")
        ).ForgetMachineDecisionsAsync(artist, ["03 Let Me Lie"]);

        forgotten.Aliases.Should().Be(1);
    }

    [Test]
    public async Task FillOnlyCompletesAnOpenTrackButNotASettledOne()
    {
        var (a, b, open, settled) = (SongId.New(), SongId.New(), Guid.NewGuid(), Guid.NewGuid());
        var first = await As(AuthorTypes.Llm, "catalogue-llm@4");
        await first.WriteSongsAsync([
            new SongRecord(a, artist, "Funky Bitch", Confidence: 0.95f),
            new SongRecord(b, artist, "The Pendulum", Confidence: 0.95f),
        ]);
        await first.WriteTrackSongsAsync(
            [
                new TrackPartRecord(open, 1, a, "Funky Bitch", true, Confidence: 0.95f),
                new TrackPartRecord(
                    open,
                    2,
                    null,
                    "The Pendulum",
                    Confidence: 0.95f,
                    Resolved: false
                ),
                new TrackPartRecord(settled, 1, a, "Funky Bitch", Confidence: 0.95f),
            ],
            NormWriteMode.FillOnly
        );

        var later = await As(AuthorTypes.Llm, "catalogue-llm@4");
        await later.WriteTrackSongsAsync(
            [
                new TrackPartRecord(open, 1, a, "Funky Bitch", true, Confidence: 0.95f),
                new TrackPartRecord(open, 2, b, "The Pendulum", Confidence: 0.95f),
                new TrackPartRecord(settled, 1, b, "Funky Bitch", Confidence: 0.99f),
            ],
            NormWriteMode.FillOnly
        );

        (
            await db.QueryAsync<(Guid, int, SongId?, bool)>(
                "SELECT track_uuid, part, song_id, resolved FROM norm.track_songs WHERE track_uuid IN (@open, @settled) ORDER BY track_uuid = @settled, part",
                new { open, settled },
                tx
            )
        )
            .Should()
            .Equal(
                (open, 1, (SongId?)a, true),
                (open, 2, (SongId?)b, true),
                (settled, 1, (SongId?)a, true)
            );
    }
}
