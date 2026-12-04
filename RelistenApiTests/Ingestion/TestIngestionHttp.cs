using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Relisten.Import.PhishNet;
using Relisten.Ingestion;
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

    [Test]
    public async Task ItemScrapeRejectsAShortListing()
    {
        using var server = new FixtureHttpServer
        {
            Respond = _ => """{"total":2,"items":[{"identifier":"only-one"}]}""",
        };
        using var http = new HttpClient(new FixtureRedirectHandler(server.Address));

        Func<Task> list = () =>
            new ArchiveItemScrapeClient(http).ListCollectionAsync(
                "aadamjacobs",
                CancellationToken.None
            );

        await list.Should().ThrowAsync<InvalidDataException>().WithMessage("*1 of 2*");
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
