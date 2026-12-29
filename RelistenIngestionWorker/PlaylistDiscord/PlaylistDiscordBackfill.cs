using Dapper;
using Npgsql;
using Relisten.Accounts.Contracts.Playlists;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Exceptions;

namespace RelistenIngestionWorker.PlaylistDiscord;

internal static class PlaylistDiscordBackfill
{
    internal static async Task<IEnumerable<string>> Read(string accounts)
    {
        await using var db = new NpgsqlConnection(accounts);
        // Later edits move updated_at. Use the first retained published summary,
        // falling back to creation if library history has been pruned.
        return await db.QueryAsync<string>(
            $"""
            WITH first_publication AS (
                SELECT playlist_json->>'playlist_id' AS playlist_id, min(changed_at) AS published_at
                FROM user_data.library_changes
                WHERE change_type = 'playlist_summary' AND playlist_json->>'published' = 'true'
                GROUP BY 1
            )
            SELECT p.id {PlaylistAnnouncement.PublicPlaylists}
            ORDER BY coalesce((SELECT published_at FROM first_publication WHERE playlist_id = p.id), p.created_at), p.id
            """
        );
    }

    public static async Task Run(string accounts, ITemporalClient? client)
    {
        foreach (var id in await Read(accounts))
        {
            if (client is null)
            {
                Console.WriteLine(
                    await PlaylistAnnouncement.Read(accounts, id, CancellationToken.None)
                );
                Console.WriteLine();
                continue;
            }

            var workflowId = PlaylistDiscordJob.Id(id);
            try
            {
                var run = await client.StartWorkflowAsync(
                    (PlaylistDiscordWorkflow workflow) => workflow.RunAsync(id),
                    new WorkflowOptions(workflowId, PlaylistDiscordJob.Queue)
                    {
                        IdReusePolicy = WorkflowIdReusePolicy.RejectDuplicate,
                    }
                );

                var message = await run.GetResultAsync();
                Console.WriteLine($"{workflowId} — {message ?? "No longer public"}");
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
            catch (WorkflowAlreadyStartedException)
            {
                // Leave live publications on their original 30-minute timer.
                Console.WriteLine($"{workflowId} — already scheduled or retained, skipping");
            }
        }
    }
}
