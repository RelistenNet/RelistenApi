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
            // URLs with an ID pin the file. Readable names count repeats separately
            // so a provider spelling never consumes a normalized song's suffix.
            var upstream = new TrackSlugs();
            var normalized = new TrackSlugs();
            foreach (var track in source.OrderBy(t => t.track_position).ThenBy(t => t.uuid))
            {
                var original =
                    track.upstream_title == null
                        ? track.slug
                        : SlugUtils.Slugify(track.upstream_title);
                track.UpstreamSlug = upstream.Next(NonEmpty(original));
                track.NormalizedSlug = normalized.Next(
                    NonEmpty(SlugUtils.Slugify(LinkTitle(track)))
                );
            }
        }
    }

    private static string NonEmpty(string slug) => slug.Length == 0 ? "track" : slug;

    // Do not turn a partial match into a link that drops the rest of a medley.
    private static string LinkTitle(CatalogTrack track)
    {
        var parts = track.Normalization.Parts;
        return parts.Count > 0 && parts.All(part => part.Song != null)
            ? string.Join(" ", parts.Select(part => part.Song!.name))
            : track.title;
    }
}
