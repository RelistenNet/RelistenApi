using System.Net.Http.Json;
using System.Text.Json;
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

    [Activity]
    public async Task<string?> AnnouncePlaylist(string id)
    {
        var token = ActivityExecutionContext.Current.CancellationToken;
        var payload = await PlaylistAnnouncement.Read(accounts, id, token);
        if (payload is null)
        {
            return null;
        }

        // Transport exceptions can contain the secret webhook URL. Keep it out of Temporal history.
        HttpResponseMessage response;
        try
        {
            response = await webhook.PostAsJsonAsync("?wait=true", payload, token);
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException("Discord did not confirm playlist delivery.");
        }

        using (response)
        {
            response.EnsureSuccessStatusCode();
            var message = await response.Content.ReadFromJsonAsync<JsonElement>(token);
            return message.GetProperty("id").GetString();
        }
    }
}
