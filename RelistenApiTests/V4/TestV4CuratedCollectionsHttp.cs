using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Relisten.Catalog;
using Relisten.Identifiers;
using Relisten.Services.Popularity;

namespace RelistenApiTests.V4;

public sealed partial class TestV4CatalogHttp
{
    private const string CollectionsPath = "/api/v4/collections";

    private static Task AddArchiveRecordings(
        NpgsqlConnection db,
        string tag,
        params int[] sourceIds
    ) =>
        db.ExecuteAsync(
            """
            INSERT INTO upstream_sources(id,name) VALUES (1,'archive.org') ON CONFLICT DO NOTHING;
            UPDATE sources SET upstream_collections=ARRAY[@tag] WHERE id=ANY(@sourceIds);
            INSERT INTO links (source_id,upstream_source_id,url,label,for_source,for_ratings,for_reviews)
            SELECT id,1,'https://archive.org/','test-collection',true,false,false FROM sources WHERE id=ANY(@sourceIds);
            """,
            new { tag, sourceIds }
        );

    [Test, Category("CuratedCollections")]
    public async Task CollectionPopularityCountsOnlyMemberTapesAndKeepsTheLastCompleteRefresh()
    {
        await using var db = await MigratedTestDatabase.OpenAsync();
        var catalog = app.Services.GetRequiredService<Relisten.DbService>();
        var store = new PopularityStore(catalog);
        var now = DateTime.UtcNow;
        Guid? id = null;
        var path = $"{CollectionsPath}/by-slug/nyctaper";
        try
        {
            await AddArchiveRecordings(db, "NYCTaper", 910001, 910004);
            // The second recording of show 4 belongs to another taper.
            await db.ExecuteAsync("UPDATE sources SET show_id=910004 WHERE id=910010");
            id = CuratedCollectionId.Parse((await GetJson(path))["id"]!.ToString()).Value;
            var memberships = await CuratedCollectionReader.RecordingsByArtist(catalog, default);
            var members = memberships[id.Value];
            var tapes = (
                await db.QueryAsync<(int Id, Guid Artist, Guid Tape)>(
                    """
                    SELECT s.id,a.uuid,s.uuid FROM sources s JOIN artists a ON a.id=s.artist_id
                    WHERE s.id IN (910001,910004,910010)
                    """
                )
            ).ToDictionary(row => row.Id);

            static PlayPopularity Plays(long count) =>
                new()
                {
                    Plays30d = count,
                    Plays90d = count,
                    Plays1y = count,
                };

            var batch = new CollectionPlayback(id.Value, members);
            batch.IncludeArtist(
                tapes[910001].Artist,
                new Dictionary<Guid, PlayPopularity> { [tapes[910001].Tape] = Plays(1) }
            );
            batch.IncludeArtist(
                tapes[910004].Artist,
                new Dictionary<Guid, PlayPopularity>
                {
                    [tapes[910004].Tape] = Plays(3),
                    [tapes[910010].Tape] = Plays(20),
                }
            );

            // All trend ratios tie at zero. Four plays puts this collection at the median.
            await store.PublishCollections(
                [batch],
                [Plays(1).ToMetrics(), Plays(4).ToMetrics(), Plays(9).ToMetrics()],
                now,
                default
            );

            var listed = (await GetJson(CollectionsPath))
                .AsArray()
                .Single(x => x!["slug"]!.ToString() == "nyctaper")!;
            var score = listed["popularity"]!;
            score["windows"]!["1y"]!["plays"]!.GetValue<int>().Should().Be(4);
            score["windows"]!["30d"]!["hot_score"]!.GetValue<double>().Should().Be(2);
            score["momentum_score"]!.GetValue<double>().Should().Be(0.5);

            var noPlays = new Dictionary<Guid, PlayPopularity>();
            var retry = new CollectionPlayback(id.Value, members);
            retry.IncludeArtist(tapes[910001].Artist, noPlays);
            await store.PublishCollections([retry], [], now.AddMinutes(1), default);
            JsonNode.DeepEquals(listed, await GetJson(path)).Should().BeTrue();

            retry.IncludeArtist(tapes[910004].Artist, noPlays);
            await store.PublishCollections([retry], [], now.AddMinutes(2), default);
            (await GetJson(path))["popularity"].Should().BeNull();
        }
        finally
        {
            await db.ExecuteAsync(
                """
                DELETE FROM collection_popularity WHERE uuid=@id;
                DELETE FROM links WHERE label='test-collection';
                UPDATE sources SET upstream_collections=NULL WHERE id IN (910001,910004);
                UPDATE sources SET show_id=910010 WHERE id=910010;
                """,
                new { id }
            );
        }
    }

    [Test, Category("CuratedCollections")]
    public async Task ListedNYCTaperOpensFromBrowseAndSearchWithOnlyItsOwnShows()
    {
        await using var db = await MigratedTestDatabase.OpenAsync();
        try
        {
            await AddArchiveRecordings(db, "aadamjacobs", 910010);
            await AddArchiveRecordings(db, "NYCTaper", 910001);

            var entry = (await GetJson(CollectionsPath))
                .AsArray()
                .Single(x => x!["slug"]!.ToString() == "nyctaper")!;
            entry["visibility"]!.ToString().Should().Be("listed");
            JsonNode
                .DeepEquals(entry, await GetJson($"{CollectionsPath}/by-slug/nyctaper"))
                .Should()
                .BeTrue();

            var match = (await GetJson("/api/v4/search?q=nyctaper"))["collections"]!
                .AsArray()
                .Single()!;
            match["id"]!.ToString().Should().Be(entry["id"]!.ToString());
            var shows = await GetJson($"{CollectionsPath}/{match["id"]}/shows");
            shows
                .AsArray()
                .Select(show => show!["id"]!.ToString())
                .Should()
                .Contain(ShowId(1))
                .And.NotContain(ShowId(10));
        }
        finally
        {
            await db.ExecuteAsync(
                """
                DELETE FROM links WHERE label='test-collection';
                UPDATE sources SET upstream_collections=NULL WHERE id IN (910010,910001);
                """
            );
        }
    }

    [Test, Category("CuratedCollections")]
    public async Task AllYearsFiltersPerformersWithinTheCollection()
    {
        await using var db = await MigratedTestDatabase.OpenAsync();
        try
        {
            // The 1994 performer also has a 1995 show outside the collection.
            await AddArchiveRecordings(db, "aadamjacobs", 910010, 910001);

            var collection = await GetJson($"{CollectionsPath}/by-slug/aadam-jacobs");
            var path = $"{CollectionsPath}/{collection["id"]}";
            var shows = (await GetJson($"{path}/shows")).AsArray();
            shows.Select(x => x!["id"]!.ToString()).Should().Equal(ShowId(10), ShowId(1));

            var artist = shows[0]!["artist_id"];
            var performers = (await GetJson($"{path}/artists")).AsArray();
            var performer = performers.Single(x => JsonNode.DeepEquals(x!["artist_id"], artist))!;
            performer["slug"]!.ToString().Should().Be("v4-review-4");
            performer["show_count"]!.GetValue<int>().Should().Be(1);

            var filtered = await GetJson($"{path}/shows?performer={artist}");
            JsonNode.DeepEquals(filtered, await GetJson($"{path}/years/1994")).Should().BeTrue();

            var other = (await GetJson(ShowPath(2)))["artist_id"];
            (await GetJson($"{path}/shows?performer={other}")).AsArray().Should().BeEmpty();
            (await http.GetAsync($"{path}/shows?performer=bad"))
                .StatusCode.Should()
                .Be(HttpStatusCode.UnprocessableEntity);
        }
        finally
        {
            await db.ExecuteAsync(
                """
                DELETE FROM links WHERE label='test-collection';
                UPDATE sources SET upstream_collections=NULL WHERE id IN (910010,910001);
                """
            );
        }
    }

    [Test, Category("CuratedCollections")]
    public async Task AadamListsTheWholeShowWhileAnyMemberRecordingIsPlayable()
    {
        await using var db = await MigratedTestDatabase.OpenAsync();
        try
        {
            await AddArchiveRecordings(db, "aadamjacobs", 910004, 910010);
            await db.ExecuteAsync(
                """
                UPDATE sources SET show_id=910004 WHERE id=910010;
                INSERT INTO show_source_information(show_id,artist_id,max_created_at,max_updated_at,source_count)
                VALUES (910004,910004,now(),now(),2);
                """
            );
            var entry = (await GetJson(CollectionsPath))
                .AsArray()
                .Single(x => x!["slug"]!.ToString() == "aadam-jacobs")!;
            entry["visibility"]!.ToString().Should().Be("featured");
            entry["show_count"]!.GetValue<int>().Should().Be(1);

            var matches = (await GetJson("/api/v4/search?q=JACOBS&typing=true"))["collections"]!;
            var match = matches.AsArray().Single()!;
            match["slug"]!.GetValue<string>().Should().Be("aadam-jacobs");
            var slugPath = $"{CollectionsPath}/by-slug/{match["slug"]}";
            var detail = await GetJson(slugPath);
            var path = $"{CollectionsPath}/{detail["id"]}";
            match["id"]!.ToString().Should().Be(detail["id"]!.ToString());
            JsonNode.DeepEquals(detail, await GetJson(path)).Should().BeTrue();
            (await GetJson(path + "/years")).AsArray().Single()!["year"]!
                .GetValue<int>()
                .Should()
                .Be(1995);
            (await GetJson("/api/v4/search?q=jacobs&mode=add_tracks"))["collections"]
                .Should()
                .BeNull();

            var year = path + "/years/1995";
            var show = (await GetJson(year)).AsArray().Single()!;
            show["id"]!.ToString().Should().Be(ShowId(4));
            show["source_count"]!.GetValue<int>().Should().Be(2);

            await db.ExecuteAsync("UPDATE sources SET upstream_collections=NULL WHERE id=910004");
            (await GetJson(year)).AsArray().Single()!["source_count"]!
                .GetValue<int>()
                .Should()
                .Be(2);

            await db.ExecuteAsync("UPDATE source_tracks SET is_orphaned=true WHERE id=910010");
            (await http.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await http.GetAsync(slugPath)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            await db.ExecuteAsync(
                """
                UPDATE source_tracks SET is_orphaned=false WHERE id=910010;
                UPDATE sources SET upstream_collections=NULL WHERE id=910010;
                """
            );
            (await http.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await GetJson("/api/v4/search?q=jacobs"))["collections"].Should().BeNull();
            var ordinary = await GetJson(ShowPath(4));
            ordinary["sources"]!
                .AsArray()
                .Select(source => source!["id"]!.ToString())
                .Should()
                .BeEquivalentTo(
                    UuidTypeId.Format("source", Guid.Parse("00000000-0000-0000-0000-000000000024")),
                    UuidTypeId.Format("source", Guid.Parse("00000000-0000-0000-0000-000000000120"))
                );
        }
        finally
        {
            await db.ExecuteAsync(
                """
                DELETE FROM links WHERE label='test-collection';
                DELETE FROM show_source_information WHERE show_id=910004;
                UPDATE sources SET show_id=id, upstream_collections=NULL WHERE id IN (910004,910010);
                UPDATE source_tracks SET is_orphaned=false WHERE id=910010;
                """
            );
        }
    }

    [Test, Category("CuratedCollections")]
    public async Task GarciaIncludesSameDateMemberShowsButExcludesMelvinSealsJgbAndTributes()
    {
        await using var db = await MigratedTestDatabase.OpenAsync();
        var otherBands = new[]
        {
            "jerry-garcia",
            "reconstruction",
            "old-and-in-the-way",
            "garcia-grisman",
            "legion-of-mary",
            "jerry-garcia-acoustic-band",
            "merl-saunders-jerry-garcia",
        };
        try
        {
            await db.ExecuteAsync(
                """
                UPDATE artists SET slug=CASE id
                    WHEN 910001 THEN 'jerry-garcia-john-kahn'
                    WHEN 910002 THEN 'jerry-garcia-band'
                    WHEN 910003 THEN 'garcia-birthday-band'
                    WHEN 910004 THEN 'jgb'
                END WHERE id BETWEEN 910001 AND 910004;
                UPDATE sources SET upstream_collections=ARRAY['taperssection'] WHERE id IN (910001,910003,910004);
                """
            );
            (await GetJson(CollectionsPath))
                .AsArray()
                .Should()
                .NotContain(x => x!["slug"]!.ToString() == "jerry-garcia-family");
            await db.ExecuteAsync(
                """
                INSERT INTO artists(uuid,name,slug,updated_at)
                SELECT gen_random_uuid(),slug,slug,now() FROM unnest(@otherBands) slug
                """,
                new { otherBands }
            );
            var entry = (await GetJson(CollectionsPath))
                .AsArray()
                .Single(x => x!["slug"]!.ToString() == "jerry-garcia-family")!;
            entry["visibility"]!.ToString().Should().Be("featured");
            var path = $"{CollectionsPath}/{entry["id"]}";

            var search = await GetJson("/api/v4/search?q=jerry%20garcia%20collection");
            var match = search["collections"]!.AsArray().Single()!;
            match["id"]!.ToString().Should().Be(entry["id"]!.ToString());
            match["slug"]!.GetValue<string>().Should().Be("jerry-garcia-family");
            (await http.GetAsync($"{CollectionsPath}/by-slug/jerry-garcia"))
                .StatusCode.Should()
                .Be(HttpStatusCode.NotFound);
            (await GetJson("/api/v4/search?q=co"))["collections"].Should().BeNull();

            var year = path + "/years/1995";
            var shows = (await GetJson(year)).AsArray();
            shows.Select(x => x!["id"]!.ToString()).Should().Equal(ShowId(1), ShowId(2));
            var artist = shows[1]!["artist_id"];
            (await GetJson($"/api/v4/search?q=garcia&artist_id={artist}"))["collections"]
                .Should()
                .BeNull();

            var filtered = (await GetJson($"{year}?performer={artist}&sort=popularity")).AsArray();
            filtered.Single()!["id"]!.ToString().Should().Be(ShowId(2));
            (await http.GetAsync(year + "?performer=bad"))
                .StatusCode.Should()
                .Be(HttpStatusCode.UnprocessableEntity);
        }
        finally
        {
            await db.ExecuteAsync(
                """
                DELETE FROM artists WHERE slug=ANY(@otherBands) AND name=slug;
                UPDATE artists SET slug='v4-review-'||(id-910000) WHERE id BETWEEN 910001 AND 910004;
                UPDATE sources SET upstream_collections=NULL WHERE id IN (910001,910003,910004);
                """,
                new { otherBands }
            );
        }
    }
}
