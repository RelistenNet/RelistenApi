using System;
using System.Collections.Frozen;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Relisten.Catalog;

/// <summary>Estimates whether the leading reviews can satisfy an artist-wide search.</summary>
public sealed class ReviewSearchSample(
    DbService db,
    IConfiguration configuration,
    ILogger<ReviewSearchSample> logger
) : BackgroundService
{
    // This covers a 25-hit China Cat page on the launch catalog while keeping
    // the sample to about two million characters per API process.
    private const int Size = 320;
    private volatile FrozenDictionary<int, string[]>? _byArtist;

    // Only predict the access path. PostgreSQL still applies every filter and
    // ranks live rows even if the sample is stale or case folding differs.
    internal int ProbeSize(int artistId, CatalogReviewQuery query)
    {
        if (query.ShowUuid != null || query.Years != null)
        {
            return 0;
        }

        var sample = _byArtist;
        if (sample == null)
        {
            return Size / 2;
        }

        if (!sample.TryGetValue(artistId, out var reviews) || reviews.Length < query.Limit)
        {
            return 0;
        }

        // Only try a smaller prefix when we cannot predict literal matches.
        // Song aliases use PostgreSQL word boundaries.
        if (query.SongId != null)
        {
            return Size / 2;
        }

        if (
            query.Text is { } text
            && reviews
                .Where(body => body.Contains(text, StringComparison.OrdinalIgnoreCase))
                .Take(query.Limit)
                .Count() < query.Limit
        )
        {
            return 0;
        }

        return Size;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Skip the dedicated Hangfire process, which shares the API image.
        if (!configuration.GetValue("Search:RefreshQueryEvidence", true))
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Refresh(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "Could not refresh the review search sample");
            }

            // Keep the last good sample. Retry sooner if none has loaded yet.
            await Task.Delay(
                _byArtist == null ? TimeSpan.FromSeconds(30) : TimeSpan.FromHours(1),
                stoppingToken
            );
        }
    }

    internal async Task Refresh(CancellationToken token)
    {
        await using var connection = db.CreateReplicaConnection(commandTimeout: 2);
        var rows = await connection.QueryAsync<SampleRow>(
            new CommandDefinition(ReviewSearchSql.Sample(Size), cancellationToken: token)
        );
        _byArtist = rows.GroupBy(row => row.ArtistId)
            .ToFrozenDictionary(
                group => group.Key,
                group => group.Select(row => row.Body).ToArray()
            );
    }

    private sealed record SampleRow(int ArtistId, string Body);
}
