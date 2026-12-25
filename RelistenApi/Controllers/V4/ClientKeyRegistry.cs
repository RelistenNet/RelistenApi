using System;
using System.Collections.Frozen;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Relisten.Controllers.V4;

internal sealed class ClientKeyOptions
{
    public bool Enforce { get; set; }
    public string? Environment { get; set; }
    public string[] LegacyUserAgents { get; set; } = [];
    public DateTimeOffset? LegacyUntilUtc { get; set; }
}

internal sealed record ClientKeyOwner(string IntegrationId, string Fingerprint);

internal sealed record ClientKeySnapshot(
    FrozenDictionary<string, ClientKeyOwner> Owners,
    DateTimeOffset LoadedAt
);

/// <summary>Each replica publishes complete snapshots. A failed read never clears a good one.</summary>
internal sealed class ClientKeyRegistry(
    DbService db,
    IHostEnvironment host,
    IOptions<ClientKeyOptions> options,
    ILogger<ClientKeyRegistry> logger,
    IMeterFactory meters
) : BackgroundService
{
    private readonly string environment = (
        options.Value.Environment ?? host.EnvironmentName
    ).ToLowerInvariant();
    private volatile ClientKeySnapshot? current;
    public ClientKeySnapshot? Current => current;
    public bool IsReady => !options.Value.Enforce || current is not null;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        meters
            .Create("Relisten.Catalog")
            .CreateObservableGauge(
                "catalog.client_keys.refresh_age",
                () =>
                    current is { } snapshot
                        ? (DateTimeOffset.UtcNow - snapshot.LoadedAt).TotalSeconds
                        : -1,
                "s"
            );
        await RefreshAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RefreshAsync(stoppingToken);
        }
    }

    internal async Task RefreshAsync(CancellationToken token)
    {
        try
        {
            // A single small primary read avoids adding replica lag to revocations.
            await using var connection = db.CreatePrimaryConnection(commandTimeout: 5);
            var rows = await connection.QueryAsync<(
                string Key,
                string Integration,
                string Fingerprint
            )>(
                new CommandDefinition(
                    "SELECT key_id, integration_id, fingerprint FROM api_access.active_keys WHERE environment = @environment",
                    new { environment },
                    cancellationToken: token
                )
            );
            current = new ClientKeySnapshot(
                rows.ToFrozenDictionary(
                    row => row.Key,
                    row => new ClientKeyOwner(row.Integration, row.Fingerprint),
                    StringComparer.Ordinal
                ),
                DateTimeOffset.UtcNow
            );
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            logger.LogError(
                error,
                "Catalog client key refresh failed for {Environment}. Last success {LastRefreshUtc}",
                environment,
                current?.LoadedAt
            );
        }
    }
}
