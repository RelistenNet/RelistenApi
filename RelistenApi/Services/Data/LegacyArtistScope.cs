namespace Relisten.Data;

internal static class LegacyArtistScope
{
    // Legacy clients browse the original catalog and any new artist they can open from their list.
    public const string Predicate = "(a.predates_long_tail OR a.featured <> 2 OR a.listed)";
}
