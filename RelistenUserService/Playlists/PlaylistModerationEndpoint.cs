using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RelistenUserService.Playlists;

/// <summary>The Admin pod sends explicit desired states over a private listener.</summary>
internal static class PlaylistModerationEndpoint
{
    public const int Port = 8083;

    private sealed record Command(string Action, string Id, string Actor, string? Version = null);

    public static async Task HandleAsync(HttpContext context, string? key)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers.CacheControl = "private, no-store";
        if (key is null || request.Method != "POST" || request.Path != "/playlist-moderation")
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (
            !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(request.Headers.Authorization.ToString()),
                Encoding.UTF8.GetBytes($"Bearer {key}")
            )
        )
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var cancellation = context.RequestAborted;
        var command = await ReadCommandAsync(request, cancellation);
        if (command is null)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var service = context.RequestServices.GetRequiredService<PlaylistModerationService>();
        bool changed;
        try
        {
            if (
                command.Action == "close-report"
                && PlaylistReportId.TryParse(command.Id, out var report)
            )
            {
                changed = await service.CloseReportAsync(report, cancellation);
            }
            else if (
                command.Action is "take-down" or "lift-takedown"
                && PlaylistId.TryParse(command.Id, out var playlist)
                && !string.IsNullOrEmpty(command.Version)
            )
            {
                changed = await service.SetTakedownAsync(
                    playlist,
                    command.Action == "take-down",
                    cancellation,
                    command.Version
                );
            }
            else
            {
                response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
        }
        catch (PlaylistException error)
        {
            response.StatusCode = error.Status;
            return;
        }

        context
            .RequestServices.GetRequiredService<ILogger<PlaylistModerationService>>()
            .LogInformation(
                "Admin {Actor} requested {Action} for {Id}, changed={Changed}",
                command.Actor,
                command.Action,
                command.Id,
                changed
            );
        await response.WriteAsJsonAsync(new { changed }, cancellation);
    }

    private static async Task<Command?> ReadCommandAsync(
        HttpRequest request,
        CancellationToken cancellation
    )
    {
        if (!request.HasJsonContentType() || request.ContentLength is not (> 0 and <= 2048))
        {
            return null;
        }
        Command? command;
        try
        {
            command = await request.ReadFromJsonAsync<Command>(PlaylistJson.Options, cancellation);
        }
        catch (JsonException)
        {
            return null;
        }
        if (
            command is null
            || string.IsNullOrWhiteSpace(command.Actor)
            || command.Actor.Any(char.IsControl)
        )
        {
            return null;
        }

        return command;
    }
}
