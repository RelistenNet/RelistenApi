using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using Temporalio.Activities;

namespace RelistenIngestionWorker.PlaylistDiscord;

internal sealed class PlaylistDiscordActivities(string accounts, HttpClient webhook)
{
    public static PlaylistDiscordActivities Create(string accounts, string url)
    {
        // Avoid HttpClientFactory request logging. The webhook path is a credential.
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(url),
            Timeout = TimeSpan.FromSeconds(10),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Relisten/1.0");
        return new(accounts, client);
    }

    internal sealed record Delivery(string? MessageId = null, TimeSpan? RetryAfter = null);

    [Activity]
    public async Task<Delivery> AnnouncePlaylist(string id)
    {
        var token = ActivityExecutionContext.Current.CancellationToken;
        string? content;
        try
        {
            content = await PlaylistAnnouncement.Read(accounts, id, token);
        }
        catch (NpgsqlException error)
        {
            ActivityExecutionContext.Current.Logger.LogError(
                error,
                "Could not check playlist visibility"
            );
            return new(RetryAfter: TimeSpan.FromSeconds(10));
        }

        if (content is null)
        {
            return new();
        }

        return await PostMessage(content, token);
    }

    private async Task<Delivery> PostMessage(string content, CancellationToken token)
    {
        // Only the message ID leaves the activity. Never propagate the secret webhook URL in exceptions.
        try
        {
            using var response = await webhook.PostAsJsonAsync(
                "?wait=true",
                new
                {
                    content,
                    flags = 4, // SUPPRESS_EMBEDS prevents a second preview of the playlist.
                    allowed_mentions = new { parse = Array.Empty<string>() },
                },
                token
            );

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return new(
                    RetryAfter: response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1)
                );
            }
            if (
                response.StatusCode
                is HttpStatusCode.Unauthorized
                    or HttpStatusCode.Forbidden
                    or HttpStatusCode.NotFound
            )
            {
                ActivityExecutionContext.Current.Logger.LogError(
                    "Discord rejected the playlist webhook with HTTP {Status}. Check the worker secret.",
                    (int)response.StatusCode
                );
                return new(RetryAfter: TimeSpan.FromMinutes(5));
            }

            response.EnsureSuccessStatusCode();
            var message = await response.Content.ReadFromJsonAsync<JsonElement>(token);
            return new(message.GetProperty("id").GetString() ?? throw new InvalidDataException());
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("Discord did not confirm playlist delivery.");
        }
    }
}
