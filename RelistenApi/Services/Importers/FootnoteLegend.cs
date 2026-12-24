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

    public string? Explain(string marker, string song, int? citation = null)
    {
        if (!definitions.TryGetValue(marker, out var entries))
        {
            return null;
        }

        var text = entries.Count == 1 ? entries.Keys.Single() : NamedRepair(entries.Keys, song);
        if (text == null || !Usable(text))
        {
            return null;
        }

        if (citation == null)
        {
            return Timestamp().IsMatch(text) ? null : text;
        }
        if (
            entries[text] <= citation
            || Wrapped().IsMatch(text)
            || EmbeddedMarker().IsMatch(text)
            || text.EndsWith(" -", StringComparison.Ordinal)
            || text.Contains("---", StringComparison.Ordinal)
            || Equipment().IsMatch(text)
        )
        {
            return null;
        }

        var only = OnlySong().Match(text);
        return only.Success && TitleNormalizer.Normalize(only.Groups[1].Value, false) != song
            ? null
            : text;
    }

    // "Bird Song - clipping at 1:28" names the affected song. A phrase
    // like "Patch notes - ..." can describe several tracks.
    public static string? RepairTitle(string text)
    {
        var separator = text.IndexOf(" - ", StringComparison.Ordinal);
        return separator > 0 && Repair().IsMatch(text)
            ? TitleNormalizer.Normalize(text[..separator], false)
            : null;
    }

    private static string? NamedRepair(IEnumerable<string> entries, string song)
    {
        var matches = entries.Where(text => RepairTitle(text) == song).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public void Read(string[] source, bool expanded = false)
    {
        var lines = source
            .SelectMany(
                (line, i) =>
                    (expanded ? FootnoteLines.Definitions(line) : [line]).Select(text =>
                        (Text: text, Number: i + 1)
                    )
            )
            .ToArray();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Text;
            if (line.StartsWith("=>", StringComparison.Ordinal))
            {
                continue;
            }

            var match = Definition().Match(line);
            if (!match.Success)
            {
                match = Credit().Match(line);
            }
            if (!match.Success)
            {
                continue;
            }

            var marker = match.Groups["marker"].Value;
            var text = match.Groups["text"].Value.Trim();
            if (text.Length == 0 || !text.Any(char.IsLetter))
            {
                continue;
            }

            var next = i + 1 < lines.Length ? lines[i + 1].Text : "";
            var definition = Complete(marker, text, next, expanded);
            if (definition == null)
            {
                continue;
            }

            if (!definitions.TryGetValue(marker, out var entries))
            {
                definitions[marker] = entries = new(StringComparer.OrdinalIgnoreCase);
            }
            // Prefer the spelling in the last copy, usually the taper notes.
            entries.Remove(definition);
            entries[definition] = lines[i].Number;
        }
    }

    private static string? Complete(string marker, string text, string next, bool expanded)
    {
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
            text = text[..^marker.Length].TrimEnd();
        }
        else if (
            expanded
            && text.EndsWith(',')
            && Definition().IsMatch(next)
            && Performance().IsMatch(text)
        )
        {
            text = text.TrimEnd(',');
        }
        else if (
            (Continues().IsMatch(text) || expanded && Wrapped().IsMatch(text))
            && next.Length > 0
            && !Definition().IsMatch(next)
            && !Heading().IsMatch(next)
        )
        {
            text += " " + next;
            if (text.EndsWith(marker, StringComparison.Ordinal))
            {
                text = text[..^marker.Length].TrimEnd();
            }
        }

        return text;
    }

    private static bool Usable(string text) =>
        text.Length is >= 3 and <= 260
        && text.Count(c => c == '(') == text.Count(c => c == ')')
        // A heading like "Featuring guest vocalists:" needs the list
        // below it. A heading alone cannot explain a track.
        && !text.EndsWith(':')
        && !Continues().IsMatch(text)
        && !Heading().IsMatch(text)
        && !Noise().IsMatch(text)
        && (!Timestamp().IsMatch(text) || Repair().IsMatch(text))
        && RecordingTextFilter.Filter(text) == text;

    [GeneratedRegex(
        @"^(?:[-•]\s+)?(?<marker>\[\d{1,2}\]|(?<symbol>[*#^@†‡$%+&!~=])\k<symbol>*)(?![*#^@†‡$%+&!~])\s*(?:[-–—=:/]+\s*)?(?<text>.+)$",
        RegexOptions.None,
        250
    )]
    private static partial Regex Definition();

    [GeneratedRegex(
        @"^(?<text>[\p{L}.'’ -]{2,46} [-–:] (?:Guest )?(?:Lead |Backing |Acoustic |Electric )?(?:Vocals?|Guitars?|Bass|Saxophone|Drums|Keys|Piano|Fiddle|Mandolin|Harmonica))\s*(?<marker>[*#@^]+)$",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Credit();

    [GeneratedRegex(
        @"(?:[,/&+(]|\b(?:and|with|the|on|or|at|to|as|of|through|a|in|into|by|from|during|an|featuring|including|but|his|her|for|until|than))$",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Continues();

    [GeneratedRegex(@"\b(?:were|was|that)$", RegexOptions.IgnoreCase, 250)]
    private static partial Regex Wrapped();

    [GeneratedRegex(
        @"^(?:\d+[.):]\s|(?:notes?|source|lineage|taped?(?! flip)|transferred?|set\s*\d|disc|recording|thanks|please|uploaded|equipment|metadata)\b)",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Heading();

    [GeneratedRegex(
        @"[<>]|\b(?:flac|shn|md5|kbps|khz|bit|download|seeding|tracker|recorded by|taped by|taper|microphones|transfer|setlist|copyright|please|do not sell)\b|\[removed\]|[*#@†‡^$]+\s*\w",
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
}
