using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Relisten.Accounts.Contracts.Playlists;
using RelistenUserService.Playlists;

namespace RelistenUserServiceTests;

public sealed partial class TestPlaylistApi
{
    [Test]
    public async Task Admin_moderates_only_over_the_private_listener_and_rejects_stale_reviews()
    {
        const string key = "disposable-test-credential-for-moderation";
        await using var app = await StartApp(key);
        var server = app.GetTestServer();
        var playlist = (await SeedPublicPlaylists(1)).Single();
        var id = playlist.Id.Value;
        var url = $"/v1/public-playlists/{playlist.PublicCode}";
        var reporter = await NewSharingListener();
        (
            await Send(
                HttpMethod.Post,
                url + "/reports",
                new ReportPublicPlaylistRequest("Please review this"),
                actor: reporter
            )
        )
            .StatusCode.Should()
            .Be(HttpStatusCode.NoContent);
        await using var db = _database.CreateContext();
        var report = await db.PlaylistReports.SingleAsync(r => r.PlaylistId == playlist.Id);
        // This fixture has one playlist and no other owner library changes.
        async Task<string> Version() =>
            (
                await db
                    .LibraryChanges.Where(c => c.UserId == _user)
                    .MaxAsync(c => (long?)c.Revision)
                ?? 0
            ).ToString();

        async Task<int> Submit(
            string action,
            string target,
            string? version = null,
            int port = PlaylistModerationEndpoint.Port,
            string token = key
        )
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    action,
                    id = target,
                    version,
                    actor = "fixture@example.com",
                }
            );
            var result = await server.SendAsync(context =>
            {
                context.Request.Host = new HostString("accounts.relisten.net");
                context.Connection.LocalPort = port;
                context.Request.Headers["X-Forwarded-Port"] = "8083";
                context.Request.Headers.Authorization = "Bearer " + token;
                context.Request.Path = "/playlist-moderation";
                context.Request.Method = "POST";
                context.Request.ContentType = "application/json";
                context.Request.ContentLength = body.Length;
                context.Request.Body = new MemoryStream(body);
            });
            return result.Response.StatusCode;
        }

        var before = await Version();
        (await Submit("take-down", id, before, port: 8080)).Should().NotBe(200);
        (await Submit("take-down", id, before, token: "invalid")).Should().Be(403);
        (await Submit("take-down", id)).Should().Be(400);
        (await _client.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK);
        // Follower activity must not invalidate a review of unchanged content.
        using var follow = await Send(HttpMethod.Put, $"{url}/follow", actor: reporter);
        follow.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Submit("take-down", id, before)).Should().Be(200);
        (await _client.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var hidden = await Version();
        (await Submit("take-down", id, before)).Should().Be(200);
        (await Version()).Should().Be(hidden);
        (await SharingLibrary(_user)).Playlists.Single().TakenDown.Should().BeTrue();
        (await Submit("lift-takedown", id, hidden)).Should().Be(200);
        (await Submit("take-down", id, before)).Should().Be(409);
        (await _client.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK);

        await db.Entry(report).ReloadAsync();
        report.ClosedAt.Should().BeNull();
        (await Submit("close-report", report.Id.Value)).Should().Be(200);
        await db.Entry(report).ReloadAsync();
        report.ClosedAt.Should().NotBeNull();
        (await SharingLibrary(_user)).Playlists.Single().TakenDown.Should().BeFalse();
    }
}
