using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Titles;
using static Relisten.Normalization.SectionNotation;

namespace Relisten.Normalization.Recordings;

/// Interpret one printed line without inferring its file position. The sheet
/// reader and the checks on model citations use the same notation.
internal static partial class SheetNotation
{
    // "Disc 2 (Set II)" and "Set II / Disc 2" carry the same information.
    // Read both markers before deciding whether a time belongs to a song.
    internal static (int? Disc, Match? Section, string Remainder)? ReadHeading(string text)
    {
        var first = SectionMarker().Match(text);
        if (!first.Success)
        {
            return null;
        }

        var discFirst = first.Groups["disc"].Success;
        var rest = text[first.Length..].TrimStart(' ', '/', '\t');
        // Some tapers put the running time between the two markers,
        // as in "Disc 2 (49:13) Set 2".
        if (SectionTime().Match(rest) is { Success: true } time)
        {
            var afterTime = rest[time.Length..].TrimStart(' ', '\t', ')', ']', ':', '-', '/');
            rest = SectionMarker().IsMatch(afterTime) ? afterTime : "";
        }

        // A comment about an opener or closer does not start a list.
        if (SectionComment().IsMatch(rest))
        {
            return null;
        }

        var next = rest.Length > 0 ? SectionMarker().Match(rest) : Match.Empty;
        if (next.Success && next.Groups["disc"].Success != discFirst)
        {
            rest = rest[next.Length..].Trim();
        }
        else
        {
            next = Match.Empty;
        }

        var media = discFirst ? first : next;
        var section = discFirst ? next : first;
        return (
            Ordinal(media.Groups["disc"].Value),
            section.Success ? section : null,
            SectionTime().IsMatch(rest) || DiscContents().IsMatch(rest) ? "" : rest
        );
    }

    internal static int? PrintedSeconds(string line, int? fileSeconds = null)
    {
        var locator = Numbered().Match(line);
        var match = locator.Success
            ? TrackTime(line[locator.Length..].Trim())
            : Duration().Match(line);
        return match.Success ? ReadSeconds(match, fileSeconds) : null;
    }

    // Shared by sheet alignment and the checks on Luna's cited rows.
    // A pipe-delimited column can precede the title ("d3t06 | 1:58 | Crowd").
    internal static Match TrackTime(string text)
    {
        var trailing = Duration().Match(text);
        return trailing.Success ? trailing : TimeBefore().Match(text);
    }

    internal static int ReadSeconds(Match duration, int? fileSeconds = null)
    {
        var minutes = int.Parse(duration.Groups["m"].Value, CultureInfo.InvariantCulture);
        var seconds = int.Parse(duration.Groups["s"].Value, CultureInfo.InvariantCulture);
        var elapsed = minutes * 60 + seconds;

        // Some sheets time a song and the applause that follows it
        // separately. Both intervals belong to the same numbered file.
        if (duration.Groups["tailMinutes"].Success)
        {
            var tail =
                int.Parse(duration.Groups["tailMinutes"].Value, CultureInfo.InvariantCulture) * 60
                + int.Parse(duration.Groups["tailSeconds"].Value, CultureInfo.InvariantCulture);
            return elapsed + tail;
        }

        // The third column usually counts CD frames. A continuous
        // recording can be printed in hours, minutes and seconds instead.
        if (
            fileSeconds >= 3600
            && minutes > 0
            && ClockSeconds().Match(duration.Value) is { Success: true } clock
        )
        {
            var clockTime =
                elapsed * 60 + int.Parse(clock.Groups["s"].Value, CultureInfo.InvariantCulture);
            if (RecordingTiming.SameAudio(clockTime, fileSeconds.Value))
            {
                return clockTime;
            }
        }
        return elapsed;
    }

    [GeneratedRegex(
        @"\b\d{1,2}:[0-5]\d:(?<s>[0-5]\d)\b",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex ClockSeconds();

    // Preserve a taper's guess in the printed list without asserting a file title.
    [GeneratedRegex(
        @"^(?:unknown|unidentified|untitled)\b(?:.*\b(?:possibly|maybe|perhaps|probably)\b|\s+.{1,70}\s+(?:song|cover|tune)$)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex TentativeTitle();

    // An explicit "untitled original" is still unidentified even if the
    // taper quotes a working label. A real song called "New Song" survives.
    [GeneratedRegex(
        @"\b(?:new (?:song|tune|original)|original)\b.{0,12}\b(?:unti[l]?tled|unnamed|no title)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex UntitledOriginal();

    internal static bool IsUnknownRow(string line, string title)
    {
        if (RepeatedIndex().Match(line) is { Success: true } index && index.Length == line.Length)
        {
            return true;
        }

        var number = Numbered().Match(line);
        var text = line[number.Length..].Trim();
        var time = TrackTime(text);
        if (time.Success)
        {
            text = text.Remove(time.Index, time.Length).Trim();
        }

        if (ReadHeading(text) is { Remainder.Length: > 0 } heading)
        {
            text = heading.Remainder;
        }

        // A citation can cover a whole list. A name printed only inside
        // "? (with guest)" describes the guest, never the missing song.
        if (text.Contains('?') || text.Contains("unknown", StringComparison.OrdinalIgnoreCase))
        {
            var slots = InlineList()
                .Split(text)
                .Where(s => EvidenceText.ContainsWords(s, title))
                .ToArray();
            if (slots.Length > 0 && slots.All(IsUnidentifiedSlot))
            {
                return true;
            }
        }

        return IsPlaceholder(text)
            || TentativeTitle().IsMatch(text)
            || UntitledOriginal().IsMatch(text);
    }

    internal static bool IsPlaceholder(string text) =>
        TitlePlaceholder.IsGap(Markers().Replace(text, "").TrimEnd('.', ' '));

    internal static bool IsUnidentifiedSlot(string slot)
    {
        var text = slot.Trim(' ', '*', '+', '#');
        return IsPlaceholder(ReadHeading(text)?.Remainder ?? text);
    }

    [GeneratedRegex(
        @"\s*(?:,|(?:-+)?[>→»]+|[.]+\s+(?:-\s+)?(?=[eE][1-4]?\s*:))\s*",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex InlineList();

    internal static string? PrintedTitle(string text, bool numbered = false)
    {
        if (IsTechnicalReport(text))
        {
            return null;
        }

        text = AudioFileSuffix().Replace(text, "");
        text = text.Replace("\\'", "'").TrimStart('*', ' ', '\\');
        if (text.Length < 2 || !char.IsDigit(text[1]))
        {
            text = text.TrimStart('#', ' ');
        }
        if (UnnamedInstrumental().IsMatch(text))
        {
            return "Instrumental";
        }

        text = MissingCue().Replace(text, "");
        text = PlaceholderPart().Replace(text, "");
        text = Markers().Replace(text, "");
        var quoted = QuotedTitle().Match(text);
        if (quoted.Success)
        {
            text = quoted.Groups["name"].Value + quoted.Groups["role"].Value;
        }

        text = TechnicalSuffix().Replace(text, "");
        text = TrailingCredit().Replace(text, "");
        if (!text.StartsWith('['))
        {
            text = Annotation().Replace(text, "");
        }
        text = Suffix()
            .Replace(text, "")
            .Trim(' ', '\t', ',', '.', '-', '→', '>', '<', '»', '~', '_', '/');
        if (
            text.Length is 0 or > 240
            || text.Contains("[removed]", StringComparison.Ordinal)
            || Markup().IsMatch(text)
            || GuestOnly().IsMatch(text)
            || TitlePlaceholder.IsGap(text)
            || Technical().IsMatch(text)
                && !TitleParser.SoundcheckMarker().IsMatch(text)
                && !(numbered && NumberedLabel().IsMatch(text))
        )
        {
            return null;
        }

        var parsed = TitleParser.Parse(text);
        if (
            !parsed.HasText
            || FileReference().IsMatch(text)
            || parsed.Parts.All(p => TitlePlaceholder.IsGap(p.Key))
            || TitlePlaceholder.IsGap(RecordingTrack.TitleKey(parsed))
        )
        {
            return null;
        }

        return text;
    }

    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    internal static bool IsStandaloneHeading(string text)
    {
        return ReadHeading(text.Trim().Trim('{', '}')) is { Remainder.Length: 0 };
    }

    internal static int? OpeningDisc(string text) =>
        ReadHeading(text) is { Disc: int number, Section: not null, Remainder.Length: 0 }
            ? number
            : null;

    internal static bool IntroducesSong(string text, string label)
    {
        var number = Numbered().Match(text);
        if (!number.Success)
        {
            return false;
        }

        var title = text[number.Length..].Trim();
        // “12. Encore Break” names the crowd file. “12. Encore: Fire”
        // marks the start of the song. Only the latter fixes the jump.
        return !BreakTrack().IsMatch(title)
            && !IsStandaloneHeading(title)
            && (
                HeadingLabel(title) == label
                || label == "Encore" && SectionNotation.EncoreSuffix().IsMatch(title)
            );
    }

    internal static Evidence? OpenerHeading(PrintedSong opener, string label, Evidence citation)
    {
        // Older proposals only kept the heading in the printed row or the jump's citation.
        var row = opener.Evidence;
        var heading = opener.Heading ?? (SupportsSection(row.Quote, label) ? row : citation);
        if (
            heading.Line <= 0
            || heading.Source != row.Source
            || heading.Line > row.Line
            || !SupportsSection(heading.Quote, label)
            || IsUnknownRow(row.Quote, opener.Title)
        )
        {
            return null;
        }

        // An unidentified song or soundcheck may have been omitted from the
        // parsed list. Check the first slot before word normalization drops "???".
        var text = heading.Quote.Trim();
        var marker = ReadHeading(text) ?? ReadHeading(text[Numbered().Match(text).Length..].Trim());
        if (marker is { Remainder.Length: > 0 } inline)
        {
            var first = InlineList().Split(inline.Remainder, 2)[0];
            if (
                IsUnidentifiedSlot(first)
                || !EvidenceText.StartsWithWords(inline.Remainder, opener.Title)
            )
            {
                return null;
            }
        }

        return heading;
    }

    internal static bool SupportsSection(string text, string label)
    {
        text = text.Trim().Trim('{', '}');
        // "Disc 3 (Set 2 + Encore, 73:17)" tells us where Set 2 begins.
        // It gives no file for the encore.
        if (ReadHeading(text) is { Remainder.Length: 0 } heading)
        {
            return heading.Section != null && Label(heading.Section) == label;
        }

        var numbered = Numbered().Match(text);
        if (numbered.Groups["encoreTrack"].Success)
        {
            return label == "Encore";
        }
        // In "02 Set II Outro" the 2 belongs to the track number. It
        // cannot also be the start of a "2 Set" heading.
        foreach (Match marker in SectionInLine().Matches(text, numbered.Length))
        {
            // A printed "12. Proving Ground > E: Low Spark" names music
            // before the encore within that file. It gives no jump point.
            if (
                numbered.Success
                && marker.Index > numbered.Length
                && text[numbered.Length..marker.Index].TrimEnd(' ', '(').EndsWith('>')
                && !Numbered().IsMatch(text[(marker.Index + marker.Length)..])
            )
            {
                continue;
            }

            if (
                !marker.Groups["disc"].Success
                && Label(marker) == label
                && !SectionComment().IsMatch(text[(marker.Index + marker.Length)..])
            )
            {
                return true;
            }
        }

        var code = ExplicitLocator(text);
        return code is { Set: int section, Number: 1 } && label == $"Set {section}";
    }

    // "Set II Intro" can mark the jump. "Set II Outro" names the end.

    [GeneratedRegex(
        @"(?:^|\W)(?:[ds]\d{1,2}[\s._-]*)?t(?:rack)?[\s._-]*\d{1,3}\s*$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex FileReference();

    [GeneratedRegex(
        @"^(?:d[0-9]{1,2})?t[0-9]{1,3}\s+.*\b(?:distortion|glitch|dropout|diginoise|clicks?|channel|static|(?:was|were) (?:missing|patched|replaced)|there (?:is|was) (?:a |an )?(?:station ID|gap|patch|cut))\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex DefectRow();

    // An encoder can report success for each file in playback order, just
    // like a perfect numbered setlist. Exclude those lines before matching
    // file codes, counting an unnumbered list or accepting a model citation.
    internal static bool IsTechnicalReport(string text) =>
        EncoderReport().IsMatch(text)
        || ChecksumLine().IsMatch(text)
        || text.StartsWith("compiled by ", StringComparison.OrdinalIgnoreCase)
        || DefectRow().IsMatch(text)
        || AudioTestResult().IsMatch(text)
        || PatchDuration().IsMatch(text)
        || ListTitle().IsMatch(text)
        || EncodingStep().IsMatch(text)
        || CaptureSetup.IsTechnicalPath(text)
        || RecordingSignal.NamesBothFeeds(text)
        || RecordingNote().IsMatch(text)
        || MusicianCredit().IsMatch(text)
        || CueOffsets().IsMatch(text)
        || WebLink().IsMatch(text);

    // A line wrap or copy from a table can insert spaces inside a fingerprint.
    [GeneratedRegex(@"\b[0-9a-f](?:[ \t]?[0-9a-f]){31}", IgnoreCase, RecordingText.MatchTimeoutMs)]
    internal static partial Regex ChecksumLine();

    // Some sheets end each row with a filename column. Others are sidecar
    // exports like "Intro.WAV4.4 MB<img ...>". Keep the untouched citation.
    [GeneratedRegex(
        @"(?:(?:\t| {2,})\S+| +[\w.-]*[ds]\d{1,2}t\d{1,3}[a-z]?)?\.(?:flac|shn|mp3|wav)(?:\s*\d+(?:\.\d+)?\s*[kmg]b(?:\s*<.*)?)?\s*$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex AudioFileSuffix();

    [GeneratedRegex(@"</?[a-z][a-z0-9]*\s+[\w-]+\s*=", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex Markup();

    // A repair log can name both a set and a song. Its time describes
    // the replacement audio, not the full track.
    [GeneratedRegex(
        @"\b(?:first|last)\s+\d{1,3}:\d{2}\s+(?:is|are|from|patched)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex PatchDuration();

    [GeneratedRegex(
        @"^(?:xact\s*\(?\s*)?flac(?:\s*\(?\s*(?:level\s*)?\d\)?)?$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex EncodingStep();

    // A cue report can end in exactly the right duration for every file.
    // The columns before it are offsets, not titles.
    [GeneratedRegex(
        @"^(?:\d+\s+){0,2}(?:(?:\d+:)?\d{1,3}:[0-5]\d(?:[.:]\d{1,3})?[\s|]+){1,3}(?:\d+:)?\d{1,3}:[0-5]\d(?:[.:]\d{1,3})?$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex CueOffsets();

    [GeneratedRegex(
        @"(?:https?://|www\.)\S+|^(?:[\w-]+\.)+(?:org|com|net|edu|us|io|co|tv)(?:/|$)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex WebLink();

    [GeneratedRegex(
        @"^length\s*=\s*\d+:\d+|^(?:#\s*)?generated (?:on|by)\b|^\d+:\d+\.\d+\s+\d{5,}\s+B\b|\b(?:verify (?:ok|md5)|wrote \d+ bytes|ratio\s*=\s*\d|file[- ]set\s*\d+bit|\d+\s*bit[/ ]+\d+(\.\d+)?\s*khz)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex EncoderReport();

    // File verification and dynamic range logs repeat once per track.
    // Both can include track codes and the latter even includes durations.
    [GeneratedRegex(
        @"\.(?:flac|shn|wav|ape|wv):\s*(?:testing|tested|ok|error|failed|successfully|verified)\b"
            + @"|^DR\d+\s+(?:[-+]?(?:\d+(?:[.,]\d+)?|inf)\s*dB\s+){2}",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex AudioTestResult();

    [GeneratedRegex(
        @"\b(?:(?:set [1-4iv]+|encore)\s+source\s*:|thanks to\b|photo(?:graph|s)? by\b|running time\s*\d|(?:ortf|schoeps|sennheiser|neumann|sound devices)\b.{0,40}(?:[>@]|\b(?:mic|cmc\d|mk\d|mixpre)\w*))|\b(?:(?:tapes?|cassettes?)\s*:?\s*(?:set\s*[1-4iv]+\s+)?|set\s*[1-4iv]+\s*:\s*)(?:maxell|tdk|sony)\b|\b(?:crossfaded in\b|lowered peak @|level adjustment @)|^stage lip (?:ortf|dfc)|\b(?:cdwav(?:e)?|soundforge|shntool|flac frontend)\b|^(?:at|akg|mk|km|dpa|ck|cmc)[ -]?\d{1,5}\w*\b.{0,40}(?:>|→)|\b(?:last (?:time )?played|last performance)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex RecordingNote();

    // A musician's name can precede an instrument. A file code in the
    // same position ("d2t07 - Drums") identifies a track.
    [GeneratedRegex(
        @"^[\p{L} .'’\-]{1,50}\s+-\s+(?:bass|keys|keyboards?|piano|sax(?:ophone)?|drums|vocals?|guitar)\s*(?:$|,)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex MusicianCredit();

    [GeneratedRegex(
        @"^\[?(?:(?<encoreTrack>e)(?<n>0[1-9]|[1-9]\d):\s+|(?<n>\d{1,2})(?<encoreTrack>e)[.:]\s*(?=\p{L})|(?<check>soundcheck)(?:t|[._-])?(?<n>[0-9]{1,3})\b[\s.)\]:_\-–]*|\{(?<n>[0-9]{1,3})\}\s*|(?<disc>[1-9])\.(?<n>[0-9]{2})\s+(?!\d{2,4}\b)|(?<n>[0-9]{1,3})\.0\s+|\.(?<n>[0-9]{2})(?:\s+|$)|(?:(?:(?:cd|disc|d)(?<disc>[0-9]{1,2})|(?:set|s)(?<set>[0-9]{1,2}))\s*[._-]?\s*)?(?:t|trk|track)[ _-]*#?\s*(?<n>[0-9]{1,3})\b[\s.)\]:_\-–]*|(?<disc>[1-9])-(?<n>[0-9]{2})\.\s*|(?<n>[0-9]{1,3})(?![0-9:/-][0-9]|\.[0-9]{1,2}(?:[./-][0-9]|\s))(?:\s*(?:\.\)|[.,)\]:_\-–])\s*|(?<bare>\*{1,3}\s+|\s+|$)))",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex Numbered();

    internal static TrackCode? ExplicitLocator(string text)
    {
        var filename = NamedEntry().Match(text);
        if (filename.Success)
        {
            return TrackCode.FromFile(filename.Groups["file"].Value);
        }

        var number = Numbered().Match(text);
        return number.Success ? TrackCode.Read(number) : null;
    }

    internal static bool HasLocator(string text) =>
        Numbered().IsMatch(text) || Duration().IsMatch(text) || NamedEntry().IsMatch(text);

    // CD exports sometimes number every line twice ("02. 02 Song").
    [GeneratedRegex(
        @"^(?<index>\d{1,3})[.)]\s+\k<index>(?:\s+|$)",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex RepeatedIndex();

    [GeneratedRegex(
        @"^(?:(?<file>[^>]{1,200}\.(?:mp3|flac|shn|wav))\s*[-:]\s*|(?<file>[\w.-]{3,130}[sd]\d{1,2}t\d{1,3})\s+(?=\d{1,3}:\d\d))",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex NamedEntry();

    [GeneratedRegex(
        @"^[+*=\-(\s]*(?:the set|(?:set|song|track)\s*list(?: from (?:the )?stage)?|songs|set:)[\s:+*=\-)]*$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex ListTitle();

    [GeneratedRegex(
        @"(?<=\p{L})(?<m>[0-9]{1,2}):(?<s>[0-5][0-9])$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex AttachedDuration();

    [GeneratedRegex(
        @"^(?:\[(?<m>[0-9]{1,3})\.(?<s>[0-5][0-9])\]|(?:\|\s*)?(?:\d{1,3}:[0-5]\d\s+)?[\[(]?(?:0+:)?(?<m>[0-9]{1,3}):(?<s>[0-5][0-9])(?:[.:][0-9]{1,3})?[\])]?(?!\s*[ap]\.?m\b))(?:\s*\|\s*|\s+[-\s]*)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex TimeBefore();

    // A cached printed title may have lost its trailing notation during
    // matching. Only copy a suffix from a complete, single-song citation.
    internal static string? PrintedSuffix(
        string quote,
        string title,
        IReadOnlySet<string> definitions
    )
    {
        var line = quote.Trim();
        if (!line.StartsWith(title, StringComparison.OrdinalIgnoreCase))
        {
            line = line[Numbered().Match(line).Length..];
        }

        if (!line.StartsWith(title, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var suffix = line[title.Length..];
        if (suffix.Length == 0)
        {
            return null;
        }

        // Durations can follow the printed transition. Do not copy the time.
        var time = Duration().Match(suffix);
        if (time.Success)
        {
            suffix = suffix[..time.Index].TrimEnd();
        }
        // Sheet titles omit terminal periods, e.g. S.A.N.T.O.S. >
        if (suffix.StartsWith('.') && suffix.Length > 1)
        {
            suffix = suffix[1..];
        }
        var ending = PrintedEnding().Match(suffix);
        if (!ending.Success)
        {
            return null;
        }

        var marker = ending.Groups["marker"];
        if (!marker.Success || definitions.Contains(marker.Value))
        {
            return suffix;
        }

        // The uploaded sheet may be the only place the footnote is explained.
        // Restore the transition without inventing a dangling reference.
        var arrow = ending.Groups["arrow"];
        return arrow.Success ? " " + arrow.Value : null;
    }

    [GeneratedRegex(
        @"^[ \t]*(?:"
            + Arrow
            + @"[ \t]+(?<marker>"
            + Footnote
            + @")|(?:(?<marker>"
            + Footnote
            + @")[ \t]*)??"
            + Arrow
            + @"?)\z",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex PrintedEnding();

    internal static HashSet<string> DefinedMarkers(string notes) =>
        Definition()
            .Matches(notes)
            .GroupBy(m => m.Groups["marker"].Value)
            .Where(g => g.Count() == 1 && Explanation().IsMatch(g.First().Groups["text"].Value))
            .Select(g => g.Key)
            .ToHashSet();

    [GeneratedRegex(
        @"^[ \t]*(?<marker>" + Footnote + @")[ \t:=-]+(?<text>[^\r\n]+)",
        RegexOptions.Multiline,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Definition();

    // Numbered lists and bullets can look like definitions. Only restore a
    // missing reference for an explicit performance note or credit.
    [GeneratedRegex(
        @"^(?:w/|(?:with|feat(?:uring)?|guest|first time|1st time|debut|unfinished|teases?|acoustic|dedicated to|includes)\b)|\bon (?:guitar|bass|keys|drums|vocals)[.!]?[ \t]*$|\bcover[.!]?[ \t]*$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Explanation();

    private const string Arrow = @"(?<arrow>" + TrackNotation.Arrow + ")";
    private const string Footnote = @"(?:\[\d{1,2}\]|[*#%~†‡^@+&=]+)";

    [GeneratedRegex(
        Footnote + @"(?=\s*(?:[-→>»]|$))",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Markers();

    [GeneratedRegex(
        @"\s*\[(?!(?:reprise|jam|intro|outro|part|instrumental|acoustic|cut|incomplete)\b)[^][]+\](?=\s*(?:[-→>»]|$))",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Annotation();

    // A footnote can refer to the cut itself, even on an unnamed row like "D1T03: 07:43**".
    // Consume the closing brackets and padding once. Otherwise a wide gap before
    // a song name makes the optional suffixes retry every division of the spaces.
    [GeneratedRegex(
        @"(?:\s{2,}(?<m>[0-9]{1,2})\.(?<s>[0-5][0-9])|\s+\((?<m>[0-9]{1,2})\.(?<s>[0-5][0-9])\)|(?:^|\s+|[\[({])(?:[\[({]\s*#?)?(?:0*:)?(?<m>[0-9]{1,3}):(?<s>[0-5][0-9])(?:[.:][0-9]{1,3})?(?:\]\s*\[(?<tailMinutes>[0-9]{1,3}):(?<tailSeconds>[0-5][0-9])\])?"
            + @"(?>[\])} ]*\s*)(?:->|>|(?i:tape flip))?)"
            + $@"(?:\s*{Footnote})?\s*$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex Duration();

    // Running times, disc capacities and clock ranges all describe the
    // section. Leave "01: Fire" and other inline titles for the track reader.
    [GeneratedRegex(
        """
            ^ [\[(]?\s* (?:total(?:\s+time)?\s*:?\s*)?
            (?:[~≈]|about\b|approx(?:imately)?\b\.?)?\s*
            \d+\s* (?:
               :\d{2}(?:[.:]\d{1,3})? (?=$|[^\d\p{L}]|[ap]m\b)
              |\.[0-5]\d\s*$
              |(?:min(?:ute)?s?|h(?:ou)?rs?)\b\.?
            )
            """,
        IgnoreCase | RegexOptions.IgnorePatternWhitespace,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SectionTime();

    [GeneratedRegex(
        @"^(?:part\s+\d+|[+&]\s*encore)(?:[\s)]*$|\s*,?\s*[\[(]?\d+:)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex DiscContents();

    // Consume one marker per repetition. A repeated run inside this loop
    // backtracks over every partition of a divider before a section heading.
    [GeneratedRegex(
        @"(?:\s*(?:\[\d{1,2}\]|[*#%~†‡^@+&=]|\((?:[^()]{1,60}\s+)?cover\)))+\s*$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex Suffix();

    [GeneratedRegex(
        @"\s+[-–—]\s+(?:\d+\s*(?:second|sec)s?\s+(?:drop[ -]?out|cut|patch)\b.*|\(repeat,\s+[^()]+\))$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex TechnicalSuffix();

    [GeneratedRegex(
        @"^(?:.{1,75}\s+-\s+)?[""“](?<name>[^""”]+)[""”](?<role>\s+(?:tuning|jam|tease|reprise)\b)?\s*(?:(?:[(\[*#]|[-–]\s*|(?:w/|with|by|feat\.?|a|an)\s).*)?>?\s*$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex QuotedTitle();

    [GeneratedRegex(@"^x{3,}\s*-\s*(?=.+\(missing\))", IgnoreCase, RecordingText.MatchTimeoutMs)]
    internal static partial Regex MissingCue();

    [GeneratedRegex(
        @"^track\s*[0-9]{1,3}\s*>+\s*(?=\p{L})",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex PlaceholderPart();

    [GeneratedRegex(
        @"\s*(?:->|>)?\s*(?:\((?:(?:[A-Z]\.\s+[^)]{2,40})|[^)]*\b(?:played|on (?:guitar|drums)|had to leave|solo|\p{L}+ (?:&|and) \p{L}+ only)\b[^)]*)\)(?:\s*orig\.? by .*)?|\[removed\])\s*$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex TrailingCredit();

    [GeneratedRegex(
        @"^[Ww]/\s*\p{Lu}[\p{L}.'’\-]+\s+\p{Lu}[\p{L}.'’\-]+$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex GuestOnly();

    [GeneratedRegex(@"^\?+\s*\(instrumental\)$", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex UnnamedInstrumental();

    // "Soundcheck" alone can introduce a section. After a track number
    // it names a file. Similarly, "02) #2 Pencil" is not a footnote.
    [GeneratedRegex(
        @"^(?:sound[ -]?check(?:\s+jam|\s*[/\-:>]\s*.+)?|#\d+\s+(?!w(?:ith)?\b|feat\b)\p{L}.*)$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex NumberedLabel();

    // "#41" can be the whole title. "#1 with a guest" is a note.
    // Likewise, only a total with a quantity or unit ends a list.
    [GeneratedRegex(
        @"^(?:(?:[0-9]{1,2}\s+)?(?:first|1st) time played|first (?:few )?seconds? of\b|please report\b"
            + @"|[;*^@=]|#(?!\d{1,3}\s*(?:$|[-→>»]))|-{3,}|\[\d+\]\s+[a-z]|[0-9a-f]{32}\b|\d+:\d+[\.:]\d+\s+\d{5,}"
            + @"|total\b\s*(?:$|[^\p{L}\s]|(?:times?|run(?:ning)?|runtime|size|tracks?|length|duration|recording|min|disc|show|set)\b)"
            + @"|(?:tape(?:d|r)?(?!\s+(?:chatter|announcement|comments?))|record(?:ed|ing)|transfer(?:red)?|location|venue|source|lineage|mics?"
            + @"|master(?:ed|ing)?|conversion|notes?(?=\s*[:,=\-(]|\s*$|\s+(?-i:[a-z]))|length(?=\s*:)|comments?(?=\s*[:=-])|shntool|length expanded|thanks(?=\s+(?:to|for)\b|\s*:)"
            + @"|band members|personnel|setlist|soundcheck(?!\s*[-=>])|filler|patch(?:es)?(?=\s*[:=-]))(?:\b|:))",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex Technical();
}
