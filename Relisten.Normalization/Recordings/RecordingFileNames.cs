using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

/// Read names and indices from the audio files without depending on a track sheet.
internal sealed partial class RecordingFileNames(IReadOnlyList<RecordingFile> files)
{
    private readonly string?[]? series = SeriesTitles(files);
    private Dictionary<int, string>? repeatedIndices;

    // Recorders can number each take independently, e.g. ...010, ...101, ...102.
    // Require the take counter to advance as well as the file counter to restart.
    internal static bool RestartsBefore(string previous, string intro, string opener)
    {
        var last = System.IO.Path.GetFileNameWithoutExtension(previous);
        var first = System.IO.Path.GetFileNameWithoutExtension(intro);
        var second = System.IO.Path.GetFileNameWithoutExtension(opener);
        return first.Length >= 3
            && last.Length == first.Length
            && second.Length == first.Length
            && first.EndsWith("01", StringComparison.Ordinal)
            && second.EndsWith("02", StringComparison.Ordinal)
            && first.AsSpan(..^2).SequenceEqual(second.AsSpan(..^2))
            && last.AsSpan(..^3).SequenceEqual(first.AsSpan(..^3))
            && char.IsAsciiDigit(last[^3])
            && char.IsAsciiDigit(first[^3])
            && first[^3] == last[^3] + 1
            && !last.EndsWith("00", StringComparison.Ordinal)
            && char.IsAsciiDigit(last[^2])
            && char.IsAsciiDigit(last[^1]);
    }

    public string? FromSeries(int position) => series?[position - 1];

    public string? WithoutRepeatedIndex(int position, string? title)
    {
        if (string.IsNullOrEmpty(title) || !char.IsAsciiDigit(title[0]))
        {
            return title;
        }

        repeatedIndices ??= RepeatedIndices(files);
        return
            repeatedIndices.TryGetValue(position, out var index)
            && title.StartsWith(index + " ", StringComparison.Ordinal)
            ? title[index.Length..].TrimStart()
            : title;
    }

    // A short excerpt can carry the song after a date, or before a
    // recording identifier. Only confirm words supplied by the notes.
    // Never turn that arbitrary slice of a filename into a song on its own.
    public static bool Confirms(string name, string printed)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(name);
        var words = Compact(printed);
        if (words.Length < 4 || !words.Any(char.IsLetter))
        {
            return false;
        }

        var tail = stem.Length - words.Length;
        if (
            tail > 0
            && (char.IsDigit(stem[tail - 1]) || stem[tail - 1] is '-' or '_')
            && stem.EndsWith(words, StringComparison.OrdinalIgnoreCase)
        )
        {
            return true;
        }

        // The track number and the song can be separated by punctuation
        // and spaces ("20010823_01. Song Beard"). Require the complete
        // suffix. "Grace" cannot confirm "02. Amazing Grace".
        var numbered = NumberedSuffix().Match(stem);
        if (numbered.Success && Compact(numbered.Groups["title"].Value) == words)
        {
            return true;
        }

        var prefix = SongBeforeDate().Match(stem);
        return prefix.Success && Compact(prefix.Groups["title"].Value) == words;
    }

    [GeneratedRegex(
        @"(?:^|[\s_.-])\d{1,3}[.)]\s*(?<title>\p{L}[^/\\]{1,179})$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex NumberedSuffix();

    // The sheet supplies word boundaries in "Set2T04GoldenAge>". Require
    // every character other than spaces, including punctuation and numbers.
    internal static bool JoinsTrackAndSong(string stem, PrintedSong entry, int position)
    {
        var title = entry.Title;
        if (title.Length < 2 || !char.IsLetter(title[0]))
        {
            return false;
        }

        if (stem.EndsWith('>'))
        {
            stem = stem[..^1];
        }

        if (!stem.EndsWith(title, StringComparison.OrdinalIgnoreCase))
        {
            title = title.Replace(" ", "");
            if (!stem.EndsWith(title, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        var prefix = stem[..^title.Length];
        return prefix.IndexOfAny(['>', '→', '»', '(', '[']) < 0
            && TrackCode.EndsInTrackNumber(
                prefix,
                position,
                SheetNotation.ExplicitLocator(entry.Evidence.Quote)
            );
    }

    internal static string Compact(string value) =>
        TitleNormalizer.Normalize(value, tokens: false).Replace(" ", "");

    [GeneratedRegex(
        @"^(?:\d{1,3}(?=\p{L}))?(?<title>[\p{L}\d][^/\\]{1,150}?)\s*[-_]\s*[a-zA-Z]+(?:19|20)\d{2}[-_.]\d{1,2}[-_.]\d{1,2}(?!\d)",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SongBeforeDate();

    // The title tag can be a file name with a song after the track code.
    // Isolate that field before the shared parser strips a recording identifier.
    internal static string? FileTitle(string value, TrackCode? code = null)
    {
        if (!AudioFile().IsMatch(value))
        {
            return null;
        }

        var stem = System.IO.Path.GetFileNameWithoutExtension(value);
        if (code?.Disc != null && TrackCode.DiscPair(value) is { Success: true } pair)
        {
            return FilenameWords(pair, value);
        }

        if (
            DatedSong().IsMatch(stem)
            && TitleParser.Parse(value).Parts is [var songPart]
            && songPart.Hint == PartHint.Song
        )
        {
            return songPart.Text;
        }

        var match =
            code is { Disc: null, Set: null, Number: >= 101 }
            && stem.StartsWith(
                code.Value.Number.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal
            )
                ? JoinedTitle().Match(stem)
                : Match.Empty;
        if (!match.Success)
        {
            match = SongSuffix(stem);
        }
        if (!match.Success)
        {
            return null;
        }

        return FilenameWords(match, value);
    }

    private static string? FilenameWords(Match match, string value)
    {
        var song = match.Groups["song"].Value;
        // "06a Banter - Artist - Venue (City, State) June 3, 2017".
        // Preserve hyphens in the music unless the final field is dated.
        var fields = song.Split(" - ");
        if (fields.Length >= 3 && Year().IsMatch(fields[^1]))
        {
            song = string.Join(" - ", fields[..^2]);
        }

        if (SongBeforeDate().Match(song) is { Success: true } dated)
        {
            song = dated.Groups["title"].Value;
        }
        if (song.EndsWith("_vbr", StringComparison.OrdinalIgnoreCase))
        {
            song = song[..^4];
        }

        // archive.org can derive 01-Round_Here.wav.mp3 from a file
        // whose name still contains the earlier encoding's extension.
        var words = TitleParser
            .TrailingFileCode()
            .Replace(AudioFile().Replace(song, ""), "")
            .Replace('_', ' ')
            .Trim();
        words = TitleParser.MedleyContents(words) ?? words;
        if (
            words.Equals("full", StringComparison.OrdinalIgnoreCase)
            && FullVersionStem(value) != null
        )
        {
            // A "-full" suffix after a track code can identify an
            // alternate edit. It cannot supply the name by itself.
            return null;
        }
        if (words.StartsWith('[') && words.EndsWith(']'))
        {
            words = words[1..^1].Trim();
        }

        if (words.All(char.IsDigit))
        {
            return words.Length is 3 or 4 ? words : null;
        }

        return
            (words.Any(char.IsLetter) || words.StartsWith('#') || match.Groups["range"].Success)
            && !TitleParser.CodecSuffix().IsMatch(words)
            ? words
            : null;
    }

    // Check "01Chameleon" and "show_01_The_Wheel" against other files
    // on the same transfer. Another mix or an unnumbered bonus track
    // need not share that format. A disc number never implies a set.
    private static string?[]? SeriesTitles(IReadOnlyList<RecordingFile> files)
    {
        if (files.Count < 3)
        {
            return null;
        }

        var series = files
            .Select((file, i) => (Index: i, Match: SeriesMatch(file.Name)))
            .Where(item => item.Match.Success)
            .GroupBy(item =>
                (item.Match.Groups["prefix"].Value, item.Match.Groups["disc"].Success)
            );

        string?[]? titles = null;
        foreach (var group in series)
        {
            // A repeated suffix like "dsbd" describes the recording.
            if (
                group.Count() < 3
                || !FollowsSequence(group.Select(item => item.Match))
                || !group
                    .Select(item => item.Match.Groups["song"].Value)
                    .Where(value => value.Length != 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Skip(1)
                    .Any()
            )
            {
                continue;
            }

            titles ??= new string?[files.Count];
            foreach (var (index, match) in group)
            {
                if (
                    FilenameWords(match, files[index].Name) is { } words
                    && !RecorderCode().IsMatch(words)
                )
                {
                    titles[index] = SuggestedTitle(words);
                }
            }
        }

        return titles;
    }

    // A missing title is an invitation to inspect the filename, not to
    // promote source labels or a counter such as "Part_3_of_8".
    internal static string? SuggestedTitle(string words)
    {
        var title = SheetNotation.PrintedTitle(words, numbered: true);
        return title == null || FileLabel().IsMatch(Compact(title)) ? null : title;
    }

    [GeneratedRegex(
        @"^(?:e|enc|sbd|dsbd|aud|daud|mtx|of\d+|(?:set\d+)?(?:song|part|track)\d+|unknown(?:song|title|track)?\d*)$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex FileLabel();

    [GeneratedRegex(
        @"(?<!\d)(?:19|20)\d{2}(?!\d)",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Year();

    private static Match SeriesMatch(string name)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(name);
        var match = DatedSeriesIndex().Match(stem);
        return match.Success ? match : SeriesIndex().Match(stem);
    }

    private static bool FollowsSequence(IEnumerable<Match> matches)
    {
        foreach (var disc in matches.GroupBy(m => m.Groups["disc"].Value))
        {
            var numbers = disc.Select(m =>
                    int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture)
                )
                .ToArray();
            if (disc.Key.Length > 0)
            {
                Array.Sort(numbers);
            }

            // An explicit track marker (t01, t02, t04) identifies its
            // own file despite a missing track. A bare number cannot.
            var explicitTrack = disc.First().Groups["marker"].Success;
            if (
                numbers[0] != 1
                || numbers
                    .Zip(numbers.Skip(1))
                    .Any(p => p.Second <= p.First || p.Second > p.First + 1 && !explicitTrack)
            )
            {
                return false;
            }
        }
        return true;
    }

    [GeneratedRegex(
        @"^(?:(?<prefix>.+?[-_ ])(?<n>[0-9]{2})(?:[.)]?[-_ ]+|$)|(?<disc>0[1-9])?(?<n>[0-9]{2})|(?<prefix>.*(?:(?<=\d)(?<marker>[tT])|\p{L}))(?<n>[0-9]{2}))(?<song>(?:[0-9]+[ _])?\p{L}[^/\\]{1,179})?$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SeriesIndex();

    [GeneratedRegex(
        @"^(?:(?:(?<prefix>.*(?:19|20)\d\d[-_.]\d\d[-_.]\d\d)(?:[-_](?<disc>0[1-9]))?|(?<prefix>.*[0-9]{6})(?<disc>i{1,3}|iv))[-_](?<n>[0-9]{2})|(?<n>[0-9]{2})_(?<prefix>\d{1,2}_\d{1,2}_\d{2,4}))[-_](?<song>(?:[0-9]+[ _])?\p{L}[^/\\]{1,179})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex DatedSeriesIndex();

    [GeneratedRegex(
        @"\d{6}|(?:19|20)\d{2}[.-]\d\d[.-]\d\d|[sd]\d+t\d+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex RecorderCode();

    internal static string? FullVersionStem(string name)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(name);
        return
            stem.EndsWith("-full", StringComparison.OrdinalIgnoreCase)
            && TitleSuffix().IsMatch(stem)
            ? stem[..^5]
            : null;
    }

    internal static string BeforeFileTitle(string stem)
    {
        var suffix = SongSuffix(stem);
        return suffix.Success ? stem[..suffix.Groups["suffix"].Index] : stem;
    }

    [GeneratedRegex(
        @"\.(?:mp3|flac|wav|shn)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex AudioFile();

    // A standalone excerpt can be named by date, song and recording type,
    // without a track number. The regular title parser removes the source.
    [GeneratedRegex(
        @"^[a-z]+\d{4}-\d\d-\d\d-\s+\p{L}[^/\\]{1,100}\s+(?:sbd|aud)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex DatedSong();

    [GeneratedRegex(
        @"(?:[ds]0?[1-9][._ -]*t|(?:set|disc|(?<![a-z])s|(?<![a-z])d)[ _-]*0?[1-9][ _-]+|(?<!se)t(?:rack)?[ ._-]*)[0-9]{1,3}(?<suffix>[ _-]+(?<song>[^/\\]{1,180}))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex TitleSuffix();

    // "03 03 Cold Rain" can repeat the local number, while "d2t01 18 Cold Rain"
    // also counts across discs. Preserve numbers in song titles ("03 46 Days")
    // unless several files establish the same numbering convention.
    private static Dictionary<int, string> RepeatedIndices(IReadOnlyList<RecordingFile> files)
    {
        var local = new Dictionary<int, string>();
        var continuous = new Dictionary<int, string>();
        foreach (var file in files)
        {
            var match = DoubleIndex().Match(file.Name);
            if (!match.Success)
            {
                continue;
            }

            var number = match.Groups["second"].Value;
            if (match.Groups["first"].Value == number)
            {
                local[file.Position] = number;
            }
            if (int.Parse(number, CultureInfo.InvariantCulture) == file.Position)
            {
                continuous[file.Position] = number;
            }
        }

        if (local.Values.Distinct().Count() < 3)
        {
            local.Clear();
        }
        if (continuous.Count >= 3)
        {
            foreach (var (position, number) in continuous)
            {
                local[position] = number;
            }
        }
        return local;
    }

    [GeneratedRegex(
        @"(?:^|[/tT])(?<first>[0-9]{1,3})[ _-]+(?<second>[0-9]{1,3})[ _-]+(?=\p{L})",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex DoubleIndex();

    // "01 Crowd.mp3", "03-Letters_From_The_Wasteland.mp3" and
    // "show 04. Ballad.mp3" have no explicit t before the track number.
    private static Match SongSuffix(string stem)
    {
        // An index at the start takes precedence over a suffix inside
        // the song name, such as the "t 1" in "Part 1".
        var indexed = IndexedTitle().Match(stem);
        if (indexed.Success)
        {
            return indexed;
        }

        var marked = TitleSuffix().Match(stem);
        if (marked.Success)
        {
            return marked;
        }

        var numbered = NumericSong().Match(stem);
        return numbered.Success ? numbered : NumberAndTitle().Match(stem);
    }

    [GeneratedRegex(
        @"^(?:[1-9]\.)?\d{1,3}[a-c]?(?<suffix>\.?\s+(?<song>\p{L}[^/\\]{0,179}))$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex IndexedTitle();

    // Consume the first index in "03 46 Days" or "03 555". Searching
    // for the last number followed by a word would silently drop "46".
    [GeneratedRegex(
        @"^\d{1,3}(?<suffix>[.)]?[\s_-]+(?<song>\d{1,4}(?:[\s_]+\p{L}[^/\\]{0,176})?))$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex NumericSong();

    [GeneratedRegex(
        @"^\d{3}(?<song>\p{L}[^/\\]{1,179})$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex JoinedTitle();

    [GeneratedRegex(
        @"(?:^\d{1,3}| \d{2,3})(?<suffix>(?:[.)][\s_-]*|[\s_-]+)(?<song>[\p{L}(\[""'’][^/\\]{0,179})|[.)]?\s+(?<song>#\d{1,4}|(?<range>\d{1,2}-\d{1,2})))$",
        RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex NumberAndTitle();

    public static string? NumberedStem(string name)
    {
        var match = VariableNumber().Match(name);
        if (!match.Success)
        {
            return null;
        }

        var stem = name[..match.Index];
        if (stem.EndsWith(" Song", StringComparison.OrdinalIgnoreCase) && AudioFile().IsMatch(name))
        {
            return "Song";
        }

        if (stem is "d" or "D" or "s" or "S" && name.Length == 4)
        {
            return stem;
        }

        return AudioFile().IsMatch(name) || stem.Any(char.IsDigit) || match.Groups["code"].Success
            ? stem
            : null;
    }

    [GeneratedRegex(
        @"(?:(?<code>(?:set|s|disc|d)\d{1,2}[\s._-]*)?(?:track|t)[\s._-]*|early|late)?\d{1,3}(?:_split)?(?:_vbr)?(?:\.(?:mp3|flac|wav|shn))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex VariableNumber();
}
