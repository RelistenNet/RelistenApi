using System.Text.Json;
using Relisten.Import.Archive;

namespace Relisten.RecordingMetadata;

/// Build the review from a positive list of public music fields. Never copy
/// Archive account data, reviews, request headers or the raw cache to the site.
internal static class ReviewSource
{
    // Let reviewers inspect rejected placements without copying them into
    // the proposed track list or counting them as new names or set starts.
    public static object Withheld(Methods results) =>
        new
        {
            titles = results
                .Proposals.Where(p => p.WithheldReason != null)
                .Select(p => p with { Title = ArchiveRecording.Clean(p.Title) }),
            sections = results
                .SectionProposals.Where(p => p.WithheldReason != null)
                .Select(p => p with { Label = ArchiveRecording.Clean(p.Label) }),
        };

    public static object? Catalog(ReviewCase item, ReviewPlayback? playback)
    {
        var context = item.Catalog;
        if (context == null)
        {
            return null;
        }

        // Older manifests include presence only. Do not display a blank
        // value as missing when the export did not include the field.
        static string? Clean(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : ArchiveRecording.Clean(value);

        return new
        {
            context.ExportedAt,
            context.Production,
            context.PerSourceVenues,
            recording = new
            {
                venue = Clean(context.Recording.Venue),
                location = Clean(context.Recording.Location),
            },
            show = new
            {
                venue = Clean(context.Show.Venue),
                location = Clean(context.Show.Location),
            },
            playback,
            context.Soundboard,
            context.Populated,
            taper = Clean(context.Fields?.Taper),
            transfer = Clean(context.Fields?.Transfer),
            source = Clean(context.Fields?.Source),
            lineage = Clean(context.Fields?.Lineage),
        };
    }

    private static readonly HashSet<string> Header =
    [
        "identifier",
        "creator",
        "date",
        "title",
        "venue",
        "coverage",
        "source",
        "lineage",
        "taper",
        "transferer",
        "description",
        "notes",
    ];
    private static readonly HashSet<string> FileFields =
    [
        "name",
        "source",
        "format",
        "original",
        "title",
        "track",
        "length",
        "size",
        "md5",
    ];

    public static object Read(Snapshot snapshot)
    {
        using var json = JsonDocument.Parse(snapshot.MetadataJson);
        var original = json.RootElement;
        var metadata = Select(original.GetProperty("metadata"), Header);
        if (snapshot.Collections is { } names)
        {
            metadata["collection"] = names.Select(ArchiveRecording.Clean).ToArray();
        }

        var files = original
            .GetProperty("files")
            .EnumerateArray()
            .Where(f => f.ValueKind == JsonValueKind.Object)
            .Where(f =>
                f.TryGetProperty("format", out var format) && format.ToString() == "VBR MP3"
                || f.TryGetProperty("source", out var source) && source.ToString() == "original"
            )
            .Select(f => Select(f, FileFields))
            .ToArray();
        return new { metadata, files };
    }

    private static Dictionary<string, object?> Select(JsonElement element, HashSet<string> names)
    {
        var result = new Dictionary<string, object?>();
        foreach (var property in element.EnumerateObject().Where(p => names.Contains(p.Name)))
        {
            var value = property.Value;
            result[property.Name] = value.ValueKind switch
            {
                JsonValueKind.String => ArchiveRecording.Clean(value.GetString()!),
                JsonValueKind.Array => value
                    .EnumerateArray()
                    .Where(v => v.ValueKind == JsonValueKind.String)
                    .Select(v => ArchiveRecording.Clean(v.GetString()!))
                    .ToArray(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.Clone(),
                _ => null,
            };
        }

        return result;
    }
}
