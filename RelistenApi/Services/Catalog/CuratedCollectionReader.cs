using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Relisten.Api.Models.Api.V4;
using Relisten.Identifiers;
using Relisten.Import.RaveTapes;
using Relisten.Search;
using Relisten.Vendor.ArchiveOrg;

namespace Relisten.Catalog;

public sealed record CuratedCollectionSummary(
    CuratedCollectionId Id,
    string Slug,
    string Name,
    ArtistVisibility Visibility,
    string Description,
    CollectionLink[] Links,
    int ShowCount,
    int ArtistCount,
    PopularityResource? Popularity
);

public sealed record CollectionLink(string Label, string Url);

/// <summary>ShowCount counts only this artist's shows in the collection.</summary>
public sealed record CollectionArtist(
    ArtistId ArtistId,
    string Name,
    [property: Required] string Slug,
    int ShowCount
);

public sealed record CollectionYear(int Year, int ShowCount, int ArtistCount);

/// <summary>Membership selects shows. Every recording remains available on the ordinary show.</summary>
public sealed class CuratedCollectionReader(DbService db, CatalogShowMetadataReader metadata)
{
    private sealed record Definition(
        Guid Id,
        string Slug,
        string Name,
        ArtistVisibility Visibility,
        string Description,
        CollectionLink[] Links,
        string RecordingsSql,
        object Parameters
    )
    {
        // Several tapes can qualify the same show. Browse lists the show once,
        // while popularity credits only the recordings selected here.
        public string MembershipSql => $"SELECT DISTINCT show_id FROM ({RecordingsSql}) tapes";
    }

    private sealed record Member(Guid ShowId, Guid ArtistId, string Name, string Slug, int Year);

    private static readonly string[] GarciaArtists =
    [
        "jerry-garcia",
        "jerry-garcia-band", // The separate "jgb" artist is Melvin Seals' band.
        "legion-of-mary",
        "reconstruction",
        "old-and-in-the-way",
        "garcia-grisman",
        "jerry-garcia-john-kahn",
        "jerry-garcia-acoustic-band",
        "merl-saunders-jerry-garcia",
    ];

    private const string ArchiveMembership = """
        SELECT src.show_id, src.uuid AS source_uuid
        FROM sources src
        WHERE @tag = ANY(src.upstream_collections)
          AND src.show_id IS NOT NULL
          AND EXISTS (SELECT FROM links l WHERE l.source_id=src.id AND l.upstream_source_id=1)
          AND EXISTS (SELECT FROM source_tracks t WHERE t.source_id=src.id AND NOT COALESCE(t.is_orphaned,false))
        """;

    private static readonly Definition[] Collections =
    [
        new(
            new("270f8a33-9e45-4afb-b35e-99ac89852a5a"),
            "aadam-jacobs",
            "Aadam Jacobs",
            ArtistVisibility.Featured,
            "Starting in 1984, Aadam Jacobs recorded thousands of concerts, mostly in Chicago clubs. "
                + "He often taped the opening acts as well as the headliners. "
                + "These are the shows volunteers have digitized from his tapes and shared on the Internet Archive.",
            [
                new("Tapes on Internet Archive", "https://archive.org/details/aadamjacobs"),
                new(
                    "The story in the Chicago Sun-Times",
                    "https://chicago.suntimes.com/music/2026/05/04/aadam-jacobs-online-archive-tapes-concerts"
                ),
            ],
            ArchiveMembership,
            new { tag = ArchiveItemScrapeClient.AadamJacobs }
        ),
        new(
            new("d614a453-926f-4b35-99e5-9b779cfe3475"),
            "nyctaper",
            "NYCTaper",
            ArtistVisibility.Listed,
            "NYCTaper started in 2007 as a music blog where fans could download concert recordings. "
                + "Its tapers have recorded shows everywhere from Brooklyn backyards to Madison Square Garden. "
                + "This collection brings together the tapes they’ve shared on the Internet Archive.",
            [
                new("NYCTaper", "https://www.nyctaper.com/"),
                new("Tapes on Internet Archive", "https://archive.org/details/NYCTaper"),
            ],
            ArchiveMembership,
            new { tag = ArchiveItemScrapeClient.NYCTaper }
        ),
        new(
            new("d77c72f0-90b7-4bf6-aabb-5c0468f8c636"),
            RaveCatalog.UkTag,
            "UK Rave Tapes",
            ArtistVisibility.Listed,
            "Browse UK raves by series or club. The earliest recordings come from five volumes compiled by Baguette4334.",
            RaveCatalog
                .Volumes.Keys.Select(years => new CollectionLink(
                    years,
                    $"https://archive.org/details/rave-tapes-{years}"
                ))
                .ToArray(),
            ArchiveMembership,
            new { tag = RaveCatalog.UkTag }
        ),
        new(
            new("2a51c45e-4864-40e1-8d61-232e6fdb8abb"),
            RaveCatalog.Tag,
            "Rave Tapes",
            ArtistVisibility.Listed,
            "Browse live DJ sets and performances by rave, festival or club. This collection includes UK Rave Tapes alongside recordings from around the world.",
            [new("Tapes on Internet Archive", "https://archive.org/details/ravetapes")],
            ArchiveMembership,
            new { tag = RaveCatalog.Tag }
        ),
        new(
            new("9d83d55a-33eb-4719-a611-d8eb2f945814"),
            "jerry-garcia-family",
            "Jerry Garcia",
            ArtistVisibility.Featured,
            "This collection covers Jerry Garcia’s work outside the Grateful Dead, including his solo shows, "
                + "the Jerry Garcia Band and his collaborations with John Kahn, Merl Saunders and David Grisman.",
            [],
            """
            -- A partially populated catalog would show a misleading family page.
            WITH family AS (SELECT id, slug FROM artists WHERE slug=ANY(@artists))
            SELECT s.id AS show_id, src.uuid AS source_uuid
            FROM shows s JOIN family f ON f.id=s.artist_id
            LEFT JOIN sources src ON src.show_id=s.id
            WHERE (SELECT count(*)=cardinality(@artists) AND count(DISTINCT slug)=cardinality(@artists) FROM family)
            """,
            new { artists = GarciaArtists }
        ),
    ];

    internal static async Task<Dictionary<Guid, ILookup<Guid, Guid>>> RecordingsByArtist(
        DbService db,
        CancellationToken token
    )
    {
        await using var session = await CatalogReadSession.Open(db, token);
        var result = new Dictionary<Guid, ILookup<Guid, Guid>>();
        foreach (var collection in Collections)
        {
            var sql = $"""
                SELECT a.uuid, tapes.source_uuid
                FROM ({collection.RecordingsSql}) tapes
                JOIN shows s ON s.id=tapes.show_id JOIN artists a ON a.id=s.artist_id
                WHERE tapes.source_uuid IS NOT NULL
                """;
            var rows = await session.Connection.QueryAsync<(Guid Artist, Guid Source)>(
                session.Command(sql, collection.Parameters, token)
            );
            result[collection.Id] = rows.ToLookup(row => row.Artist, row => row.Source);
        }
        return result;
    }

    private static async Task<Member[]> Members(
        CatalogReadSession session,
        Definition collection,
        CancellationToken token
    )
    {
        var sql = $"""
            SELECT s.uuid AS ShowId, a.uuid AS ArtistId, a.name, a.slug, extract(year from s.date)::int AS Year
            FROM ({collection.MembershipSql}) members
            JOIN shows s ON s.id=members.show_id JOIN artists a ON a.id=s.artist_id
            """;
        return (
            await session.Connection.QueryAsync<Member>(
                session.Command(sql, collection.Parameters, token)
            )
        ).ToArray();
    }

    public Task<CuratedCollectionSummary[]> List(CancellationToken token) =>
        Summaries(Collections, token);

    public Task<CuratedCollectionSummary?> ById(Guid id, CancellationToken token) =>
        Summary(Collections.SingleOrDefault(c => c.Id == id), token);

    public Task<CuratedCollectionSummary?> BySlug(string slug, CancellationToken token) =>
        Summary(Collections.SingleOrDefault(c => c.Slug == slug), token);

    private async Task<CuratedCollectionSummary?> Summary(
        Definition? collection,
        CancellationToken token
    ) => collection == null ? null : (await Summaries([collection], token)).SingleOrDefault();

    internal async Task<SearchCollection[]> Search(string text, CancellationToken token)
    {
        // Match names before opening a database connection. A collection
        // must have the same playable shows here as it does in browse.
        var query = SearchText.Fold(text);
        if (query.Length < 2)
        {
            return [];
        }

        var matches = Collections.Where(c => MatchesName(c.Name, query)).ToArray();
        if (matches.Length == 0)
        {
            return [];
        }

        var summaries = await Summaries(matches, token);
        return summaries
            .Select(c => new SearchCollection(
                c.Id.ToString(),
                c.Slug,
                c.Name,
                c.ShowCount,
                c.ArtistCount
            ))
            .ToArray();
    }

    private static bool MatchesName(string name, string query)
    {
        // “Collection” alone lists all collections, but typing “co” should not promote every collection.
        if (query is "collection" or "collections")
        {
            return true;
        }

        var folded = SearchText.Fold(name);
        return (folded + " collection").StartsWith(query, StringComparison.Ordinal)
            || folded.Contains(" " + query, StringComparison.Ordinal);
    }

    private async Task<CuratedCollectionSummary[]> Summaries(
        IEnumerable<Definition> definitions,
        CancellationToken token
    )
    {
        await using var session = await CatalogReadSession.Open(db, token);
        List<CuratedCollectionSummary> summaries = [];
        foreach (var collection in definitions)
        {
            var sql = $"""
                SELECT count(*)::int AS shows, count(DISTINCT s.artist_id)::int AS artists,
                    (SELECT popularity::text FROM collection_popularity WHERE uuid=@collectionId) AS popularity
                FROM ({collection.MembershipSql}) members
                JOIN shows s ON s.id=members.show_id
                """;
            var parameters = new DynamicParameters(collection.Parameters);
            parameters.Add("collectionId", collection.Id);
            var (shows, artists, popularity) = await session.Connection.QuerySingleAsync<(
                int,
                int,
                string?
            )>(session.Command(sql, parameters, token));
            if (shows != 0)
            {
                summaries.Add(
                    new(
                        new(collection.Id),
                        collection.Slug,
                        collection.Name,
                        collection.Visibility,
                        collection.Description,
                        collection.Links,
                        shows,
                        artists,
                        popularity == null
                            ? null
                            : JsonSerializer.Deserialize<PopularityResource>(popularity)
                    )
                );
            }
        }
        return summaries.ToArray();
    }

    public async Task<CollectionArtist[]?> Artists(Guid id, CancellationToken token)
    {
        await using var session = await CatalogReadSession.Open(db, token);
        var members = await MembersById(session, id, token);
        return members
            ?.GroupBy(m => (m.ArtistId, m.Name, m.Slug))
            .Select(group => new CollectionArtist(
                new(group.Key.ArtistId),
                group.Key.Name,
                group.Key.Slug,
                group.Count()
            ))
            .OrderByDescending(x => x.ShowCount)
            .ThenBy(x => x.Name, StringComparer.Ordinal)
            .ThenBy(x => x.ArtistId.Value)
            .ToArray();
    }

    public async Task<CollectionYear[]?> Years(Guid id, CancellationToken token)
    {
        await using var session = await CatalogReadSession.Open(db, token);
        var members = await MembersById(session, id, token);
        return members
            ?.GroupBy(m => m.Year)
            .Select(group => new CollectionYear(
                group.Key,
                group.Count(),
                group.DistinctBy(m => m.ArtistId).Count()
            ))
            .OrderByDescending(x => x.Year)
            .ToArray();
    }

    public async Task<CatalogShow[]?> Shows(
        Guid id,
        int? year,
        Guid? performer,
        bool popular,
        CancellationToken token
    )
    {
        await using var session = await CatalogReadSession.Open(db, token);
        var members = await MembersById(session, id, token);
        if (members == null)
        {
            return null;
        }

        var ids = members
            .Where(m => year == null || m.Year == year)
            .Where(m => performer == null || m.ArtistId == performer)
            .Select(m => m.ShowId)
            .ToArray();
        var shows = await CatalogEntityReader.ReadShows(session, ids, token);
        await metadata.Apply(session, shows, token);

        var ordered = popular
            ? shows.OrderByDescending(s => s.Popularity?.windows.days_30d.hot_score ?? 0)
            : shows.OrderBy(s => s.display_date, StringComparer.Ordinal);
        return ordered.ThenBy(s => s.uuid).ToArray();
    }

    private static async Task<Member[]?> MembersById(
        CatalogReadSession session,
        Guid id,
        CancellationToken token
    )
    {
        var collection = Collections.SingleOrDefault(c => c.Id == id);
        if (collection == null)
        {
            return null;
        }

        var members = await Members(session, collection, token);
        return members.Length == 0 ? null : members;
    }
}
