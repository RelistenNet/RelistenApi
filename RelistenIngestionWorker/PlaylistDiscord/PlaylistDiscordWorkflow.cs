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
    public Task<string?> RunAsync(string playlistId) =>
        Workflow.ExecuteActivityAsync(
            (PlaylistDiscordActivities activities) => activities.AnnouncePlaylist(playlistId),
            new ActivityOptions
            {
                StartToCloseTimeout = TimeSpan.FromMinutes(1),
                // A lost response can mean Discord already posted the message.
                RetryPolicy = new RetryPolicy { MaximumAttempts = 1 },
            }
        );
}
