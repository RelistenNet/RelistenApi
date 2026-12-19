using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

internal sealed partial record RecordingTrack
{
    public RecordingFile File { get; init; }
    public int Position => File.Position;
    public TrackCode? Code { get; }
    public ParsedTitle Parsed { get; }
    public string? SeriesTitle { get; }
    public bool NeedsTitle { get; }
    public string? NameFromFile { get; }

    // A named song containing "crowd" or "break" is not a lead-in.
    // Intro can be a genuine song and must not be dropped from the song list.
    internal static bool IsLeadIn(string key, bool noise) =>
        BreakName().IsMatch(key)
        || key.StartsWith("intro by ", StringComparison.Ordinal)
        || key is "walk on" or "walkon" or "intro" or "intro tuning" or "tuning intro"
        || noise && LeadIn().IsMatch(key);

    [GeneratedRegex(
        @"^(?:\d{1,3} )?(?:encore ?(?:break|call)|(?:crowd (?:demands|calls for|chants for)|call(?:ing)? for) (?:an )?encores?|set break|set (?:[1-4]|i{1,3}|iv|one|two|three|four) intro(?:duction)?|pre ?encore crowd|crowd thanks)$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex BreakName();

    public bool IsBreak =>
        !NeedsTitle && IsLeadIn(Key, Parsed.Parts.All(part => part.Hint == PartHint.Noise))
        || NeedsTitle
            && SeriesTitle != null
            && BreakName().IsMatch(TitleNormalizer.Normalize(SeriesTitle));
    public string Key { get; }
    public string Identity { get; }
    public bool IsSeriesCaption { get; }

    public RecordingTrack(
        RecordingFile file,
        int expected,
        bool numberedFile,
        TrackCode? code,
        RecordingTitles titles,
        RecordingFileNames? filenames
    )
    {
        if (file.Position != expected || file.Seconds < 0 || string.IsNullOrWhiteSpace(file.Name))
        {
            throw new ArgumentException(
                "Expected consecutive playable files with a name and duration."
            );
        }

        File = file;
        IsSeriesCaption = numberedFile;
        Code = code;
        var words = RecordingFileNames.FileTitle(file.Title, code);
        if (words == null && file.Title == System.IO.Path.GetFileNameWithoutExtension(file.Name))
        {
            words = RecordingFileNames.FileTitle(file.Name, code);
        }
        words = filenames?.WithoutRepeatedIndex(file.Position, words) ?? words;
        NameFromFile = numberedFile ? null : words;
        Parsed = TitleParser.Parse(words ?? file.Title, words == null ? file.Position : null);
        Identity = titles.Key(Parsed);
        Key = TitleKey(Parsed);
        NeedsTitle =
            !Parsed.HasText
            || Placeholder().IsMatch(Key)
            || numberedFile
            || IsNumber(file)
            || Junk().IsMatch(file.Title)
            || (
                file.Title == file.Name
                && (
                    OpaqueFile().IsMatch(file.Name)
                    || RecordingFileNames.FullVersionStem(file.Name) != null
                )
            );

        // A tag can be just "31." even when the audio file is named
        // "31. I Know You Rider.mp3". Read that name only for an empty slot.
        var seriesTitle = filenames?.FromSeries(file.Position);
        if (
            NeedsTitle
            && file.Title != file.Name
            && seriesTitle == null
            && RecordingFileNames.FileTitle(file.Name, code) is { } suffix
        )
        {
            seriesTitle = RecordingFileNames.SuggestedTitle(suffix);
        }

        // An inferred suffix may be abbreviated ("CaliKing"). Keep a
        // fitted sheet's full title and only use the suffix as a fallback.
        if (
            words == null
            && seriesTitle != null
            && (
                NeedsTitle
                || file.Title == file.Name
                || file.Title == System.IO.Path.GetFileNameWithoutExtension(file.Name)
            )
        )
        {
            SeriesTitle =
                filenames?.WithoutRepeatedIndex(file.Position, seriesTitle) ?? seriesTitle;
        }
    }

    public bool FilenameSpells(string printed) =>
        NameFromFile != null
        && RecordingFileNames.Compact(NameFromFile) == RecordingFileNames.Compact(printed);

    public bool RepeatsFilename(string title) =>
        SeriesTitle != null
        && title.Equals(
            System.IO.Path.GetFileNameWithoutExtension(File.Name),
            StringComparison.OrdinalIgnoreCase
        );

    // Use the sheet’s punctuation and expansions when a filename carries
    // the same words or their initials. A real title tag always wins.
    public bool FileAbbreviation(ParsedTitle printed)
    {
        if (NameFromFile == null)
        {
            return false;
        }

        var words = TitleNormalizer.Normalize(printed.Raw, tokens: false);
        var compact = RecordingFileNames.Compact(NameFromFile);
        var named = words.Replace(" ", "");
        if (
            compact == named
            || NameFromFile.StartsWith("E-", StringComparison.OrdinalIgnoreCase)
                && compact == "e" + named
        )
        {
            return true;
        }

        // A filename can use just one word from each song, in order.
        // Require every part, including repeats ("Bayou-Suzy-Bayou").
        if (printed.Parts.Count >= 3)
        {
            var names = NameFromFile.Split('-', StringSplitOptions.TrimEntries);
            if (
                names.Length == printed.Parts.Count
                && names
                    .Zip(printed.Parts)
                    .All(pair =>
                        pair.First.Length >= 3
                        && pair.Second.Key.Split(' ')
                            .Contains(TitleNormalizer.Normalize(pair.First))
                    )
            )
            {
                return true;
            }
        }

        var tokens = words.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var initials = string.Concat(tokens.Select(w => w[0]));
        if (initials.Length >= 3 && (compact == initials || compact == "e" + initials))
        {
            return true;
        }

        // The title can be abbreviated while the qualifier stays in
        // full, as in "DWD Reprise" for "Down With Disease (Reprise)".
        return tokens.Length >= 4
            && tokens[^1] is "reprise" or "jam"
            && compact == initials[..^1] + tokens[^1];
    }

    private static bool IsNumber(RecordingFile file) =>
        file.Title.Trim().Length <= 3 && int.TryParse(file.Title, out var n) && n == file.Position;

    // Some uploads tag every track with the concert or venue. A repeated
    // song ("Jam") alone is never a reason to discard an existing title.
    public static IEnumerable<int> RepeatedCaptions(RecordingInput input, DetailClaim[] header)
    {
        var venues = header
            .Where(c => c.Field == "venue")
            .Select(c => TitleNormalizer.Normalize(c.Value))
            .ToHashSet();
        if (input.Venue != null)
        {
            venues.Add(TitleNormalizer.Normalize(input.Venue));
        }

        // A whole sequence of "Song 1", "Song 2", ... or artist names plus
        // numbers is boilerplate. A single "Song 2" can be a real title.
        var artist = TitleNormalizer.Normalize(input.Artist ?? "");
        if (
            input.Files.Count >= 3
            && input.Files.All(f =>
                CaptionSuffix().Match(f.Title) is { Success: true } suffix
                && int.Parse(
                    suffix.Groups["n"].Value,
                    System.Globalization.CultureInfo.InvariantCulture
                ) == f.Position
                && TitleNormalizer.Normalize(f.Title[..suffix.Index]) is { Length: > 0 } prefix
                && (prefix == "song" || prefix == artist)
            )
        )
        {
            foreach (var file in input.Files)
            {
                yield return file.Position;
            }
            yield break;
        }

        var groups = input.Files.GroupBy(f => CaptionNumber().Replace(f.Title, ""));
        foreach (var group in groups)
        {
            if (group.Count() < 3 || group.Count() * 2 < input.Files.Count)
            {
                continue;
            }

            var key = TitleNormalizer.Normalize(group.Key);
            if (
                key is "tmp"
                || key.Length > 3
                    && (
                        venues.Contains(key)
                        || key.StartsWith("live at ", StringComparison.Ordinal)
                        || RecordingDate().IsMatch(group.Key)
                    )
            )
            {
                foreach (var file in group)
                {
                    yield return file.Position;
                }
            }
        }
    }

    [GeneratedRegex(@"^\d{1,3}[ ._-]+", RegexOptions.None, RecordingText.MatchTimeoutMs)]
    private static partial Regex CaptionNumber();

    [GeneratedRegex(@"[ ._-]+(?<n>[0-9]{1,3})$", RegexOptions.None, RecordingText.MatchTimeoutMs)]
    private static partial Regex CaptionSuffix();

    [GeneratedRegex(
        @"\b(?:\d{1,4}[-./](?:\d{1,2}|[a-z]{3,9})[-./](?:\d{2}|\d{4}))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex RecordingDate();

    public static string TitleKey(ParsedTitle parsed) =>
        string.Join(' ', parsed.Parts.Select(p => p.Key));

    // Track numbers alone are ambiguous. A tagged "2001" is a song candidate,
    // whereas a bare numeric file name is only a locator.
    [GeneratedRegex(
        @"^(?:unknown(?: song| track| title)?|untitled|unidentified|not known|no title|tba|tbd|t[0-9]{1,3}|0{4,}|overall compression ratio|compression ratio|track|cd track|audio track|trk|wav)(?: \d+)?$",
        RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex Placeholder();

    [GeneratedRegex(
        @"^(?:\d{1,4}|[\w. -]*[ds]\d+[ ._-]*t\d+[ _-]\d{1,2}|(?:[\w.-]*\d[\w.-]*[._ -])?(?:d(?:isc)?\d+|s(?:et)?\d+)?[ ._-]*(?:t|track)[ ._-]*\d+)(?:[._ -]?(?:fixed|repaired|corrected|split))?(?:_vbr)?\.(?:mp3|flac|wav|shn)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex OpaqueFile();

    [GeneratedRegex(
        @"^(?:[0-9]{1,2}/[0-9]{1,2} All|[""']?\d+(?:\.\d+)? seconds[""']?|(?:[0-9]+\s*)?bit\s+file\s*set|(?:[0-9]+[:.,] *)?(?:overall )?compression ratio\)?|track\s*\d+\s*\((?:cuts? (?:in|out)|incomplete|partial)\)|(?:untitled|unknown)\s+\[[^\]]+\])$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Junk();

    [GeneratedRegex(
        @"\b(?:crowd|audience|tuning|applause|setbreak|break|tuneup|encore)\b",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex LeadIn();
}
