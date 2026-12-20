using System.Text.RegularExpressions;

namespace Relisten.Normalization.Titles;

/// Numbered recorder labels never name a song. Words like "Untitled" can
/// be real names in a song catalog but mark gaps on a recording sheet.
internal static partial class TitlePlaceholder
{
    private const string FileLabel = @"(?:track|marker|chapter|index|cue|title)\s*\d+";

    internal static bool IsFileLabel(string key) => Numbered().IsMatch(key);

    internal static bool IsGap(string text) => Placeholder().IsMatch(text);

    [GeneratedRegex(
        "^" + FileLabel + "$",
        RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex Numbered();

    [GeneratedRegex(
        """
            ^(?:
            """
            + FileLabel
            + """
                   | \+?\?+ (?:\s*\([^)]+\)|\s+(?:w/|with\b).+)?
                   | unknown (?:\s+(?:song|title|track))? \s*\d*
                     (?:\s*(?:[\[(][^\])]+[\])]|['"‘“][^'"’”]+['"’”]))?
                   | (?:untitled|unidentified|not\s+known|no\s+title|tba|tbd|t\d{1,3}|0{4,}
                     |(?:overall\s+)?compression\s+ratio|track|cd\s+track|audio\s+track|trk|wav)(?:\s+\d+)?
                   | n/a | title\s*\?+ | \[removed\]
                   | track\s*(?:one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|
                     thirteen|fourteen|fifteen|sixteen|seventeen|eighteen|nineteen|twenty(?:[ -](?:one|two|three|four|five|six|seven|eight|nine))?)
                )$
                """,
        RegexOptions.IgnorePatternWhitespace
            | RegexOptions.IgnoreCase
            | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex Placeholder();
}
