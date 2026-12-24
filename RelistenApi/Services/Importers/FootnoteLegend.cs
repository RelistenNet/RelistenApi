using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Recordings;

namespace Relisten.Import;

// Definitions belong to a recording. Two different explanations for the
// same marker are evidence for the marker, never permission to pick one.
internal sealed partial class FootnoteLegend
{
    private readonly Dictionary<string, string?> definitions = new();

    public string? Explain(string marker) => definitions.GetValueOrDefault(marker);

    public void Read(string[] lines)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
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
            if (
                text.Length == 0
                || !text.Any(char.IsLetter)
                || text.EndsWith(marker, StringComparison.Ordinal)
            )
            {
                continue;
            }

            var next = i + 1 < lines.Length ? lines[i + 1] : "";
            if (
                Continues().IsMatch(text)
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
            string? explanation = Usable(text) ? text : null;
            if (
                definitions.TryGetValue(marker, out var previous)
                && !string.Equals(previous, explanation, StringComparison.OrdinalIgnoreCase)
            )
            {
                explanation = null;
            }
            definitions[marker] = explanation;
        }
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
        @"(?:[,/&+(]|\b(?:and|with|the|on|or|at|to|as|of|through|a|in|into|by|from|during|an|featuring|including|but|his|her|for|until))$",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Continues();

    [GeneratedRegex(
        @"^(?:\d+[.):]\s|(?:notes?|source|lineage|taped?|transferred?|set\s*\d|disc|recording|thanks|please|uploaded|equipment|metadata)\b)",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Heading();

    [GeneratedRegex(
        @"[<>]|(?:\d{1,2}:\d\d)|\b(?:flac|shn|md5|kbps|khz|bit|download|seeding|tracker|recorded by|taped by|taper|microphones|transfer|setlist|copyright|please|do not sell)\b|\[removed\]|[*#@†‡^$]+\s*\w",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Noise();
}
