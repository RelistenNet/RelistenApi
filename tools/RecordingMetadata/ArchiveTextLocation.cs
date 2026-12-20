using System.Text.Json;
using System.Text.RegularExpressions;
using Relisten.Import.Archive;

namespace Relisten.RecordingMetadata;

/// archive.org usually names a public file server in the metadata response.
/// Use it only for checked text attachments. The regular /download URL owns
/// access decisions and remains the cache key, even when the server changes.
internal static partial class ArchiveTextLocation
{
    public static Uri? DirectoryFor(string identifier, string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (
                Restricted(root)
                || !root.TryGetProperty("metadata", out var metadata)
                || Restricted(metadata)
                || !root.TryGetProperty("files", out var files)
                || files.ValueKind != JsonValueKind.Array
                || files.EnumerateArray().Any(Restricted)
            )
            {
                return null;
            }

            if (
                root.TryGetProperty("alternate_locations", out var locations)
                && locations.ValueKind == JsonValueKind.Object
                && locations.TryGetProperty("workable", out var alternatives)
                && alternatives.ValueKind == JsonValueKind.Array
            )
            {
                foreach (var location in alternatives.EnumerateArray())
                {
                    if (DirectoryFor(identifier, location) is { } directory)
                    {
                        return directory;
                    }
                }
            }

            var primary = DirectoryFor(identifier, root);
            return
                primary != null
                && root.TryGetProperty("workable_servers", out var servers)
                && servers.ValueKind == JsonValueKind.Array
                && servers
                    .EnumerateArray()
                    .Any(server =>
                        server.ValueKind == JsonValueKind.String && server.ValueEquals(primary.Host)
                    )
                ? primary
                : null;
        }
        catch (JsonException)
        {
            // The importer tolerates some older, nonstandard JSON.
            return null;
        }
    }

    public static Uri? FileAt(Uri? directory, ArchiveTextFile file, string encodedName) =>
        directory != null && file.Md5 is { Length: 32 } digest && digest.All(char.IsAsciiHexDigit)
            ? new Uri(directory.AbsoluteUri + encodedName)
            : null;

    private static bool Restricted(JsonElement value) =>
        value.ValueKind != JsonValueKind.Object
        || value.TryGetProperty("access-restricted-item", out _)
        || value.TryGetProperty("restricted", out _)
        || value.TryGetProperty("private", out _)
        || value.TryGetProperty("nodownload", out _)
        || value.TryGetProperty("no-download", out _);

    private static Uri? DirectoryFor(string identifier, JsonElement location)
    {
        if (
            location.ValueKind != JsonValueKind.Object
            || !location.TryGetProperty("server", out var server)
            || server.ValueKind != JsonValueKind.String
            || !FileServer().IsMatch(server.GetString()!)
            || !location.TryGetProperty("dir", out var directory)
            || directory.ValueKind != JsonValueKind.String
        )
        {
            return null;
        }

        var path = directory.GetString()!;
        var prefix = ItemDirectory().Match(path);
        return prefix.Success && path[prefix.Length..] == identifier
            ? new Uri($"https://{server}{path}/")
            : null;
    }

    [GeneratedRegex(@"\A(?:dn|ia)[0-9]{1,12}\.[a-z]{2}\.archive\.org\z")]
    private static partial Regex FileServer();

    [GeneratedRegex(@"\A/[0-9]{1,3}/items/")]
    private static partial Regex ItemDirectory();
}
