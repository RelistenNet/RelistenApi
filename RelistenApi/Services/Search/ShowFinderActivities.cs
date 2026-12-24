using System;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Extensions.Logging;
using Relisten.Ingestion;
using Relisten.Normalization.Temporal;
using Temporalio.Activities;

namespace Relisten.Search;

internal sealed class ShowFinderActivities(DbService db, ILogger<ShowFinderActivities> logger)
{
    // The daily pass also covers deferred imports. Each artist commits independently
    // so a failed rebuild leaves its previous data intact and cannot block the rest.
    [Activity(SearchReindexStep.FinderActivity)]
    public async Task RebuildShowFinder(Guid? artist)
    {
        using var heartbeat = new ActivityHeartbeat();
        var token = ActivityExecutionContext.Current.CancellationToken;
        await using var connection = db.CreateConnection(longTimeout: true, readOnly: false);
        var approved = await connection.QueryAsync<Guid>(
            new CommandDefinition(
                """
                SELECT a.uuid FROM artists a JOIN features f ON f.artist_id=a.id
                WHERE f.norm_catalogue AND (@artist::uuid IS NULL OR a.uuid=@artist)
                """,
                new { artist },
                cancellationToken: token
            )
        );
        foreach (var id in approved)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        "SELECT norm.refresh_song_recording_stats(@id)",
                        new { id },
                        commandTimeout: 240,
                        cancellationToken: token
                    )
                );
            }
            catch (Exception error) when (!token.IsCancellationRequested && artist == null)
            {
                logger.LogError(error, "Daily Show Finder rebuild failed for {Artist}", id);
            }
        }
    }
}
