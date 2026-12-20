using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Venues;

namespace Relisten.Normalization.Recordings;

/// A header can give a site and locality together, or put the site on
/// the preceding line. Keep the spelling on the sheet. Venue normalization
/// tells us whether the suffix really names a city and region.
internal static partial class ConcertHeader
{
    public static IEnumerable<DetailClaim> Read(RecordingInput input, List<RecordingLine> lines)
    {
        var artist = input.Artist;
        if (
            input.Venue is { Length: <= 180 } place
            && TryLocate(place, out var locality, out var site)
            && site != null
            && IsVenue(site, artist)
        )
        {
            var evidence = new Evidence("metadata.venue", 0, place);
            yield return new("venue", site, evidence);
            yield return new("location", locality, evidence);
        }

        // "Live ... in Ridgewood, Queens, NY at TV Eye" explicitly
        // separates a neighbourhood and city from the room name.
        if (
            input.Heading is { Length: > 0 and <= 280 } heading
            && InCityAtVenue().Match(heading) is { Success: true } at
            && VenueNormalizer.ParseLocation(at.Groups["city"].Value) is { Trusted: true }
            && IsVenue(at.Groups["room"].Value, artist)
        )
        {
            var credit = new Evidence("metadata.title", 0, heading);
            yield return new("location", at.Groups["city"].Value, credit);
            yield return new("venue", at.Groups["room"].Value, credit);
            yield break;
        }

        var taggedCity = VenueNormalizer.ParseLocation(input.Location);
        foreach (var document in lines.GroupBy(l => l.Evidence.Source))
        {
            RecordingLine? previous = null;
            RecordingLine? preceding = null;
            foreach (var line in document.Take(8))
            {
                var text = Prefix().Replace(line.Text, "").Trim(' ', '.', '-', '*');
                // A room can have the same name on many campuses. Keep
                // the institution with the room, even on a tape without a city.
                if (
                    previous != null
                    && RoomAndSite(previous.Text, text)
                    && IsVenue(previous.Text, artist)
                    && IsVenue(text, artist)
                )
                {
                    var both = previous.Evidence with
                    {
                        Quote = previous.Evidence.Quote + "\n" + line.Evidence.Quote,
                    };
                    yield return new("venue", $"{previous.Text}, {text}", both);
                }

                if (
                    text.Length is > 2 and <= 160
                    && TryLocate(
                        text,
                        out var city,
                        out var venue,
                        previous != null && IsVenue(previous.Text, artist),
                        taggedCity
                    )
                )
                {
                    yield return new("location", city, line.Evidence);
                    var source = venue == null ? previous : line;
                    if (source != null)
                    {
                        var name = PhysicalSite(venue ?? source.Text, artist);
                        if (
                            venue == null
                            && preceding != null
                            && (
                                SiteContext().IsMatch(name) && !Room().IsMatch(name)
                                || StageOrDebut().IsMatch(name)
                                || Room().IsMatch(preceding.Text) && !Room().IsMatch(name)
                            )
                        )
                        {
                            // A festival, university or street address often
                            // sits between the room name and the city.
                            var room = PhysicalSite(preceding.Text, artist);
                            if (IsVenue(room, artist) && !SiteContext().IsMatch(room))
                            {
                                name = room;
                                source = preceding;
                            }
                        }

                        if (IsVenue(name, artist))
                        {
                            yield return new("venue", name, source.Evidence);
                        }
                    }
                    break;
                }

                preceding = previous;
                previous = line;
            }
        }

        // The Archive item title often names a venue even when the band,
        // date and set list are the only information in the notes.
        if (input.Heading is { Length: > 0 and <= 280 } title)
        {
            var evidence = new Evidence("metadata.title", 0, title);
            var text = TitlePlace(title, artist);
            if (text != null && TryLocate(text, out var location, out var name))
            {
                yield return new("location", location, evidence);
                text = name;
            }

            if (text != null && IsVenue(text, artist))
            {
                yield return new("venue", PhysicalSite(text, artist), evidence);
            }
        }
    }

    private static string PhysicalSite(string value, string? artist)
    {
        value = Prefix().Replace(value, "").Trim(' ', '-', '*', ',');
        if (
            value.LastIndexOf(" (", StringComparison.Ordinal) is var open
            && open > 0
            && value.EndsWith(')')
            && EventName().IsMatch(value[open..])
        )
        {
            value = value[..open];
        }
        if (
            !string.IsNullOrEmpty(artist)
            && value.StartsWith(artist + " - ", StringComparison.OrdinalIgnoreCase)
        )
        {
            value = value[(artist.Length + 3)..].Trim();
        }

        if (value.LastIndexOf(" @ ", StringComparison.Ordinal) is var at && at >= 0)
        {
            var before = value[..at].Trim();
            var after = value[(at + 3)..].Trim();
            value = Room().IsMatch(before) && !Room().IsMatch(after) ? before : after;
        }

        // Pick the named stage when it is the only physical site.
        // Keep the park or building when the stage is inside it.
        var parts = value.Split([";", ",", " - "], StringSplitOptions.TrimEntries);
        if (parts.Length == 2 && RoomAndSite(parts[0], parts[1]))
        {
            return value;
        }
        if (
            parts.Length == 3
            && SiteContext().IsMatch(parts[0])
            && (
                parts[1].EndsWith(" Stage", StringComparison.OrdinalIgnoreCase)
                || Room().IsMatch(parts[2]) && !Room().IsMatch(parts[1])
            )
            && IsVenue(parts[2], artist)
        )
        {
            return parts[2];
        }
        if (
            parts.Length == 3
            && EventName().IsMatch(parts[0])
            && !parts[1].EndsWith(" Stage", StringComparison.OrdinalIgnoreCase)
            && value.Contains(';')
            && IsVenue(parts[1], artist)
        )
        {
            return parts[1];
        }
        if (parts.Length == 2 && SiteContext().IsMatch(parts[0]) && parts[1].Length > 1)
        {
            return parts[1];
        }

        if (
            parts.Length is 2 or 3
            && parts[0].Length > 0
            && parts[^1].EndsWith(" Stage", StringComparison.OrdinalIgnoreCase)
        )
        {
            return parts[^2];
        }

        if (
            parts.Length == 2
            && (
                EventName().IsMatch(parts[1])
                || parts[1].EndsWith(" College", StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            return parts[0];
        }

        var suffix = SiteSuffix().Match(value);
        return suffix.Success ? value[..suffix.Index].TrimEnd() : value;
    }

    private static string? TitlePlace(string title, string? artist)
    {
        title = SourceSuffix().Replace(title, "");
        var live = LiveAt().Match(title);
        if (live.Success)
        {
            var place = title[(live.Index + live.Length)..];
            var date = ConcertDate().Match(place);
            return (date.Success ? place[..date.Index] : place).Trim(' ', '-', ',', '.');
        }

        if (
            string.IsNullOrWhiteSpace(artist)
            || !title.StartsWith(artist, StringComparison.OrdinalIgnoreCase)
        )
        {
            return null;
        }

        var rest = title[artist.Length..].TrimStart(' ', '-', ',', ':');
        var when = ConcertDate().Match(rest);
        if (!when.Success)
        {
            return null;
        }

        var before = rest[..when.Index].Trim(' ', '-');
        if (before.Equals("Live", StringComparison.OrdinalIgnoreCase))
        {
            before = "";
        }
        var after = rest[(when.Index + when.Length)..].Trim(' ', ',', '-');
        if (IsVenue(before, artist) && IsCity(after))
        {
            return $"{before} - {after}";
        }

        // Without "live at" or a state, "Artist - date - words" could
        // just as easily be the recording technique or a release title.
        if (before.Length == 0)
        {
            return TryLocate(after, out _, out _) ? after : null;
        }

        return after.Length == 0 && before.StartsWith("at ", StringComparison.OrdinalIgnoreCase)
            ? before[3..].TrimEnd(' ', '(')
            : null;
    }

    private static bool TryLocate(
        string text,
        out string location,
        out string? venue,
        bool hasVenueLine = false,
        Locality? taggedCity = null
    )
    {
        var open = text.LastIndexOf('(');
        if (open > 0 && text.EndsWith(')') && IsCity(text[(open + 1)..^1]))
        {
            venue = text[..open].Trim();
            location = text[(open + 1)..^1];
            return true;
        }

        // Test the entire locality first so that "Toronto, Ontario,
        // Canada" never becomes a venue in a city named Ontario.
        if (IsCity(text, hasVenueLine, taggedCity))
        {
            location = text;
            venue = null;
            return true;
        }

        foreach (Match match in Separator().Matches(text))
        {
            var left = text[..match.Index].Trim();
            var right = text[(match.Index + match.Length)..].Trim();
            if (IsCity(right))
            {
                location = right;
                venue = left;
                return true;
            }
            if (match.Value.Contains('@') && IsCity(left))
            {
                location = left;
                venue = right;
                return true;
            }
        }

        location = text;
        venue = null;
        return false;
    }

    private static bool IsCity(string text, bool hasVenueLine = false, Locality? taggedCity = null)
    {
        if (text.Length is < 4 or > 65 || text.EndsWith(',') || NotCity().IsMatch(text))
        {
            return false;
        }

        var fields = text.Split(',', StringSplitOptions.TrimEntries);
        // A lowercase state abbreviation could be a word in a song title.
        // An all-caps list ("LEAN ON ME") loses that distinction too.
        if (
            fields.Length == 1
            && (
                !ShortRegion().IsMatch(text)
                || taggedCity is { Trusted: true } && !text.Any(char.IsLower)
            )
        )
        {
            return taggedCity is { Trusted: true }
                && VenueNormalizer.ParseLocation(text) is { Trusted: true } parsed
                && parsed.Key == taggedCity.Key;
        }

        var possible = fields.Length switch
        {
            1 or 2 => true,
            3 => VenueNormalizer.IsCountry(fields[2])
                && (hasVenueLine || VenueNormalizer.IsRegionOrCountry(fields[1])),
            _ => false,
        };
        return possible && VenueNormalizer.ParseLocation(text) is { Trusted: true };
    }

    internal static bool IsVenue(string name, string? artist) =>
        name.Length is >= 2 and <= 110
        && name.Any(char.IsLetter)
        && !NotSite().IsMatch(name)
        && VenueNormalizer.Key(name) is { } key
        && key != VenueNormalizer.Key(artist)
        && (artist == null || key != VenueNormalizer.Key(artist + " Band"))
        && VenueNormalizer.LocationInName(name) == null;

    internal static bool Agrees(string field, string left, string right)
    {
        if (
            field == "location"
            && VenueNormalizer.ParseLocation(left) is { Trusted: true } city
            && VenueNormalizer.ParseLocation(right) is { Trusted: true } other
        )
        {
            return city.Key == other.Key;
        }

        if (
            field == "venue"
            && VenueNormalizer.Key(left) is { } a
            && VenueNormalizer.Key(right) is { } b
            && VenueNormalizer.SameName(a, b)
        )
        {
            return true;
        }

        return EvidenceText.ContainsWords(left, right) || EvidenceText.ContainsWords(right, left);
    }

    [GeneratedRegex(
        @"\b(?:\w*fest(?:ival)?|university|college|boulevard|avenue|music showcase|birthday party)\b|^\d+\s+.+\s+(?:road|street|st|drive|blvd|rd|ave|parkway|pkwy)\.?$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SiteContext();

    [GeneratedRegex(
        @"\b(?:\w*fest(?:ival)?|music showcase)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex EventName();

    private static bool RoomAndSite(string room, string site) =>
        RoomName().IsMatch(room) && Building().IsMatch(site) && room.Length + site.Length <= 108;

    [GeneratedRegex(
        @"\b(?:room|hall|ballroom|auditorium|theat(?:er|re)|gym(?:nasium)?)$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex RoomName();

    [GeneratedRegex(
        @"\b(?:college|university|museum|hotel|club|casino|of the seas)$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Building();

    [GeneratedRegex(
        @"^(?:venue debut|(?:main|east|west|north|south|second|side|outdoor|indoor) stage)$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex StageOrDebut();

    [GeneratedRegex(
        @"\b(?:auditorium|arena|theat(?:er|re)|ballroom|field house|gym(?:nasium)?|concert hall|music hall|farm|ranch|park|fairgrounds)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Room();

    [GeneratedRegex(
        @"\blive\b.{0,30}\bin (?<city>[\p{L} .,'’\-]+,\s*[A-Z]{2}) at (?<room>[^,|()]+)$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex InCityAtVenue();

    [GeneratedRegex(
        @"(?:\s+-\s+|/)(?:university of\b|(?:\w+ ){1,4}university$|[^\s/]+[- ]fest(?:ival)?\b)|\s+night\s+\d+$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SiteSuffix();

    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"\blive\s+(?:at|@)\s+", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex LiveAt();

    [GeneratedRegex(@"\s+\[[^\]]{1,50} source\]$", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex SourceSuffix();

    [GeneratedRegex(
        @"(?:^|\s+)\(?(?:on\s+)?(?:\d{4}[-./]\d{1,2}[-./]\d{1,2}|\d{1,2}[-./]\d{1,2}[-./](?:\d{4}|\d{2}))\b\)?",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex ConcertDate();

    [GeneratedRegex(
        @"^(?:city|venue|location|place)\s*[:\-]\s*",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Prefix();

    [GeneratedRegex(
        @"\s+[-–@|]\s+|[-–]\s+|[,;]\s*|[ \t]{2,}",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Separator();

    [GeneratedRegex(
        @"[\d<>@#:/|=;\[\]]|[-–]\s|\b(?:DFC|FOB|SBD|row|section|taper|source|stage|recorded|university(?! (?:city|park)\b)|from|live|festival|auditorium|theat(?:re|er)|center|arena|stadium|campus|pavilion|county|hall|grounds|amphitheat(?:re|er))\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex NotCity();

    [GeneratedRegex(@"\s[A-Z]{2,3}$", RegexOptions.None, RecordingText.MatchTimeoutMs)]
    private static partial Regex ShortRegion();

    [GeneratedRegex(
        @"[<>|=\[\]]|(?<!\d):|:(?!\d\d\b)|,$|\b(?:unknown|various|boulevard|avenue|guitar|bass|vocals|set|tape[dr]?|soundboard|recording|recorded|source|lineage|transferred|DFC|SBD|FOB|AUD|DAT|FLAC|live at|show|soundcheck)\b|\d[./-]\d|(?:19|20)\d{2}",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex NotSite();
}
