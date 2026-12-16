using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Relisten.Identifiers;

namespace Relisten.Catalog;

public sealed record CuratedCollectionSummary(
    CuratedCollectionId Id,
    string Slug,
    string Name,
    string Description,
    int ShowCount,
    int ArtistCount
);

public sealed record CollectionArtist(ArtistId ArtistId, string Name, int ShowCount);

public sealed record CollectionYear(int Year, int ShowCount, int ArtistCount);

/// <summary>Membership selects shows. Every recording remains available on the ordinary show.</summary>
public sealed class CuratedCollectionReader(DbService db, CatalogShowMetadataReader metadata)
{
    private sealed record Definition(
        Guid Id,
        string Slug,
        string Name,
        string Description,
        string MembershipSql
    );

    private sealed record Member(Guid ShowId, Guid ArtistId, string Name, int Year);

    private static readonly string[] GarciaArtists =
    [
        "jerry-garcia",
        "jerry-garcia-band",
        "legion-of-mary",
        "reconstruction",
        "old-and-in-the-way",
        "garcia-grisman",
        "jerry-garcia-acoustic-band",
        "merl-saunders-jerry-garcia",
        "jgb",
    ];

    private static readonly Definition[] Collections =
    [
        new(
            new("270f8a33-9e45-4afb-b35e-99ac89852a5a"),
            "aadam-jacobs",
            "Aadam Jacobs",
            "Shows recorded by Aadam Jacobs and preserved by the Aadam Jacobs Collection.",
            """
            SELECT DISTINCT src.show_id
            FROM sources src
            WHERE 'aadamjacobs' = ANY(src.upstream_collections)
              AND src.show_id IS NOT NULL
              AND EXISTS (SELECT FROM links l WHERE l.source_id=src.id AND l.upstream_source_id=1)
              AND EXISTS (SELECT FROM source_tracks t WHERE t.source_id=src.id AND NOT COALESCE(t.is_orphaned,false))
            """
        ),
        new(
            new("9d83d55a-33eb-4719-a611-d8eb2f945814"),
            "jerry-garcia-family",
            "Jerry Garcia",
            "Jerry Garcia and his bands, from acoustic collaborations to Legion of Mary and the Jerry Garcia Band.",
            """
            -- A partially populated catalog would show a misleading family page.
            WITH family AS (SELECT id, slug FROM artists WHERE slug=ANY(@artists))
            SELECT s.id AS show_id FROM shows s JOIN family f ON f.id=s.artist_id
            WHERE (SELECT count(*)=cardinality(@artists) AND count(DISTINCT slug)=cardinality(@artists) FROM family)
            """
        ),
    ];

    private static async Task<Member[]> Members(
        CatalogReadSession session,
        Definition collection,
        CancellationToken token
    )
    {
        var sql = $"""
            SELECT s.uuid AS ShowId, a.uuid AS ArtistId, a.name, extract(year from s.date)::int AS Year
            FROM ({collection.MembershipSql}) members
            JOIN shows s ON s.id=members.show_id JOIN artists a ON a.id=s.artist_id
            """;
        return (
            await session.Connection.QueryAsync<Member>(
                session.Command(sql, new { artists = GarciaArtists }, token)
            )
        ).ToArray();
    }

    public async Task<CuratedCollectionSummary[]> List(CancellationToken token, Guid? id = null)
    {
        await using var session = await CatalogReadSession.Open(db, token);
        List<CuratedCollectionSummary> summaries = [];
        foreach (var collection in Collections)
        {
            if (id != null && collection.Id != id)
            {
                continue;
            }

            var shows = await Members(session, collection, token);
            if (shows.Length != 0)
            {
                summaries.Add(
                    new(
                        new(collection.Id),
                        collection.Slug,
                        collection.Name,
                        collection.Description,
                        shows.Length,
                        shows.DistinctBy(m => m.ArtistId).Count()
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
            ?.GroupBy(m => m.ArtistId)
            .Select(group => new CollectionArtist(
                new(group.Key),
                group.First().Name,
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
        int year,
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
            .Where(m => m.Year == year && (performer == null || performer == m.ArtistId))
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
