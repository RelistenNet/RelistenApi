using System.Text.RegularExpressions;

namespace Relisten.Normalization.Titles;

/// Numbered recorder labels never name a song. Words like "Untitled" can
/// be real names in a song catalog but mark gaps on a recording sheet.
internal static partial class TitlePlaceholder
{
    private const string FileLabel = @"(?:track|marker|chapter|index|cue|title)\s*\d+";

    internal static bool IsFileLabel(string key) => Numbered().IsMatch(key);

    internal static bool IsRecorderLabel(string text, int? position, bool fromFileName)
    {
        // A padded file index can restart in each set. For bare tags
        // require the playback position to confirm the number.
        if (text.Length == 2 && text[0] == '0' && text[1] is >= '1' and <= '9')
        {
            return fromFileName || position == text[1] - '0';
        }

        return DatedLabel().IsMatch(text);
    }

    // Require a date and a terminal recorder code. A short title like
    // "T03" alone, or a song after the code, can carry real song text.
    [GeneratedRegex(
        """
            ^(?:
                [a-z_]* \d{4}-\d{2}-\d{2} [\w.]+ -t\d{1,3}   # um2014-05-23.mk41v.16bit-t03
              | \d{4}-\d{2}-\d{2} [ -]+ [\w.]+ [ -]+ set\d{3} # 2019-02-16 Moe set206
              | [\w.]+ \s-\s \d{4}-\d{2}-\d{2} _d\d+t\d+      # moe. - 2001-09-20_D1T03
            )$
            """,
        RegexOptions.IgnorePatternWhitespace
            | RegexOptions.IgnoreCase
            | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex DatedLabel();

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
