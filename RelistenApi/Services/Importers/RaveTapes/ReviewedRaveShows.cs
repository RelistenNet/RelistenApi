using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Relisten.Import.Archive;
using Relisten.Normalization.Recordings;

namespace Relisten.Import.RaveTapes;

// File checksums catch exact copies. Alternate rips and misleading dates need
// editorial review before an upload enters this list.
internal sealed record ReviewedTrack(
    string Title,
    string Item,
    string File,
    string Md5,
    int Seconds,
    string? StartsTape = null
);

internal sealed record ReviewedShow(
    string Series,
    string Date,
    bool UK,
    ReviewedTrack[] Tracks,
    string? Venue = null,
    string? Bill = null
)
{
    internal string Label => Bill ?? Series;
}

internal static class ReviewedRaveShows
{
    internal static ReviewedShow[] Read()
    {
        using var data = typeof(ReviewedRaveShows).Assembly.GetManifestResourceStream(
            "RaveTapes.ReviewedShows.json"
        )!;
        return Deserialize(data);
    }

    internal static ReviewedShow[] Deserialize(Stream data)
    {
        try
        {
            return JsonSerializer.Deserialize<ReviewedShow[]>(data, JsonSerializerOptions.Strict)
                ?? throw new InvalidDataException("Expected an array in ReviewedShows.json.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"Invalid ReviewedShows.json: {error.Message}", error);
        }
    }

    // Playback replaces a whole source. Assemble all packs before the first
    // write so a retry cannot orphan the volume tracks or the additional sets.
    internal static RaveShow[] Combine(
        IEnumerable<RaveShow> volumes,
        IEnumerable<ReviewedShow> additions
    )
    {
        var shows = volumes.ToDictionary(s => (s.Series, s.Date));
        var seen = shows
            .Values.SelectMany(s => s.Tracks)
            .Select(t => t.Mp3.md5)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reviewed = additions.ToDictionary(s => (s.Series, s.Date));
        foreach (var (key, show) in reviewed)
        {
            shows.TryGetValue(key, out var original);
            Validate(show, original, seen);
            shows[key] = Assemble(show, original);
        }

        return shows.Values.ToArray();
    }

    private static void Validate(ReviewedShow show, RaveShow? original, HashSet<string> seen)
    {
        if (
            string.IsNullOrWhiteSpace(show.Series)
            || string.IsNullOrWhiteSpace(show.Date)
            || !RaveTape.IsDisplayDate(show.Date)
            || show.Tracks is not { Length: > 0 }
        )
        {
            throw new InvalidDataException($"Invalid rave show: {show.Series} on {show.Date}.");
        }

        // A partial date is not enough evidence to join a second upload to an existing night.
        if (
            original != null
            && (
                !show.UK
                || show.Date.Contains("XX")
                || show.Venue != null && show.Venue != original.Venue
            )
        )
        {
            throw new InvalidDataException(
                $"Conflicting rave shows for {show.Series} on {show.Date}."
            );
        }

        foreach (var track in show.Tracks)
        {
            if (
                track.Seconds <= 0
                || string.IsNullOrWhiteSpace(track.Title)
                || string.IsNullOrWhiteSpace(track.Item)
                || string.IsNullOrWhiteSpace(track.File)
                || string.IsNullOrWhiteSpace(track.Md5)
                || !seen.Add(track.Md5)
            )
            {
                throw new InvalidDataException(
                    $"Invalid or duplicate audio in {track.Item}: {track.File}"
                );
            }
        }
    }

    private static RaveShow Assemble(ReviewedShow show, RaveShow? original)
    {
        var first = (original?.Tracks.Length ?? 0) + 1;
        var tracks = show
            .Tracks.Select(
                (track, index) =>
                    new ArchivePlayback(
                        first + index,
                        new() { name = PlaybackPath(track.File), md5 = track.Md5 },
                        null,
                        track.Title,
                        track.Seconds,
                        track.Item
                    )
            )
            .ToArray();
        var packs = TapeBoundaries(show, first);
        var files = RaveShow.FileCount(tracks.Length);
        var notes = Credits(show, original);

        if (original != null)
        {
            return original with
            {
                Packs = [.. original.Packs, .. packs],
                Tracks = [.. original.Tracks, .. tracks],
                Source = $"{original.Source} plus {string.Join(", ", tracks.Select(t => t.Title))}",
                Notes = $"{original.Notes}\n\n{notes}",
            };
        }

        return new RaveShow(
            null,
            show.Series,
            show.Date,
            show.Venue,
            packs,
            tracks,
            $"{show.Label}, {files}",
            notes,
            show.UK
        );
    }

    // One partial date can cover unrelated tapes. Only the first side starts
    // a set, even when the other side comes from a different Archive upload.
    private static SetStart[] TapeBoundaries(ReviewedShow show, int first)
    {
        var packs = new List<SetStart>();
        for (var i = 0; i < show.Tracks.Length; i++)
        {
            var tape = show.Tracks[i].StartsTape;
            if (i == 0 || tape != null)
            {
                packs.Add(new(tape ?? show.Label, first + i, null));
            }
        }

        return packs.ToArray();
    }

    // Track IDs depend on the stored URL. Preserve existing paths unless a
    // URL delimiter would change which file the player requests.
    private static string PlaybackPath(string file) =>
        file.IndexOfAny(['#', '?', '%']) >= 0 ? ArchiveResource.EncodeName(file) : file;

    private static string Credits(ReviewedShow show, RaveShow? original)
    {
        // Relisten has one Archive link per source. Attribute the additional
        // uploads alongside the titles they supply, in playback order.
        var items = show.Tracks.GroupBy(t => t.Item).ToArray();
        if (original == null && items.Length == 1)
        {
            return $"https://archive.org/details/{show.Tracks[0].Item}";
        }

        return string.Join(
            "\n",
            items.Select(group =>
                $"{string.Join(", ", group.Select(t => t.Title))}\nhttps://archive.org/details/{group.Key}"
            )
        );
    }
}
