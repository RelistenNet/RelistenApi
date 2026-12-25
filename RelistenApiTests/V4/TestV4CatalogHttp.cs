using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;
using Hangfire;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Relisten;
using Relisten.Controllers.V4;
using Relisten.Identifiers;
using Relisten.Search;
using Relisten.Services.Health;
using RelistenApiTests.Popularity;
using Serilog;

namespace RelistenApiTests.V4;

/// <summary>
/// Exercises the native catalog through real HTTP, production controllers and SQL.
/// Synthetic edge cases run only in a disposable test database; no upstream calls run.
/// </summary>
[TestFixture, NonParallelizable, Category("LocalIngestion")]
public sealed partial class TestV4CatalogHttp
{
    private WebApplication app = null!;
    private readonly RecordingPopularityJobs refreshJobs = new();
    private HttpClient http = null!;
    private string previousPrimary = null!;
    private string previousReplica = null!;

    [OneTimeSetUp]
    public async Task Start()
    {
        MigratedTestDatabase.RequireLocalDatabase();
        await using var connection = await MigratedTestDatabase.OpenAsync();
        await V4CatalogFixture.EnsureLoaded(connection);
        await SeedVisibilityArtists(connection);
        previousPrimary = DbService.ConnStr;
        previousReplica = DbService.ReadOnlyConnStr;
        var db = new DbService(
            LocalTestDatabase.DatabaseUrl,
            null,
            null,
            new HostingEnvironment { EnvironmentName = Environments.Production },
            NullLogger<DbService>.Instance
        );
        var builder = WebApplication.CreateBuilder();
        builder.Configuration[CatalogSearchExchange.KeySetting] = ReviewServiceKey;
        builder.Configuration["Catalog:ReviewSearchTrustedProxyNetworks:0"] = "127.0.0.1/32";
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(db);
        builder.Services.AddTransient<
            IConfigureOptions<MvcNewtonsoftJsonOptions>,
            RelistenApiJsonOptionsWrapper
        >();
        builder
            .Services.AddControllers(options => options.EnableEndpointRouting = false)
            .AddApplicationPart(typeof(CatalogReadController).Assembly)
            .AddNewtonsoftJson();
        // Reads use stored scores; only queue submission is replaced in this host.
        builder.Services.AddSingleton<IBackgroundJobClient>(refreshJobs);
        builder.Services.AddV4Catalog();
        builder.Services.AddSerilog();
        builder.Services.AddSingleton<ClientKeyRegistry>();
        builder.Services.AddSingleton<IReadinessCheck, DatabaseReadinessCheck>();
        builder.Services.Configure<ClientKeyOptions>(options => options.Environment = "test");
        builder
            .Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options => options.LoginPath = "/relisten-admin/login");
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(
            Relisten.GraphQL.CatalogPersistedOperations.Load(typeof(TestV4CatalogHttp).Assembly)
        );
        Relisten
            .GraphQL.CatalogGraphRegistration.AddCatalogGraph(builder.Services)
            .ModifyRequestOptions(o => o.IncludeExceptionDetails = true);
        builder.Services.AddResponseCompression(options => options.EnableForHttps = true);
        builder.Services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v2", new OpenApiInfo { Title = "Legacy", Version = "v2" });
            options.SwaggerDoc("v3", new OpenApiInfo { Title = "Legacy", Version = "v3" });
        });
        builder.Services.AddSwaggerGenNewtonsoftSupport();
        app = builder.Build();
        app.UseDeveloperExceptionPage();
        app.UseResponseCompression();
        app.UseReviewSearchForwardedClient(app.Configuration);
        app.UseRouting();
        app.UseV4CatalogCors();
        app.UseMiddleware<ClientKeyMiddleware>();
        app.UseCors(policy =>
            policy.WithMethods("GET", "POST", "OPTIONS", "HEAD").WithOrigins("*").AllowAnyMethod()
        );
        app.UseAuthentication();
        app.UseAuthorization();
        // Issue a real test-host cookie without requiring production Identity users.
        app.MapPost(
            "/test-admin-login",
            async (HttpContext context) =>
            {
                await context.SignInAsync(
                    new ClaimsPrincipal(
                        new ClaimsIdentity(
                            [new Claim(ClaimTypes.Name, "catalog-test-admin")],
                            CookieAuthenticationDefaults.AuthenticationScheme
                        )
                    )
                );
            }
        );
        Relisten.GraphQL.CatalogGraphRegistration.UseCatalogGraph(app);
        app.UseMvc();
        app.UseSwagger(options => options.RouteTemplate = "api-docs/{documentName}/swagger.json");
        await app.StartAsync();
        var address = app
            .Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.Single();
        http = new HttpClient { BaseAddress = new Uri(address) };
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        http?.Dispose();
        if (app is not null)
        {
            await app.DisposeAsync();
        }
        DbService.ConnStr = previousPrimary;
        DbService.ReadOnlyConnStr = previousReplica;
    }

    [Test]
    public async Task Track_aliases_count_repeats_independently_on_show_and_direct_reads()
    {
        await using var connection = await MigratedTestDatabase.OpenAsync();
        try
        {
            await connection.ExecuteAsync(
                """
                UPDATE source_tracks SET title='Tweezer Reprise',
                    upstream_title=CASE WHEN track_position=2 THEN '02 Mike_s Song.mp3' ELSE 'Tweezer Reprise' END,
                    slug=CASE WHEN track_position=2 THEN 'tweezer-reprise-2' ELSE 'tweezer-reprise' END
                WHERE id IN (910005,910006);
                UPDATE source_tracks SET title='Old Name', upstream_title='Tweezer Reprise'
                WHERE id=910004;
                """
            );
            var show = await GetJson(ShowPath(4));
            var tracks = show["sources"]![0]!["sets"]![0]!["tracks"]!.AsArray();
            var first = tracks[0]!;
            first["normalized_slug"]!
                .GetValue<string>()
                .Should()
                .Be("scarlet-begonias-fire-on-the-mountain");
            first["upstream_slug"]!.GetValue<string>().Should().Be("tweezer-reprise");
            tracks[1]!["upstream_slug"]!.GetValue<string>().Should().Be("02-mike-s-songmp3");
            tracks[1]!["normalized_slug"]!.GetValue<string>().Should().Be("tweezer-reprise");
            tracks[2]!["upstream_slug"]!.GetValue<string>().Should().Be("tweezer-reprise-2");
            tracks[2]!["normalized_slug"]!.GetValue<string>().Should().Be("tweezer-reprise-2");

            var direct = await GetJson(
                "/api/v4/source-tracks/" + tracks[2]!["id"]!.GetValue<string>()
            );
            JsonNode.DeepEquals(direct, tracks[2]).Should().BeTrue();
        }
        finally
        {
            await connection.ExecuteAsync(
                """
                UPDATE source_tracks SET upstream_title=NULL,
                    title=CASE id WHEN 910004 THEN 'Scarlet Begonias > Fire on the Mountain' WHEN 910005 THEN 'Tuning' ELSE 'Unknown title' END,
                    slug=CASE id WHEN 910004 THEN 'scarlet-fire' WHEN 910005 THEN 'tuning' ELSE 'unknown' END
                WHERE id IN (910004,910005,910006);
                """
            );
        }
    }

    [TestCase(1, "unavailable", "disabled")]
    [TestCase(2, "unavailable", "disabled")]
    [TestCase(3, "partial", null)]
    [TestCase(4, "interpreted", null)]
    public async Task Track_and_nested_show_preserve_playback_and_publish_the_same_interpretation(
        int scenario,
        string state,
        string? reason
    )
    {
        var track = await GetJson(TrackPath(scenario));
        var show = await GetJson(ShowPath(scenario));
        track["id"]!.GetValue<string>().Should().Be(TrackId(scenario));
        track["short_id"]!
            .GetValue<string>()
            .Should()
            .MatchRegex("^[0123456789abcdefghjkmnpqrstvwxyz]{6}$");
        track["upstream_slug"]!.GetValue<string>().Should().Be("scarlet-fire");
        track["normalized_slug"]!
            .GetValue<string>()
            .Should()
            .Be("scarlet-begonias-fire-on-the-mountain");
        track["source_id"]!.GetValue<string>().Should().StartWith("source_");
        track["show_id"]!.GetValue<string>().Should().Be(ShowId(scenario));
        track["title"]!.GetValue<string>().Should().Be("Scarlet Begonias > Fire on the Mountain");
        track["mp3_url"]!.GetValue<string>().Should().EndWith($"/{scenario}.mp3");
        track["normalization"]!["state"]!.GetValue<string>().Should().Be(state);
        (track["normalization"]!["reason"]?.GetValue<string>()).Should().Be(reason);
        var nested = show["sources"]![0]!["sets"]![0]!["tracks"]![0]!;
        JsonNode.DeepEquals(track, nested).Should().BeTrue();
        show.AsObject().ContainsKey("meta").Should().BeFalse();
        show.AsObject().ContainsKey("venue_display").Should().BeFalse();
        show.AsObject().ContainsKey("normalized_venue").Should().BeFalse();
        show["imported_venue"]!["name"]!.GetValue<string>().Should().Be("Imported Civic Center");
        if (scenario >= 3)
        {
            var parts = track["normalization"]!["parts"]!.AsArray();
            parts.Should().HaveCount(2);
            parts[0]!["song"]!["id"]!.GetValue<string>().Should().StartWith("song_");
            parts[1]!["state"]!
                .GetValue<string>()
                .Should()
                .Be(scenario == 3 ? "unresolved" : "matched");
        }
        else
        {
            show["artist_venue"].Should().BeNull();
            track["normalization"]!["parts"]!.AsArray().Should().BeEmpty();
        }
    }

    [Test]
    public async Task Conditional_reads_detect_normalization_only_changes_and_work_with_compression_and_Cors()
    {
        using var initial = await http.GetAsync(ShowPath(4));
        initial
            .StatusCode.Should()
            .Be(HttpStatusCode.OK, await initial.Content.ReadAsStringAsync());
        var etag = initial.Headers.ETag!;
        etag.IsWeak.Should().BeTrue();
        initial.Headers.CacheControl!.Public.Should().BeTrue();
        initial.Headers.CacheControl.NoCache.Should().BeFalse();
        initial.Headers.CacheControl.MaxAge.Should().NotBeNull();
        initial.Headers.CacheControl.MaxAge!.Value.Should().BeGreaterThan(TimeSpan.Zero);
        var before = JsonNode.Parse(await initial.Content.ReadAsStringAsync())!;
        using var unchanged = await Conditional(ShowPath(4), etag.ToString());
        unchanged.StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await unchanged.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
        unchanged.Headers.ETag.Should().Be(etag);
        unchanged.Headers.CacheControl.Should().BeEquivalentTo(initial.Headers.CacheControl);
        await using var connection = await MigratedTestDatabase.OpenAsync();
        try
        {
            await ChangeNormalization(
                connection,
                "UPDATE norm.track_songs SET notes=ARRAY['Reviewed correction: café 🎵'] WHERE track_uuid='00000000-0000-0000-0000-000000000044' AND part=1"
            );
            using var changed = await Conditional(ShowPath(4), etag.ToString());
            changed.StatusCode.Should().Be(HttpStatusCode.OK);
            changed.Headers.ETag.Should().NotBe(etag);
            var after = JsonNode.Parse(await changed.Content.ReadAsStringAsync())!;
            after["updated_at"]!.ToJsonString().Should().Be(before["updated_at"]!.ToJsonString());
            after["sources"]![0]!["sets"]![0]!["tracks"]![0]!["normalization"]!["parts"]![0]![
                "notes"
            ]![0]!
                .GetValue<string>()
                .Should()
                .Be("Reviewed correction: café 🎵");
            using var compressed = new HttpRequestMessage(HttpMethod.Get, ShowPath(4));
            compressed.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
            compressed.Headers.Add("Origin", "https://review.example");
            using var response = await http.SendAsync(compressed);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.ETag.Should().Be(changed.Headers.ETag);
            response.Content.Headers.ContentEncoding.Should().Contain("gzip");
            response.Headers.Vary.Should().Contain("Accept-Encoding");
            response
                .Headers.GetValues("Access-Control-Expose-Headers")
                .Should()
                .Contain(value => value.Contains("ETag", StringComparison.OrdinalIgnoreCase));
            using var gzipConditional = await Conditional(
                ShowPath(4),
                changed.Headers.ETag!.ToString(),
                gzip: true
            );
            gzipConditional.StatusCode.Should().Be(HttpStatusCode.NotModified);
        }
        finally
        {
            await ChangeNormalization(
                connection,
                "UPDATE norm.track_songs SET notes='{}'::text[] WHERE track_uuid='00000000-0000-0000-0000-000000000044' AND part=1"
            );
        }
    }

    [Test]
    public async Task Canonical_merges_follow_survivors_without_rewriting_imported_playback_titles()
    {
        await using var connection = await MigratedTestDatabase.OpenAsync();
        try
        {
            await ChangeNormalization(
                connection,
                """
                INSERT INTO norm.venues (id,name,slug,author_type,author_ref,run_uuid)
                VALUES ('venue_00000002','Survivor Arena','survivor-review-arena','importer','v4-review','00000000-0000-0000-0000-000000000099');
                INSERT INTO norm.venue_names (venue_id,normalized,name,kind,valid_from,valid_to,author_type,author_ref,run_uuid)
                VALUES ('venue_00000002','survivor-official','Survivor Official','official','1996-01-01',NULL,'importer','v4-review','00000000-0000-0000-0000-000000000099'),
                       ('venue_00000002','historical-arena','Historical Arena','official','1990-01-01','2000-01-01','importer','v4-review','00000000-0000-0000-0000-000000000099'),
                       ('venue_00000002','historical-arena','Historical Arena','spelling','-infinity',NULL,'importer','v4-review','00000000-0000-0000-0000-000000000099');
                UPDATE norm.venues SET merged_into='venue_00000002' WHERE id='venue_00000001';
                UPDATE norm.songs SET merged_into='song_00000004' WHERE id='song_00000003';
                """
            );
            var show = await GetJson(ShowPath(4));
            show["artist_venue"]!["venue"]!["id"]!.GetValue<string>().Should().Be("venue_00000002");
            show["imported_venue"]!["name"]!
                .GetValue<string>()
                .Should()
                .Be("Imported Civic Center");
            // The spelling alias exists only on the retired venue.
            var found = await SearchShows(new { q = "Areena" });
            found["items"]!
                .AsArray()
                .Should()
                .Contain(item => item!["show"]!["id"]!.GetValue<string>() == ShowId(4));
            var transition = show["artist_venue"]!["venue"]!["name_periods"]![2]!;
            transition["name"]!.GetValue<string>().Should().Be("Survivor Official");
            transition["valid_from"]!.GetValue<string>().Should().Be("1996-01-01");
            var aliases = show["artist_venue"]!["venue"]!["names"]!.AsArray();
            aliases.Should().HaveCount(5);
            aliases.Should().NotContain(item => item!["kind"]!.GetValue<string>() == "spelling");
            aliases
                .Should()
                .Contain(item => item!["name"]!.GetValue<string>() == "Survivor Official");
            aliases
                .Where(item => item!["name"]!.GetValue<string>() == "Historical Arena")
                .Select(item => item!["kind"]!.GetValue<string>())
                .Should()
                .BeEquivalentTo("official");
            var track = await GetJson(TrackPath(4));
            track["title"]!
                .GetValue<string>()
                .Should()
                .Be("Scarlet Begonias > Fire on the Mountain");
            track["normalization"]!["parts"]![0]!["song"]!["id"]!
                .GetValue<string>()
                .Should()
                .Be("song_00000004");
        }
        finally
        {
            await ChangeNormalization(
                connection,
                """
                UPDATE norm.songs SET merged_into=NULL WHERE id='song_00000003';
                UPDATE norm.venues SET merged_into=NULL WHERE id='venue_00000001';
                DELETE FROM norm.venue_names WHERE venue_id='venue_00000002';
                DELETE FROM norm.venues WHERE id='venue_00000002';
                """
            );
        }
    }

    [Test]
    public async Task Resolved_non_song_and_uninterpreted_tracks_remain_distinct()
    {
        var nonSong = await GetJson(TrackPath(5));
        nonSong["normalization"]!["state"]!.GetValue<string>().Should().Be("interpreted");
        var part = nonSong["normalization"]!["parts"]![0]!;
        part["state"]!.GetValue<string>().Should().Be("non_song");
        part["song"].Should().BeNull();
        var unknown = await GetJson(TrackPath(6));
        unknown["normalization"]!["state"]!.GetValue<string>().Should().Be("unavailable");
        unknown["normalization"]!["reason"]!.GetValue<string>().Should().Be("not_interpreted");
        unknown["normalization"]!["parts"]!.AsArray().Should().BeEmpty();
    }

    private const string UnavailableDatabase =
        "Host=127.0.0.1;Port=1;Database=unavailable;Username=relisten;Timeout=1";

    private static Task WithCatalogReadsUnavailable(Func<Task> exercise) =>
        WithCatalogReadConnection(UnavailableDatabase, exercise);

    private static async Task WithCatalogReadConnection(
        string connectionString,
        Func<Task> exercise
    )
    {
        var previous = DbService.ReadOnlyConnStr;
        try
        {
            DbService.ReadOnlyConnStr = connectionString;
            await exercise();
        }
        finally
        {
            DbService.ReadOnlyConnStr = previous;
        }
    }

    [Test]
    public async Task Database_failure_returns_a_retryable_problem_instead_of_partial_data()
    {
        await WithCatalogReadsUnavailable(async () =>
        {
            using var response = await http.GetAsync(ShowPath(4));
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            var problem = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            problem["code"]!.GetValue<string>().Should().Be("catalog_unavailable");
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
        });
        (await GetJson(ShowPath(4)))["id"]!.GetValue<string>().Should().Be(ShowId(4));
    }

    [Test]
    public async Task Invalid_kind_and_unknown_resource_have_distinct_problem_responses()
    {
        using var invalid = await http.GetAsync("/api/v4/source-tracks/" + ShowId(4));
        invalid.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        JsonNode.Parse(await invalid.Content.ReadAsStringAsync())!["code"]!
            .GetValue<string>()
            .Should()
            .Be("invalid_id");
        invalid.Headers.CacheControl!.NoStore.Should().BeTrue();
        using var missing = await http.GetAsync(
            "/api/v4/shows/"
                + UuidTypeId.Format("show", Guid.Parse("00000000-0000-0000-0000-000000000009"))
        );
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        JsonNode.Parse(await missing.Content.ReadAsStringAsync())!["code"]!
            .GetValue<string>()
            .Should()
            .Be("not_found");
    }

    [Test]
    public async Task Nullable_resource_references_serialize_as_strings_or_null()
    {
        var show = await GetJson(ShowPath(4));
        show["year_id"]!.GetValue<string>().Should().StartWith("year_");
        show["tour_id"]!.GetValue<string>().Should().StartWith("tour_");
        show["artist_venue"]!["venue"]!["parent_id"]!
            .GetValue<string>()
            .Should()
            .Be("venue_00000003");
        var withoutTour = await GetJson(ShowPath(1));
        withoutTour["tour_id"].Should().BeNull();
        withoutTour["artist_venue"].Should().BeNull();
    }

    [TestCase("GET", "X-Relisten-Client-Key")]
    [TestCase("GET", "if-none-match")]
    [TestCase("POST", "content-type")]
    public async Task Browser_preflight_permits_catalog_requests(string method, string header)
    {
        var path = method == "GET" ? ShowPath(4) : "/api/v4/catalog/resolve";
        using var request = new HttpRequestMessage(HttpMethod.Options, path);
        request.Headers.Add("Origin", "https://review.example");
        request.Headers.Add("Access-Control-Request-Method", method);
        request.Headers.Add("Access-Control-Request-Headers", header);
        using var response = await http.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        response
            .Headers.GetValues("Access-Control-Allow-Headers")
            .Should()
            .Contain(value => value.Contains(header, StringComparison.OrdinalIgnoreCase));
        response
            .Headers.GetValues("Access-Control-Allow-Methods")
            .SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries))
            .Should()
            .Contain(method);
    }

    [Test]
    public async Task Artist_listing_and_detail_use_compact_capabilities_and_provider_assignments()
    {
        // Other integration fixtures share this catalog. Check our fixture's membership
        // and order without assuming it owns every artist returned by the public route.
        var fixtureArtistIds = new[] { 11, 12, 13, 14, 20 }
            .Select(value => CatalogId("artist", value))
            .ToHashSet();
        var artists = (await GetJson("/api/v4/artists")).AsArray();
        artists
            .Where(artist => fixtureArtistIds.Contains(artist!["id"]!.GetValue<string>()))
            .Select(artist => artist!["name"]!.GetValue<string>())
            .Should()
            .Equal("Raw Artist", "Matched Artist", "Partial Artist");
        var listed = artists.Single(artist => artist!["id"]!.GetValue<string>() == BrowseArtistId)!;
        var detail = await GetJson(BrowseArtistPath);
        JsonNode.DeepEquals(listed, detail).Should().BeTrue();
        detail["show_count"]!.GetValue<int>().Should().Be(2);
        detail["source_count"]!.GetValue<int>().Should().Be(2);
        (
            System.Numerics.BigInteger.Parse(detail["features"]!.GetValue<string>())
            & (System.Numerics.BigInteger.One << 23)
        )
            .Should()
            .NotBe(System.Numerics.BigInteger.Zero);
        detail.AsObject().ContainsKey("capabilities").Should().BeFalse();
        var assignment = detail["upstream_sources"]![0]!;
        assignment["provider"].Should().BeNull("unknown providers must not break artist reads");
        assignment["upstream_identifier"]!.GetValue<string>().Should().Be("matched-upstream");
        assignment
            .AsObject()
            .Select(field => field.Key)
            .Should()
            .BeEquivalentTo("provider", "upstream_identifier");
    }

    [Test]
    public async Task Artist_year_show_and_track_resources_form_one_navigable_catalog()
    {
        var years = (await GetJson(BrowseArtistPath + "/years")).AsArray();
        years.Select(year => year!["year"]!.GetValue<string>()).Should().Equal("1994", "1995");
        foreach (var year in years)
        {
            year!["artist_id"]!.GetValue<string>().Should().Be(BrowseArtistId);
            var yearId = year["id"]!.GetValue<string>();
            yearId.Should().StartWith("year_");
            var byId = await GetJson(BrowseArtistPath + "/years/" + yearId);
            var byNumber = await GetJson(
                BrowseArtistPath + "/years/by-number/" + year["year"]!.GetValue<string>()
            );
            JsonNode.DeepEquals(byId, byNumber).Should().BeTrue();
            foreach (var property in year.AsObject())
            {
                JsonNode
                    .DeepEquals(property.Value, byId[property.Key])
                    .Should()
                    .BeTrue(property.Key);
            }
            var shows = byId["shows"]!.AsArray();
            shows.Should().HaveCount(year["show_count"]!.GetValue<int>());
            foreach (var summary in shows)
            {
                summary!["artist_id"]!.GetValue<string>().Should().Be(BrowseArtistId);
                summary["year_id"]!.GetValue<string>().Should().Be(yearId);
                summary.AsObject().ContainsKey("sources").Should().BeFalse();
                var full = await GetJson("/api/v4/shows/" + summary["id"]!.GetValue<string>());
                foreach (var property in summary.AsObject())
                {
                    JsonNode
                        .DeepEquals(property.Value, full[property.Key])
                        .Should()
                        .BeTrue(property.Key);
                }
                var track = full["sources"]![0]!["sets"]![0]!["tracks"]![0]!;
                var direct = await GetJson(
                    "/api/v4/source-tracks/" + track["id"]!.GetValue<string>()
                );
                JsonNode.DeepEquals(track, direct).Should().BeTrue();
            }
        }

        var allShows = (await GetJson(BrowseArtistPath + "/shows")).AsArray();
        allShows
            .Select(show => show!["display_date"]!.GetValue<string>())
            .Should()
            .Equal("1994-07-01", "1995-12-31");
        allShows[0]!["imported_venue"]!["name"]!
            .GetValue<string>()
            .Should()
            .Be("Imported Civic Center");
        allShows[1]!["imported_venue"]!["name"]!
            .GetValue<string>()
            .Should()
            .Be("Imported Civic Center");
    }

    [Test]
    public async Task Calendar_year_lookup_preserves_imported_leading_zero_labels()
    {
        var artistPath = "/api/v4/artists/" + CatalogId("artist", 11);
        var byId = await GetJson(artistPath + "/years/" + CatalogId("year", 23));
        var byNumber = await GetJson(artistPath + "/years/by-number/23");
        var byPaddedNumber = await GetJson(artistPath + "/years/by-number/0023");
        byId["year"]!.GetValue<string>().Should().Be("0023");
        byId["shows"]!.AsArray().Should().BeEmpty();
        JsonNode.DeepEquals(byId, byNumber).Should().BeTrue();
        JsonNode.DeepEquals(byId, byPaddedNumber).Should().BeTrue();
    }

    [Test]
    public async Task Known_empty_artist_collections_are_arrays_and_unknown_artists_are_not_found()
    {
        var emptyPath = "/api/v4/artists/" + CatalogId("artist", 20);
        (await GetJson(emptyPath))["show_count"]!.GetValue<int>().Should().Be(0);
        foreach (var collection in new[] { "/years", "/shows" })
        {
            (await GetJson(emptyPath + collection)).AsArray().Should().BeEmpty();
            using var unknown = await http.GetAsync(
                "/api/v4/artists/" + CatalogId("artist", 99) + collection
            );
            unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
    }

    [TestCase("years/show_00000000000000000000000000", HttpStatusCode.UnprocessableEntity)]
    [TestCase("years/by-number/0", HttpStatusCode.UnprocessableEntity)]
    [TestCase("years/by-number/10000", HttpStatusCode.UnprocessableEntity)]
    [TestCase("years/by-number/not-a-year", HttpStatusCode.UnprocessableEntity)]
    public async Task Browse_routes_reject_malformed_year_identity_and_calendar_values(
        string suffix,
        HttpStatusCode status
    )
    {
        using var response = await http.GetAsync(BrowseArtistPath + "/" + suffix);
        response.StatusCode.Should().Be(status);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Test]
    public async Task Artist_listing_rejects_invalid_boolean_filters()
    {
        using var response = await http.GetAsync("/api/v4/artists?include_autocreated=maybe");
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Test]
    public async Task Year_lookup_does_not_cross_artist_ownership()
    {
        using var foreignYear = await http.GetAsync(
            BrowseArtistPath + "/years/" + CatalogId("year", 61)
        );
        foreignYear.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var unknownYear = await http.GetAsync(
            BrowseArtistPath + "/years/" + CatalogId("year", 99)
        );
        unknownYear.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var missingCalendarYear = await http.GetAsync(
            BrowseArtistPath + "/years/by-number/1993"
        );
        missingCalendarYear.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var malformedArtist = await http.GetAsync("/api/v4/artists/" + ShowId(4) + "/years");
        malformedArtist.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Test]
    public async Task Show_list_revalidation_detects_venue_alias_corrections_without_recording_updates()
    {
        using var initial = await http.GetAsync(BrowseArtistPath + "/shows");
        initial.StatusCode.Should().Be(HttpStatusCode.OK);
        var before = JsonNode.Parse(await initial.Content.ReadAsStringAsync())!.AsArray();
        var etag = initial.Headers.ETag!.ToString();
        using var unchanged = await Conditional(BrowseArtistPath + "/shows", etag);
        unchanged.StatusCode.Should().Be(HttpStatusCode.NotModified);
        await using var connection = await MigratedTestDatabase.OpenAsync();
        try
        {
            await ChangeNormalization(
                connection,
                "UPDATE norm.venue_names SET name='Reviewed Historical Arena' WHERE venue_id='venue_00000001' AND normalized='historical-arena'"
            );
            using var changed = await Conditional(BrowseArtistPath + "/shows", etag);
            changed.StatusCode.Should().Be(HttpStatusCode.OK);
            changed.Headers.ETag!.ToString().Should().NotBe(etag);
            var after = JsonNode.Parse(await changed.Content.ReadAsStringAsync())!.AsArray();
            after[1]!["artist_venue"]!["venue"]!["names"]!
                .AsArray()
                .Should()
                .Contain(item => item!["name"]!.GetValue<string>() == "Reviewed Historical Arena");
            after[1]!["imported_venue"]!["name"]!
                .GetValue<string>()
                .Should()
                .Be(before[1]!["imported_venue"]!["name"]!.GetValue<string>());
            after[1]!["updated_at"]!
                .ToJsonString()
                .Should()
                .Be(before[1]!["updated_at"]!.ToJsonString());
        }
        finally
        {
            await ChangeNormalization(
                connection,
                "UPDATE norm.venue_names SET name='Historical Arena' WHERE venue_id='venue_00000001' AND normalized='historical-arena'"
            );
        }
    }

    [Test]
    public async Task Venue_aliases_are_distinct_typed_names_shared_across_navigation()
    {
        var show = await GetJson(ShowPath(4));
        var venue = show["artist_venue"]!["venue"]!;
        venue["name"]!.GetValue<string>().Should().Be("Current Arena");
        show["imported_venue"]!["name"]!.GetValue<string>().Should().Be("Imported Civic Center");
        var periods = venue["name_periods"]!.AsArray();
        periods
            .Select(p =>
                (
                    p!["name"]!.GetValue<string>(),
                    p["valid_from"]?.GetValue<string>(),
                    p["valid_to"]?.GetValue<string>()
                )
            )
            .Should()
            .Equal(
                ("Original Arena", null, "1990-01-01"),
                ("Historical Arena", "1990-01-01", "2000-01-01"),
                ("Current Arena", "2000-01-01", null)
            );
        var names = venue["names"]!.AsArray();
        names
            .Select(item => (item!["name"]!.GetValue<string>(), item["kind"]!.GetValue<string>()))
            .Should()
            .Equal(
                ("Current Arena", "official"),
                ("Historical Arena", "official"),
                ("Original Arena", "official"),
                ("Arena", "short")
            );
        foreach (var name in names)
        {
            name!
                .AsObject()
                .Select(property => property.Key)
                .Should()
                .BeEquivalentTo("name", "kind");
        }

        var summary = (await GetJson(BrowseArtistPath + "/shows"))
            .AsArray()
            .Single(item => item!["id"]!.GetValue<string>() == ShowId(4))!;
        var year = await GetJson(BrowseArtistPath + "/years/by-number/1995");
        JsonNode.DeepEquals(venue, summary["artist_venue"]!["venue"]).Should().BeTrue();
        JsonNode.DeepEquals(venue, year["shows"]![0]!["artist_venue"]!["venue"]).Should().BeTrue();
        summary["imported_venue"]!["name"]!.GetValue<string>().Should().Be("Imported Civic Center");
        summary.AsObject().ContainsKey("venue_display").Should().BeFalse();
        year["shows"]![0]!.AsObject().ContainsKey("venue_display").Should().BeFalse();

        var graph = await Graph(
            """
            query($venue: ID!, $show: ID!) {
              venue(id: $venue) { ...PublicNames }
              show(id: $show) { artistVenue { venue { ...PublicNames } } }
              search(q: "Historical Areena") {
                venues(first: 10) { nodes { artistVenue { venue { id ...PublicNames } } } }
              }
              __type(name: "VenueNameResourceKind") { enumValues { name } }
            }
            fragment PublicNames on Venue { names { name kind } namePeriods { name validFrom validTo } }
            """,
            new { venue = "venue_00000001", show = ShowId(4) }
        );
        var searchVenues = graph["search"]!["venues"]!["nodes"]!
            .AsArray()
            .Select(entry => entry?["artistVenue"]?["venue"])
            .OfType<JsonNode>()
            .Where(value => value["id"]!.GetValue<string>() == "venue_00000001")
            .ToArray();
        searchVenues.Should().NotBeEmpty();
        var graphVenues = new[]
        {
            graph["venue"]!,
            graph["show"]!["artistVenue"]!["venue"]!,
        }.Concat(searchVenues);
        var expectedNames = names
            .Select(item =>
                (
                    item!["name"]!.GetValue<string>(),
                    item["kind"]!.GetValue<string>().ToUpperInvariant()
                )
            )
            .ToArray();
        foreach (var graphVenue in graphVenues)
        {
            graphVenue["namePeriods"]![1]!["validTo"]!.GetValue<string>().Should().Be("2000-01-01");
            graphVenue["names"]!
                .AsArray()
                .Select(item =>
                    (item!["name"]!.GetValue<string>(), item["kind"]!.GetValue<string>())
                )
                .Should()
                .Equal(expectedNames);
        }
        graph["__type"]!["enumValues"]!
            .AsArray()
            .Select(value => value!["name"]!.GetValue<string>())
            .Should()
            .BeEquivalentTo("OFFICIAL", "SHORT");

        var document = await GetJson("/api-docs/v4/swagger.json");
        AssertSchemaFields(document, "VenueResource", venue);
        AssertSchemaFields(document, "VenueNameResource", names[0]!);
        AssertSchemaFields(document, "VenueNamePeriodResource", periods[1]!);
        EnumValues(document, "VenueNameResource", "kind")
            .Should()
            .BeEquivalentTo("official", "short");
    }

    [Test]
    public async Task Hidden_overlap_does_not_invalidate_catalog_responses_but_a_visible_gap_does()
    {
        var paths = new[]
        {
            ShowPath(4),
            BrowseArtistPath + "/shows",
            BrowseArtistPath + "/years/by-number/1995",
        };
        var validators = new Dictionary<string, string>();
        foreach (var path in paths)
        {
            using var initial = await http.GetAsync(path);
            initial.StatusCode.Should().Be(HttpStatusCode.OK);
            validators[path] = initial.Headers.ETag!.ToString();
        }
        await using var connection = await MigratedTestDatabase.OpenAsync();
        try
        {
            await ChangeNormalization(
                connection,
                "UPDATE norm.venue_names SET valid_to='2001-01-01' WHERE venue_id='venue_00000001' AND normalized='historical-arena' AND valid_from='1990-01-01'"
            );
            foreach (var path in paths)
            {
                using var unchanged = await Conditional(path, validators[path]);
                unchanged.StatusCode.Should().Be(HttpStatusCode.NotModified);
                unchanged.Headers.ETag!.ToString().Should().Be(validators[path]);
            }
            await ChangeNormalization(
                connection,
                "UPDATE norm.venue_names SET valid_to='1999-01-01' WHERE venue_id='venue_00000001' AND normalized='historical-arena' AND valid_from='1990-01-01'"
            );
            foreach (var path in paths)
            {
                using var changed = await Conditional(path, validators[path]);
                changed.StatusCode.Should().Be(HttpStatusCode.OK);
                changed.Headers.ETag!.ToString().Should().NotBe(validators[path]);
            }
        }
        finally
        {
            await ChangeNormalization(
                connection,
                "UPDATE norm.venue_names SET valid_to='2000-01-01' WHERE venue_id='venue_00000001' AND normalized='historical-arena' AND valid_from='1990-01-01'"
            );
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Venue_alias_name_or_kind_corrections_refresh_metadata_without_changing_imported_display(
        bool rename
    )
    {
        using var initial = await http.GetAsync(ShowPath(4));
        initial.StatusCode.Should().Be(HttpStatusCode.OK);
        var before = JsonNode.Parse(await initial.Content.ReadAsStringAsync())!;
        var etag = initial.Headers.ETag!.ToString();
        await using var connection = await MigratedTestDatabase.OpenAsync();
        try
        {
            await ChangeNormalization(
                connection,
                rename
                    ? "UPDATE norm.venue_names SET name='Reviewed Arena' WHERE venue_id='venue_00000001' AND name='Arena'"
                    : "UPDATE norm.venue_names SET kind='short' WHERE venue_id='venue_00000001' AND normalized='historical-areena'"
            );
            using var response = await Conditional(ShowPath(4), etag);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.ETag!.ToString().Should().NotBe(etag);
            var after = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            after["updated_at"]!.ToJsonString().Should().Be(before["updated_at"]!.ToJsonString());
            after["artist_venue"]!["venue"]!["name"]!
                .GetValue<string>()
                .Should()
                .Be("Current Arena");
            JsonNode
                .DeepEquals(after["imported_venue"], before["imported_venue"])
                .Should()
                .BeTrue();
            after["artist_venue"]!["venue"]!["names"]!
                .AsArray()
                .Should()
                .Contain(item =>
                    item!["name"]!.GetValue<string>()
                        == (rename ? "Reviewed Arena" : "Historical Areena")
                    && item["kind"]!.GetValue<string>() == "short"
                );
        }
        finally
        {
            await ChangeNormalization(
                connection,
                rename
                    ? "UPDATE norm.venue_names SET name='Arena' WHERE venue_id='venue_00000001' AND name='Reviewed Arena'"
                    : "UPDATE norm.venue_names SET kind='spelling' WHERE venue_id='venue_00000001' AND normalized='historical-areena'"
            );
        }
    }

    [Test]
    public async Task Imported_venue_remains_displayable_when_normalized_venue_has_no_aliases()
    {
        await using var connection = await MigratedTestDatabase.OpenAsync();
        try
        {
            await ChangeNormalization(
                connection,
                "UPDATE norm.show_venues SET venue_id='venue_00000003' WHERE show_uuid='00000000-0000-0000-0000-000000000004'"
            );
            var show = await GetJson(ShowPath(4));
            show["artist_venue"]!["venue"]!["names"]!.AsArray().Should().BeEmpty();
            show["artist_venue"]!["venue"]!["id"]!.GetValue<string>().Should().Be("venue_00000003");
            show["imported_venue"]!["name"]!
                .GetValue<string>()
                .Should()
                .Be("Imported Civic Center");
        }
        finally
        {
            await ChangeNormalization(
                connection,
                "UPDATE norm.show_venues SET venue_id='venue_00000001' WHERE show_uuid='00000000-0000-0000-0000-000000000004'"
            );
        }
    }

    private static string BrowseArtistId => CatalogId("artist", 14);
    private static string BrowseArtistPath => "/api/v4/artists/" + BrowseArtistId;

    private static string CatalogId(string prefix, int suffix) =>
        UuidTypeId.Format(prefix, Guid.Parse($"00000000-0000-0000-0000-{suffix:000000000000}"));

    [Test]
    public async Task Openapi_describes_conditional_reads_and_actual_error_media_types()
    {
        var paths = (await GetJson("/api-docs/v4/swagger.json"))["paths"]!;
        var show = paths["/api/v4/shows/{showId}"]!["get"]!;
        using var initial = await http.GetAsync(ShowPath(4));
        using var unchanged = await Conditional(ShowPath(4), initial.Headers.ETag!.ToString());
        var status = ((int)unchanged.StatusCode).ToString();
        show["responses"]![status].Should().NotBeNull();
        show["responses"]![status]!["content"].Should().BeNull();
        foreach (var code in new[] { "200", status })
        {
            show["responses"]![code]!["headers"]!["ETag"].Should().NotBeNull();
        }
        show["parameters"]!
            .AsArray()
            .Should()
            .Contain(parameter =>
                parameter!["name"]!.GetValue<string>() == "If-None-Match"
                && parameter["in"]!.GetValue<string>() == "header"
            );
        using var invalid = await http.GetAsync("/api/v4/shows/invalid");
        show["responses"]![((int)invalid.StatusCode).ToString()]!["content"]!
            .AsObject()
            .Select(item => item.Key)
            .Should()
            .Equal(invalid.Content.Headers.ContentType!.MediaType);
        foreach (
            var (path, method) in new[]
            {
                ("/api/v4/artists/{artistId}/shows/random", "get"),
                ("/api/v4/live/history", "get"),
                ("/api/v4/live/play", "post"),
                ("/api/v4/catalog/resolve", "post"),
            }
        )
        {
            paths[path]![method]!["responses"]!["304"].Should().BeNull();
        }
    }

    [Test]
    public async Task Openapi_property_names_and_id_types_match_the_actual_json()
    {
        var document = await GetJson("/api-docs/v4/swagger.json");
        var show = await GetJson(ShowPath(4));
        var track = await GetJson(TrackPath(4));
        AssertSchemaFields(document, "ShowResource", show);
        AssertSchemaFields(document, "TrackResource", track);
        AssertSchemaFields(document, "TrackNormalizationResource", track["normalization"]!);
        AssertSchemaFields(document, "TrackPartResource", track["normalization"]!["parts"]![0]!);
        AssertSchemaFields(
            document,
            "SongResource",
            track["normalization"]!["parts"]![0]!["song"]!
        );
        var trackProperties = document["components"]!["schemas"]!["TrackResource"]!["properties"]!;
        foreach (var field in new[] { "id", "artist_id", "show_id", "source_id", "source_set_id" })
        {
            trackProperties[field]!["type"]!.GetValue<string>().Should().Be("string");
            trackProperties[field]!["format"]?.GetValue<string>().Should().NotBe("uuid");
        }
    }

    [Test]
    public async Task Openapi_property_names_are_snake_case_like_every_v4_body()
    {
        // Generated clients read the documented names, including on unannotated records.
        var document = await GetJson("/api-docs/v4/swagger.json");
        var camel = document["components"]!["schemas"]!
            .AsObject()
            // A framework type that the search document's raw fields reference.
            .Where(schema => schema.Key != "JsonElement")
            .SelectMany(schema =>
                (schema.Value!["properties"]?.AsObject() ?? [])
                    .Select(property => property.Key)
                    .Where(name => name.Any(char.IsUpper))
                    .Select(name => $"{schema.Key}.{name}")
            );
        camel.Should().BeEmpty();
    }

    [Test]
    public async Task Openapi_nullable_object_references_match_raw_and_partial_responses()
    {
        var document = await GetJson("/api-docs/v4/swagger.json");
        var raw = await GetJson(ShowPath(1));
        raw["artist_venue"].Should().BeNull();
        raw["era"].Should().BeNull();
        var partial = await GetJson(TrackPath(3));
        partial["normalization"]!["parts"]![1]!["song"].Should().BeNull();
        foreach (
            var (resource, property) in new[]
            {
                ("ShowResource", "artist_venue"),
                ("ShowResource", "era"),
                ("ShowSummaryResource", "artist_venue"),
                ("ShowSummaryResource", "era"),
                ("TrackPartResource", "song"),
            }
        )
        {
            var schema = document["components"]!["schemas"]![resource]!["properties"]![property]!;
            schema["type"]!.GetValue<string>().Should().Be("object");
            schema["nullable"]!.GetValue<bool>().Should().BeTrue();
            schema["$ref"]
                .Should()
                .BeNull("nullable reference siblings are ignored in OpenAPI 3.0");
        }
        foreach (
            var (resource, property) in new[]
            {
                ("TrackResource", "normalization"),
                ("ArtistResource", "features"),
            }
        )
        {
            var schema = document["components"]!["schemas"]![resource]!["properties"]![property]!;
            if (schema["$ref"] is { } reference)
            {
                schema = document["components"]!["schemas"]![
                    reference.GetValue<string>().Split('/').Last()
                ]!;
            }
            (schema["nullable"]?.GetValue<bool>() ?? false).Should().BeFalse();
        }
        foreach (var name in new[] { "VenueResource", "EraResource", "SongResource" })
        {
            var definition = document["components"]!["schemas"]![name]!;
            (definition["nullable"]?.GetValue<bool>() ?? false).Should().BeFalse();
        }
    }

    [Test]
    public async Task Openapi_closed_vocabularies_admit_the_unchanged_wire_strings()
    {
        var document = await GetJson("/api-docs/v4/swagger.json");
        EnumValues(document, "TrackNormalizationResource", "state")
            .Should()
            .BeEquivalentTo("unavailable", "partial", "interpreted");
        EnumValues(document, "TrackNormalizationResource", "reason")
            .Should()
            .BeEquivalentTo("disabled", "not_interpreted", "inconsistent");
        EnumValues(document, "TrackPartResource", "state")
            .Should()
            .BeEquivalentTo("matched", "non_song", "unresolved");
        EnumValues(document, "SongResource", "kind")
            .Should()
            .BeEquivalentTo("song", "jam", "segment", "tuning", "banter", "other");
        EnumValues(document, "VenueResource", "kind").Should().BeEquivalentTo("site", "room");
        EnumValues(document, "VenueResource", "coordinate_precision")
            .Should()
            .BeEquivalentTo("venue", "city");
        EnumValues(document, "SourceResource", "flac_type")
            .Should()
            .BeEquivalentTo("NoFlac", "Flac16Bit", "Flac24Bit", "NoPlayableFlac", "Unknown");
        EnumValues(document, "TrackPartResource", "qualifiers", arrayItems: true)
            .Should()
            .BeEquivalentTo(
                "reprise",
                "partial",
                "unfinished",
                "instrumental",
                "acoustic",
                "with_guest",
                "continued",
                "tape_flip",
                "soundcheck",
                "tease",
                "intro",
                "outro",
                "jam"
            );

        foreach (var scenario in new[] { 1, 3, 4, 5, 6 })
        {
            var track = await GetJson(TrackPath(scenario));
            var normalization = track["normalization"]!;
            EnumValues(document, "TrackNormalizationResource", "state")
                .Should()
                .Contain(normalization["state"]!.GetValue<string>());
            if (normalization["reason"] is { } reason)
            {
                EnumValues(document, "TrackNormalizationResource", "reason")
                    .Should()
                    .Contain(reason.GetValue<string>());
            }
            foreach (var part in normalization["parts"]!.AsArray())
            {
                EnumValues(document, "TrackPartResource", "state")
                    .Should()
                    .Contain(part!["state"]!.GetValue<string>());
                if (part["song"] is { } song)
                {
                    EnumValues(document, "SongResource", "kind")
                        .Should()
                        .Contain(song["kind"]!.GetValue<string>());
                }
            }
        }
        var show = await GetJson(ShowPath(4));
        EnumValues(document, "VenueResource", "kind")
            .Should()
            .Contain(show["artist_venue"]!["venue"]!["kind"]!.GetValue<string>());
        EnumValues(document, "SourceResource", "flac_type")
            .Should()
            .Contain(show["sources"]![0]!["flac_type"]!.GetValue<string>());
        show["artist_venue"]!["venue"]!["coordinate_precision"].Should().BeNull();
    }

    [Test]
    public async Task Nullable_categories_remain_null_and_qualifiers_preserve_underscores()
    {
        await using var connection = await MigratedTestDatabase.OpenAsync();
        try
        {
            await ChangeNormalization(
                connection,
                """
                UPDATE norm.songs SET kind=NULL WHERE id='song_00000003';
                UPDATE norm.track_songs SET qualifiers=ARRAY['with_guest','tape_flip']
                WHERE track_uuid='00000000-0000-0000-0000-000000000044' AND part=1;
                """
            );
            var track = await GetJson(TrackPath(4));
            var normalization = track["normalization"]!;
            normalization["reason"].Should().BeNull();
            var part = normalization["parts"]![0]!;
            part["song"]!["kind"].Should().BeNull();
            var qualifiers = part["qualifiers"]!
                .AsArray()
                .Select(value => value!.GetValue<string>())
                .ToArray();
            qualifiers.Should().Equal("with_guest", "tape_flip");
            var document = await GetJson("/api-docs/v4/swagger.json");
            EnumValues(document, "TrackPartResource", "qualifiers", arrayItems: true)
                .Should()
                .Contain(qualifiers);
            var show = await GetJson(ShowPath(4));
            show["artist_venue"]!["venue"]!["coordinate_precision"].Should().BeNull();
            foreach (
                var (resource, property) in new[]
                {
                    ("TrackNormalizationResource", "reason"),
                    ("SongResource", "kind"),
                    ("VenueResource", "coordinate_precision"),
                }
            )
            {
                var schema = document["components"]!["schemas"]![resource]!["properties"]![
                    property
                ]!;
                // OpenAPI 3.0 must permit null both through its type flag and enum.
                schema["nullable"]!
                    .GetValue<bool>()
                    .Should()
                    .BeTrue($"{resource}.{property} returns null");
                schema["enum"]!.AsArray().Should().Contain(value => value == null);
            }
        }
        finally
        {
            await ChangeNormalization(
                connection,
                """
                UPDATE norm.songs SET kind='song' WHERE id='song_00000003';
                UPDATE norm.track_songs SET qualifiers='{}'::text[]
                WHERE track_uuid='00000000-0000-0000-0000-000000000044' AND part=1;
                """
            );
        }
    }

    private static string[] EnumValues(
        JsonNode document,
        string resource,
        string property,
        bool arrayItems = false
    )
    {
        var schema = document["components"]!["schemas"]![resource]!["properties"]![property]!;
        if (arrayItems)
        {
            schema = schema["items"]!;
        }
        // Nullable references can wrap the enum schema; follow the public OpenAPI graph.
        while (schema["$ref"] is not null || schema["allOf"] is not null)
        {
            schema = schema["$ref"] is { } reference
                ? document["components"]!["schemas"]![
                    reference.GetValue<string>().Split('/').Last()
                ]!
                : schema["allOf"]![0]!;
        }
        schema["type"]!.GetValue<string>().Should().Be("string");
        return schema["enum"]!
            .AsArray()
            .Where(value => value is not null)
            .Select(value => value!.GetValue<string>())
            .ToArray();
    }

    private static JsonNode ResourceMetadata(JsonNode detail)
    {
        var metadata = detail.DeepClone().AsObject();
        metadata.Remove("shows");
        metadata.Remove("tracks");
        return metadata;
    }

    private static void AssertSchemaFields(
        JsonNode document,
        string schema,
        JsonNode response,
        params string[] omitted
    )
    {
        var properties = document["components"]!["schemas"]![schema]!["properties"]!.AsObject();
        properties
            .Select(field => field.Key)
            .Should()
            .BeEquivalentTo(response.AsObject().Select(field => field.Key).Concat(omitted));
        document["components"]!["schemas"]![schema]!["required"]!
            .AsArray()
            .Select(field => field!.GetValue<string>())
            .Should()
            .BeEquivalentTo(response.AsObject().Select(field => field.Key));
    }

    [Test]
    public async Task Openapi_separates_v4_and_documents_validated_browse_choices()
    {
        var document = await GetJson("/api-docs/v4/swagger.json");
        document["components"]!["securitySchemes"]!["ClientKey"]!["name"]!
            .GetValue<string>()
            .Should()
            .Be("X-Relisten-Client-Key");
        document["security"]![0]!["ClientKey"].Should().NotBeNull();
        var paths = document["paths"]!.AsObject();
        var sort = paths["/api/v4/shows/recently-added"]!["get"]!["parameters"]!
            .AsArray()
            .Single(parameter => parameter!["name"]!.GetValue<string>() == "sort_by")!;
        sort["schema"]!["enum"]!
            .AsArray()
            .Select(value => value!.GetValue<string>())
            .Should()
            .Equal("created_at", "updated_at");
        paths["/api/v4/shows/recently-added"]!["get"]!["responses"]!["422"]!["content"]!
            .AsObject()
            .Select(entry => entry.Key)
            .Should()
            .Equal("application/problem+json");
        var legacy = await GetJson("/api-docs/v3/swagger.json");
        legacy["security"].Should().BeNull();
        legacy["paths"]!
            .AsObject()
            .Select(entry => entry.Key)
            .Should()
            .NotContain(path => path.StartsWith("/api/v4/"));
    }

    private async Task<JsonNode> GetJson(string path)
    {
        using var response = await http.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!;
    }

    private async Task<HttpResponseMessage> Conditional(string path, string etag, bool gzip = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        if (gzip)
        {
            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        }
        return await http.SendAsync(request);
    }

    private static async Task ChangeNormalization(Npgsql.NpgsqlConnection connection, string sql)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        await connection.ExecuteAsync(
            """
            SELECT pg_advisory_xact_lock(hashtext('norm-venues'));
            SET LOCAL norm.author_type='importer';
            SET LOCAL norm.author_ref='v4-review';
            SET LOCAL norm.run_uuid='00000000-0000-0000-0000-000000000099';
            """,
            transaction: transaction
        );
        await connection.ExecuteAsync(sql, transaction: transaction);
        await connection.ExecuteAsync(
            "SELECT norm.refresh_artist_venues()",
            transaction: transaction
        );
        await V4CatalogFixture.RefreshSongCounts(connection, transaction);
        await transaction.CommitAsync();
    }

    private static string ShowId(int scenario) =>
        UuidTypeId.Format("show", Guid.Parse($"00000000-0000-0000-0000-{scenario:000000000000}"));

    private static string TrackId(int scenario) =>
        UuidTypeId.Format(
            "track",
            Guid.Parse($"00000000-0000-0000-0000-{40 + scenario:000000000000}")
        );

    private static string ShowPath(int scenario) => "/api/v4/shows/" + ShowId(scenario);

    private static string TrackPath(int scenario) => "/api/v4/source-tracks/" + TrackId(scenario);
}
