using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Npgsql;
using Relisten.Identifiers;

namespace RelistenIngestionWorker.PlaylistDiscord;

internal static class PlaylistAnnouncement
{
    // Match PlaylistVisibility.Public, including account deletion and moderation.
    internal const string PublicPlaylists = """
        FROM user_data.playlists p JOIN identity.users u ON u.id = p.owner_id
        WHERE p.published AND NOT p.archived AND NOT p.taken_down AND u.status = 'active'
        """;

    private sealed class Playlist
    {
        public required string Code { get; init; }
        public required string Name { get; init; }
        public string? Description { get; init; }
        public required string Creator { get; init; }
        public int Tracks { get; init; }
        public int Seconds { get; init; }
        public required string[] TrackIds { get; init; }
    }

    private sealed record Recording(string Artist, string? ShowDate);

    public static async Task<JsonElement?> Read(string accounts, string id, CancellationToken token)
    {
        await using var db = new NpgsqlConnection(accounts);
        await db.OpenAsync(token);
        var playlist = await db.QuerySingleOrDefaultAsync<Playlist>(
            new CommandDefinition(
                $"""
                SELECT p.public_code AS "Code", p.name AS "Name", p.description AS "Description", u.username AS "Creator",
                       p.track_count AS "Tracks",
                       CASE WHEN p.catalog_indexed_revision = p.revision THEN p.catalog_duration_seconds ELSE 0 END AS "Seconds",
                       ARRAY(SELECT e.track_id FROM user_data.playlist_entries e
                             JOIN user_data.playlist_segments s ON s.id = e.segment_id AND s.playlist_id = e.playlist_id
                             WHERE e.playlist_id = p.id AND NOT e.deleted AND NOT s.deleted AND e.track_id IS NOT NULL) AS "TrackIds"
                {PublicPlaylists} AND p.id = @id
                """,
                new { id },
                cancellationToken: token
            )
        );
        if (playlist is null)
        {
            return null;
        }

        var tracks = playlist.TrackIds.Select(value => TrackId.Parse(value).Value).ToArray();
        var recordings = (
            await db.QueryAsync<Recording>(
                new CommandDefinition(
                    """
                    SELECT a.name AS "Artist", h.display_date AS "ShowDate"
                    FROM unnest(@tracks::uuid[]) entry(uuid)
                    JOIN public.source_tracks t ON t.uuid = entry.uuid
                    JOIN public.artists a ON a.id = t.artist_id
                    LEFT JOIN public.sources s ON s.id = t.source_id
                    LEFT JOIN public.shows h ON h.id = s.show_id
                    """,
                    new { tracks },
                    cancellationToken: token
                )
            )
        ).ToArray();

        return Format(playlist, recordings);
    }

    private sealed record Field(string Name, string Value, bool Inline = true);

    private static readonly JsonSerializerOptions WebhookJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static JsonElement Format(Playlist playlist, Recording[] recordings)
    {
        var artists = recordings
            .GroupBy(row => row.Artist)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => group.Key)
            .ToArray();
        var dates = recordings
            .Select(row => row.ShowDate)
            .OfType<string>()
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();

        var fields = new List<Field>();
        var byline = $"Playlist by {playlist.Creator}";
        if (artists.Length > 0)
        {
            // Discord limits the author line to 256 characters. Give large mixes a separate field.
            var withArtists = $"{string.Join(", ", artists)}  ·  {byline}";
            if (withArtists.Length <= 256)
            {
                byline = withArtists;
            }
            else
            {
                fields.Add(new("Artists", ArtistList(artists), Inline: false));
            }
        }

        fields.Add(new("Tracks", playlist.Tracks.ToString()));
        if (playlist.Seconds > 0)
        {
            fields.Add(new("Duration", Duration(playlist.Seconds)));
        }

        if (dates.Length > 0)
        {
            fields.Add(new("Show dates", dates.Length.ToString()));
        }

        var embed = new
        {
            author = new { name = byline },
            title = playlist.Name,
            url = $"https://relisten.net/playlists/{playlist.Code}",
            color = 0x00B8E6,
            description = playlist.Description?.Trim(),
            fields,
            footer = dates.Length == 0 ? null : new { text = ShowDates(dates) },
        };

        return JsonSerializer.SerializeToElement(
            new
            {
                embeds = new[] { embed },
                allowed_mentions = new { parse = Array.Empty<string>() },
            },
            WebhookJson
        );
    }

    private static string ShowDates(string[] dates)
    {
        if (dates.Length <= 6)
        {
            return string.Join(" · ", dates);
        }

        return $"{DisplayDate(dates[0])}  –  {DisplayDate(dates[^1])}";
    }

    private static string DisplayDate(string date) =>
        DateOnly.TryParseExact(
            date,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var day
        )
            ? day.ToString("MMM d, yyyy", CultureInfo.InvariantCulture)
            : date;

    private static string ArtistList(string[] artists)
    {
        // Fit whole names in a 1,024-character field, leaving room for the count.
        var names = new System.Text.StringBuilder();
        for (var i = 0; i < artists.Length; i++)
        {
            if (names.Length + artists[i].Length > 1000)
            {
                return $"{names} + {artists.Length - i} more";
            }

            if (i > 0)
            {
                names.Append(", ");
            }

            names.Append(artists[i]);
        }

        return names.ToString();
    }

    private static string Duration(int seconds)
    {
        var minutes = (seconds + 30) / 60;
        return minutes switch
        {
            0 => $"{seconds}s",
            < 60 => $"{minutes}m",
            _ => $"{minutes / 60}h {minutes % 60}m",
        };
    }
}
