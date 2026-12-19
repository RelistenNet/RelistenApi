using System;
using System.Text.RegularExpressions;

namespace Relisten.Normalization.Titles;

/// When the file position differs from a printed number, the artist's
/// vocabulary can still confirm a show-wide number ("10 Rebubula") or
/// disc and track ("204 Jack Straw"). A known full title always wins.
public static partial class TrackNumberFold
{
    public static string Fold(string key, Func<string, bool> isKnown)
    {
        var match = NumberPrefix().Match(key);
        return match.Success && !isKnown(key) && isKnown(match.Groups[1].Value)
            ? match.Groups[1].Value
            : key;
    }

    // TitleParser already removes a zero-padded number when the file
    // position confirms it. Otherwise "007 Theme" could become "Theme".
    [GeneratedRegex(
        @"^(?:\d{1,2}|(?!00)\d{3}) (.+)$",
        RegexOptions.None,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex NumberPrefix();
}
