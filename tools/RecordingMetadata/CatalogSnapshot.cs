using System.Text.Json;
using Relisten.Normalization;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;

namespace Relisten.RecordingMetadata;

// catalog.sql returns one row per source, including when two artists share
// one Archive identifier. UUIDs address the target. Numeric IDs only group
// the recordings and select a vocabulary from the same catalog export.
internal sealed record CatalogTrack(
    Guid Uuid,
    string Title,
    int? Seconds,
    string? Url,
    string? Md5,
    Guid SetUuid,
    int Position,
    string[]? Authors
);

internal sealed record CatalogSource(
    Guid SourceUuid,
    string Identifier,
    int ArtistId,
    int? ShowId,
    string Revision,
    CatalogTrack[] Tracks
)
{
    // Never attach one item's results to a similarly timed transfer. These
    // are the current Relisten files, not necessarily what Archive serves today.
    public string? Mismatch(RecordingInput item)
    {
        if (
            Identifier != item.Identifier
            || Tracks.Length != item.Files.Count
            || Tracks.Length == 0
        )
        {
            return "The identifier or file count differs.";
        }

        var prefix = $"https://archive.org/download/{Identifier}/";
        for (var i = 0; i < Tracks.Length; i++)
        {
            var track = Tracks[i];
            var file = item.Files[i];
            if (
                track.Url == null
                || !track.Url.StartsWith(prefix, StringComparison.Ordinal)
                || !SameName(track.Url[prefix.Length..], file.Name)
                || track.Seconds == null
                || Math.Abs((long)track.Seconds.Value - file.Seconds) > 1
            )
            {
                return $"File {i + 1} differs in name, order or duration.";
            }

            if (
                !string.IsNullOrEmpty(track.Md5)
                && !string.IsNullOrEmpty(file.Md5)
                && !track.Md5.Equals(file.Md5, StringComparison.OrdinalIgnoreCase)
            )
            {
                return $"File {i + 1} has a different audio checksum.";
            }

            if (track.Title != file.Title)
            {
                return $"File {i + 1} has a different title in Relisten.";
            }
        }

        return null;
    }

    private static bool SameName(string path, string name) =>
        path == name || Uri.UnescapeDataString(path) == name;

    public void Validate()
    {
        if (
            SourceUuid == Guid.Empty
            || string.IsNullOrWhiteSpace(Identifier)
            || ArtistId <= 0
            || ShowId is null or <= 0
            || string.IsNullOrWhiteSpace(Revision)
            || Tracks == null
            || Tracks.Any(t => t.Uuid == Guid.Empty || t.SetUuid == Guid.Empty || t.Title == null)
            || Tracks.Select(t => t.Uuid).Distinct().Count() != Tracks.Length
        )
        {
            throw new InvalidDataException($"Invalid catalog row for {Identifier}.");
        }
    }

    public string? CurationHold =>
        Tracks.Any(t => t.Authors?.Any(AuthorTypes.IsHuman) == true)
            ? "A person curated a track on this recording."
            : null;
}

internal sealed record ArtistIndex(RecordingTitles Titles, string Stamp)
{
    public static readonly ArtistIndex Empty = new(RecordingTitles.TextOnly, "text-only");

    public static ArtistIndex Create(SongVocabulary vocabulary)
    {
        if (
            vocabulary.Songs.Count == 0
            && vocabulary.Aliases.Count == 0
            && vocabulary.Slug != "phish"
        )
        {
            return Empty;
        }

        // Only inputs used by the song matcher should invalidate the result.
        // An alias dictionary's iteration order and the song kind have no effect.
        var stamp = CatalogSnapshot.Stamp(
            new
            {
                vocabulary.Slug,
                Songs = vocabulary
                    .Songs.OrderBy(s => s.Id.Value, StringComparer.Ordinal)
                    .Select(s => new { s.Id, s.Name }),
                Aliases = vocabulary.Aliases.OrderBy(a => a.Key, StringComparer.Ordinal),
                Exact = vocabulary.ExactOnlyAliases?.Order(StringComparer.Ordinal).ToArray() ?? [],
            }
        );
        return new(vocabulary.Index(), stamp);
    }
}

internal sealed record CatalogShow(CatalogSource[] Sources, ArtistIndex Artist, string Stamp);

internal static class CatalogSnapshot
{
    public static string Stamp<T>(T value) =>
        DiskCache.Key(JsonSerializer.Serialize(value, Program.Json));

    // Stream in export order. Keep every transfer of a show together, even
    // when the show spans a processing batch or the input is compressed.
    public static IEnumerable<CatalogShow> Read(string path, SongVocabulary[] vocabularies)
    {
        var artists = vocabularies.ToDictionary(a => a.ArtistId, ArtistIndex.Create);
        var seen = new HashSet<Guid>();
        var rows = new List<CatalogSource>();
        var previous = (0, 0);

        CatalogShow Finish()
        {
            var artist = artists.GetValueOrDefault(rows[0].ArtistId, ArtistIndex.Empty);
            return new(rows.ToArray(), artist, Stamp(rows));
        }

        foreach (var row in Program.Load<CatalogSource>(path))
        {
            row.Validate();
            var key = (row.ArtistId, row.ShowId!.Value);
            if (!seen.Add(row.SourceUuid) || key.CompareTo(previous) < 0)
            {
                throw new InvalidDataException("Expected unique sources in artist and show order.");
            }

            if (key != previous && rows.Count > 0)
            {
                yield return Finish();
                rows.Clear();
            }

            rows.Add(row);
            previous = key;
        }

        if (rows.Count == 0)
        {
            throw new InvalidDataException("The catalog export is empty.");
        }

        yield return Finish();
    }
}
