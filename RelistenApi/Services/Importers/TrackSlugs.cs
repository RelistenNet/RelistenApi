using System;
using System.Collections.Generic;

namespace Relisten.Import;

// One counter per spelling. A literal "song-2" can already occupy a repeat's next suffix.
internal sealed class TrackSlugs
{
    private readonly Dictionary<string, int> counts = new(StringComparer.Ordinal);

    public string Next(string slug)
    {
        if (counts.TryAdd(slug, 1))
        {
            return slug;
        }

        var suffix = counts[slug];
        string candidate;
        do
        {
            candidate = $"{slug}-{++suffix}";
        } while (!counts.TryAdd(candidate, 1));

        counts[slug] = suffix;
        return candidate;
    }
}
