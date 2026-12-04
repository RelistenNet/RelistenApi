using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;
using Npgsql;
using Relisten.Api.Models.Api.V4;
using Relisten.Identifiers;

namespace RelistenApiTests.V4;

public sealed partial class TestV4CatalogHttp
{
    private sealed record VisibilityArtist(int Flags, bool Listed, string Suffix, string Visibility)
    {
        public Guid Uuid { get; } = Guid.NewGuid();
        public string Id => new ArtistId(Uuid).ToString();
        public string Slug => $"visibility-{Suffix}";
    }

    private readonly VisibilityArtist[] visibilityArtists =
    [
        new(0, false, "default", "featured"),
        new(1, false, "featured", "featured"),
        new(3, false, "combined", "featured"),
        new(2, true, "listed", "listed"),
        new(2, false, "search-only", "search_only"),
    ];

    private async Task SeedVisibilityArtists(NpgsqlConnection connection)
    {
        await connection.ExecuteAsync(
            """
            WITH seeded AS (
                INSERT INTO artists (uuid, name, slug, featured, listed, updated_at)
                VALUES (@Uuid, @Slug, @Slug, @Flags, @Listed, now())
                RETURNING id
            )
            INSERT INTO shows (artist_id, uuid, date, display_date, updated_at)
            SELECT id, gen_random_uuid(), DATE '2001-02-03', '2001-02-03', now() FROM seeded;
            """,
            visibilityArtists
        );
    }

    [Test]
    public async Task ArtistVisibilityFollowsFlagsAndListing()
    {
        foreach (var expected in visibilityArtists)
        {
            var artist = await GetJson($"/api/v4/artists/{expected.Id}");
            ((string?)artist["visibility"]).Should().Be(expected.Visibility, expected.Slug);
        }

        var document = await GetJson("/api-docs/v4/swagger.json");
        EnumValues(document, "ArtistResource", "visibility")
            .Should()
            .BeEquivalentTo("featured", "listed", "search_only");
    }

    [TestCase("")]
    [TestCase("?include_autocreated=true")]
    public async Task ArtistListReturnsFeaturedAndListedArtists(string query)
    {
        var artists = (await GetJson("/api/v4/artists" + query)).AsArray();
        var fixtureIds = visibilityArtists.Select(artist => artist.Id).ToHashSet();
        artists
            .Select(artist => (string)artist!["id"]!)
            .Where(fixtureIds.Contains)
            .Should()
            .BeEquivalentTo(
                visibilityArtists
                    .Where(artist => artist.Visibility != "search_only")
                    .Select(artist => artist.Id)
            );
    }

    [Test]
    public async Task SearchOnlyArtistStillResolves()
    {
        var expected = visibilityArtists.Single(artist => artist.Visibility == "search_only");
        var direct = await GetJson($"/api/v4/artists/{expected.Id}");
        var resolved = await Resolve(
            Reference("artist", "v4", expected.Id),
            Reference("artist", "legacy_slug", expected.Slug)
        );

        resolved["references"]!
            .AsArray()
            .Select(reference => (string)reference!["availability"]!)
            .Should()
            .Equal("available", "available");
        var artist = resolved["entities"]!["artists"]!.AsArray().Should().ContainSingle().Subject!;
        JsonNode.DeepEquals(artist, direct).Should().BeTrue();
        ((string?)artist["visibility"]).Should().Be("search_only");
    }

    [Test]
    public async Task Artist_feature_mask_serializes_strings_and_revalidates_changes()
    {
        var columns = new[]
        {
            "descriptions",
            "eras",
            "multiple_sources",
            "reviews",
            "ratings",
            "tours",
            "taper_notes",
            "source_information",
            "sets",
            "per_show_venues",
            "per_source_venues",
            "venue_coords",
            "songs",
            "years",
            "track_md5s",
            "review_titles",
            "jam_charts",
            "setlist_data_incomplete",
            "track_names",
            "venue_past_names",
            "reviews_have_ratings",
            "track_durations",
            "can_have_flac",
            "norm_catalogue",
        };
        await using var connection = await MigratedTestDatabase.OpenAsync();
        var original = await connection.QuerySingleAsync<string>(
            "SELECT row_to_json(f)::text FROM features f WHERE artist_id=910004"
        );
        var reset =
            "UPDATE features SET "
            + string.Join(",", columns.Select(column => column + "=false"))
            + " WHERE artist_id=910004";
        try
        {
            await connection.ExecuteAsync(reset);
            using var zero = await http.GetAsync(BrowseArtistPath);
            zero.EnsureSuccessStatusCode();
            JsonNode.Parse(await zero.Content.ReadAsStringAsync())!["features"]!
                .GetValue<string>()
                .Should()
                .Be("0");
            var etag = zero.Headers.ETag!.ToString();
            await connection.ExecuteAsync(
                "UPDATE features SET descriptions=true,track_durations=true,norm_catalogue=true WHERE artist_id=910004"
            );
            using var changed = await Conditional(BrowseArtistPath, etag);
            changed.StatusCode.Should().Be(HttpStatusCode.OK);
            JsonNode.Parse(await changed.Content.ReadAsStringAsync())!["features"]!
                .GetValue<string>()
                .Should()
                .Be("10485761");

            await connection.ExecuteAsync(
                "UPDATE features SET "
                    + string.Join(",", columns.Select(column => column + "=true"))
                    + " WHERE artist_id=910004"
            );
            (await GetJson(BrowseArtistPath))["features"]!
                .GetValue<string>()
                .Should()
                .Be("16777215");

            var document = await GetJson("/api-docs/v4/swagger.json");
            foreach (var resource in new[] { "ArtistResource", "RankedArtistResource" })
            {
                var schema = document["components"]!["schemas"]![resource]!["properties"]![
                    "features"
                ]!;
                schema["type"]!.GetValue<string>().Should().Be("string");
                schema["format"].Should().BeNull();
                schema["pattern"]!.GetValue<string>().Should().Be("^(0|[1-9][0-9]*)$");
                schema["enum"].Should().BeNull("combined masks must be allowed");
                schema["description"]!.GetValue<string>().Should().Contain("Normalization=8388608");
                schema["x-feature-flags"]!
                    .AsObject()
                    .ToDictionary(flag => flag.Key, flag => flag.Value!.GetValue<string>())
                    .Should()
                    .BeEquivalentTo(
                        Enum.GetValues<ArtistFeatures>()
                            .Where(flag => flag != ArtistFeatures.None)
                            .ToDictionary(flag => flag.ToString(), flag => flag.ToString("D"))
                    );
            }
        }
        finally
        {
            var columnList = string.Join(",", columns);
            await connection.ExecuteAsync(
                $"UPDATE features SET ({columnList})=(SELECT {columnList} FROM json_populate_record(NULL::features,CAST(@original AS json))) WHERE artist_id=910004",
                new { original }
            );
        }
    }

    [Test]
    public async Task Artist_providers_keep_typed_names_and_per_artist_identifiers()
    {
        var providers = new[]
        {
            "archive.org",
            "phish.in",
            "phish.net",
            "setlist.fm",
            "phantasytour.com",
            "jerrygarcia.com",
            "panicstream.com",
            "local",
        };
        await using var connection = await MigratedTestDatabase.OpenAsync();
        try
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO upstream_sources(id,name) VALUES(910011,'archive.org');
                INSERT INTO artists_upstream_sources(artist_id,upstream_source_id,upstream_identifier)
                VALUES(910004,910011,'artist-collection');
                UPDATE upstream_sources SET name='archive.org' WHERE id=910010;
                """
            );
            var assignments = (await GetJson(BrowseArtistPath))["upstream_sources"]!.AsArray();
            assignments.Should().HaveCount(2);
            assignments
                .Should()
                .OnlyContain(item => item!["provider"]!.GetValue<string>() == "archive.org");
            assignments
                .Select(item => item!["upstream_identifier"]!.GetValue<string>())
                .Should()
                .BeEquivalentTo("matched-upstream", "artist-collection");
            foreach (var assignment in assignments)
            {
                assignment!
                    .AsObject()
                    .Select(field => field.Key)
                    .Should()
                    .BeEquivalentTo("provider", "upstream_identifier");
            }
            EnumValues(
                    await GetJson("/api-docs/v4/swagger.json"),
                    "ArtistProviderResource",
                    "provider"
                )
                .Should()
                .BeEquivalentTo(providers);
        }
        finally
        {
            await connection.ExecuteAsync(
                """
                DELETE FROM artists_upstream_sources WHERE artist_id=910004 AND upstream_source_id=910011;
                DELETE FROM upstream_sources WHERE id=910011;
                UPDATE upstream_sources SET name='review.provider' WHERE id=910010;
                """
            );
        }
    }

    [TestCase(910001, 11, "venues")]
    [TestCase(925003, 303, "songs")]
    public async Task Enabling_normalization_returns_an_empty_canonical_list_without_imported_fallbacks(
        long artistId,
        int suffix,
        string collection
    )
    {
        var path = ArtistPath(suffix) + "/" + collection;
        using var initial = await http.GetAsync(path);
        initial.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonNode.Parse(await initial.Content.ReadAsStringAsync())!.AsArray().Should().NotBeEmpty();
        var etag = initial.Headers.ETag!.ToString();
        await using var connection = await MigratedTestDatabase.OpenAsync();
        try
        {
            await connection.ExecuteAsync(
                "UPDATE features SET norm_catalogue=true WHERE artist_id=@artistId",
                new { artistId }
            );
            using var changed = await Conditional(path, etag);
            changed.StatusCode.Should().Be(HttpStatusCode.OK);
            JsonNode.Parse(await changed.Content.ReadAsStringAsync())!.AsArray().Should().BeEmpty();
        }
        finally
        {
            await connection.ExecuteAsync(
                "UPDATE features SET norm_catalogue=false WHERE artist_id=@artistId",
                new { artistId }
            );
        }
        (await GetJson(path)).AsArray().Should().NotBeEmpty();
    }
}
