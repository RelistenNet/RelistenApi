using Relisten.Accounts.Contracts.Playlists;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Exceptions;

namespace RelistenUserService.Playlists;

public sealed class PlaylistDiscordNotifier(
    ITemporalClient client,
    ILogger<PlaylistDiscordNotifier> logger
)
{
    public async Task Published(PlaylistId id)
    {
        // Publication already committed. Bound the lazy connection and the RPC independently of the caller.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            await client.Connection.ConnectAsync().WaitAsync(deadline.Token);
            await client.StartWorkflowAsync(
                PlaylistDiscordJob.WorkflowName,
                [id.Value],
                new WorkflowOptions(PlaylistDiscordJob.Id(id.Value), PlaylistDiscordJob.Queue)
                {
                    StartDelay = TimeSpan.FromMinutes(30),
                    IdReusePolicy = WorkflowIdReusePolicy.RejectDuplicate,
                    Rpc = new RpcOptions { CancellationToken = deadline.Token },
                }
            );
        }
        catch (WorkflowAlreadyStartedException)
        {
            // The playlist already has a pending or retained announcement.
        }
        catch (Exception error)
        {
            logger.LogWarning(
                error,
                "Could not schedule Discord announcement for {PlaylistId}",
                id
            );
        }
    }
}
