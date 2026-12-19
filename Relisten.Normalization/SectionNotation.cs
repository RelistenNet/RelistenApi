using System;
using System.Text.RegularExpressions;

namespace Relisten.Normalization;

/// Printed headings allow more variants than prefixes we can safely
/// remove from a song title. Keep both readers on the same vocabulary.
internal static partial class SectionNotation
{
    internal static string? HeadingLabel(string value)
    {
        var match = SectionMarker().Match(value);
        return
            !match.Success
            || match.Groups["disc"].Success
            || SectionComment().IsMatch(value[match.Length..])
            ? null
            : Label(match);
    }

    internal static string Label(Match match)
    {
        if (match.Groups["enc"].Success)
        {
            var number = Ordinal(match.Groups["encore"].Value);
            return number is > 1 ? $"Encore {number}" : "Encore";
        }

        var word = match.Groups["set"].Value;
        if (match.Groups["fraction"].Success)
        {
            return $"Set {Ordinal(word)}.5";
        }
        return word.ToLowerInvariant() switch
        {
            "early" => "Early Show",
            "late" => "Late Show",
            _ => $"Set {Ordinal(word)}",
        };
    }

    internal static int? Ordinal(string text) =>
        text.ToLowerInvariant() switch
        {
            "1" or "01" or "one" or "i" or "first" or "1st" or "early" => 1,
            "2" or "02" or "two" or "ii" or "second" or "2nd" or "late" => 2,
            "3" or "03" or "three" or "iii" or "third" or "3rd" or "3ed" => 3,
            "4" or "04" or "four" or "iv" or "fourth" or "4th" => 4,
            _ => null,
        };

    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private const string Order =
        @"(?:0?[1-4]|i{1,3}|iv|one|two|three|four|first|second|third|fourth|1st|2nd|3rd|4th)";

    private const string SectionPattern =
        @"[\s*~#=\[\(\-]*(?:(?:disc|disk|cd|d(?=\d\s*(?:/\s*set\b|[:.]?$)))\s*[#:]?\s*(?<disc>"
        + Order
        + @")(?:\s+of\s+\d{1,2})?|(?:cd/)?set\s*[-#]?\s*(?:the\s+)?(?<set>"
        + Order
        + @")(?:\s*/\s*[2-4](?=\s*:?\s*$)|(?<part>[a-e])(?=\s*:?\s*$))?(?<fraction>\.5\b(?:\s*\([^)]{1,65}\))?)?|(?<set>first|second|third|fourth|1st|2nd|3rd|3ed|4th|[1-4])\s+set(?!\s*\d)|(?<set>i{1,3}|iv)(?=\s*[:)\]])|(?<set>early|late)\s+(?:show|set)|(?<enc>(?<encore>[1-4])(?:st|nd|rd|th)\s+(?:e|enc|encore)(?=[:.]|$))|(?<enc>encore(?:s|\(s\))?|enc|e(?=\s*(?:[1-4]\b|[:>\])]|\.(?!\p{L}\.)|-\s|$)))\s*(?:#\s*)?(?<encore>(?:0?[1-4]|i{1,3}|iv|(?:one|two|three|four)(?=\s*(?:[:.)]|$))))?)(?=$|[\s,:/\]\(\).~*#=\->|])[\s,:\]\).~*#=\->]*";

    [GeneratedRegex("^" + SectionPattern, IgnoreCase, NormalizationRegex.MatchTimeoutMs)]
    internal static partial Regex SectionMarker();

    [GeneratedRegex(@"(?<!\p{L})" + SectionPattern, IgnoreCase, NormalizationRegex.MatchTimeoutMs)]
    internal static partial Regex SectionInLine();

    [GeneratedRegex(
        @"^\s*(?:(?:opener|closer)\s+(?:is|was|features?|included)|outro|crowd out|clos(?:es|ed) with|ends? with)\b",
        IgnoreCase,
        NormalizationRegex.MatchTimeoutMs
    )]
    internal static partial Regex SectionComment();

    [GeneratedRegex(
        @"^[\[\(* ~_-]*(?:(?:pre[ -])?enc(?:ore)?[\s._-]+(?:break|call|crowd|applause|noise|intro)\b|call for (?:an )?encore\b|set\s*break\b)",
        IgnoreCase,
        NormalizationRegex.MatchTimeoutMs
    )]
    internal static partial Regex BreakTrack();

    [GeneratedRegex(
        @"^(?:e[1-4]\s*:|(?:encore|enc|e)\s*(?::|\.(?!\p{L}\.))|[\[(]e(?:ncore)?[\])](?=\s*\S)|encore\s*-(?=\s+\S))\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    internal static partial Regex EncorePrefix();

    // "Ripple (Encore)" and "E: Ripple" name the same song. Keep
    // standalone "Encore" available to classify as a break.
    [GeneratedRegex(
        @"(?<=\S)\s+[\[(](?:enc(?:ore)?\.?|e)[\])]\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    internal static partial Regex EncoreSuffix();

    [GeneratedRegex(
        @"^(?:set|disc|cd)\s*(?:\d+|[ivx]+)\s*[-:.]\s*",
        RegexOptions.IgnoreCase,
        NormalizationRegex.MatchTimeoutMs
    )]
    internal static partial Regex SetPrefix();

    [GeneratedRegex(
        @"(?:^|\s)e(?<n>[1-9]):\s*(?=\p{L})",
        IgnoreCase,
        NormalizationRegex.MatchTimeoutMs
    )]
    internal static partial Regex InlineEncore();

    [GeneratedRegex(
        @"^(?:(?:set|encore)\s*(?:\d|i{1,3}|iv|one|two|three|four)?|late (?:show|set)|second set)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    internal static partial Regex SectionLabel();

    [GeneratedRegex(
        @"^(?:\d{1,3} )?(?:encore ?(?:break|call)|(?:crowd (?:demands|calls for|chants for)|call(?:ing)? for) (?:an )?encores?|set break|set (?:[1-4]|i{1,3}|iv|one|two|three|four) intro(?:duction)?|pre ?encore crowd|crowd thanks)$",
        RegexOptions.None,
        NormalizationRegex.MatchTimeoutMs
    )]
    internal static partial Regex BreakName();

    [GeneratedRegex(
        @"^\W*enc(?:ore)?[ ._-]+(?:break|call)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    internal static partial Regex EncoreBreak();

    [GeneratedRegex(
        @"\p{L}.*(?:\|\s*encore\s*$|\(encore (?:applause|break) (?:is )?cut\)\s*$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    internal static partial Regex EncoreAfterSong();

    internal static string? FileLabel(string title)
    {
        if (
            title
                .TrimStart(' ', '[', '(')
                .StartsWith("second encore", StringComparison.OrdinalIgnoreCase)
        )
        {
            return "Encore 2";
        }

        // A sheet may distinguish encores only on the applause rows.
        // Keep "Encore Break (two)" separate from the first break.
        if (
            EncoreBreak().Match(title) is { Success: true } markerBreak
            && Ordinal(title[markerBreak.Length..].Trim(' ', '(', ')', '[', ']', ':', '.', '#'))
                is int encore
        )
        {
            return encore == 1 ? "Encore" : $"Encore {encore}";
        }

        var ordinal = OrdinalEncore().Match(title);
        if (ordinal.Success)
        {
            var number = ordinal.Groups["number"].Value;
            return number == "1" ? "Encore" : $"Encore {number}";
        }

        var match = FileMarker().Match(title);
        if (!match.Success || SectionComment().IsMatch(title[match.Length..]))
        {
            return null;
        }

        var marker = match.Groups["marker"].Value;
        if (marker.EndsWith(')') || marker.EndsWith(']'))
        {
            return "Encore";
        }

        return marker.EndsWith("second set", StringComparison.OrdinalIgnoreCase)
            ? "Set 2"
            : HeadingLabel(marker);
    }

    [GeneratedRegex(
        @"^[[( ]*(?<number>[1-4])(?:st|nd|rd|th)[. -]+encore\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex OrdinalEncore();

    [GeneratedRegex(
        @"^[\s*#\[(\-]*(?:\d{1,3}[.) -]+\s*)?(?<marker>(?:encore|enc|e)\s*\d?\s*(?:[:>\-]|\.(?!\p{L}\.))|\(?e[\])]|encore[1-4]?(?=\s+\p{L})|set\s*(?:[234]|ii|iii|iv|two|three|four)\b|(?:intro(?:duction)? to )?second set\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    internal static partial Regex FileMarker();
}
