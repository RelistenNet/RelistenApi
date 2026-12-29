using Relisten.Accounts.Contracts.Playlists;
using Temporalio.Common;
using Temporalio.Workflows;

namespace RelistenIngestionWorker.PlaylistDiscord;

[Workflow(PlaylistDiscordJob.WorkflowName)]
public sealed class PlaylistDiscordWorkflow
{
    // The publisher sets StartDelay. Backfill runs immediately. The result is the
    // Discord message ID, or null when the playlist was no longer public.
    [WorkflowRun]
    public async Task<string?> RunAsync(string playlistId)
    {
        while (true)
        {
            var delivery = await Workflow.ExecuteActivityAsync(
                (PlaylistDiscordActivities activities) => activities.AnnouncePlaylist(playlistId),
                new ActivityOptions
                {
                    StartToCloseTimeout = TimeSpan.FromSeconds(60),
                    // A lost response could mean Discord already posted. Only retry a
                    // confirmed rejection, and recheck public access on each attempt.
                    RetryPolicy = new RetryPolicy { MaximumAttempts = 1 },
                }
            );
            if (delivery.RetryAfter is not { } delay)
            {
                return delivery.MessageId;
            }

            await Workflow.DelayAsync(delay);
        }
    }
}
