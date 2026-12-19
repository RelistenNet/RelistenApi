using System;
using System.Collections.Generic;

namespace Relisten.Normalization.Songs;

/// Exact names heard on Phish tapes. Keep them out of the typo index so they don't
/// make otherwise unrelated track titles match, including titles from other providers.
internal static class PhishArchiveTitles
{
    private static readonly HashSet<string> Noise =
    [
        "intro",
        "encore break",
        "encore intro",
        "callback",
        "trey banter",
        "rowdy wooks",
        // phish.in's catalogue treats the audience game as non-song.
        "big ball jam",
    ];

    public static PartDecision? Match(
        string? key,
        IReadOnlyDictionary<string, (SongId Song, string Basis)> known,
        TrackQualifier? qualifier = null
    )
    {
        if (key == null)
        {
            return null;
        }

        if (Noise.Contains(key) || key.StartsWith("banter ", StringComparison.Ordinal))
        {
            return new PartDecision([], TrackMatcher.Exact, TrackBasis.Noise);
        }

        // Try the other spelling of the whole name once. TrackMatcher has already
        // preferred an exact catalogue name or alias, including names such as "The Curtain".
        var alternate = key switch
        {
            "2001" => "also sprach zarathustra",
            _ when key.StartsWith("the ", StringComparison.Ordinal) => key[4..],
            _ => "the " + key,
        };

        return known.TryGetValue(alternate, out var hit)
            ? new PartDecision([hit.Song], TrackMatcher.Exact, TrackBasis.Alias, qualifier)
            {
                MatchedKey = alternate,
            }
            : null;
    }
}
