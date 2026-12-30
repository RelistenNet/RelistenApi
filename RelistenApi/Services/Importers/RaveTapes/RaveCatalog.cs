using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Relisten.Normalization.Recordings;
using Relisten.Vendor.ArchiveOrg.Metadata;
using File = System.IO.File;

namespace Relisten.Import.RaveTapes;

internal sealed record RaveShow(
    string? Volume,
    string Series,
    string Date,
    string? Venue,
    SetStart[] Packs,
    ArchivePlayback[] Tracks,
    string Source,
    string Notes,
    bool UK
)
{
    // The source belongs to the night. Adding another upload must not change
    // the first batch's source key, or tie a new show to its first DJ.
    public string SourceKey => $"{Volume ?? RaveCatalog.Tag}:{Date}";
    public string PrimaryItem => Volume ?? Tracks[0].Item!;
    public bool FromVolume => Volume != null;

    public static string FileCount(int count) => count == 1 ? "1 MP3" : $"{count} MP3s";

    public string Slug => (UK ? "uk-rave-" : "rave-") + SlugUtils.Slugify(Series);
}

internal static class RaveCatalog
{
    public const string UkTag = "uk-rave-tapes";
    public const string Tag = "rave-tapes";

    // This is a reviewed anthology. Check each volume before writing anything:
    // a truncated file list must never replace an existing pack.
    public static readonly Dictionary<string, int> Volumes = new()
    {
        ["1988-1991"] = 189,
        ["1992"] = 255,
        ["1993"] = 383,
        ["1994"] = 585,
        ["1995"] = 319,
    };

    public static RaveShow[] Read(string directory)
    {
        var shows = new List<RaveShow>();
        foreach (var (years, count) in Volumes)
        {
            var item = $"rave-tapes-{years}";
            var path = Path.Combine(directory, item + ".json");
            if (!File.Exists(path))
            {
                throw new InvalidDataException($"Missing Archive metadata at {path}.");
            }

            var json = File.ReadAllText(path);
            var volume = RootObject.Read(json);
            var files = volume
                .files?.Where(f => f.source == "original" && ArchivePlayback.IsPlayable(f))
                .ToArray();
            if (
                volume.metadata?.identifier != item
                || string.IsNullOrWhiteSpace(volume.metadata.title)
                || volume.is_dark == true
                || files?.Length != count
                || files.Select(f => f.name).Distinct().Count() != count
            )
            {
                throw new InvalidDataException($"Expected {count} original MP3s in {item}.");
            }

            shows.AddRange(Group(volume.metadata, files.Select(RaveTape.Parse)));
        }

        return ReviewedRaveShows.Combine(shows, ReviewedRaveShows.Read());
    }

    internal static IEnumerable<RaveShow> Group(Metadata volume, IEnumerable<RaveTape> tapes)
    {
        // One series and display date identify a Relisten show. Keep different
        // bills on that date as named sets, including when only the year is known.
        foreach (var show in tapes.GroupBy(t => (t.Series, t.DisplayDate)))
        {
            var packs = new List<SetStart>();
            var tracks = new List<ArchivePlayback>();

            var bills = UniqueTapes(show)
                .GroupBy(t => (t.Event, t.Pack))
                .OrderBy(bill => bill.Key.Event, StringComparer.Ordinal)
                .ThenBy(bill => bill.Key.Pack)
                .ToArray();

            foreach (var bill in bills)
            {
                var (name, pack) = bill.Key;
                packs.Add(new(pack == 0 ? name : $"{name}, Pack {pack}", tracks.Count + 1, null));
                foreach (var tape in bill.OrderBy(t => t.Number))
                {
                    tracks.Add(new(tracks.Count + 1, tape.File, null, tape.Dj, tape.Seconds));
                }
            }

            var venues = show.Select(t => t.Venue)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (venues.Length > 1)
            {
                throw new InvalidDataException(
                    $"{show.Key.Series} on {show.Key.DisplayDate} has conflicting venues: {string.Join(", ", venues)}."
                );
            }

            yield return new(
                volume.identifier,
                show.Key.Series,
                show.Key.DisplayDate,
                venues[0],
                packs.ToArray(),
                tracks.ToArray(),
                $"{volume.title}, {RaveShow.FileCount(tracks.Count)}",
                string.Join("\n", bills.Select(b => b.Key.Event).Distinct())
                    + "\nCompiled by Baguette4334",
                UK: true
            );
        }
    }

    // A duplicate can use a different spelling of the event. Prefer the
    // bill with the rest of the pack over a single stray copy.
    private static IEnumerable<RaveTape> UniqueTapes(IEnumerable<RaveTape> tapes) =>
        tapes
            .OrderBy(t => t.File.name, StringComparer.Ordinal)
            .GroupBy(t => (t.Event, t.Pack))
            .OrderByDescending(bill => bill.Count())
            .SelectMany(bill => bill)
            .DistinctBy(t => t.File.md5);
}
