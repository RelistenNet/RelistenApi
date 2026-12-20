using Hangfire;
using Hangfire.Redis.StackExchange;
using Microsoft.Extensions.DependencyInjection;
using Relisten.Data;
using Relisten.Import;

namespace RelistenApiTests.Ingestion;

public partial class TestIngestionPersistence
{
    // Retired ScheduledService refresh methods intentionally do nothing.
    // Exercise the provider entry point in an isolated Redis queue.
    private async Task RunProviderJob(string? identifier)
    {
        var storage = new RedisStorage(
            host.Services.GetRequiredService<Relisten.RedisService>().connection,
            new RedisStorageOptions { Prefix = "recording-test-" + artistUuid.ToString("N") + ":" }
        );
        using var server = new BackgroundJobServer(
            new BackgroundJobServerOptions
            {
                WorkerCount = 1,
                Activator = new FixtureActivator(this),
            },
            storage
        );
        var client = new BackgroundJobClient(storage);
        var id = client.Enqueue<TestIngestionPersistence>(fixture =>
            fixture.ImportProviderJob(identifier)
        );
        using var connection = storage.GetConnection();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (true)
        {
            var state = connection.GetStateData(id);
            if (state?.Name == "Succeeded")
            {
                return;
            }
            if (state?.Name is "Failed" or "Scheduled")
            {
                Assert.Fail(state.Reason);
            }
            await Task.Delay(50, timeout.Token);
        }
    }

    private sealed class FixtureActivator(TestIngestionPersistence fixture) : JobActivator
    {
        public override object ActivateJob(Type type) =>
            type == typeof(TestIngestionPersistence) ? fixture : base.ActivateJob(type);
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task ImportProviderJob(string? identifier)
    {
        using var scope = host.Services.CreateScope();
        var artist = (
            await scope.ServiceProvider.GetRequiredService<ArtistService>().FindArtistById(artistId)
        )!;
        var importer = artist.upstream_sources.Single().upstream_source.importer!;
        importer.UseIngestionHttpClient(
            new HttpClient(new FixtureRedirectHandler(upstream.Address))
        );
        await scope
            .ServiceProvider.GetRequiredService<ImporterService>()
            .Import(artist, null, identifier, null);
    }
}
