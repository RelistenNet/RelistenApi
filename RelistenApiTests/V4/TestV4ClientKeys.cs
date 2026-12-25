using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Relisten;
using Relisten.Controllers.V4;
using Relisten.Identifiers;

namespace RelistenApiTests.V4;

public sealed partial class TestV4CatalogHttp
{
    private const string ClientHeader = "X-Relisten-Client-Key";

    [Test]
    public async Task Client_key_grace_only_covers_missing_headers_from_exact_builds_until_expiry()
    {
        var policy = app.Services.GetRequiredService<IOptions<ClientKeyOptions>>().Value;
        const string agent = "TestFlight/19";
        using var client = new HttpClient { BaseAddress = http.BaseAddress };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(agent);
        client.DefaultRequestHeaders.Add("Origin", "https://app.example");
        var path = ShowPath(4);
        try
        {
            policy.Enforce = true;
            policy.LegacyUserAgents = [agent];
            policy.LegacyUntilUtc = DateTimeOffset.UtcNow.AddHours(1);
            (await client.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await http.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            client.DefaultRequestHeaders.Add(ClientHeader, "bad");
            using var denied = await client.GetAsync(path);
            denied.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            denied.Headers.CacheControl!.NoStore.Should().BeTrue();
            denied.Headers.GetValues("Access-Control-Allow-Origin").Should().Contain("*");
            denied.Headers.WwwAuthenticate.Single().Scheme.Should().Be("ApiKey");
            denied.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
            var problem = JsonNode.Parse(await denied.Content.ReadAsStringAsync())!;
            problem["code"]!.GetValue<string>().Should().Be("invalid_client_key");
            problem["detail"]!.GetValue<string>().Should().Contain("team@relisten.net");
            client.DefaultRequestHeaders.Remove(ClientHeader);
            policy.LegacyUntilUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
            (await client.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await http.GetAsync("/api/v4/graphql/schema.graphql"))
                .StatusCode.Should()
                .Be(HttpStatusCode.Unauthorized);
            (await http.PostAsync(McpArtistPath("/shows/search"), null))
                .StatusCode.Should()
                .Be(HttpStatusCode.Unauthorized);
            (await http.GetAsync("/api-docs/v4/swagger.json"))
                .StatusCode.Should()
                .Be(HttpStatusCode.OK);
        }
        finally
        {
            policy.Enforce = false;
            policy.LegacyUserAgents = [];
            policy.LegacyUntilUtc = null;
        }
    }

    [Test]
    public async Task Client_keys_rotate_across_complete_snapshots_and_survive_a_refresh_outage()
    {
        var owner = UuidTypeId.Format("integration", Guid.CreateVersion7());
        var original = UuidTypeId.Format("api_key", Guid.CreateVersion7());
        var next = UuidTypeId.Format("api_key", Guid.CreateVersion7());
        var foreign = UuidTypeId.Format("api_key", Guid.CreateVersion7());
        var registry = app.Services.GetRequiredService<ClientKeyRegistry>();
        var policy = app.Services.GetRequiredService<IOptions<ClientKeyOptions>>().Value;
        await using var db = await MigratedTestDatabase.OpenAsync();
        await db.ExecuteAsync(
            """
            INSERT INTO api_access.integrations(integration_id, name, kind, contacts)
            VALUES (@owner, 'Example', 'independent', '{"primary":"owner@example.org"}');
            INSERT INTO api_access.keys(key_id, integration_id, label, environment, fingerprint)
            SELECT k, @owner, 'Test', CASE WHEN k = @foreign THEN 'other' ELSE 'test' END,
                   left(encode(sha256(convert_to(k, 'UTF8')), 'hex'), 16)
            FROM unnest(ARRAY[@original, @next, @foreign]) k
            """,
            new
            {
                owner,
                original,
                next,
                foreign,
            }
        );

        async Task<HttpResponseMessage> Read(params string[] keys)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ShowPath(4));
            request.Headers.Add(ClientHeader, keys);
            return await http.SendAsync(request);
        }

        var primary = DbService.ConnStr;
        try
        {
            DbService.ConnStr = UnavailableDatabase;
            await registry.RefreshAsync(default);
            DbService.ConnStr = primary;
            (await http.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await Read(original)).StatusCode.Should().Be(HttpStatusCode.OK);

            policy.Enforce = true;
            (await http.GetAsync("/health/ready"))
                .StatusCode.Should()
                .Be(HttpStatusCode.ServiceUnavailable);
            (await Read("bad")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            using var unavailable = await Read(original);
            unavailable.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            unavailable.Headers.CacheControl!.NoStore.Should().BeTrue();

            await registry.RefreshAsync(default);
            (await http.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
            using var first = await Read(original);
            first.StatusCode.Should().Be(HttpStatusCode.OK);
            first.Headers.Vary.Should().NotContain(ClientHeader);
            first.Headers.ETag.Should().NotBeNull();
            (await Read(next)).Headers.ETag.Should().Be(first.Headers.ETag);
            (await Read(foreign)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await Read(next, next)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            await db.ExecuteAsync(
                "UPDATE api_access.keys SET revoked_at=now() WHERE key_id=@original",
                new { original }
            );
            DbService.ConnStr = UnavailableDatabase;
            await registry.RefreshAsync(default);
            DbService.ConnStr = primary;
            (await Read(original)).StatusCode.Should().Be(HttpStatusCode.OK);
            await registry.RefreshAsync(default);
            (await Read(original)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await Read(next)).StatusCode.Should().Be(HttpStatusCode.OK);
            await db.ExecuteAsync(
                "UPDATE api_access.integrations SET disabled_at=now() WHERE integration_id=@owner",
                new { owner }
            );
            await registry.RefreshAsync(default);
            (await Read(next)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        finally
        {
            DbService.ConnStr = primary;
            policy.Enforce = false;
        }
    }
}
