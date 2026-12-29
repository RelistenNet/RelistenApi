using System;
using System.Text.RegularExpressions;
using Relisten.Normalization.Recordings;

namespace Relisten.Normalization.Titles;

/// When the file position differs from a printed number, the artist's
/// vocabulary can still confirm a show-wide number ("10 Rebubula") or
/// disc and track ("204 Jack Straw"). A known full title always wins.
public static partial class TrackNumberFold
{
    public static string Fold(string key, Func<string, bool> isKnown)
    {
        var match = NumberPrefix().Match(key);
        if (!match.Success || IsMultiplication(key) || isKnown(key))
        {
            return key;
        }

        // Slashes have become spaces here. "16/16" cannot be distinguished
        // from a printed index followed by "16" on the key alone.
        var rest = match.Groups[1].Value;
        return !int.TryParse(rest, out _) && isKnown(rest) ? rest : key;
    }

    // Keep both the full "2 x 2" and a truncated "2 x" together even
    // when the recording happens to put the song in position two.
    internal static bool IsMultiplication(string text) => Multiplication().IsMatch(text);

    [GeneratedRegex(
        @"^\d+\s+[xX](?:\s+\d+)?\s*(?=$|[*#@]|\(|" + TrackNotation.Arrow + ")",
        RegexOptions.None,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex Multiplication();

    // TitleParser already removes a zero-padded number when the file
    // position confirms it. Otherwise "007 Theme" could become "Theme".
    [GeneratedRegex(
        @"^(?:\d{1,2}|(?!00)\d{3}) (.+)$",
        RegexOptions.None,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex NumberPrefix();
}
