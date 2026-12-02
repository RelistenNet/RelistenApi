using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NUnit.Framework;
using Relisten.Accounts.Contracts.History;
using RelistenIngestionWorker.AccountDeletion;
using RelistenUserService.Sonos;

namespace RelistenUserServiceTests;

public sealed partial class TestPlayHistoryApi
{
    private const string ReadPath = "/v1/history/plays";

    [Test]
    public async Task Read_only_account_can_download_the_wire_fixture()
    {
        var fixture = Path.Combine(
            TestContext.CurrentContext.TestDirectory,
            "Fixtures/play-history-page.v1.json"
        );
        var expected = JsonNode.Parse(await File.ReadAllTextAsync(fixture))!;
        await using var connection = NewConnection();
        foreach (var item in expected["plays"]!.AsArray())
        {
            await SeedLegacyPlayAsync(connection, _user, item!.Deserialize<PlayUpload>(Json)!);
        }

        using var anonymous = await _http.GetAsync(ReadPath);
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var response = await GetHistoryAsync(readOnly: true);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var actual = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        actual["next_cursor"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
        expected["next_cursor"] = actual["next_cursor"]!.GetValue<string>();
        JsonNode
            .DeepEquals(actual, expected)
            .Should()
            .BeTrue("the mobile fixture mirrors the exact wire response: {0}", actual);
    }

    [Test]
    public async Task Pages_all_revision_zero_rows_and_resumes_after_late_uploads()
    {
        var older = NewPlay();
        var newer = older with { QualifiedAt = older.QualifiedAt.AddSeconds(1) };
        await using var connection = NewConnection();
        await SeedLegacyPlayAsync(connection, _user, newer);
        await SeedLegacyPlayAsync(connection, _user, older);

        var first = await ReadPageAsync("?limit=1");
        first.HasMore.Should().BeTrue();
        first
            .Plays.Should()
            .ContainSingle()
            .Which.QualifiedAt.Should()
            .Be($"{older.QualifiedAt:yyyy-MM-ddTHH:mm:ss}.000000Z");
        var last = await ReadPageAsync($"?after={first.NextCursor}&limit=1");
        last.HasMore.Should().BeFalse();
        last.Plays.Should()
            .ContainSingle()
            .Which.QualifiedAt.Should()
            .Be($"{newer.QualifiedAt:yyyy-MM-ddTHH:mm:ss}.000000Z");

        var empty = await ReadPageAsync($"?after={last.NextCursor}");
        empty.Plays.Should().BeEmpty();
        empty.HasMore.Should().BeFalse();

        var late = NewPlay(older.QualifiedAt.AddDays(-10));
        await UploadAsync(new PlayBatchUpload(1, [late]));
        var incremental = await ReadPageAsync($"?after={empty.NextCursor}");
        incremental.Plays.Should().ContainSingle().Which.PlayId.Should().Be(late.PlayId.Value);
    }

    [Test]
    public async Task Read_isolates_accounts_and_rejects_foreign_tampered_and_old_cursors()
    {
        var otherUser = await _database.CreateUserAsync($"listener_{Guid.NewGuid():N}"[..30]);
        var mine = NewPlay();
        await using var connection = NewConnection();
        await SeedLegacyPlayAsync(connection, _user, mine);
        await SeedLegacyPlayAsync(connection, otherUser, NewPlay());

        var page = await ReadPageAsync();
        page.Plays.Should().ContainSingle().Which.PlayId.Should().Be(mine.PlayId.Value);
        var tampered = (page.NextCursor[0] == 'A' ? "B" : "A") + page.NextCursor[1..];
        using var unreadable = await GetHistoryAsync($"?after={tampered}");
        using var foreign = await GetHistoryAsync($"?after={page.NextCursor}", otherUser);
        await AssertProblemAsync(unreadable, HttpStatusCode.Gone, "sync_cursor_expired");
        await AssertProblemAsync(foreign, HttpStatusCode.Gone, "sync_cursor_expired");

        await connection.ExecuteAsync(
            "UPDATE user_data.history_generation SET value = @generation WHERE id = 1",
            new { generation = Guid.CreateVersion7().ToString() }
        );
        using var oldGeneration = await GetHistoryAsync($"?after={page.NextCursor}");
        await AssertProblemAsync(oldGeneration, HttpStatusCode.Gone, "sync_cursor_expired");
        (await ReadPageAsync())
            .Plays.Should()
            .ContainSingle()
            .Which.PlayId.Should()
            .Be(mine.PlayId.Value);
    }

    [TestCase("?unexpected=true")]
    [TestCase("?limit=0")]
    [TestCase("?limit=1001")]
    [TestCase("?limit=one")]
    [TestCase("?limit=1&limit=2")]
    [TestCase("?after=a&after=b")]
    public async Task Invalid_read_query_returns_422(string query)
    {
        using var response = await GetHistoryAsync(query);
        await AssertProblemAsync(response, HttpStatusCode.UnprocessableEntity, "invalid_request");
    }

    [TestCase(false, TestName = "An_upload_waits_for_an_open_upload_before_advancing_history")]
    [TestCase(true, TestName = "A_Sonos_report_waits_for_an_open_upload_before_advancing_history")]
    public async Task Writers_commit_in_the_order_a_reader_pulls_them(bool sonos)
    {
        var empty = await ReadPageAsync();
        empty.Plays.Should().BeEmpty();
        var seed = NewPlay();
        await UploadAsync(new PlayBatchUpload(1, [seed]));
        // With state already committed, ON CONFLICT cannot serialize the next two writers.
        var before = await ReadPageAsync($"?after={empty.NextCursor}");
        before.Plays.Should().ContainSingle().Which.PlayId.Should().Be(seed.PlayId.Value);

        var first = NewPlay();
        var second = NewPlay(first.QualifiedAt.AddDays(-1));
        var queue = sonos ? await SeedSonosQueueAsync(second.TrackId) : null;

        await using var blocker = NewConnection();
        await blocker.OpenAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        // Stop the first upload after it locks history but before its write can commit.
        await blocker.ExecuteAsync(
            "LOCK TABLE public.source_track_plays IN SHARE MODE",
            transaction: transaction
        );
        var firstWrite = UploadAsync(new PlayBatchUpload(1, [first]));
        var firstWriter = (await WaitForBlockedBackendsAsync(blocker.ProcessID)).Single();
        var secondWrite = queue is null
            ? UploadAsync(new PlayBatchUpload(1, [second]))
            : RecordSonosAsync(queue);
        await WaitForBlockedBackendsAsync(firstWriter);

        (await ReadPageAsync($"?after={before.NextCursor}")).Plays.Should().BeEmpty();
        await transaction.CommitAsync();
        await Task.WhenAll(firstWrite, secondWrite);

        var firstPage = await ReadPageAsync($"?after={before.NextCursor}&limit=1");
        firstPage.HasMore.Should().BeTrue();
        firstPage.Plays.Should().ContainSingle().Which.PlayId.Should().Be(first.PlayId.Value);
        var secondPage = await ReadPageAsync($"?after={firstPage.NextCursor}&limit=1");
        secondPage.HasMore.Should().BeFalse();
        var secondPlay = secondPage.Plays.Should().ContainSingle().Which;
        secondPlay.TrackId.Should().Be(second.TrackId);
        secondPlay.AppType.Should().Be(sonos ? (short)3 : second.AppType);
    }

    [Test]
    public async Task Purge_can_finish_while_both_writers_wait_for_the_account()
    {
        var original = NewPlay();
        await UploadAsync(new PlayBatchUpload(1, [original]));
        var phonePlay = NewPlay();
        var sonosPlay = NewPlay();
        var queue = await SeedSonosQueueAsync(sonosPlay.TrackId);

        await using var blocker = NewConnection();
        await blocker.OpenAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        // Stop purge after it takes the account lock, before it deletes any rows.
        await blocker.ExecuteAsync(
            "LOCK TABLE identity.openiddict_tokens IN SHARE MODE",
            transaction: transaction
        );
        var purge = new AccountPurge(_database.ConnectionString).RunForUserAsync(
            _user.Value,
            CancellationToken.None
        );
        var purger = (await WaitForBlockedBackendsAsync(blocker.ProcessID)).Single();
        var phoneWrite = PostAsync(_http, new PlayBatchUpload(1, [phonePlay]));
        var sonosWrite = RecordSonosAsync(queue);
        await WaitForBlockedBackendsAsync(purger, count: 2);
        await transaction.CommitAsync();

        await Task.WhenAll(purge, phoneWrite, sonosWrite);
        using var response = await phoneWrite;
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await AnonymousPlaysAsync(blocker, phonePlay)).Should().BeEmpty();
        (await AnonymousPlaysAsync(blocker, sonosPlay)).Should().BeEmpty();
        (
            await blocker.QuerySingleAsync<bool>(
                """
                SELECT EXISTS (SELECT FROM user_data.plays WHERE user_id = @user)
                    OR EXISTS (SELECT FROM user_data.play_history_states WHERE user_id = @user)
                    OR EXISTS (SELECT FROM user_data.sonos_playback_reports WHERE queue_id = @queueId)
                """,
                new { user = _user.Value, queueId = queue.Id }
            )
        ).Should().BeFalse();
    }

    [Test]
    public async Task Migration_keeps_existing_rowstore_and_columnstore_plays_at_revision_zero()
    {
        var database = new PostgresIntegrationDatabase();
        try
        {
            await database.StartAsync("20261129193658_DropWebSessionShapeConstraint");
            var user = await database.CreateUserAsync("migration_listener");
            var recent = NewPlay();
            var archived = NewPlay(recent.QualifiedAt.AddYears(-1));
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await SeedLegacyPlayAsync(connection, user, recent);
            await SeedLegacyPlayAsync(connection, user, archived);
            await CompressPlayChunkAsync(connection, archived.PlayId);

            await using var context = database.CreateContext();
            await context.GetService<IMigrator>().MigrateAsync();

            (await connection.QueryAsync<long>("SELECT history_revision FROM user_data.plays"))
                .Should()
                .Equal(0L, 0L);
            (
                await connection.QueryAsync<bool>(
                    "SELECT is_compressed FROM timescaledb_information.chunks WHERE hypertable_name = 'plays'"
                )
            )
                .Should()
                .BeEquivalentTo(new[] { true, false });
        }
        finally
        {
            await database.StopAsync();
        }
    }

    private async Task<PlayHistoryPage> ReadPageAsync(string query = "")
    {
        using var response = await GetHistoryAsync(query);
        response
            .StatusCode.Should()
            .Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var page = (await response.Content.ReadFromJsonAsync<PlayHistoryPage>(Json))!;
        page.NextCursor.Should().NotBeNullOrWhiteSpace();
        return page;
    }

    private async Task<HttpResponseMessage> GetHistoryAsync(
        string query = "",
        UserId? user = null,
        bool readOnly = false
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ReadPath + query);
        request.Headers.Add("X-Proof-Account", (user ?? _user).Value);
        if (readOnly)
        {
            request.Headers.Add("X-Proof-Read-Only", "true");
        }
        return await _http.SendAsync(request);
    }

    private static async Task AssertProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string code
    )
    {
        response.StatusCode.Should().Be(status);
        (await response.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("code")
            .GetString()
            .Should()
            .Be(code);
    }

    private Task<long> ReadRevisionAsync(NpgsqlConnection connection) =>
        connection.QuerySingleAsync<long>(
            "SELECT revision FROM user_data.play_history_states WHERE user_id = @user",
            new { user = _user.Value }
        );

    private static async Task CompressPlayChunkAsync(NpgsqlConnection connection, PlayId playId)
    {
        var chunk = await connection.QuerySingleAsync<string>(
            "SELECT tableoid::regclass::text FROM user_data.plays WHERE play_id = @id",
            new { id = playId.Value }
        );
        await connection.ExecuteAsync(
            "CALL public.convert_to_columnstore(CAST(@chunk AS regclass))",
            new { chunk }
        );
        (
            await connection.QuerySingleAsync<bool>(
                """
                SELECT is_compressed FROM timescaledb_information.chunks
                WHERE format('%I.%I', chunk_schema, chunk_name) = @chunk
                """,
                new { chunk }
            )
        ).Should().BeTrue();
    }

    private static Task SeedLegacyPlayAsync(
        NpgsqlConnection connection,
        UserId user,
        PlayUpload play
    ) =>
        connection.ExecuteAsync(
            """
            INSERT INTO user_data.plays
                (user_id, play_id, track_id, qualified_at, started_at, received_at,
                 app_type, offline, origin, playlist_id, playlist_entry_id, catalog_duration_ms)
            VALUES (@userId, @playId, @TrackId, @QualifiedAt, @StartedAt, now(),
                    @AppType, @Offline, @origin, @playlistId, @playlistEntryId, @CatalogDurationMs)
            """,
            new
            {
                userId = user.Value,
                playId = play.PlayId.Value,
                play.TrackId,
                play.QualifiedAt,
                play.StartedAt,
                play.AppType,
                play.Offline,
                origin = play.Origin == "live" ? 1 : 2,
                playlistId = play.PlaylistId?.Value,
                playlistEntryId = play.PlaylistEntryId?.Value,
                play.CatalogDurationMs,
            }
        );

    private async Task<SonosQueue> SeedSonosQueueAsync(string trackId)
    {
        var queue = new SonosQueue
        {
            Id = Guid.NewGuid(),
            UserId = _user,
            SessionId = SessionId.New(),
            ItemsJson = JsonSerializer.Serialize(
                new[]
                {
                    new QueueTrack(
                        "item",
                        new(new("Relisten", $"TrackU:{trackId}"), "Track", 300_000, "audio/mpeg")
                    ),
                },
                SonosHandoff.QueueJson
            ),
        };
        await using var connection = NewConnection();
        await connection.ExecuteAsync(
            """
            INSERT INTO user_data.sonos_queues
                (id, user_id, session_id, group_id, household_id, request_hash, credential_hash, items_json, expires_at, status)
            VALUES (@Id, @userId, @sessionId, 'office', 'home', 'request', 'credential', @ItemsJson, now() + interval '1 hour', 'loaded')
            """,
            new
            {
                queue.Id,
                userId = queue.UserId.Value,
                sessionId = queue.SessionId.Value,
                queue.ItemsJson,
            }
        );
        return queue;
    }

    private async Task RecordSonosAsync(SonosQueue queue)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var reports = scope.ServiceProvider.GetRequiredService<SonosPlaybackReports>();
        var report = JsonSerializer.SerializeToElement(
            new
            {
                items = new[]
                {
                    new
                    {
                        reportId = Guid.NewGuid(),
                        id = "item",
                        durationPlayedMillis = 180_000,
                    },
                },
            }
        );
        await reports.RecordAsync(queue, report, CancellationToken.None);
    }

    private async Task<int[]> WaitForBlockedBackendsAsync(int blocker, int count = 1)
    {
        await using var observer = NewConnection();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!deadline.IsCancellationRequested)
        {
            var waiting = (
                await observer.QueryAsync<int>(
                    """
                    SELECT pid FROM pg_stat_activity
                    WHERE datname = current_database() AND @blocker = ANY(pg_blocking_pids(pid))
                    """,
                    new { blocker }
                )
            ).ToArray();
            if (waiting.Length >= count)
            {
                return waiting;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException($"Expected {count} backend(s) blocked by {blocker}.");
    }
}
