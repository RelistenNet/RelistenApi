using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Extensions.Logging;
using Relisten.Api.Models;
using Relisten.Api.Models.Api.V4;
using Relisten.Catalog;
using Relisten.Search;

namespace Relisten.Services.Popularity;

public partial class PopularityService
{
    private async Task<CollectionPlayback[]> LoadCollections(
        List<Exception> failures,
        CancellationToken token
    )
    {
        try
        {
            var members = await CuratedCollectionReader.RecordingsByArtist(db, token);
            return members.Select(pair => new CollectionPlayback(pair.Key, pair.Value)).ToArray();
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            // An unavailable membership snapshot must not prevent ordinary artist refreshes.
            logger.LogWarning(error, "Could not load collection membership for popularity");
            failures.Add(error);
            return [];
        }
    }
}

/// <summary>Accumulates raw listening windows before the per-recording scores are rounded.</summary>
internal sealed class CollectionPlayback(Guid id, ILookup<Guid, Guid> members)
{
    private readonly HashSet<Guid> pending = members.Select(group => group.Key).ToHashSet();
    private PlayPopularity total;

    public Guid Id => id;
    public bool Complete => pending.Count == 0;

    public void IncludeArtist(Guid artist, IReadOnlyDictionary<Guid, PlayPopularity> recordings)
    {
        if (!pending.Remove(artist))
        {
            return;
        }

        foreach (var source in members[artist])
        {
            if (recordings.TryGetValue(source, out var playback))
            {
                total += playback;
            }
        }
    }

    public PopularityResource? Score(PopularityMetrics[] activeArtists)
    {
        if (!total.HasPlays)
        {
            return null;
        }

        var metrics = total.ToMetrics();
        if (total.Plays30d > 0 && activeArtists.Length > 0)
        {
            metrics.momentum_score = PopularityService.MomentumAgainstArtists(
                metrics,
                activeArtists
            );
        }
        else
        {
            metrics.trend_ratio = 0;
        }

        return V4CatalogProjection.ProjectPopularity(metrics);
    }
}

public sealed partial class PopularityStore
{
    internal async Task PublishCollections(
        CollectionPlayback[] collections,
        IEnumerable<PopularityMetrics> artists,
        DateTime generatedAt,
        CancellationToken token
    )
    {
        // A failed owner leaves its collections pending. Keep their last complete
        // scores while publishing unrelated collections, including newly quiet ones.
        var active = artists.Where(artist => artist.windows.days_30d.plays > 0).ToArray();
        var rows = collections
            .Where(c => c.Complete)
            .Select(c => new { uuid = c.Id, popularity = c.Score(active) })
            .ToArray();
        if (rows.Length == 0)
        {
            return;
        }

        await using var connection = db.CreateConnection(longTimeout: false, readOnly: false);
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO collection_popularity(uuid, generated_at, popularity)
                SELECT uuid, @generatedAt, popularity
                FROM jsonb_to_recordset(@rows::jsonb) AS scores(uuid uuid, popularity jsonb)
                ORDER BY uuid
                ON CONFLICT (uuid) DO UPDATE
                SET generated_at=EXCLUDED.generated_at, popularity=EXCLUDED.popularity
                WHERE collection_popularity.generated_at <= EXCLUDED.generated_at
                """,
                new { generatedAt, rows = JsonSerializer.Serialize(rows) },
                cancellationToken: token
            )
        );
    }
}
