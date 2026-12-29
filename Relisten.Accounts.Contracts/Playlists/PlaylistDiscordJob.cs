namespace Relisten.Accounts.Contracts.Playlists;

public static class PlaylistDiscordJob
{
    public const string Queue = "playlist-discord";
    public const string WorkflowName = "PlaylistDiscordWorkflow";

    // Live publication and the one-time backfill share Temporal's duplicate check.
    public static string Id(string playlistId) => $"playlist-discord-{playlistId}";
}
