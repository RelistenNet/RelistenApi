using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using OpenIddict.Server;

namespace RelistenUserServiceTests;

public sealed partial class TestMcpHttp
{
    [Test]
    public async Task MobileRetryRequiresTheOriginalScopesAndStopsWorkingAtLogout()
    {
        await StartApp();
        const string scopes =
            "openid profile offline_access user.read library.read library.write account.manage";
        var fields = AuthorizeFields(Native, NativeRedirect, scopes);
        var cookie = await SignIn(fields);
        using var code = await Authorize(fields, cookie);
        var original = await Exchange(Native, NativeRedirect, ReadCode(code));

        Task<HttpResponseMessage> Rotate(string scope) =>
            SendForm(
                AuthOrigin + "/connect/token",
                new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = Native,
                    ["refresh_token"] = original.Refresh,
                    ["scope"] = scope,
                }
            );

        using var first = await Rotate(scopes);
        var rotated = await ReadTokens(first);
        using var changed = await Rotate(ReadScopes);
        (await OAuthError(changed)).Should().Be("invalid_grant");
        using var recovered = await Rotate(scopes);
        (await ReadTokens(recovered)).Should().Be(rotated);

        using var logout = await Send(
            new(HttpMethod.Post, AccountsOrigin + "/v1/logout")
            {
                Headers = { Authorization = new("Bearer", rotated.Access) },
            }
        );
        logout.StatusCode.Should().Be(System.Net.HttpStatusCode.NoContent);
        using var replay = await Rotate(scopes);
        (await OAuthError(replay)).Should().Be("invalid_grant");
    }

    [Test]
    public async Task ExistingProtectedTokenRefreshesPastItsOriginalExpiryAndSlidesBeyondAYear()
    {
        var clock = new OAuthClock();
        await StartApp(issuanceClock: clock);
        var server = app
            .Services.GetRequiredService<IOptionsMonitor<OpenIddictServerOptions>>()
            .CurrentValue;
        var lifetime = server.RefreshTokenLifetime;
        server.RefreshTokenLifetime = TimeSpan.FromDays(180);
        var original = await ConnectChatGpt("google-alice");
        server.RefreshTokenLifetime = lifetime;

        // Preserve the old encrypted payload and change only its database deadline,
        // as the migration does. The schema upgrade itself is tested separately.
        await using var db = database.CreateContext();
        var extended = await db.Database.ExecuteSqlRawAsync(
            """
            UPDATE identity.openiddict_tokens SET expiration_date = creation_date + interval '365 days'
            WHERE type LIKE '%:refresh_token' AND status = 'valid'
              AND expiration_date BETWEEN now() + interval '179 days' AND now() + interval '181 days'
            """
        );
        extended.Should().Be(1, "the original token must have the legacy 180-day deadline");

        clock.Offset = TimeSpan.FromDays(200);
        using var first = await Refresh(original.Refresh);
        var rotated = await ReadTokens(first);
        clock.Offset = TimeSpan.FromDays(400);
        using var second = await Refresh(rotated.Refresh);
        var current = await ReadTokens(second);
        clock.Offset = TimeSpan.FromDays(766);
        using var expired = await Refresh(current.Refresh);
        (await OAuthError(expired)).Should().Be("invalid_grant");
    }

    [Test]
    public async Task FailedReceiptWriteLeavesOriginalTokenUsable()
    {
        await StartApp();
        var original = await ConnectChatGpt("google-alice");
        await using var db = database.CreateContext();
        await db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE identity.refresh_retries ADD CONSTRAINT simulate_failure CHECK (false) NOT VALID"
        );
        try
        {
            using var failed = await Refresh(original.Refresh);
            failed.StatusCode.Should().Be(System.Net.HttpStatusCode.InternalServerError);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE identity.refresh_retries DROP CONSTRAINT simulate_failure"
            );
        }

        using var retry = await Refresh(original.Refresh);
        (await ReadTokens(retry)).Refresh.Should().NotBe(original.Refresh);
    }

    [Test]
    public async Task ConcurrentRefreshReturnsOneUsablePairAndCannotFollowLaterRotations()
    {
        await StartApp();
        var original = await ConnectChatGpt("google-alice");
        var responses = await Task.WhenAll(Refresh(original.Refresh), Refresh(original.Refresh));
        using var first = responses[0];
        using var second = responses[1];
        var rotated = await ReadTokens(first);
        var duplicate = await ReadTokens(second);
        duplicate.Should().Be(rotated);
        rotated.Refresh.Should().NotBe(original.Refresh);
        (await Json(first)).GetProperty("expires_in").GetInt32().Should().BeInRange(3598, 3600);

        using var next = await Refresh(rotated.Refresh);
        var latest = await ReadTokens(next);
        using var stale = await Refresh(original.Refresh);
        (await OAuthError(stale)).Should().Be("invalid_grant");
        (await Call("whoami", new { }, latest.Access))
            .GetProperty("structuredContent")
            .GetProperty("id")
            .GetString()
            .Should()
            .NotBeNullOrEmpty();
    }

    [Test]
    public async Task ReplayOutsideRetryWindowRevokesAccessAndReplacement()
    {
        var clock = new OAuthClock();
        await StartApp(issuanceClock: clock);
        var original = await ConnectChatGpt("google-alice");
        using var response = await Refresh(original.Refresh);
        var rotated = await ReadTokens(response);

        clock.Offset = TimeSpan.FromSeconds(30);
        using var recovered = await Refresh(original.Refresh);
        (await ReadTokens(recovered)).Should().Be(rotated);
        (await Json(recovered)).GetProperty("expires_in").GetInt32().Should().BeInRange(3565, 3570);

        clock.Offset = TimeSpan.FromMinutes(2);
        using var replay = await Refresh(original.Refresh);
        (await OAuthError(replay)).Should().Be("invalid_grant");
        ChallengeFrom(await Call("whoami", new { }, rotated.Access))
            .Should()
            .Contain("invalid_token");
        using var replacement = await Refresh(rotated.Refresh);
        (await OAuthError(replacement)).Should().Be("invalid_grant");
        await using var db = database.CreateContext();
        (await db.NativeSessions.AnyAsync(s => s.RevocationReason == "refresh_replay"))
            .Should()
            .BeTrue();
    }
}
