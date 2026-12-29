using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Relisten.Import.PhishNet;
using Relisten.Ingestion;
using Relisten.Ingestion.Intake;
using Relisten.Normalization;
using Relisten.Vendor.ArchiveOrg;
using Temporalio.Exceptions;

namespace RelistenApiTests.Ingestion;

[TestFixture]
public class TestIngestionHttp
{
    [Test]
    public async Task ItemScrapeFollowsTheCursorAndRequestsNoUploader()
    {
        const string fields = "identifier,creator,date,title,venue,coverage";
        var requests = new List<(string Query, string Fields, string Cursor)>();
        using var server = new FixtureHttpServer
        {
            Respond = uri =>
            {
                var query = QueryHelpers.ParseQuery(uri.Query);
                query.TryGetValue("cursor", out var cursor);
                requests.Add(
                    (query["q"].ToString(), query["fields"].ToString(), cursor.ToString())
                );
                return requests.Count == 1
                    ? """{"total":2,"cursor":"next+/=","items":[{"identifier":"one","creator":["Jerry Garcia","David Grisman"],"date":"2000-31-01","uploader":"ignored"}]}"""
                    : """{"total":2,"items":[{"identifier":"two","creator":"Various","date":"unknown"}]}""";
            },
        };
        using var http = new HttpClient(new FixtureRedirectHandler(server.Address));

        var items = await new ArchiveItemScrapeClient(http).ListCollectionAsync(
            "taperssection",
            CancellationToken.None
        );

        requests
            .Should()
            .Equal(
                ("collection:taperssection", fields, ""),
                ("collection:taperssection", fields, "next+/=")
            );
        items.Select(item => item.Identifier).Should().Equal("one", "two");
        items[0].Creators.Should().Equal("Jerry Garcia", "David Grisman");
        items[0].Date.Should().Be(new DateOnly(2000, 1, 31));
        items[1].Creators.Should().Equal("Various");
        items[1].Date.Should().BeNull();
    }

    private sealed class ScanDatabase : INormalizationDatabase
    {
        public NpgsqlConnection CreateWriteConnection() =>
            throw new InvalidOperationException(
                "An incomplete scan must not reach the catalog or queue."
            );
    }

    [Test, Category("ArchiveIntake")]
    public async Task AShortNYCTaperListingPreservesTagsAndReviewQuestions()
    {
        var scanner = new IntakeScan(
            new ScanDatabase(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntakeScan>.Instance
        );
        using var server = new FixtureHttpServer
        {
            Respond = uri =>
                !uri.Query.Contains("NYCTaper") ? """{"total":0,"items":[]}"""
                : uri.Query.Contains("cursor=") ? """{"total":2,"items":[]}"""
                : """{"total":2,"cursor":"later","items":[{"identifier":"incomplete","creator":"Unreviewed"}]}""",
        };
        using var http = new HttpClient(new FixtureRedirectHandler(server.Address));
        var client = new ArchiveItemScrapeClient(http);
        Func<Task> scan = () => scanner.RunAsync(client, default);
        await scan.Should().ThrowAsync<InvalidDataException>();
    }

    [Test, Category("ArchiveIntake")]
    public async Task CreatorSearchFollowsPagesAndKeepsCreatorArrays()
    {
        const int count = 1001;
        var requests = new List<string>();
        using var server = new FixtureHttpServer
        {
            Respond = uri =>
            {
                var query = QueryHelpers.ParseQuery(uri.Query);
                requests.Add(query["q"].ToString());
                query.TryGetValue("page", out var page);
                var start = page == "2" ? 1000 : 0;
                var length = page == "1" ? 1000 : 1;
                return System.Text.Json.JsonSerializer.Serialize(
                    new
                    {
                        responseHeader = new { status = 0 },
                        response = new
                        {
                            numFound = count,
                            start,
                            docs = Enumerable
                                .Range(start, length)
                                .Select(i => new
                                {
                                    identifier = $"tape-{i:0000}",
                                    creator = new[] { "Jerry Garcia", "David Grisman" },
                                }),
                        },
                    }
                );
            },
        };
        using var http = new HttpClient(new FixtureRedirectHandler(server.Address));

        var docs = await new ArchiveOrgSearchClient(http).FetchByCreatorsAsync([
            "Jerry Garcia; David Grisman",
        ]);

        docs.Should().HaveCount(count).And.Contain(doc => doc.identifier == "tape-1000");
        docs[0].creator.Should().Equal("Jerry Garcia", "David Grisman");
        requests
            .Should()
            .OnlyContain(query =>
                query.Contains("\"Jerry Garcia\"") && query.Contains("\"David Grisman\"")
            );
    }

    [Test, Category("ArchiveIntake")]
    public async Task CreatorSearchReturnsTapesWhoseCreatorContainsQuotes()
    {
        using var server = new FixtureHttpServer
        {
            Respond = uri =>
                QueryHelpers
                    .ParseQuery(uri.Query)["q"]
                    .ToString()
                    .EndsWith(" AND creator:(\"Bonnie Prince Billy\")", StringComparison.Ordinal)
                    ? """{"responseHeader":{"status":0},"response":{"numFound":1,"start":0,"docs":[{"identifier":"bonnie-tape","creator":["Bonnie \"Prince\" Billy"]}]}}"""
                    : """{"error":"[BACKEND_ERROR] Invalid or no response from Elasticsearch"}""",
        };
        using var http = new HttpClient(new FixtureRedirectHandler(server.Address));

        var docs = await new ArchiveOrgSearchClient(http).FetchByCreatorsAsync([
            " Bonnie\"Prince\"\t Billy ",
            "Bonnie \"Prince\" Billy",
        ]);

        var tape = docs.Should().ContainSingle().Subject;
        tape.identifier.Should().Be("bonnie-tape");
        tape.creator.Should().Equal("Bonnie \"Prince\" Billy");
    }

    [Test, Category("ArchiveIntake")]
    public async Task CreatorSearchBatchesVariantsAndIncludesMissingCreators()
    {
        var creators = Enumerable
            .Range(0, 50)
            .Select(i => $"Variant {i:00} {new string('x', 60)}")
            .Append("")
            .ToArray();
        var queries = new List<string>();
        using var server = new FixtureHttpServer
        {
            Respond = uri =>
            {
                queries.Add(QueryHelpers.ParseQuery(uri.Query)["q"].ToString());
                return """{"responseHeader":{"status":0},"response":{"numFound":0,"start":0,"docs":[]}}""";
            },
        };
        using var http = new HttpClient(new FixtureRedirectHandler(server.Address));

        await new ArchiveOrgSearchClient(http).FetchByCreatorsAsync(creators);

        queries.Should().HaveCountGreaterThan(2);
        queries.Should().OnlyContain(query => Uri.EscapeDataString(query).Length < 2000);
        queries.Should().Contain(query => query.Contains("-creator:[* TO *]"));
        foreach (var creator in creators.Where(name => name.Length > 0))
        {
            queries.Should().ContainSingle(query => query.Contains(creator));
        }
    }

    [Test]
    public async Task ActivityCancellationAndDisposalDoNotAffectTheNextClient()
    {
        using var server = new FixtureHttpServer { Respond = uri => uri.PathAndQuery };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTemporalIngestionWorkers(new ConfigurationBuilder().Build());
        services
            .AddHttpClient(nameof(IngestionHttpClientFactory))
            .ConfigurePrimaryHttpMessageHandler(() => new FixtureRedirectHandler(server.Address));
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IngestionHttpClientFactory>();
        using var cancellation = new CancellationTokenSource();

        using (var canceledClient = factory.Create(cancellation.Token))
        {
            cancellation.Cancel();
            Func<Task> fetch = () => canceledClient.GetAsync("https://upstream.invalid/canceled");
            await fetch.Should().ThrowAsync<OperationCanceledException>();
            server.Requests.Should().Be(0);
        }

        using var nextClient = factory.Create(CancellationToken.None);
        var body = await nextClient.GetStringAsync("https://upstream.invalid/items?cursor=next");
        body.Should().Be("/items?cursor=next");
        server.Requests.Should().Be(1);
    }

    [Test]
    public async Task OneItemCanFollowARedirectAndFetchAnotherRelatedInput()
    {
        using var server = new FixtureHttpServer();
        server.Redirects["/first"] = "/canonical";
        using var http = new HttpClient(
            new IngestionHttpHandler(CancellationToken.None)
            {
                InnerHandler = new FixtureRedirectHandler(server.Address),
            }
        );
        using var first = await http.GetAsync("https://upstream.invalid/first");
        using var second = await http.GetAsync("https://upstream.invalid/reviews");
        first.IsSuccessStatusCode.Should().BeTrue();
        second.IsSuccessStatusCode.Should().BeTrue();
        server.Requests.Should().Be(3);
    }

    [TestCase(HttpStatusCode.TooManyRequests, 1)]
    [TestCase(HttpStatusCode.BadGateway, 2)]
    public async Task DeletionChecksKeepUncertainItemsWithoutRetryingTheWholeActivity(
        HttpStatusCode failure,
        int requests
    )
    {
        using var server = new FixtureHttpServer { Status = failure };
        using var http = new HttpClient(
            new IngestionHttpHandler(CancellationToken.None)
            {
                InnerHandler = new FixtureRedirectHandler(server.Address),
            }
        );
        var client = new ArchiveOrgMetadataClient(http);
        (await client.CheckAsync("unavailable")).Status.Should().Be(ArchiveOrgItemStatus.Unknown);

        server.Status = HttpStatusCode.OK;
        server.Respond = _ => """{"errcode":104}""";
        var next = await client.CheckAsync("removed");
        server.Requests.Should().Be(requests);
        next.Status.Should()
            .Be(
                failure == HttpStatusCode.TooManyRequests
                    ? ArchiveOrgItemStatus.Unknown
                    : ArchiveOrgItemStatus.Deleted
            );
    }

    [Test]
    public async Task UpstreamRetryAfterControlsTheNextTemporalAttempt()
    {
        using var server = new FixtureHttpServer
        {
            Status = HttpStatusCode.TooManyRequests,
            RetryAfter = TimeSpan.FromSeconds(30),
        };
        using var http = new HttpClient(
            new IngestionHttpHandler(CancellationToken.None)
            {
                InnerHandler = new FixtureRedirectHandler(server.Address),
            }
        );
        Func<Task> fetch = async () => await http.GetAsync("https://upstream.invalid/");
        var error = await fetch.Should().ThrowAsync<ApplicationFailureException>();
        error.Which.NextRetryDelay.Should().Be(TimeSpan.FromSeconds(30));
        server.Requests.Should().Be(1);
    }

    [Test]
    public async Task PhishNetReadsReviewsFromTheNormalObjectEnvelope()
    {
        using var server = new FixtureHttpServer
        {
            Respond = _ => """{"error":false,"data":[{"reviewid":42,"review_text":"A review"}]}""",
        };
        using var http = new HttpClient(
            new IngestionHttpHandler(CancellationToken.None)
            {
                InnerHandler = new FixtureRedirectHandler(server.Address),
            }
        );
        var reviews = await new PhishNetApiClient(http, "test-key").Reviews("2000-01-01", null);
        reviews.Should().ContainSingle().Which.reviewid.Should().Be(42);
    }

    [TestCase("{\"error\":true,\"data\":[]}")]
    [TestCase("{}")]
    public async Task PhishNetErrorsCannotBeMistakenForAnEmptyReviewList(string body)
    {
        using var server = new FixtureHttpServer { Respond = _ => body };
        using var http = new HttpClient(
            new IngestionHttpHandler(CancellationToken.None)
            {
                InnerHandler = new FixtureRedirectHandler(server.Address),
            }
        );
        Func<Task> fetch = async () =>
            await new PhishNetApiClient(http, "test-key").Reviews("2000-01-01", null);
        await fetch.Should().ThrowAsync<InvalidDataException>();
    }
}
