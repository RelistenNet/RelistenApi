using System.Collections.Generic;
using System.Linq;
using Relisten.Import;

namespace Relisten.Catalog;

/// Assign aliases in playback order across sets. Sources never compete for a name.
internal static class CatalogTrackLinks
{
    internal static void Assign(IEnumerable<CatalogTrack> tracks)
    {
        foreach (var source in tracks.GroupBy(t => t.source_uuid))
        {
            AssignSource(source.OrderBy(t => t.track_position).ThenBy(t => t.uuid).ToArray());
        }
    }

    private static void AssignSource(CatalogTrack[] ordered)
    {
        var slugs = new TrackSlugs();
        foreach (var track in ordered)
        {
            slugs.Reserve(track.slug, track.uuid);
        }

        foreach (var track in ordered)
        {
            track.UpstreamSlug =
                track.upstream_title == null && slugs.Owns(track.slug, track.uuid)
                    ? track.slug
                    : slugs.Next(track.upstream_title ?? track.title, track.uuid);
        }

        foreach (var track in ordered)
        {
            track.NormalizedSlug = slugs.Next(LinkTitle(track), track.uuid);
        }
    }

    // Do not turn a partial match into a link that drops the rest of a medley.
    private static string LinkTitle(CatalogTrack track)
    {
        var parts = track.Normalization.Parts;
        return parts.Count > 0 && parts.All(part => part.Song != null)
            ? string.Join(" ", parts.Select(part => part.Song!.name))
            : track.title;
    }
}
