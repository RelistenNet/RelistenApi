using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Relisten.Accounts.Contracts.Playlists;
using RelistenIngestionWorker.PlaylistDiscord;
using RelistenUserService.Playlists;
using Temporalio.Testing;
using Temporalio.Worker;

namespace RelistenUserServiceTests;

public sealed partial class TestPlaylistApi
{
    [Test]
    public async Task Discord_announces_only_playlists_still_public_after_the_grace_period()
    {
        var artist = await SeedArtistAsync(420);
        var published = PlaylistOf(artist.Tracks) with
        {
            Metadata = new("Discovery playlist", "My *favorite* version."),
        };
        await Send(HttpMethod.Post, "/v1/playlists", published);
        var withdrawn = await Create(1);

        await using var temporal = await WorkflowEnvironment.StartTimeSkippingAsync();
        var discord = new Discord();
        using var http = new HttpClient(discord)
        {
            BaseAddress = new Uri("https://discord.test/webhook"),
        };
        using var worker = new TemporalWorker(
            temporal.Client,
            new TemporalWorkerOptions(PlaylistDiscordJob.Queue)
                .AddWorkflow<PlaylistDiscordWorkflow>()
                .AddAllActivities(new PlaylistDiscordActivities(_database.ConnectionString, http))
        );
        await using var db = _database.CreateContext();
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

        await writes.SetPublicationAsync(_user, withdrawn.PlaylistId, new(1, true), default);
        var publication = await writes.SetPublicationAsync(
            _user,
            published.PlaylistId,
            new(1, true),
            default
        );
        (await PlaylistDiscordBackfill.Read(_database.ConnectionString))
            .Should()
            .ContainInOrder(withdrawn.PlaylistId.Value, published.PlaylistId.Value);
        await writes.SetPublicationAsync(_user, withdrawn.PlaylistId, new(1, false), default);

        await worker.ExecuteAsync(async () =>
        {
            await temporal.DelayAsync(TimeSpan.FromMinutes(29));
            discord.Messages.Should().BeEmpty();

            await temporal.DelayAsync(TimeSpan.FromMinutes(2));
            var live = temporal.Client.GetWorkflowHandle(
                PlaylistDiscordJob.Id(published.PlaylistId.Value)
            );
            var hidden = temporal.Client.GetWorkflowHandle(
                PlaylistDiscordJob.Id(withdrawn.PlaylistId.Value)
            );
            (await live.GetResultAsync<string>()).Should().Be("999");
            (await hidden.GetResultAsync<string?>()).Should().BeNull();

            await notifier.Published(published.PlaylistId);
            await temporal.DelayAsync(TimeSpan.FromMinutes(31));
            var message = discord.Messages.Should().ContainSingle().Which;
            var embed = message.GetProperty("embeds").EnumerateArray().Single();
            embed.GetProperty("title").GetString().Should().Be("Discovery playlist");
            embed
                .GetProperty("url")
                .GetString()
                .Should()
                .Be($"https://relisten.net/playlists/{publication.PublicCode}");
            embed.GetProperty("description").GetString().Should().Be("My *favorite* version.");
            embed
                .GetProperty("author")
                .GetProperty("name")
                .GetString()
                .Should()
                .Contain("Discovery artist");
            var fields = embed
                .GetProperty("fields")
                .EnumerateArray()
                .ToDictionary(
                    field => field.GetProperty("name").GetString()!,
                    field => field.GetProperty("value").GetString()
                );
            fields["Tracks"].Should().Be("1");
            fields["Duration"].Should().Be("7m");
            message
                .GetProperty("allowed_mentions")
                .GetProperty("parse")
                .GetArrayLength()
                .Should()
                .Be(0);
        });
    }

    private sealed class Discord : HttpMessageHandler
    {
        public List<JsonElement> Messages { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken token
        )
        {
            Messages.Add(await request.Content!.ReadFromJsonAsync<JsonElement>(token));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = "999" }) };
        }
    }
}
