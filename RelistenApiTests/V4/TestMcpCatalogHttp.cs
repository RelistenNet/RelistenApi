using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Relisten;
using Relisten.Catalog;
using Relisten.Identifiers;
using Relisten.Services.Popularity;
using RelistenApiTests.Popularity;
using StackExchange.Redis;

namespace RelistenApiTests.V4;

public sealed partial class TestV4CatalogHttp
{
    private const string ReviewServiceKey = "synthetic-catalog-review-key-for-tests-only";

    private static readonly Guid McpArtistUuid = Guid.Parse("00000000-0000-0000-0000-000000000014");

    private static string McpArtistPath(string suffix) =>
        "/api/v4/artists/" + UuidTypeId.Format("artist", McpArtistUuid) + suffix;

    [Test]
    public async Task Mcp_performance_page_groups_by_show_and_song_and_reports_a_segue()
    {
        var path = McpArtistPath("/performances");
        var first = await GetJson(path + "?years=1995&limit=1");
        var row = first["items"]![0]!;
        row["show_id"]!.GetValue<string>().Should().Be(ShowId(4));
        row["venue"]!.GetValue<string>().Should().Be("Historical Arena");
        row["track_ids"]!
            .AsArray()
            .Select(track => track!.GetValue<string>())
            .Should()
            .Equal(TrackId(4));
        var recording = row["representative"]!;
        recording["track_id"]!.GetValue<string>().Should().Be(TrackId(4));
        recording["file_duration_seconds"]!.GetValue<int>().Should().Be(600);
        recording["link"]!
            .GetValue<string>()
            .Should()
            .Be(
                "https://relisten.net/v4-review-4/1995/12/31?source=00000000-0000-0000-0000-000000000024"
            );

        var second = await GetJson(
            path + "?years=1995&limit=1&cursor=" + first["next_cursor"]!.GetValue<string>()
        );
        second["items"]![0]!["song_id"]!
            .GetValue<string>()
            .Should()
            .NotBe(row["song_id"]!.GetValue<string>());
        second["next_cursor"].Should().BeNull();

        var segue = await GetJson(
            path
                + "?song_id=song_00000004&segued_from=song_00000003&soundboard_only=true&min_minutes=9"
        );
        var match = segue["items"]!.AsArray().Should().ContainSingle().Subject!;
        match["representative"]!["previous"]!["id"]!
            .GetValue<string>()
            .Should()
            .Be("song_00000003");
        match["representative"]!["previous"]!["segue"]!.GetValue<bool>().Should().BeTrue();
        var excluded = await GetJson(path + "?exclude=" + TrackId(4));
        excluded["items"]!.AsArray().Should().BeEmpty();
    }

    [Test]
    public async Task Performance_segued_into_requires_a_recorded_transition_between_adjacent_songs()
    {
        var path = McpArtistPath("/performances?song_id=song_00000003&segued_into=song_00000004");
        var page = await GetJson(path);
        var match = page["items"]!.AsArray().Should().ContainSingle().Subject!;
        var next = match["representative"]!["next"]!;
        next["id"]!.GetValue<string>().Should().Be("song_00000004");
        next["segue"]!.GetValue<bool>().Should().BeTrue();

        await using var connection = await MigratedTestDatabase.OpenAsync();
        Task SetSegue(bool enabled) =>
            ChangeNormalization(
                connection,
                $"""
                UPDATE norm.track_songs SET segue_after = {enabled}
                WHERE track_uuid = '00000000-0000-0000-0000-000000000044' AND part = 1
                """
            );
        try
        {
            await SetSegue(false);
            var adjacent = await GetJson(path);
            adjacent["items"]!.AsArray().Should().BeEmpty();
        }
        finally
        {
            await SetSegue(true);
        }
    }

    [Test]
    public async Task Mcp_date_page_passes_shows_without_playable_matches_and_keeps_its_song_cursor()
    {
        await using var connection = await MigratedTestDatabase.OpenAsync();
        var imported = (
            await connection.QueryAsync<Guid>(
                """
                INSERT INTO shows (uuid, artist_id, date, display_date, created_at, updated_at)
                SELECT gen_random_uuid(), artist_id, date + n, (date + n)::text, now(), now()
                FROM shows CROSS JOIN generate_series(1, 17) n
                WHERE uuid = '00000000-0000-0000-0000-000000000004'
                RETURNING uuid
                """
            )
        ).ToArray();
        try
        {
            var path = McpArtistPath("/performances?limit=1");
            var first = await GetJson(path);
            first["items"]![0]!["show_id"]!.GetValue<string>().Should().Be(ShowId(4));
            var second = await GetJson(
                path + "&cursor=" + first["next_cursor"]!.GetValue<string>()
            );
            second["items"]![0]!["show_id"]!.GetValue<string>().Should().Be(ShowId(4));
            second["items"]![0]!["song_id"]!
                .GetValue<string>()
                .Should()
                .NotBe(first["items"]![0]!["song_id"]!.GetValue<string>());
        }
        finally
        {
            await connection.ExecuteAsync(
                "DELETE FROM shows WHERE uuid=ANY(@imported)",
                new { imported }
            );
        }
    }

    [TestCase("/performances", "norm.track_songs", "performance_query_timeout")]
    [TestCase("/reviews/search?q=Scarlet", "source_reviews", "review_search_timeout")]
    public async Task Mcp_search_timeout_suggests_a_narrower_query_and_allows_retry(
        string endpoint,
        string table,
        string code
    )
    {
        // Isolate this pool so the timeout falls on the first auto-prepare
        // and the retry uses the same connector, regardless of test order.
        var pool =
            DbService.ReadOnlyConnStr
            + ";Maximum Pool Size=1;Auto Prepare Min Usages=2;No Reset On Close=true";
        await WithCatalogReadConnection(
            pool,
            async () =>
            {
                var path = McpArtistPath(endpoint);
                await GetJson(path);

                await using var connection = await MigratedTestDatabase.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await connection.ExecuteAsync(
                    $"LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE",
                    transaction: transaction
                );

                using var response = await http.GetAsync(path);
                response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
                var problem = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
                problem["code"]!.GetValue<string>().Should().Be(code);
                problem["title"]!.GetValue<string>().Should().Contain("Narrow");
                await transaction.RollbackAsync();
                await GetJson(path);
            }
        );
    }

    [Test]
    public async Task Mcp_review_search_keeps_literals_literal_and_ignores_caller_patterns()
    {
        await using var connection = await MigratedTestDatabase.OpenAsync();
        var reviewId = Guid.NewGuid();
        var decoyId = Guid.NewGuid();
        var literal = "Rare [marker]!%_ Scarlet Begonias";
        var decoy = "Rare [marker]!XY Scarlet Begonias";
        await connection.ExecuteAsync(
            """
            INSERT INTO source_reviews (uuid, source_id, rating, review, updated_at)
            VALUES (@reviewId, 910004, 9, @literal, now()),
                   (@decoyId, 910004, 9, @decoy, now())
            """,
            new
            {
                reviewId,
                literal,
                decoyId,
                decoy,
            }
        );
        try
        {
            var path = McpArtistPath("/reviews/search");
            var query = Uri.EscapeDataString("[MARKER]!%_");
            var found = (await GetJson(path + "?q=" + query + "&years=1995"))
                .AsArray()
                .Should()
                .ContainSingle()
                .Subject!;
            found["excerpt"]!.GetValue<string>().Should().Contain(literal);
            found["show_id"]!.GetValue<string>().Should().Be(ShowId(4));
            found["track_ids"]!
                .AsArray()
                .Select(track => track!.GetValue<string>())
                .Should()
                .Contain(TrackId(4));

            var bySong = (
                await GetJson(path + "?song_id=song_00000003&show_id=" + ShowId(4))
            ).AsArray();
            bySong
                .Select(review => review!["excerpt"]!.GetValue<string>())
                .Should()
                .Contain(literal);
            // The route takes no caller-supplied regular expression. One that matches
            // nothing must not narrow the results.
            var ignoredPattern = (
                await GetJson(path + "?pattern=matches-no-review&show_id=" + ShowId(4))
            ).AsArray();
            ignoredPattern
                .Select(review => review!["excerpt"]!.GetValue<string>())
                .Should()
                .Contain(literal);
            var noMatches = (await GetJson(path + "?q=" + query + "&years=1994")).AsArray();
            noMatches.Should().BeEmpty();
        }
        finally
        {
            await connection.ExecuteAsync(
                "DELETE FROM source_reviews WHERE uuid IN (@reviewId,@decoyId)",
                new { reviewId, decoyId }
            );
        }
    }

    [TestCase(2)]
    [TestCase(5)]
    public async Task Review_search_preserves_rank_with_and_without_lower_rated_matches(int limit)
    {
        await using var connection = await MigratedTestDatabase.OpenAsync();
        var marker = Guid.NewGuid().ToString("N");
        var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).Order().ToArray();
        var sample = app.Services.GetRequiredService<ReviewSearchSample>();

        // The title puts review 3 first. Reviews 1 and 2 tie on length
        // and sort by UUID. The two longest bodies will lose on rating.
        await connection.ExecuteAsync(
            """
            INSERT INTO source_reviews (uuid, source_id, rating, title, review, updated_at)
            VALUES ((@ids)[1], 910004, 10, NULL, @marker || ' abc', now()),
                   ((@ids)[2], 910004, 10, NULL, @marker || ' xyz', now()),
                   ((@ids)[3], 910004, 10, 'Title', @marker, now()),
                   ((@ids)[4], 910004, 10, NULL, @marker || repeat('d', 40), now()),
                   ((@ids)[5], 910004, 10, NULL, @marker || repeat('e', 80), now())
            """,
            new { ids, marker }
        );
        try
        {
            // Demote two reviews after sampling so the larger page must
            // recover them from the live catalog despite the stale prediction.
            var query = new CatalogReviewQuery(marker, null, null, null, limit);
            await sample.Refresh(CancellationToken.None);
            sample.ProbeSize(910004, query).Should().BePositive();

            await connection.ExecuteAsync(
                """
                UPDATE source_reviews SET rating=CASE WHEN uuid=@d THEN 8 ELSE NULL END
                WHERE uuid IN (@d,@e)
                """,
                new { d = ids[3], e = ids[4] }
            );

            var search = app.Services.GetRequiredService<CatalogReviewSearch>();
            var hits = await search.Read(McpArtistUuid, query, CancellationToken.None);
            var expected = new[] { ids[2], ids[0], ids[1], ids[3], ids[4] };
            hits!.Select(hit => hit.Id.Value).Should().Equal(expected.Take(limit));
        }
        finally
        {
            await connection.ExecuteAsync(
                "DELETE FROM source_reviews WHERE uuid=ANY(@ids)",
                new { ids }
            );
            await sample.Refresh(CancellationToken.None);
        }
    }

    [Test]
    public async Task Mcp_review_search_limits_the_forwarded_client_independently_of_catalog_reads()
    {
        async Task<HttpStatusCode> Status(string client, string? serviceKey = null)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                McpArtistPath("/reviews/search?limit=1")
            );
            request.Headers.Add("X-Forwarded-For", client);
            if (serviceKey is not null)
            {
                request.Headers.Add("X-Relisten-Mcp-Review-Key", serviceKey);
            }
            using var response = await http.SendAsync(request);
            return response.StatusCode;
        }

        for (var count = 0; count < 10; count++)
        {
            (await Status("192.0.2.1")).Should().Be(HttpStatusCode.OK);
        }
        (await Status("192.0.2.1")).Should().Be(HttpStatusCode.TooManyRequests);
        (await Status("192.0.2.2")).Should().Be(HttpStatusCode.OK);
        (await Status("192.0.2.1", "invalid-test-key")).Should().Be(HttpStatusCode.Forbidden);
        (await Status("192.0.2.1", ReviewServiceKey)).Should().Be(HttpStatusCode.OK);
        (await Status("192.0.2.1")).Should().Be(HttpStatusCode.TooManyRequests);
        (await GetJson(McpArtistPath("/years"))).AsArray().Should().NotBeEmpty();
    }

    [Test]
    public async Task AShowWithoutAPopularityPublicationHasNullPlaybackWindows()
    {
        var artist = UuidTypeId.Format(
            "artist",
            Guid.Parse("00000000-0000-0000-0000-000000000014")
        );
        var list = await GetJson($"/api/v4/artists/{artist}/performances?song_id=song_00000004");
        var show = list["items"]!.AsArray().Single()!;
        show.AsObject().ContainsKey("popularity").Should().BeTrue();
        show["popularity"].Should().BeNull();
        show["representative"]!["popularity"].Should().BeNull();

        var song = await GetJson("/api/v4/songs/song_00000004");
        var appearance = song["shows"]!.AsArray().Single()!;
        appearance.AsObject().ContainsKey("song_popularity").Should().BeTrue();
        appearance["song_popularity"].Should().BeNull();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task BatchedPopularityCreditsHistoricalPlaysToTheFilesOwnSong(bool changedSong)
    {
        await using var connection = await MigratedTestDatabase.OpenAsync();
        var firstTrack = Guid.Parse("00000000-0000-0000-0000-000000000341");
        var secondTrack = Guid.Parse("00000000-0000-0000-0000-000000000342");
        var otherShowTrack = Guid.Parse("00000000-0000-0000-0000-000000000343");
        // The replaced file has its own mapping and is on the same recording
        // as otherShowTrack, but only the replacement is available for playback.
        var replacedTrack = Guid.Parse("00000000-0000-0000-0000-000000000344");
        const string scarlet = "song_00000101";
        const string fire = "song_00000102";
        var historicalSong = changedSong ? fire : scarlet;
        var originalTitle = await connection.QuerySingleAsync<string>(
            "SELECT title FROM source_tracks WHERE uuid=@secondTrack",
            new { secondTrack }
        );
        var replacedSet = await connection.QuerySingleAsync<long?>(
            "SELECT source_set_id FROM source_tracks WHERE uuid=@replacedTrack",
            new { replacedTrack }
        );
        var through = DateTime.UtcNow.Date;
        var completeMonth = new DateTime(
            through.Year,
            through.Month,
            1,
            0,
            0,
            0,
            DateTimeKind.Utc
        ).AddMonths(-2);
        var firstPlay = completeMonth.AddDays(3);
        var secondPlay = completeMonth.AddDays(8);
        var end = completeMonth.AddMonths(1);
        var recentDay = through.AddDays(-1);
        var recentPlay = recentDay.AddHours(12);
        var recentEnd = recentDay.AddDays(1);

        async Task RefreshRollups()
        {
            foreach (
                var aggregate in new[] { "source_track_plays_daily", "source_track_plays_monthly" }
            )
            {
                await connection.ExecuteAsync(
                    "CALL refresh_continuous_aggregate(@aggregate::regclass,@start::timestamptz,@end::timestamptz,force => true)",
                    new
                    {
                        aggregate,
                        start = completeMonth,
                        end,
                    }
                );
            }
        }

        async Task RefreshRecent()
        {
            foreach (
                var aggregate in new[] { "source_track_plays_hourly", "source_track_plays_daily" }
            )
            {
                await connection.ExecuteAsync(
                    "CALL refresh_continuous_aggregate(@aggregate::regclass,@start::timestamptz,@end::timestamptz,force => true)",
                    new
                    {
                        aggregate,
                        start = DateTime.SpecifyKind(recentDay, DateTimeKind.Utc),
                        end = DateTime.SpecifyKind(recentEnd, DateTimeKind.Utc),
                    }
                );
            }
        }

        var artistUuid = Guid.Parse("00000000-0000-0000-0000-000000000301");
        async Task RefreshCatalogPopularity(int showBatchSize)
        {
            var catalog = new Relisten.DbService(
                LocalTestDatabase.DatabaseUrl,
                null,
                null,
                new HostingEnvironment { EnvironmentName = "Production" },
                NullLogger<Relisten.DbService>.Instance
            );
            var redis = new Relisten.RedisService(ConfigurationOptions.Parse("127.0.0.1:16379"));
            try
            {
                var cache = new PopularityCacheService(redis);
                var service = new PopularityService(
                    catalog,
                    cache,
                    new RecordingPopularityJobs(),
                    NullLogger<PopularityService>.Instance
                );
                await service.RefreshDetailPopulations(
                    artistUuid,
                    DateTime.UtcNow,
                    CancellationToken.None,
                    showBatchSize
                );
            }
            finally
            {
                await redis.connection.DisposeAsync();
            }
        }

        Task ClearCatalogPublication() =>
            connection.ExecuteAsync(
                """
                DELETE FROM song_performance_popularity WHERE artist_uuid=@artistUuid;
                DELETE FROM recording_popularity WHERE artist_uuid=@artistUuid;
                DELETE FROM song_popularity WHERE artist_uuid=@artistUuid;
                DELETE FROM popularity_detail_publications WHERE artist_uuid=@artistUuid;
                """,
                new { artistUuid }
            );

        Task<IEnumerable<string>> PublishedPopularity() =>
            connection.QueryAsync<string>(
                """
                SELECT (to_jsonb(p) - 'generated_at')::text FROM song_performance_popularity p WHERE artist_uuid=@artistUuid
                UNION ALL
                SELECT (to_jsonb(p) - 'generated_at')::text FROM recording_popularity p WHERE artist_uuid=@artistUuid
                UNION ALL
                SELECT (to_jsonb(p) - 'generated_at')::text FROM song_popularity p WHERE artist_uuid=@artistUuid
                """,
                new { artistUuid }
            );

        var previousShow = await connection.QuerySingleAsync<long>(
            "SELECT s.show_id FROM source_tracks t JOIN sources s ON s.id=t.source_id WHERE t.uuid=@otherShowTrack",
            new { otherShowTrack }
        );
        var correctedShow = await connection.QuerySingleAsync<long>(
            "SELECT id FROM shows WHERE uuid='00000000-0000-0000-0000-000000000313'"
        );
        Task MoveRecording(long showId) =>
            connection.ExecuteAsync(
                "UPDATE sources SET show_id=@showId WHERE id=(SELECT source_id FROM source_tracks WHERE uuid=@otherShowTrack)",
                new { showId, otherShowTrack }
            );

        Task SetHistoricalSong(string song) =>
            connection.ExecuteAsync(
                """
                SELECT set_config('norm.author_type', author_type, true),
                       set_config('norm.author_ref', author_ref, true),
                       set_config('norm.run_uuid', run_uuid::text, true)
                FROM norm.track_songs WHERE track_uuid=@replacedTrack;
                UPDATE norm.track_songs SET song_id=@song WHERE track_uuid=@replacedTrack;
                """,
                new { song, replacedTrack }
            );

        await connection.ExecuteAsync(
            """
            INSERT INTO source_track_plays(created_at, source_track_uuid, app_type)
            VALUES (@firstPlay, @firstTrack, 0), (@firstPlay, @secondTrack, 0), (@secondPlay, @firstTrack, 0), (@recentPlay, @firstTrack, 0),
                   (@firstPlay, @otherShowTrack, 0), (@recentPlay, @otherShowTrack, 0),
                   (@firstPlay, @replacedTrack, 0)
            """,
            new
            {
                firstPlay,
                secondPlay,
                recentPlay = DateTime.SpecifyKind(recentPlay, DateTimeKind.Utc),
                firstTrack,
                secondTrack,
                otherShowTrack,
                replacedTrack,
            }
        );
        try
        {
            await connection.ExecuteAsync(
                """
                UPDATE source_tracks SET title='(soundcheck) ' || @originalTitle WHERE uuid=@secondTrack;
                UPDATE source_tracks SET source_set_id=NULL WHERE uuid=@replacedTrack;
                """,
                new
                {
                    secondTrack,
                    originalTitle,
                    replacedTrack,
                }
            );
            if (changedSong)
            {
                await SetHistoricalSong(historicalSong);
            }
            await RefreshRollups();
            await RefreshRecent();
            // A corrected show date leaves the completed month's rollup on
            // the former show until Timescale rematerializes it.
            await MoveRecording(correctedShow);
            await RefreshCatalogPopularity(int.MaxValue);
            var oneBatch = await PublishedPopularity();
            await ClearCatalogPublication();

            await RefreshCatalogPopularity(1);
            (await PublishedPopularity()).Should().BeEquivalentTo(oneBatch);
            (
                await connection.QuerySingleAsync<long>(
                    "SELECT plays_1y FROM song_popularity WHERE song_id='song_00000101'"
                )
            )
                .Should()
                .Be(changedSong ? 6 : 7);
            if (changedSong)
            {
                (
                    await connection.QuerySingleAsync<long>(
                        """
                        SELECT p.plays_1y FROM song_performance_popularity p
                        JOIN shows sh ON sh.uuid=p.uuid WHERE sh.id=@correctedShow AND p.song_id=@fire
                        """,
                        new { correctedShow, fire }
                    )
                ).Should().Be(1);
                (
                    await connection.QuerySingleAsync<long>(
                        "SELECT plays_1y FROM song_popularity WHERE song_id=@fire",
                        new { fire }
                    )
                )
                    .Should()
                    .Be(4);
            }
            (
                await connection.QuerySingleAsync<long>(
                    """
                    SELECT p.plays_1y FROM recording_popularity p
                    JOIN sources s ON s.uuid=p.uuid
                    JOIN source_tracks t ON t.source_id=s.id WHERE t.uuid=@otherShowTrack
                    """,
                    new { otherShowTrack }
                )
            ).Should().Be(3);

            var artist = UuidTypeId.Format("artist", artistUuid);
            var page = await GetJson(
                $"/api/v4/artists/{artist}/performances?song_id=song_00000101"
            );
            var replacement = page["items"]!
                .AsArray()
                .Single(item => item!["eligible_source_count"]!.GetValue<int>() == 1)!;
            replacement["popularity"]!["windows"]!["1y"]!["plays"]!
                .GetValue<int>()
                .Should()
                .Be(changedSong ? 2 : 3);
            replacement["track_ids"]!
                .AsArray()
                .Select(track => track!.GetValue<string>())
                .Should()
                .Equal(UuidTypeId.Format("track", otherShowTrack));
            var row = page["items"]!
                .AsArray()
                .Single(item => item!["eligible_source_count"]!.GetValue<int>() == 2)!;
            row["popularity"]!["windows"]!["1y"]!["plays"]!.GetValue<int>().Should().Be(4);
            row["representative"]!["popularity"]!["windows"]!["1y"]!["plays"]!
                .GetValue<int>()
                .Should()
                .Be(3);
            var song = await GetJson("/api/v4/songs/song_00000101");
            var songShow = song["shows"]!
                .AsArray()
                .Single(show => show!["show"]!["id"]!.ToString() == row["show_id"]!.ToString())!;
            var windows = songShow["song_popularity"]!["windows"]!;
            windows["1y"]!["plays"]!.GetValue<int>().Should().Be(4);
            foreach (var window in new[] { "48h", "7d", "30d" })
            {
                windows[window]!["plays"]!.GetValue<int>().Should().Be(1);
            }
        }
        finally
        {
            await MoveRecording(previousShow);
            await connection.ExecuteAsync(
                """
                UPDATE source_tracks SET title=@originalTitle WHERE uuid=@secondTrack;
                UPDATE source_tracks SET source_set_id=@replacedSet WHERE uuid=@replacedTrack;
                """,
                new
                {
                    secondTrack,
                    originalTitle,
                    replacedTrack,
                    replacedSet,
                }
            );
            if (changedSong)
            {
                await SetHistoricalSong(scarlet);
            }
            await connection.ExecuteAsync(
                "DELETE FROM source_track_plays WHERE source_track_uuid IN (@firstTrack,@secondTrack,@otherShowTrack,@replacedTrack) AND created_at IN (@firstPlay,@secondPlay,@recentPlay)",
                new
                {
                    firstTrack,
                    secondTrack,
                    otherShowTrack,
                    replacedTrack,
                    firstPlay,
                    secondPlay,
                    recentPlay = DateTime.SpecifyKind(recentPlay, DateTimeKind.Utc),
                }
            );
            await RefreshRollups();
            await RefreshRecent();
            await ClearCatalogPublication();
        }
    }
}
