using Relisten.Api.Models;
using Relisten.Api.Models.Api.V4;

namespace Relisten.Catalog;

public static class ArtistVisibilityRules
{
    // The exact AutoCreated flag value is the same comparison used by For below.
    public const string BrowseSqlPredicate = "(a.featured <> 2 OR a.listed)";

    public static ArtistVisibility For(int featuredFlags, bool listed)
    {
        // The app's featured tab includes artists with both Featured and AutoCreated.
        if (featuredFlags != (int)ArtistFeaturedFlags.AutoCreated)
        {
            return ArtistVisibility.Featured;
        }

        return listed ? ArtistVisibility.Listed : ArtistVisibility.SearchOnly;
    }
}
