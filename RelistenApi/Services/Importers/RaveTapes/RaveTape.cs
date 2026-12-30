using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using ArchiveFile = Relisten.Vendor.ArchiveOrg.Metadata.File;

namespace Relisten.Import.RaveTapes;

internal sealed record RaveTape(
    string Series,
    string DisplayDate,
    string Event,
    string? Venue,
    int Pack,
    int Number,
    string Dj,
    int Seconds,
    ArchiveFile File
)
{
    // The file path preserves the original pack and DJ billing. ID3 titles can
    // be just "Part 2", and the track tag restarts at 1 on each disc.
    private static readonly Regex Billing = new(
        @"
        ^(?<date>.+?)\s-\s
        (?:
            (?<event>.*?)\[(?<venue>[^\]]+)\]  # Club or location in brackets
          | (?<event>[^\[]+?(?:\s-\s'[^\[]+')?) # Early tapes without a venue
        )\s-\s
        (?:(?:(?<pack>\d+)\.)?(?<number>\d+)\s-\s)?
        (?<dj>.+)$",
        RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1)
    );

    public static RaveTape Parse(ArchiveFile file)
    {
        var name = Path.GetFileNameWithoutExtension(file.name);
        var match = Billing.Match(RepairName(name));
        if (!match.Success || string.IsNullOrWhiteSpace(file.md5))
        {
            throw new InvalidDataException($"Invalid rave tape: {file.name}");
        }

        var fields = match.Groups;
        var (date, range) = DateOf(fields["date"].Value);
        var place = fields["venue"].Value;
        var label = fields["event"].Value.TrimEnd(' ', '-');
        var series = SeriesOf(label, place);
        var title = EventTitle(label, series);
        if (range != null)
        {
            title += $" ({range})";
        }

        int.TryParse(fields["pack"].Value, out var pack);
        if (!int.TryParse(fields["number"].Value, out var number))
        {
            int.TryParse(file.track, out number);
        }

        return new(
            series,
            date,
            title,
            place.Length == 0 ? null : place,
            pack,
            number,
            fields["dj"].Value,
            Duration(file),
            file
        );
    }

    private static string EventTitle(string label, string series)
    {
        if (label.Length == 0)
        {
            return series;
        }

        var parts = label.Split(" - ", 2);
        if (parts.Length == 1)
        {
            return Unquote(label);
        }

        var title = Unquote(parts[1]);
        return title.StartsWith(series + " ", StringComparison.Ordinal)
            ? title
            : $"{parts[0]} – {title}";
    }

    private static string Unquote(string text) =>
        text.Length >= 2 && text.StartsWith('\'') && text.EndsWith('\'') ? text[1..^1] : text;

    private static string RepairName(string name)
    {
        // Normalize missing venue brackets before parsing. Never change the
        // actual file path used for playback or source track identity.
        return name.Replace("1992-xx-xx- Free Party", "1992-xx-xx - Free Party")
            .Replace("Festival' Longwick", "Festival' [Longwick")
            .Replace(
                "Detonator VII' [Aston Villa Leisure Centre, Birmingham -",
                "Detonator VII' [Aston Villa Leisure Centre, Birmingham] -"
            )
            .Replace("Bangin Tunes' -", "Bangin' Tunes -")
            .Replace("The Edge 'Experience", "The Edge - 'Experience")
            .Replace("1992-xx-xx - Spiral Tribe", "1992-xx-xx - Spiral Tribe - Spiral Tribe");
    }

    private static int Duration(ArchiveFile file)
    {
        // Archive reports zero for two originals. Durations measured with
        // ffprobe apply only to these exact audio files.
        var seconds = file.md5 switch
        {
            "b5a580e06045a41569cf11cae58b6e60" => 3940,
            "aed7a82a5031c0a34f5a64d4b79bc8fb" => 3521,
            _ => ArchivePlayback.Duration(file.length),
        };
        return seconds is > 0
            ? seconds.Value
            : throw new InvalidDataException($"Invalid duration: {file.name}");
    }

    private static (string Date, string? Range) DateOf(string text)
    {
        // Retain the precise range on the set and only the common month
        // or year on the show. No individual performance day is known.
        if (text == "1992-05-22-29")
        {
            return ("1992-05-XX", "22–29 May 1992");
        }
        if (text == "1994-10-xx & 1994-11-xx")
        {
            return ("1994-XX-XX", "October–November 1994");
        }

        var date = text.ToUpperInvariant();
        if (!IsDisplayDate(date))
        {
            throw new InvalidDataException($"Unexpected rave date: {text}");
        }

        return (date, null);
    }

    internal static bool IsDisplayDate(string date) =>
        (
            !date.Contains("-XX-", StringComparison.Ordinal)
            || date.EndsWith("-XX", StringComparison.Ordinal)
        )
        && DateOnly.TryParseExact(
            date.Replace("-XX", "-01"),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out _
        );

    private static string SeriesOf(string label, string venue)
    {
        var name = label.Length == 0 ? venue.Split(',')[0] : Unquote(label.Split(" - ")[0]);
        return name switch
        {
            "1st Birthday Party" => venue.Split(',')[0],
            "Haçienda 10th Birthday" => "Haçienda",
            "The Eclipse" => "Eclipse",
            "The Shaboo Club" => "Shaboo",
            "The Pleasuredrome" => "Pleasuredrome",
            "Pure-X" => "Pure X",
            "Quest & Pandemonium" => "Pandemonium & Quest",
            "Mixmag Club 100 Tour" or "Mixmag Night" => "Mixmag",
            _ => name,
        };
    }
}
