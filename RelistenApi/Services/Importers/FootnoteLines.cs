using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Recordings;

namespace Relisten.Import;

internal static partial class FootnoteLines
{
    public static string Clean(string line) =>
        line.Length > RecordingText.MaxLineLength ? "" : Spaces().Replace(line, " ").Trim();

    public static string[] Read(string text) =>
        text.ReplaceLineEndings("\n").Split('\n').Select(Clean).ToArray();

    // Keep the original line numbers for matching citations. Unpack the
    // legend separately, e.g. "Notes: * debut ** acoustic *** with guests".
    public static IEnumerable<string> Definitions(string line)
    {
        var body = line.StartsWith("-- ", StringComparison.Ordinal)
            ? line[3..]
            : Header().Replace(line, "");
        body = Parenthetical().Replace(body, "$1 ");
        body = Player().Replace(body, "$2 $1");
        if (!body.StartsWith('*'))
        {
            yield return body;
            yield break;
        }

        var pieces = Boundary().Split(body);
        if (
            pieces.Length == 1
            || pieces.Select(p => p.TakeWhile(c => c == '*').Count()).Distinct().Count()
                != pieces.Length
        )
        {
            yield return body;
            yield break;
        }
        foreach (var piece in pieces)
        {
            yield return piece.TrimEnd(' ', ',');
        }
    }

    [GeneratedRegex(@"\s+", RegexOptions.None, 250)]
    private static partial Regex Spaces();

    [GeneratedRegex(
        @"^(?:(?:comments?|notes?|footnotes?)(?:\s*[:-]\s*|\s+)|-(?=\[\d+\])|/|[^*]*?\s+(?=\*+w(?:ith\b|/|\s+)[^*]*\*\*))(?=[*#@^\[])",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Header();

    [GeneratedRegex(@"^[1-9]\d?\]\s+", RegexOptions.None, 250)]
    public static partial Regex MissingBracket();

    [GeneratedRegex(@"^\(([*@#^]+)\)\s+", RegexOptions.None, 250)]
    private static partial Regex Parenthetical();

    [GeneratedRegex(@"\s+(?=\*{2,}\s*[\p{L}])", RegexOptions.None, 250)]
    private static partial Regex Boundary();

    [GeneratedRegex(
        @"^([\p{L}.'’ -]{2,46} - (?:Percuss?ion|Accordion|Violin))\s+([*@#^]+)$",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex Player();

    public static bool HasMarker(string value) => PossibleMarker().IsMatch(value);

    [GeneratedRegex(@"[\[*#^@†‡$%+&!~=]", RegexOptions.None, 250)]
    private static partial Regex PossibleMarker();
}
