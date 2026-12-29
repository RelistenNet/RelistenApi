using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Relisten.Accounts.Contracts.Identifiers;
using Relisten.Accounts.Contracts.Playlists;
using Relisten.Identifiers;
using RelistenIngestionWorker.PlaylistDiscord;
using RelistenUserService.Playlists;
using RelistenUserService.Playlists.Entities;
using Temporalio.Activities;
using Temporalio.Client;
using Temporalio.Exceptions;
using Temporalio.Testing;
using Temporalio.Worker;

namespace RelistenUserServiceTests;

[TestFixture]
public sealed class TestPlaylistDiscord
{
    private readonly PostgresIntegrationDatabase database = new();

    [OneTimeSetUp]
    public async Task Start()
    {
        await database.StartAsync();
        await database.LoadCatalogSchemaAsync();
    }

    [OneTimeTearDown]
    public Task Stop() => database.StopAsync();

    [Test]
    public async Task PublishDelaysDeliveryAndRechecksVisibility()
    {
        await using var temporal = await WorkflowEnvironment.StartTimeSkippingAsync();
        var handler = new Discord();
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://discord.com/api/webhooks/1/test"),
        };
        var activities = new PlaylistDiscordActivities(database.ConnectionString, http);
        using var worker = new TemporalWorker(
            temporal.Client,
            new TemporalWorkerOptions(PlaylistDiscordJob.Queue)
                .AddWorkflow<PlaylistDiscordWorkflow>()
                .AddAllActivities(activities)
        );
        var owner = await database.CreateUserAsync("curator");
        await using var db = database.CreateContext();
        var notifier = new PlaylistDiscordNotifier(
            temporal.Client,
            NullLogger<PlaylistDiscordNotifier>.Instance
        );
        var writes = new PlaylistWriteService(
            db,
            new(db),
            new(db),
            TimeProvider.System,
            new(http),
            discord: notifier
        );
        var first = Draft(owner);
        var second = Draft(owner);
        await AddRecording(db, second);
        db.Playlists.AddRange(first, second);
        await db.SaveChangesAsync();

        var published = await writes.SetPublicationAsync(owner, second.Id, new(1, true), default);
        await writes.SetPublicationAsync(owner, first.Id, new(1, true), default);
        (await PlaylistDiscordBackfill.Read(database.ConnectionString))
            .Should()
            .Equal(second.Id.Value, first.Id.Value);
        await writes.SetPublicationAsync(owner, first.Id, new(1, false), default);

        await worker.ExecuteAsync(async () =>
        {
            var announced = temporal.Client.GetWorkflowHandle(
                PlaylistDiscordJob.Id(second.Id.Value)
            );
            var withdrawn = temporal.Client.GetWorkflowHandle(
                PlaylistDiscordJob.Id(first.Id.Value)
            );
            await temporal.DelayAsync(TimeSpan.FromMinutes(31));
            (await announced.GetResultAsync<string>().WaitAsync(TimeSpan.FromSeconds(15)))
                .Should()
                .Be("999");
            var events = (await announced.FetchHistoryAsync()).Events;
            var sent = events.Single(e => e.ActivityTaskScheduledEventAttributes != null);
            (sent.EventTime.ToDateTime() - events.First().EventTime.ToDateTime())
                .Should()
                .BeGreaterThanOrEqualTo(TimeSpan.FromMinutes(30));
            (await withdrawn.GetResultAsync<string?>()).Should().BeNull();
            await notifier.Published(second.Id);
            (
                await temporal
                    .Client.GetWorkflowHandle(PlaylistDiscordJob.Id(second.Id.Value))
                    .GetResultAsync<string>()
            )
                .Should()
                .Be("999");
            var message = handler.Messages.Should().ContainSingle().Which;
            message
                .GetProperty("content")
                .GetString()
                .Should()
                .Be(
                    $"**[@everyone](https://relisten.net/playlists/{published.PublicCode})** by curator\n1 track · 7m\nPhish\n2020-01-01"
                );
            message
                .GetProperty("allowed_mentions")
                .GetProperty("parse")
                .GetArrayLength()
                .Should()
                .Be(0);
            message.GetProperty("flags").GetInt32().Should().Be(4);
            handler.Url.Should().Be("https://discord.com/api/webhooks/1/test?wait=true");
        });
    }

    [Test]
    public async Task BackfillRetriesARejectionButNotALostResponse()
    {
        await using var temporal = await WorkflowEnvironment.StartTimeSkippingAsync();
        var delivery = new DeliveryProbe();
        using var worker = new TemporalWorker(
            temporal.Client,
            new TemporalWorkerOptions(PlaylistDiscordJob.Queue)
                .AddWorkflow<PlaylistDiscordWorkflow>()
                .AddAllActivities(delivery)
        );

        await worker.ExecuteAsync(async () =>
        {
            var run = await temporal.Client.StartWorkflowAsync(
                (PlaylistDiscordWorkflow workflow) => workflow.RunAsync("example"),
                new WorkflowOptions(PlaylistDiscordJob.Id("example"), PlaylistDiscordJob.Queue)
            );
            Assert.ThrowsAsync<WorkflowFailedException>(() =>
                run.GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10))
            );
            delivery.Attempts.Should().Be(2);
            var history = (await run.FetchHistoryAsync()).Events;
            var elapsed =
                history.Last().EventTime.ToDateTime() - history.First().EventTime.ToDateTime();
            elapsed
                .Should()
                .BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(5))
                .And.BeLessThan(TimeSpan.FromMinutes(1));
        });
    }

    internal sealed class DeliveryProbe
    {
        public int Attempts { get; private set; }

        [Activity]
        public PlaylistDiscordActivities.Delivery AnnouncePlaylist(string id)
        {
            if (++Attempts == 1)
            {
                return new(RetryAfter: TimeSpan.FromSeconds(5));
            }

            throw new IOException("Lost response");
        }
    }

    private static async Task AddRecording(
        RelistenUserService.Persistence.AccountsDbContext db,
        Playlist playlist
    )
    {
        var track = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO artists (id, uuid, name, slug, updated_at)
                VALUES (1, gen_random_uuid(), 'Phish', 'phish', now());
            INSERT INTO shows (id, uuid, artist_id, date, display_date, updated_at)
                VALUES (1, gen_random_uuid(), 1, '2020-01-01', '2020-01-01', now());
            INSERT INTO sources (id, uuid, artist_id, show_id, is_soundboard, is_remaster,
                                 upstream_identifier, has_jamcharts, display_date, updated_at)
                VALUES (1, gen_random_uuid(), 1, 1, false, false, 'source', false, '2020-01-01', now());
            INSERT INTO source_tracks (id, uuid, artist_id, source_id, track_position, title, slug, mp3_url, duration, updated_at)
                VALUES (1, {track}, 1, 1, 1, 'Track', 'track', 'https://example.test/track.mp3', 420, now());
            """
        );
        var segment = PlaylistSegmentId.New();
        db.Add(
            new PlaylistSegment
            {
                Id = segment,
                PlaylistId = playlist.Id,
                Rank = "a",
            }
        );
        db.Add(
            new PlaylistEntry
            {
                Id = PlaylistEntryId.New(),
                PlaylistId = playlist.Id,
                SegmentId = segment,
                TrackId = new TrackId(track).ToString(),
                Rank = "b",
            }
        );
        playlist.EntryCount = playlist.TrackCount = 1;
        playlist.CatalogDurationSeconds = 420;
        playlist.CatalogIndexedRevision = playlist.Revision;
    }

    private static Playlist Draft(UserId owner) =>
        new()
        {
            Id = PlaylistId.New(),
            OwnerId = owner,
            Name = "@everyone",
            Revision = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    private sealed class Discord : HttpMessageHandler
    {
        public List<JsonElement> Messages { get; } = [];
        public string? Url { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken token
        )
        {
            Url = request.RequestUri!.AbsoluteUri;
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Messages.Add(body);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = "999" }) };
        }
    }
}
