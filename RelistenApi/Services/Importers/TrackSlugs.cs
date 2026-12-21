using System;
using System.Collections.Generic;

namespace Relisten.Import;

// One namespace per recording. Imported slugs have priority. A second name
// for the same file can reuse a slug, but another file must take a suffix.
internal sealed class TrackSlugs
{
    private readonly Dictionary<string, Guid?> owners = new(StringComparer.Ordinal);

    public void Reserve(string slug, Guid track)
    {
        if (slug.Length == 0)
        {
            return;
        }

        // An ambiguous legacy link stays reserved, but no file can claim it as a new alias.
        if (!owners.TryAdd(slug, track) && owners[slug] != track)
        {
            owners[slug] = null;
        }
    }

    public bool Owns(string slug, Guid track) => owners.GetValueOrDefault(slug) == track;

    public string Next(string title, Guid? track = null)
    {
        var root = SlugUtils.Slugify(title);
        if (track.HasValue && root.Length == 0)
        {
            root = "track";
        }

        var candidate = root;
        var suffix = 1;
        while (!owners.TryAdd(candidate, track))
        {
            if (track.HasValue && owners[candidate] == track)
            {
                break;
            }
            candidate = $"{root}-{++suffix}";
        }
        return candidate;
    }
}
