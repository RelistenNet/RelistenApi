using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Relisten.Api.Models.Api.V4;
using Relisten.Search;

namespace Relisten.Catalog;

public sealed class CatalogShowFinder(
    DbService db,
    CatalogSongMetadataReader songs,
    ShowFinderPage pages
)
{
    public Task<ShowSearchPageResource?> Read(
        Guid artistUuid,
        ShowSearchQuery query,
        CancellationToken token
    )
    {
        ShowFinderQuery.Validate(query);
        var fingerprint = FinderCursor.Fingerprint(artistUuid, query);
        var after = FinderCursor.Decode(query.Cursor, fingerprint);
        return CatalogReadSession.RunSearch(
            db,
            token,
            session => ReadPage(session, artistUuid, query, after, fingerprint, token)
        );
    }

    private async Task<ShowSearchPageResource?> ReadPage(
        CatalogReadSession session,
        Guid artistUuid,
        ShowSearchQuery query,
        FinderPosition? after,
        string fingerprint,
        CancellationToken token
    )
    {
        var artist = await CatalogPerformances.ReadArtist(session, artistUuid, token);
        if (artist == null)
        {
            return null;
        }
        if (!artist.Approved)
        {
            return new([], 0, [], null);
        }

        query = await ShowFinderQuery.Canonicalize(session, songs, artistUuid, query, token);
        if (
            (query.HasSongRules() || query.ExcludeSongIds.Length > 0)
            && !await session.Connection.ExecuteScalarAsync<bool>(
                session.Command(
                    "SELECT EXISTS(SELECT FROM norm.show_finder_artists WHERE artist_uuid=@artistUuid)",
                    new { artistUuid },
                    token
                )
            )
        )
        {
            throw new CatalogNormalizationUnavailableException(
                "Show Finder has not finished the first artist refresh."
            );
        }

        var candidates = await ShowFinderMatches.Find(session, artistUuid, artist.Id, query, token);
        var (page, total, years, cursor) = Paginate(candidates, query, after, fingerprint);
        page = await ShowFinderMatches.IncludeDiscoveries(session, artistUuid, page, query, token);
        var items = await pages.Hydrate(session, artistUuid, query, page, token);
        return new(items, total, years, cursor);
    }

    private static (
        FinderCandidate[] Page,
        int Total,
        FinderYearResource[] Years,
        string? Cursor
    ) Paginate(
        FinderCandidate[] candidates,
        ShowSearchQuery query,
        FinderPosition? after,
        string fingerprint
    )
    {
        // The histogram deliberately ignores only the year slider.
        var years = candidates
            .GroupBy(c => c.Position.Date.Year)
            .OrderBy(g => g.Key)
            .Select(g => new FinderYearResource(g.Key, g.Count()))
            .ToArray();
        var filtered = candidates
            .Where(c =>
                FinderMatch.Within(c.Position.Date.Year, query.Years?.Min, query.Years?.Max)
            )
            .ToArray();
        var ascending = query.Sort?.Direction == "asc";
        Array.Sort(filtered, (a, b) => FinderPosition.Compare(a.Position, b.Position, ascending));
        var limit = query.Limit ?? 25;
        var window = filtered
            .Where(c => after == null || FinderPosition.Compare(c.Position, after, ascending) > 0)
            .Take(limit + 1)
            .ToArray();
        var page = window.Take(limit).ToArray();
        var cursor =
            window.Length > limit
                ? new FinderCursor(fingerprint, page[^1].Position).Encode()
                : null;
        return (page, filtered.Length, years, cursor);
    }
}
