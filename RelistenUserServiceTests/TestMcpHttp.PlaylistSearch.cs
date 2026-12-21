using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Relisten;
using Relisten.Accounts.Contracts.Identifiers;
using Relisten.Identifiers;
using Relisten.Search;
using RelistenIngestionWorker.PlaylistSearch;
using RelistenUserService.Authentication;
using RelistenUserService.Authentication.Sessions;
using RelistenUserService.Configuration;
using RelistenUserService.Playlists.Entities;
using RelistenUserService.Search;

namespace RelistenUserServiceTests;

public sealed partial class TestMcpHttp
{
    [Test]
    public async Task MergedSearchKeepsTheCatalogsCollectionSlug()
    {
        var catalog = CatalogAnswer();
        var page = catalog.Page with
        {
            Collections =
            [
                new(
                    "collection_4xgfanmczb8wctc4erxcqs8p0m",
                    "jerry-garcia-family",
                    "Jerry Garcia",
                    3,
                    2
                ),
            ],
        };
        await StartApp(
            catalogResponse: _ => catalog with { Page = page },
            playlistSearch: new PlaylistSearchStub(HttpStatusCode.OK)
        );

        var result = await SearchHttp("Jerry Garcia", "all");
        var collection = result.GetProperty("collections").EnumerateArray().Single();
        collection.GetProperty("slug").GetString().Should().Be("jerry-garcia-family");
    }

    [Test]
    public async Task BrowserSearchReturnsOnlyTheSignedInOwnersPrivatePlaylist()
    {
        var index = new PlaylistSearchStub(HttpStatusCode.OK);
        await StartApp(playlistSearch: index);
        var owner = await database.CreateUserAsync("browsersearchowner");
        var other = await database.CreateUserAsync("browsersearchother");
        var ownPlaylist = SeedNamedPlaylist(owner);
        var otherPlaylist = SeedNamedPlaylist(other);
        await using var db = database.CreateContext();
        db.Playlists.AddRange(ownPlaylist, otherPlaylist);
        await db.SaveChangesAsync();
        var history = await db.HistoryGenerations.Select(row => row.Value).SingleAsync();
        index.Hits =
        [
            .. new[] { ownPlaylist, otherPlaylist }.Select(playlist => new
            {
                document = new
                {
                    id = playlist.Id.Value,
                    history_generation = history,
                    revision = playlist.Revision,
                    published = false,
                },
            }),
        ];

        var origin = AuthenticationConstants.CanonicalWebOrigin;
        var cookie = await IssueSearchWebCookie(owner, origin);
        var path = "/v1/search?scope=playlists&q=" + Uri.EscapeDataString(ownPlaylist.Name);

        using var signedIn = await BrowserSearch(origin, cookie);
        signedIn.StatusCode.Should().Be(HttpStatusCode.OK);
        signedIn.Headers.CacheControl!.NoStore.Should().BeTrue();
        PlaylistIds(await Json(signedIn)).Should().Equal(ownPlaylist.Id.Value);

        using var anonymous = await BrowserSearch(origin);
        anonymous.StatusCode.Should().Be(HttpStatusCode.OK);
        PlaylistIds(await Json(anonymous)).Should().BeEmpty();

        using var wrongHost = await BrowserSearch(AccountsOrigin, cookie);
        wrongHost.StatusCode.Should().Be(HttpStatusCode.OK);
        PlaylistIds(await Json(wrongHost)).Should().BeEmpty();

        Task<HttpResponseMessage> BrowserSearch(string host, string? cookie = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, host + path);
            if (cookie is not null)
            {
                request.Headers.Add(
                    "Cookie",
                    $"{AuthenticationConstants.WebSessionCookie}={cookie}"
                );
            }
            return Send(request);
        }
    }

    [Test]
    public async Task SlowBrowserSessionLookupLeavesCatalogSearchAvailable()
    {
        await StartApp(
            catalogResponse: _ => CatalogAnswer(),
            playlistSearch: new PlaylistSearchStub(HttpStatusCode.OK)
        );
        var owner = await database.CreateUserAsync("slowbrowsersearch");
        var origin = AuthenticationConstants.CanonicalWebOrigin;
        var cookie = await IssueSearchWebCookie(owner, origin);
        using var request = new HttpRequestMessage(HttpMethod.Get, origin + "/v1/search?q=phish");
        request.Headers.Add("Cookie", $"{AuthenticationConstants.WebSessionCookie}={cookie}");

        // Hold the lookup past the search budget without waiting for the database command timeout.
        await using var db = database.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync(
            "LOCK TABLE identity.sessions IN ACCESS EXCLUSIVE MODE"
        );
        using var response = await Send(request).WaitAsync(TimeSpan.FromSeconds(8));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var availability = (await Json(response)).GetProperty("availability");
        availability.GetProperty("catalog").GetString().Should().Be("full");
        availability.GetProperty("playlists").GetString().Should().Be("unavailable");
    }

    private async Task<string> IssueSearchWebCookie(UserId owner, string origin)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<IdentitySessionLifecycle>();
        var runtime = scope.ServiceProvider.GetRequiredService<AccountsRuntimeConfiguration>();
        var parent = await sessions.CreateAuthSsoAsync(owner, CancellationToken.None);
        var session = await sessions.CreateWebAsync(
            owner,
            parent.SessionId,
            origin,
            runtime.BrowserOrigins.RegistrationId(origin)!,
            CancellationToken.None
        );
        return session.CookieValue;
    }

    [Test]
    public async Task SeededPlaylistSearchEvalThroughHttpAndMcp()
    {
        if (Environment.GetEnvironmentVariable("RELISTEN_LOCAL_INGESTION_TESTS") != "1")
        {
            Assert.Ignore("Requires local catalog restore and Typesense.");
        }

        var alias = "test_merged_playlists_" + Guid.NewGuid().ToString("N");
        var primary = DbService.ConnStr;
        var replica = DbService.ReadOnlyConnStr;
        using var typesenseHttp = new HttpClient();
        TypesenseClient.Configure(typesenseHttp, "http://127.0.0.1:18108", "local_dev_typesense");
        var typesense = new TypesenseClient(typesenseHttp);
        try
        {
            var catalogDb = new DbService(
                "postgresql://relisten:local_dev_password@127.0.0.1:15432/relisten_db",
                null,
                null,
                new HostingEnvironment { EnvironmentName = Environments.Production },
                NullLogger<DbService>.Instance
            );
            var track = await GratefulDeadTrack(catalogDb);
            var catalogAvailable = true;
            await StartApp(
                playlistAlias: alias,
                catalogResponse: _ =>
                    catalogAvailable
                        ? CatalogAnswer(
                            new ArtistSearchResult(
                                FixtureResource(
                                    new { id = track.Artist.ToString(), name = "Grateful Dead" }
                                )
                            )
                            {
                                Key = $"artist:{track.Artist}",
                            }
                        )
                        : CatalogUnavailable()
            );
            var fields = AuthorizeFields(Native, NativeRedirect, ReadScopes);
            var cookie = await SignIn(fields);
            using var authorize = await Authorize(fields, cookie);
            var native = await Exchange(Native, NativeRedirect, ReadCode(authorize));
            using var profile = await Get(AccountsOrigin + "/v1/me", native.Access);
            var owner = UserId.Parse((await Json(profile)).GetProperty("user_id").GetString()!);
            var mcp = await ConnectChatGpt("google-alice");

            var fixture = await SeedSearchPlaylists(owner, track.Track);
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?> { ["Search:PlaylistAlias"] = alias }
                )
                .Build();
            var index = new PlaylistSearchIndex(
                new(database.ConnectionString, catalogDb),
                typesense,
                config
            );
            await index.Rebuild(CancellationToken.None);

            await AssertPublicPlaylistSearch(fixture, track.Artist);
            catalogAvailable = false;
            var partial = await SearchHttp("Dead Mondays", "all");
            partial
                .GetProperty("availability")
                .GetProperty("catalog")
                .GetString()
                .Should()
                .Be("unavailable");
            RankedIds(partial).Should().Equal(fixture.Mondays.Value);
            catalogAvailable = true;
            await AssertPrivatePlaylistSearch(fixture.Private, native.Access, mcp.Access);
            await AssertStalePlaylistSearch(fixture, owner);
            await AssertPaginationSurvivesAStaleHit(index, owner);
            await AssertReplacedHistoryRejectsIndexedMatches(fixture.Mondays);
        }
        finally
        {
            DbService.ConnStr = primary;
            DbService.ReadOnlyConnStr = replica;
            await typesense.DeleteAlias(alias, CancellationToken.None);
            foreach (
                var name in (await typesense.ReadCollectionNames(CancellationToken.None)).Where(
                    name => name.StartsWith(alias + "_", StringComparison.Ordinal)
                )
            )
            {
                await typesense.DeleteCollection(name, CancellationToken.None);
            }
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task MergedSearchReturnsTheAvailableHalf(bool catalogAvailable)
    {
        await StartApp(
            catalogResponse: _ => catalogAvailable ? CatalogAnswer() : CatalogUnavailable(),
            playlistSearch: new PlaylistSearchStub(
                catalogAvailable ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK
            )
        );
        var response = await SearchHttp("a playlist", "all", requestId: "roundtrip");
        response
            .GetProperty("availability")
            .GetProperty("catalog")
            .GetString()
            .Should()
            .Be(catalogAvailable ? "full" : "unavailable");
        response
            .GetProperty("availability")
            .GetProperty("playlists")
            .GetString()
            .Should()
            .Be(catalogAvailable ? "unavailable" : "full");
        response.GetProperty("request_id").GetString().Should().Be("roundtrip");
    }

    [Test]
    public async Task UnavailableCatalogCannotValidateASelectedPlaylistReading()
    {
        await StartApp(
            catalogResponse: _ => CatalogUnavailable(),
            playlistSearch: new PlaylistSearchStub(HttpStatusCode.OK)
        );
        var response = await SearchHttp(
            "a playlist",
            "all",
            reading: $"artist:{new ArtistId(Guid.NewGuid())}"
        );
        response
            .GetProperty("availability")
            .GetProperty("playlists")
            .GetString()
            .Should()
            .Be("unavailable");
    }

    [TestCase(null, 19770508, false)]
    [TestCase("place:cornell", null, true)]
    public async Task CatalogEventConstraintsExcludeMatchingPlaylists(
        string? reading,
        int? date,
        bool place
    )
    {
        var constraints = new SearchConstraints(null, null, false);
        var playlistIndex = new PlaylistSearchStub(HttpStatusCode.OK);
        await StartApp(
            catalogResponse: _ => CatalogAnswer() with { Constraints = constraints },
            playlistSearch: playlistIndex
        );
        var playlist = await SeedCatalogMergePlaylist(playlistIndex);
        PlaylistIds(await SearchHttp("Scarlet", "all")).Should().Contain(playlist.Id.Value);

        constraints = new(null, date, place);
        var result = await SearchHttp("Scarlet", "all", reading: reading);
        PlaylistIds(result).Should().BeEmpty();
        result
            .GetProperty("availability")
            .GetProperty("playlists")
            .GetString()
            .Should()
            .Be("not_requested");
    }

    [Test]
    public async Task AnOrdinaryPlaylistAppearsAfterThePerformanceAndBeforeTheReview()
    {
        var performance = new PerformanceSearchResult(
            FixtureResource(new { }),
            FixtureResource(new { }),
            null,
            FixtureResource(new { id = "track_example", title = "Scarlet" })
        )
        {
            Key = "performance:track:track_example",
        };
        var review = new ReviewSearchResult(
            FixtureResource(new { }),
            FixtureResource(new { }),
            FixtureResource(new { }),
            FixtureResource(new { id = "source_review_example", title = "Scarlet encore" })
        )
        {
            Key = "review:source_review_example",
        };
        var catalog = CatalogAnswer(performance, review) with
        {
            Candidates =
            [
                new(performance, new(SearchIdentityPriority.None, false, 1_500, 0)),
                new(review, new(SearchIdentityPriority.None, false, 1_000, 0)),
            ],
        };
        var playlistIndex = new PlaylistSearchStub(HttpStatusCode.OK);
        await StartApp(catalogResponse: _ => catalog, playlistSearch: playlistIndex);
        var playlist = await SeedCatalogMergePlaylist(playlistIndex);

        RankedIds(await SearchHttp("Scarlet", "all"))
            .Should()
            .Equal("track_example", playlist.Id.Value, "source_review_example");
    }

    private async Task<Playlist> SeedCatalogMergePlaylist(PlaylistSearchStub index)
    {
        var curator = await database.CreateUserAsync($"catalog{Guid.NewGuid():N}"[..19]);
        await using var db = database.CreateContext();
        var playlist = SeedNamedPlaylist(curator, publish: true);
        playlist.Name = "Scarlet favorites";
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();
        var history = await db.HistoryGenerations.Select(row => row.Value).SingleAsync();
        index.Hits =
        [
            new
            {
                document = new
                {
                    id = playlist.Id.Value,
                    history_generation = history,
                    revision = playlist.Revision,
                    published = true,
                },
            },
        ];
        return playlist;
    }

    [Test]
    public async Task AllSearchLeadsWithAnExactLibraryTitleEvenWithoutAnIndexHit()
    {
        var catalogReplyBroken = false;
        await StartApp(
            catalogResponse: _ =>
                catalogReplyBroken
                    ? "{malformed"
                    : CatalogAnswer(
                        new PerformanceSearchResult(
                            FixtureResource(new { }),
                            FixtureResource(new { }),
                            null,
                            FixtureResource(new { id = "catalog-row", title = "Light" })
                        )
                        {
                            Key = "performance:track:catalog-row",
                        },
                        new ReviewSearchResult(
                            FixtureResource(new { }),
                            FixtureResource(new { }),
                            FixtureResource(new { }),
                            FixtureResource(
                                new { id = "review-row", title = "Field Notes from My Shelf" }
                            )
                        )
                        {
                            Key = "review:review-row",
                        }
                    ),
            playlistSearch: new PlaylistSearchStub(HttpStatusCode.ServiceUnavailable)
        );
        var fields = AuthorizeFields(Native, NativeRedirect, ReadScopes);
        var cookie = await SignIn(fields);
        using var authorize = await Authorize(fields, cookie);
        var native = await Exchange(Native, NativeRedirect, ReadCode(authorize));
        using var profile = await Get(AccountsOrigin + "/v1/me", native.Access);
        var owner = UserId.Parse((await Json(profile)).GetProperty("user_id").GetString()!);
        var other = await database.CreateUserAsync("othercataloglistener");

        await using var db = database.CreateContext();
        var owned = SeedNamedPlaylist(owner);
        var followed = SeedNamedPlaylist(other, publish: true);
        db.Playlists.AddRange(owned, followed);
        db.PlaylistFollows.Add(new PlaylistFollow { UserId = owner, PlaylistId = followed.Id });
        await db.SaveChangesAsync();

        var signedIn = await SearchHttp($" {owned.Name.ToLowerInvariant()} ", "all", native.Access);
        signedIn
            .GetProperty("availability")
            .GetProperty("playlists")
            .GetString()
            .Should()
            .Be("partial");
        RankedIds(signedIn)
            .Should()
            .Equal(owned.Id.Value, followed.Id.Value, "catalog-row", "review-row");
        RankedIds(await SearchHttp(owned.Name, "all")).Should().Equal("catalog-row", "review-row");
        var queryTokenPath = QueryHelpers.AddQueryString(
            AccountsOrigin + "/v1/search",
            new Dictionary<string, string?> { ["q"] = owned.Name, ["access_token"] = native.Access }
        );
        using var queryToken = await Send(new(HttpMethod.Get, queryTokenPath));
        queryToken.StatusCode.Should().Be(HttpStatusCode.OK);
        RankedIds(await Json(queryToken)).Should().Equal("catalog-row", "review-row");
        RankedIds(await SearchHttp(owned.Name, "all", native.Access, mode: "add_tracks"))
            .Should()
            .Equal("catalog-row", "review-row");

        followed.Published = false;
        await db.SaveChangesAsync();
        RankedIds(await SearchHttp(owned.Name, "all", native.Access))
            .Should()
            .Equal(owned.Id.Value, "catalog-row", "review-row");

        catalogReplyBroken = true;
        var fallback = await SearchHttp(owned.Name, "all", native.Access);
        fallback
            .GetProperty("availability")
            .GetProperty("catalog")
            .GetString()
            .Should()
            .Be("unavailable");
        RankedIds(fallback).Should().Equal(owned.Id.Value);
    }

    private static Playlist SeedNamedPlaylist(UserId owner, bool publish = false) =>
        new()
        {
            Id = PlaylistId.New(),
            OwnerId = owner,
            Name = "Field Notes from My Shelf",
            Revision = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Published = publish,
            PublicCode = publish ? Guid.NewGuid().ToString("N") : null,
        };

    private static string?[] RankedIds(JsonElement response) =>
        response
            .GetProperty("results")
            .EnumerateArray()
            .Select(row =>
                row.GetProperty(
                        row.GetProperty("kind").GetString()! switch
                        {
                            "performance" => "preview_track",
                            var kind => kind,
                        }
                    )
                    .GetProperty("id")
                    .GetString()
            )
            .ToArray();

    [Test]
    public async Task CancellingTheRequestInterruptsPlaylistLookahead()
    {
        using var handler = new BlockingPlaylistLookahead();
        await StartApp(playlistSearch: handler);
        await using var scope = app.Services.CreateAsyncScope();
        var search = scope.ServiceProvider.GetRequiredService<MergedSearch>();
        using var cancellation = new CancellationTokenSource();

        var request = new MergedSearchRequest { Q = "a playlist", Scope = "playlists" };
        var response = search.Run(request, viewer: null, cancellation.Token);
        await handler.Lookahead.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        Func<Task> finish = () => response.WaitAsync(TimeSpan.FromSeconds(5));
        await finish.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class BlockingPlaylistLookahead : HttpMessageHandler
    {
        public TaskCompletionSource Lookahead { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            if (QueryHelpers.ParseQuery(request.RequestUri!.Query)["page"] != "1")
            {
                Lookahead.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            // Fill the first Typesense page with IDs removed from the accounts database.
            var hits = Enumerable
                .Range(0, 20)
                .Select(_ => new
                {
                    document = new
                    {
                        id = PlaylistId.New().Value,
                        history_generation = "stale",
                        revision = 1,
                    },
                });
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { hits }) };
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SearchIgnoresEmptyBoostArtistIds(bool includeBoost)
    {
        await StartApp();
        var artist = UuidTypeId.Format("artist", Guid.NewGuid());
        var path = AccountsOrigin + "/v1/search?q=synthetic&scope=artists&boost_artist_ids=";
        if (includeBoost)
        {
            path += $"&boost_artist_ids=,%20,{artist},";
        }

        using var response = await Send(new(HttpMethod.Get, path));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(response))
            .GetProperty("availability")
            .GetProperty("catalog")
            .GetString()
            .Should()
            .Be("full");
        var forwarded = catalog.LastRequest!;
        forwarded.AbsolutePath.Should().Be(CatalogSearchPath);
        var query = QueryHelpers.ParseQuery(forwarded.Query);
        query
            .GetValueOrDefault("boost_artist_ids")
            .ToArray()
            .Should()
            .Equal(includeBoost ? [artist] : []);
    }

    [TestCase("all")]
    [TestCase("artists")]
    public async Task SearchRequiresRefreshForAnInvalidBearer(string scope)
    {
        await StartApp();
        var path = AccountsOrigin + "/v1/search?q=synthetic&scope=" + scope;

        using var invalid = await Get(path, "invalid-bearer");
        invalid.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        invalid.Headers.WwwAuthenticate.Should().Contain(challenge => challenge.Scheme == "Bearer");

        using var anonymous = await Send(new(HttpMethod.Get, path));
        anonymous.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Test]
    public async Task SearchRequiresRefreshWhenTheBearerExpires()
    {
        var clock = new OAuthClock();
        await StartApp(validationClock: clock);
        var fields = AuthorizeFields(Native, NativeRedirect, ReadScopes);
        var cookie = await SignIn(fields);
        using var authorize = await Authorize(fields, cookie);
        var native = await Exchange(Native, NativeRedirect, ReadCode(authorize));
        var path = AccountsOrigin + "/v1/search?q=synthetic";

        using var valid = await Get(path, native.Access);
        valid.StatusCode.Should().Be(HttpStatusCode.OK);
        clock.Offset = TimeSpan.FromMinutes(45);
        using var stillValid = await Get(path, native.Access);
        stillValid.StatusCode.Should().Be(HttpStatusCode.OK);

        clock.Offset = TimeSpan.FromMinutes(70);

        using var expired = await Get(path, native.Access);
        expired.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task RevokedNativeSessionsRequireRefreshAcrossAccountEndpoints()
    {
        await StartApp();
        var fields = AuthorizeFields(Native, NativeRedirect, "openid offline_access user.read");
        var cookie = await SignIn(fields);
        using var authorize = await Authorize(fields, cookie);
        var native = await Exchange(Native, NativeRedirect, ReadCode(authorize));

        using var profile = await Get(AccountsOrigin + "/v1/me", native.Access);
        var identity = await Json(profile);
        var sessionId = SessionId.Parse(identity.GetProperty("native_session_id").GetString()!);
        var ownerId = await database.CreateUserAsync("publictapesowner");

        await using var db = database.CreateContext();
        var now = DateTimeOffset.UtcNow;
        var code = Guid.NewGuid().ToString("N");
        db.Playlists.Add(
            new Playlist
            {
                Id = PlaylistId.New(),
                OwnerId = ownerId,
                Name = "Public tapes",
                PublicCode = code,
                Published = true,
                Revision = 1,
                CreatedAt = now,
                UpdatedAt = now,
            }
        );
        await db.SaveChangesAsync();

        var search = AccountsOrigin + "/v1/search?q=synthetic&scope=artists";
        var library = AccountsOrigin + "/v1/library/snapshot";
        var publicPlaylist = AccountsOrigin + "/v1/public-playlists/" + code;

        using var visibleSearch = await Get(search, native.Access);
        visibleSearch.StatusCode.Should().Be(HttpStatusCode.OK);
        using var missingScope = await Get(library, native.Access);
        missingScope.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var authenticatedPublic = await Get(publicPlaylist, native.Access);
        authenticatedPublic.StatusCode.Should().Be(HttpStatusCode.OK);
        authenticatedPublic.Headers.CacheControl!.NoStore.Should().BeTrue();

        await db
            .NativeSessions.Where(row => row.Id == sessionId)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.RevokedAt, now));

        foreach (var path in new[] { search, library, publicPlaylist })
        {
            using var revoked = await Get(path, native.Access);
            revoked.StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
            revoked
                .Headers.WwwAuthenticate.Should()
                .Contain(challenge => challenge.Scheme == "Bearer");
        }

        using var anonymous = await Send(new(HttpMethod.Get, publicPlaylist));
        anonymous.StatusCode.Should().Be(HttpStatusCode.OK);
        anonymous.Headers.GetValues("CDN-Cache-Control").Should().Equal("max-age=60");
    }

    [Test]
    public async Task AnUnavailableSessionStoreDoesNotTellTheAppToRefreshItsToken()
    {
        await StartApp();
        var fields = AuthorizeFields(Native, NativeRedirect, ReadScopes);
        var cookie = await SignIn(fields);
        using var authorize = await Authorize(fields, cookie);
        var native = await Exchange(Native, NativeRedirect, ReadCode(authorize));
        var path = AccountsOrigin + "/v1/search?q=synthetic";

        await using var db = database.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync(
            "LOCK TABLE identity.native_sessions IN ACCESS EXCLUSIVE MODE"
        );

        using var blocked = await Get(path, native.Access).WaitAsync(TimeSpan.FromSeconds(10));
        blocked.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        using var anonymous = await Send(new(HttpMethod.Get, path));
        anonymous.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task AssertPublicPlaylistSearch(PlaylistSearchFixture fixture, ArtistId artist)
    {
        var byName = await SearchHttp("Dead Mondays");
        PlaylistIds(byName).Should().Contain(fixture.Mondays.Value);
        byName
            .GetProperty("availability")
            .GetProperty("catalog")
            .GetString()
            .Should()
            .Be("not_requested");

        var byArtist = await SearchHttp("grateful dead", "all");
        RankedIds(byArtist)
            .Should()
            .Equal(artist.ToString(), fixture.Mondays.Value, fixture.RoadTrip.Value);
        PlaylistIds(await SearchHttp("bertha", artist: artist.ToString()))
            .Should()
            .Equal(fixture.RoadTrip.Value);
        PlaylistIds(await SearchHttp("curatorbluejay"))
            .Should()
            .Contain(fixture.Mondays.Value, fixture.RoadTrip.Value);
        PlaylistIds(await SearchHttp("glowstick taxonomy")).Should().Equal(fixture.Mondays.Value);
        PlaylistIds(await SearchHttp("cassette almanac")).Should().Equal(fixture.Mondays.Value);
    }

    private async Task AssertPrivatePlaylistSearch(PlaylistId id, string native, string mcp)
    {
        const string query = "Afterhours Notebook";
        PlaylistIds(await SearchHttp(query)).Should().BeEmpty();
        PlaylistIds(await SearchHttp(query, token: native)).Should().Equal(id.Value);
        RankedIds(await SearchHttp(query, "all", native)).First().Should().Be(id.Value);
        var guest = await ConnectChatGpt("google-shared");
        (await Call("find", new { text = query }, guest.Access))
            .GetProperty("structuredContent")
            .GetProperty("playlists")
            .GetArrayLength()
            .Should()
            .Be(0);
        var match = (await Call("find", new { text = query }, mcp))
            .GetProperty("structuredContent")
            .GetProperty("playlists")
            .EnumerateArray()
            .Should()
            .ContainSingle()
            .Subject;
        match.GetProperty("id").GetString().Should().Be(id.Value);
        match
            .GetProperty("untrusted_listener_text")
            .GetProperty("name")
            .GetString()
            .Should()
            .Be(query);
    }

    private async Task AssertStalePlaylistSearch(PlaylistSearchFixture fixture, UserId owner)
    {
        await using var db = database.CreateContext();
        var road = await db.Playlists.SingleAsync(row => row.Id == fixture.RoadTrip);
        var note = await db.PlaylistEntries.SingleAsync(row => row.PlaylistId == fixture.Mondays);
        var curator = await db.Users.SingleAsync(row => row.Id == owner);
        var monday = await db.Playlists.SingleAsync(row => row.Id == fixture.Mondays);

        road.Published = false;
        await db.SaveChangesAsync();
        PlaylistIds(await SearchHttp("Road Trip Reels")).Should().BeEmpty();

        road.Published = true;
        road.TakenDown = true;
        await db.SaveChangesAsync();
        PlaylistIds(await SearchHttp("Road Trip Reels")).Should().BeEmpty();

        road.TakenDown = false;
        road.Archived = true;
        await db.SaveChangesAsync();
        PlaylistIds(await SearchHttp("Road Trip Reels")).Should().BeEmpty();

        road.Archived = false;
        note.Description = "Replacement text";
        monday.Revision++;
        await db.SaveChangesAsync();
        PlaylistIds(await SearchHttp("glowstick taxonomy")).Should().BeEmpty();

        // The road-trip playlist still has its indexed revision and visibility.
        curator.Username = "curatornewhandle";
        curator.UsernameVersion++;
        await db.SaveChangesAsync();
        var oldHandle = await SearchHttp("curatorbluejay");
        var card = oldHandle
            .GetProperty("results")
            .EnumerateArray()
            .Should()
            .ContainSingle()
            .Subject;
        card.GetProperty("playlist")
            .GetProperty("id")
            .GetString()
            .Should()
            .Be(fixture.RoadTrip.Value);
        card.GetProperty("playlist")
            .GetProperty("curator")
            .GetString()
            .Should()
            .Be("curatornewhandle");
        PlaylistIds(await SearchHttp("Road Trip Reels")).Should().Contain(fixture.RoadTrip.Value);
    }

    private async Task AssertPaginationSurvivesAStaleHit(PlaylistSearchIndex index, UserId owner)
    {
        await using var db = database.CreateContext();
        var now = DateTimeOffset.UtcNow;
        db.Playlists.AddRange(
            Enumerable
                .Range(1, 21)
                .Select(number => new Playlist
                {
                    Id = PlaylistId.New(),
                    OwnerId = owner,
                    Name = $"Pagination needle {number}",
                    Published = true,
                    PublicCode = Guid.NewGuid().ToString("N"),
                    Revision = 1,
                    CreatedAt = now,
                    UpdatedAt = now.AddSeconds(number),
                })
        );
        await db.SaveChangesAsync();
        await index.Rebuild(CancellationToken.None);

        var fullPage = await SearchHttp("pagination needle");
        var ids = PlaylistIds(fullPage);
        ids.Should().HaveCount(20);
        var stale = PlaylistId.Parse(ids[0]!);
        (await db.Playlists.SingleAsync(row => row.Id == stale)).Published = false;
        await db.SaveChangesAsync();

        var shortPage = await SearchHttp("pagination needle");
        PlaylistIds(shortPage).Should().HaveCount(19).And.NotContain(stale.Value);
        var nextPage = shortPage.GetProperty("next_page").GetInt32();
        PlaylistIds(await SearchHttp("pagination needle", page: nextPage)).Should().ContainSingle();
    }

    private async Task AssertReplacedHistoryRejectsIndexedMatches(PlaylistId id)
    {
        PlaylistIds(await SearchHttp("Dead Mondays")).Should().Equal(id.Value);
        await using var db = database.CreateContext();
        var generation = Guid.CreateVersion7().ToString();
        await db.HistoryGenerations.ExecuteUpdateAsync(update =>
            update.SetProperty(row => row.Value, generation)
        );
        PlaylistIds(await SearchHttp("Dead Mondays")).Should().BeEmpty();
    }

    private async Task<JsonElement> SearchHttp(
        string query,
        string scope = "playlists",
        string? token = null,
        string? artist = null,
        string? requestId = null,
        int page = 1,
        string mode = "explore",
        string? reading = null
    )
    {
        var path = QueryHelpers.AddQueryString(
            AccountsOrigin + "/v1/search",
            new Dictionary<string, string?>
            {
                ["q"] = query,
                ["scope"] = scope,
                ["mode"] = mode,
                ["typing"] = "true",
                ["artist_id"] = artist,
                ["request_id"] = requestId,
                ["reading_id"] = reading,
                ["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }
        );
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        using var response = await Send(request);
        response
            .StatusCode.Should()
            .Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        return await Json(response);
    }

    private static string?[] PlaylistIds(JsonElement response) =>
        response
            .GetProperty("results")
            .EnumerateArray()
            .Select(row =>
                row.GetProperty(
                        row.GetProperty("kind").GetString()! switch
                        {
                            "performance" => "preview_track",
                            var kind => kind,
                        }
                    )
                    .GetProperty("id")
                    .GetString()
            )
            .ToArray();

    private static async Task<(ArtistId Artist, TrackId Track)> GratefulDeadTrack(DbService catalog)
    {
        await using var db = catalog.CreateConnection(longTimeout: false, readOnly: false);
        var item = await db.QuerySingleOrDefaultAsync<(Guid Artist, Guid Track)>(
            """
            SELECT a.uuid, t.uuid FROM artists a JOIN source_tracks t ON t.artist_id = a.id
            WHERE a.slug = 'grateful-dead' AND lower(t.title) = 'bertha' AND NOT t.is_orphaned
            ORDER BY t.id LIMIT 1
            """
        );
        if (item == default)
        {
            Assert.Ignore("The local catalog restore must contain a Grateful Dead Bertha.");
        }
        return (new ArtistId(item.Artist), new TrackId(item.Track));
    }

    private async Task<PlaylistSearchFixture> SeedSearchPlaylists(UserId owner, TrackId track)
    {
        await using var db = database.CreateContext();
        var user = await db.Users.SingleAsync(row => row.Id == owner);
        user.Username = "curatorbluejay";
        user.UsernameVersion++;
        var now = DateTimeOffset.UtcNow;
        Playlist Playlist(string name, bool published) =>
            new()
            {
                Id = PlaylistId.New(),
                OwnerId = owner,
                Name = name,
                Revision = 1,
                CreatedAt = now,
                UpdatedAt = now,
                Published = published,
                PublicCode = published ? Guid.NewGuid().ToString("N") : null,
            };
        var mondays = Playlist("Grateful Dead Mondays", true);
        var road = Playlist("Road Trip Reels", true);
        var hidden = Playlist("Afterhours Notebook", false);
        db.Playlists.AddRange(mondays, road, hidden);
        var guide = new PlaylistSegment
        {
            Id = PlaylistSegmentId.New(),
            PlaylistId = mondays.Id,
            Rank = "a",
            Description = "cassette almanac",
        };
        var music = new PlaylistSegment
        {
            Id = PlaylistSegmentId.New(),
            PlaylistId = road.Id,
            Rank = "a",
        };
        db.PlaylistSegments.AddRange(guide, music);
        db.PlaylistEntries.AddRange(
            new PlaylistEntry
            {
                Id = PlaylistEntryId.New(),
                PlaylistId = mondays.Id,
                SegmentId = guide.Id,
                Rank = "a",
                Description = "glowstick taxonomy",
            },
            new PlaylistEntry
            {
                Id = PlaylistEntryId.New(),
                PlaylistId = road.Id,
                SegmentId = music.Id,
                Rank = "a",
                TrackId = track.ToString(),
            }
        );
        await db.SaveChangesAsync();
        return new(mondays.Id, road.Id, hidden.Id);
    }

    private sealed record PlaylistSearchFixture(
        PlaylistId Mondays,
        PlaylistId RoadTrip,
        PlaylistId Private
    );

    private sealed class PlaylistSearchStub(HttpStatusCode status) : HttpMessageHandler
    {
        public object[] Hits { get; set; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                new HttpResponseMessage(status)
                {
                    Content = JsonContent.Create(new { hits = Hits }),
                }
            );
    }
}
