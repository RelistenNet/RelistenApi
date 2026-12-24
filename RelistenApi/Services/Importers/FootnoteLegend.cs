using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization;
using Relisten.Normalization.Recordings;

namespace Relisten.Import;

// A marker belongs to the document that defined it. A sheet may reuse
// a marker for several repairs if it names the affected song in each line.
internal sealed partial class FootnoteLegend
{
    private readonly Dictionary<string, Dictionary<string, int>> definitions = new();
    private readonly Dictionary<string, HashSet<string>> fallbacks = new();
    private readonly FootnoteSources sources = new();
    private readonly FootnoteRoster roster = new();

    public readonly record struct Reading(string Text, bool IsFallback = false);

    public Reading? Explain(string marker, string song, int? citation = null)
    {
        if (!definitions.TryGetValue(marker, out var entries))
        {
            if (fallbacks.TryGetValue(marker, out var options))
            {
                return options.Count == 1 && MatchesSong(options.Single(), song)
                    ? new Reading(options.Single(), true)
                    : null;
            }
            if (citation != null && sources.Explain(marker) is { } source)
            {
                return new Reading(source, true);
            }
            return roster.Credit(marker, []) is { } player && Usable(player)
                ? new Reading(player, true)
                : null;
        }

        // A roster can extend the existing credit only if it contains
        // every player already credited. A new interpretation of multiple
        // entries yields to an explicit definition on the song's own sheet.
        if (roster.Credit(marker, entries.Keys) is { } group && Usable(group))
        {
            return new Reading(group, IsFallback: entries.Count > 1);
        }

        var direct = Explicit(entries, song, citation);
        if (direct != null || citation == null)
        {
            return direct;
        }

        // An asterisk in a transfer chain can have a separate definition
        // above the songs. Only consider notes following this citation.
        if (entries.Any(e => e.Value < citation && Performance().IsMatch(e.Key)))
        {
            return null;
        }

        var notes = entries
            .Where(e => e.Value > citation && !Boilerplate().IsMatch(e.Key))
            .Select(e => e.Key)
            .ToArray();
        var note = notes.Length == 1 ? notes[0] : NamedRepair(notes, song);
        return note != null && IsTrackNote(note, song) ? new Reading(note, true) : null;
    }

    // Unlinked returns and inline pairs need an actual performance credit.
    // A repair or a reference to another date is ambiguous in those layouts.
    public static bool DescribesPerformance(string text) =>
        PerformanceCredit().IsMatch(text) && !OtherDate().IsMatch(text);

    public static bool DescribesTrack(string text) =>
        Performance().IsMatch(text) || Repair().IsMatch(text) || DescribesPerformance(text);

    public static Reading? Scoped(string song, string? text)
    {
        return text != null && IsTrackNote(text, song) && !Boilerplate().IsMatch(text)
            ? new Reading(text, true)
            : null;
    }

    private static Reading? Explicit(Dictionary<string, int> entries, string song, int? citation)
    {
        var text = entries.Count == 1 ? entries.Keys.Single() : NamedRepair(entries.Keys, song);
        if (text == null || !Usable(text))
        {
            return null;
        }

        // A performance credit must never displace a song-specific note
        // from another document (a patch or a missing intro, for example).
        var performance =
            text.Contains("originally recorded by", StringComparison.OrdinalIgnoreCase)
            || text.Contains("without microphones", StringComparison.OrdinalIgnoreCase);
        if (performance && (!CompleteCredit(text) || !MatchesSong(text, song)))
        {
            return null;
        }

        // "Vocal sit in" can stand alone or introduce a name on the next
        // line. Prefer a fuller credit from a sheet that marks this song.
        var fallback = performance || CompleteVerb().IsMatch(text);
        if (citation == null)
        {
            return Timestamp().IsMatch(text) ? null : new Reading(text, fallback);
        }

        if (
            entries[text] <= citation
            || !Standalone(text)
            || (Equipment().IsMatch(text) && RepairTitle(text) != song)
        )
        {
            return null;
        }

        return MatchesSong(text, song) ? new Reading(text, fallback) : null;
    }

    private static bool MatchesSong(string text, string song)
    {
        var only = OnlySong().Match(text);
        return !only.Success || TitleNormalizer.Normalize(only.Groups[1].Value, false) == song;
    }

    // "Bird Song - clipping at 1:28" names the affected song. A phrase
    // like "Patch notes - ..." can describe several tracks.
    public static string? RepairTitle(string text)
    {
        var separator = text.IndexOf(" - ", StringComparison.Ordinal);
        if (separator > 0 && Repair().IsMatch(text))
        {
            return TitleNormalizer.Normalize(text[..separator], false);
        }
        var cut = Cut().Match(text);
        return cut.Success ? TitleNormalizer.Normalize(cut.Groups[1].Value, false) : null;
    }

    private static string? NamedRepair(IEnumerable<string> entries, string song)
    {
        var matches = entries.Where(text => RepairTitle(text) == song).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public void Read(
        string[] source,
        IReadOnlyDictionary<string, (int First, int Last)> citations,
        bool expanded,
        Action<string, int, string>? recordDefinition = null
    )
    {
        roster.Read(source, citations);

        var lines = source
            .SelectMany(
                (line, i) =>
                    (expanded ? FootnoteLines.Definitions(line) : [line]).Select(text =>
                        (Text: text, Number: i + 1)
                    )
            )
            .ToArray();
        string? key = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Text;
            if (line.Length == 0)
            {
                continue;
            }
            if (line.StartsWith("=>", StringComparison.Ordinal))
            {
                key = null;
                continue;
            }

            var repaired = expanded && FootnoteLines.MissingBracket().IsMatch(line);
            var match = Definition().Match(repaired ? "[" + line : line);
            if (!match.Success)
            {
                key = FootnoteSources.Heading(line);
                match = FootnoteRoster.DirectCredit().Match(line);
                if (match.Success && roster.BetweenSongs(match.Groups["marker"].Value))
                {
                    continue;
                }
            }
            if (!match.Success)
            {
                continue;
            }

            var marker = match.Groups["marker"].Value;
            var text = match.Groups["text"].Value.Trim();
            if (key != null)
            {
                sources.Add(key, marker, text);
                continue;
            }
            if (text.Length == 0 || !text.Any(char.IsLetter))
            {
                continue;
            }

            var definition = Complete(marker, text, lines, i, expanded);
            if (definition == null)
            {
                continue;
            }

            var range = expanded ? citations.GetValueOrDefault(marker) : default;
            Store(marker, definition, lines[i].Number, range, repaired, recordDefinition);
        }
    }

    private void Store(
        string marker,
        string text,
        int line,
        (int First, int Last) range,
        bool repaired,
        Action<string, int, string>? recordDefinition
    )
    {
        // A song number like "1]" is a possible definition only below all
        // matching [1] references. A guest list belongs above the first one.
        if (repaired)
        {
            if (range.Last > 0 && range.Last < line)
            {
                AddFallback(marker, text);
            }
        }
        else if (line < range.First && IsGuestCredit(text))
        {
            AddFallback(marker, text);
        }
        else
        {
            recordDefinition?.Invoke(marker, line, text);
            AddDefinition(marker, text, line);
        }
    }

    // A timestamp or equipment chain can explain exactly what happened on
    // a marked track. Require the complete note on the song's own sheet.
    private static bool IsTrackNote(string text, string song) =>
        text.Length is >= 2 and <= 1024
        && CompleteCredit(text)
        && (IsComplete(text) || (Emoticon().IsMatch(text) && IsComplete(text[..^2].TrimEnd())))
        && Standalone(text)
        && !OtherMarker().IsMatch(text)
        && !text.Contains("[removed]", StringComparison.Ordinal)
        && MatchesSong(text, song)
        && RecordingTextFilter.Filter(text) == text;

    private static bool Standalone(string text) =>
        !Wrapped().IsMatch(text)
        && !EmbeddedMarker().IsMatch(text)
        && !text.EndsWith(" -", StringComparison.Ordinal)
        && !text.Contains("---", StringComparison.Ordinal);

    private static bool CompleteCredit(string text) =>
        !text.Contains(" = ", StringComparison.Ordinal)
        && !text.EndsWith('~')
        && (
            !text.Contains(". ", StringComparison.Ordinal)
            || !char.IsDigit(text[^1])
            || Timestamp().IsMatch(text)
        );

    private void AddFallback(string marker, string text)
    {
        if (!Usable(text) || !CompleteCredit(text))
        {
            return;
        }
        if (!fallbacks.TryGetValue(marker, out var options))
        {
            fallbacks[marker] = options = new(StringComparer.OrdinalIgnoreCase);
        }
        options.Add(text);
    }

    private void AddDefinition(string marker, string text, int number)
    {
        if (!definitions.TryGetValue(marker, out var entries))
        {
            definitions[marker] = entries = new(StringComparer.OrdinalIgnoreCase);
        }
        // Prefer the spelling in the last copy, usually the taper notes.
        entries.Remove(text);
        entries[text] = number;
    }

    private static string? Complete(
        string marker,
        string text,
        (string Text, int Number)[] lines,
        int index,
        bool expanded
    )
    {
        var next = index + 1 < lines.Length ? lines[index + 1].Text : "";
        // A named ensemble is a complete credit. Leave the roster on the
        // sheet instead of guessing how many lines belong to it.
        if (expanded && text.EndsWith(':') && Musician().IsMatch(next))
        {
            return IsGuestCredit(text) ? text[..^1] : null;
        }

        if (text.EndsWith(marker, StringComparison.Ordinal))
        {
            // "* First time played *" is a note. "* 24 bit recording *"
            // and other decorative banners do not define a symbol.
            if (
                !expanded
                || !text.EndsWith(" " + marker, StringComparison.Ordinal)
                || !Performance().IsMatch(text)
            )
            {
                return null;
            }
            return text[..^marker.Length].TrimEnd();
        }

        if (
            expanded
            && text.EndsWith(',')
            && Definition().IsMatch(next)
            && Performance().IsMatch(text)
        )
        {
            return text.TrimEnd(',');
        }

        // Stop at the first complete phrase, paragraph break or new definition.
        // Only follow a long continuation on the song's own sheet.
        int end = expanded ? lines.Length : Math.Min(lines.Length, index + 2);
        for (
            var j = index + 1;
            j < end && text.Length < 1024 && NeedsContinuation(text, expanded);
            j++
        )
        {
            next = lines[j].Text;
            if (next.Length == 0 || Definition().IsMatch(next) || Heading().IsMatch(next))
            {
                break;
            }
            text += " " + next;
            if (text.EndsWith(marker, StringComparison.Ordinal))
            {
                return text[..^marker.Length].TrimEnd();
            }
        }
        return text;
    }

    // A second sentence can indicate a credit for an earlier set. A
    // second "on" can limit an instrument credit to a particular song.
    private static bool IsGuestCredit(string text) =>
        GuestCredit().IsMatch(text)
        && !text.Contains(". ", StringComparison.Ordinal)
        && text.IndexOf(" on ", StringComparison.OrdinalIgnoreCase)
            == text.LastIndexOf(" on ", StringComparison.OrdinalIgnoreCase);

    private static bool NeedsContinuation(string text, bool expanded) =>
        Continues().IsMatch(text) || expanded && (Wrapped().IsMatch(text) || OpenParens(text) > 0);

    private static bool UnfinishedPhrase(string text) =>
        Continues().IsMatch(text) && !CompleteVerb().IsMatch(text);

    private static int OpenParens(string text) =>
        text.Count(c => c == '(') - text.Count(c => c == ')');

    private static bool IsComplete(string text) =>
        OpenParens(text) == 0
        // A heading like "Featuring guest vocalists:" needs the list
        // below it. A heading alone cannot explain a track.
        && !text.EndsWith(':')
        && !UnfinishedPhrase(text);

    private static bool Usable(string text) =>
        text.Length is >= 3 and <= 260
        && IsComplete(text)
        && !Heading().IsMatch(text)
        && !Noise().IsMatch(text)
        && (!Timestamp().IsMatch(text) || Repair().IsMatch(text))
        && RecordingTextFilter.Filter(text) == text;

    [GeneratedRegex(
        @"^(?:[-•]\s+)?(?<marker>\[\d{1,2}\]|(?<symbol>[*#^@†‡$%+&!~=])\k<symbol>*)(?![*#^@†‡$%+&!~])\s*(?:[-–—=:/]+\s*)?(?<text>.+)$",
        RegexOptions.None,
        250
    )]
    internal static partial Regex Definition();

    [GeneratedRegex(
        @"^(?i:w/|with\s+)\s*(?!(?i:special guests?\b))(?:the )?\p{Lu}[\p{L}’.'-]+\s+\p{Lu}",
        RegexOptions.None,
        250
    )]
    private static partial Regex GuestCredit();

    [GeneratedRegex(
        @"^[\p{L}.'’ -]{2,46}(?: [-–] | on |, | \()(?:alto |tenor |baritone )?(?:trumpet|sax(?:ophone)?|trombone|guitar|bass|drums|vocals?)\b",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Musician();

    [GeneratedRegex(
        @"(?:[,/&+(]|\b(?:and|with|the|on|or|at|to|as|of|through|a|in|into|by|from|during|an|featuring|including|but|his|her|for|until|than))$",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Continues();

    // "With a guest on" needs another line. "Guest sits in" is complete.
    [GeneratedRegex(
        @"\b(?:sit(?:s|ting)?|sat|join(?:s|ed|ing)?|fade[ds]?|cuts?|mixed|patched|spliced|plugged|kicks?) in$",
        RegexOptions.IgnoreCase,
        250
    )]
    internal static partial Regex CompleteVerb();

    [GeneratedRegex(@"\b(?:were|was|that|so|also)$", RegexOptions.IgnoreCase, 250)]
    private static partial Regex Wrapped();

    private const string Header =
        @"^(?:\d+[.):]\s|(?:notes?|lineage|transferred?|set\s*\d|disc|thanks|please|uploaded|equipment|metadata)\b)";
    private const string BoilerplateWords =
        @"\b(?:download|seeding|tracker|setlist|please|do not sell)\b";

    [GeneratedRegex(
        Header + @"|^(?:source|taped?(?! flip)|recording)\b",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Heading();

    [GeneratedRegex(
        Header
            + "|"
            + BoilerplateWords
            + @"|^(?:source(?![, :]+tracks?\b)|recorded by|recorded and transferred|taped by)\b|total run time",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Boilerplate();

    [GeneratedRegex(@"[*†‡^$]+\s*\w|#+(?!\s*\d+\b)\s*\w|@+\s*\p{L}", RegexOptions.None, 250)]
    private static partial Regex OtherMarker();

    [GeneratedRegex(@" :[()/]$", RegexOptions.None, 250)]
    private static partial Regex Emoticon();

    [GeneratedRegex(
        BoilerplateWords
            + @"|[<>]|\b(?:flac|shn|md5|kbps|khz|bit|(?<!originally )recorded by|taped by|taper|(?<!without )microphones|transfer|copyright)\b|\[removed\]|[*#@†‡^$]+\s*\w",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Noise();

    [GeneratedRegex(@"\d{1,2}:\d\d", RegexOptions.None, 250)]
    private static partial Regex Timestamp();

    [GeneratedRegex(
        @"\b(?:patch(?:ed)?|splic(?:e|ed)|drop ?outs?|cross ?fad(?:e|ed)|tape flips?|level changes?|clipping|clipped|cut (?:in|at)|missing|distortion|noise|pops?)\b",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Repair();

    [GeneratedRegex(
        @"^cut (?:at (?:start|end) of|in) (.+?) \(d\d+t\d+\) patched\b",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Cut();

    [GeneratedRegex(@"\bonly [""“]([^""”]+)", RegexOptions.IgnoreCase, 250)]
    private static partial Regex OnlySong();

    [GeneratedRegex(@"(?:^|\s)[*#@^%$]+\s*(?:[“""\p{L}])", RegexOptions.None, 250)]
    private static partial Regex EmbeddedMarker();

    [GeneratedRegex(
        @"\b(?:mic cables?|interconnect cables?|ceiling mount|sample rate|wav files?)\b",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Equipment();

    [GeneratedRegex(
        @"^(?:w(?:/|ith\b)|(?:first|last|only) (?:time|performance)|debut)|\b(?:plays?|played|acoustic|guitar|saxophone|percussion|piano|drums|vocals|tease|accordion|harmonica)\b",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Performance();

    [GeneratedRegex(@"\b(?:last|first) .{2,40}\d+/\d+/\d+", RegexOptions.IgnoreCase, 250)]
    private static partial Regex OtherDate();

    [GeneratedRegex(
        @"^(?:with |w/|w/out |without |first time played|debut|unfinished)|\b(?:tease[s]?|on (?:bass|guitar|drums|saxophone)|acoustic|solo|vocals|special guests)\b",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex PerformanceCredit();
}
