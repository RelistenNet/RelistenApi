using Dapper;
using FluentAssertions;

namespace RelistenApiTests.Controllers;

[TestFixture, NonParallelizable, Category("LocalIngestion")]
public sealed class TestArtistsController : LegacyCatalogHttp
{
    [Test]
    public async Task ArtistListsLeaveOutNewSearchOnlyArtists()
    {
        await Database.ExecuteAsync(
            """
            INSERT INTO artists (name, slug, updated_at, uuid, featured, predates_long_tail, listed)
            SELECT slug, slug, now(), gen_random_uuid(), flags, predates, listed
            FROM (VALUES
                ('old-with-shows', 2, true, false),
                ('new-search-only', 2, false, false),
                ('old-empty', 2, true, false),
                ('new-listed', 2, false, true),
                ('featured', 1, true, false),
                ('featured-and-auto', 3, true, false)
            ) AS fixtures(slug, flags, predates, listed);

            INSERT INTO features (artist_id) SELECT id FROM artists;
            INSERT INTO shows (artist_id, date, display_date, updated_at, uuid)
            SELECT id, DATE '2000-01-01', '2000-01-01', now(), gen_random_uuid()
            FROM artists WHERE slug IN ('old-with-shows', 'new-search-only', 'new-listed');
            """
        );

        foreach (var version in new[] { "v2", "v3" })
        {
            var artists = await GetJson($"/api/{version}/artists?include_autocreated=true");
            artists
                .AsArray()
                .Select(artist => (string?)artist!["slug"])
                .Should()
                .BeEquivalentTo("old-with-shows", "new-listed");
        }

        var defaultList = await GetJson("/api/v3/artists");
        defaultList.AsArray().Select(artist => (string?)artist!["slug"]).Should().Equal("featured");

        var direct = await GetJson("/api/v3/artists/new-search-only");
        ((string?)direct["slug"]).Should().Be("new-search-only");
        direct.AsObject().ContainsKey("listed").Should().BeFalse();
        direct.AsObject().ContainsKey("predates_long_tail").Should().BeFalse();
    }
}
