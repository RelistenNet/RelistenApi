using Dapper;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NUnit.Framework;
using Relisten.Accounts.Contracts.Identifiers;

namespace RelistenUserServiceTests;

[TestFixture]
[NonParallelizable]
public sealed class TestExtendNativeSessions
{
    private readonly PostgresIntegrationDatabase database = new();

    [OneTimeSetUp]
    public Task Start() => database.StartAsync("20261205203640_AddPlaylistRanges");

    [OneTimeTearDown]
    public Task Stop() => database.StopAsync();

    [Test]
    public async Task ExtendsOnlyLiveSessionsAndTheirUnspentRefreshTokens()
    {
        var user = await database.CreateUserAsync("existinglistener");
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        foreach (var state in new[] { "active", "idle", "expired", "revoked" })
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO identity.openiddict_authorizations (id, subject, status, type)
                VALUES (@Grant, @User, 'valid', 'permanent');
                INSERT INTO identity.native_sessions
                    (id, user_id, authorization_id, client_id, security_version, authenticated_at,
                     last_used_at, absolute_expires_at, revoked_at, created_at, updated_at)
                VALUES (@Session, @User, @Grant, @State, 1, now() - interval '170 days',
                    now() - CASE WHEN @State = 'idle' THEN interval '91 days' ELSE interval '7 days' END,
                    CASE WHEN @State = 'expired' THEN now() - interval '1 day' ELSE now() + interval '10 days' END,
                    CASE WHEN @State = 'revoked' THEN now() END, now() - interval '170 days', now());
                INSERT INTO identity.openiddict_tokens (id, subject, status, type, authorization_id, expiration_date)
                SELECT id, @User, status, 'urn:ietf:params:oauth:token-type:refresh_token', @Grant, expires
                FROM (VALUES (@Current, 'valid', now() + interval '173 days'),
                             (@Spent, 'redeemed', now() + interval '173 days'),
                             (@Expired, 'valid', now() - interval '1 day')) AS tokens(id,status,expires);
                """,
                new
                {
                    Grant = Guid.CreateVersion7(),
                    User = user.ToString(),
                    Session = SessionId.New().ToString(),
                    State = state,
                    Current = Guid.CreateVersion7(),
                    Spent = Guid.CreateVersion7(),
                    Expired = Guid.CreateVersion7(),
                }
            );
        }

        await using var db = database.CreateContext();
        await db.Database.MigrateAsync();

        var live = await connection.QueryAsync<string>(
            """
            SELECT client_id FROM identity.native_sessions
            WHERE revoked_at IS NULL AND absolute_expires_at > now()
            """
        );
        live.Should().Equal("active");
        var extended = await connection.QueryAsync<string>(
            """
            SELECT client_id || '/' || t.status
            FROM identity.openiddict_tokens t JOIN identity.native_sessions s USING (authorization_id)
            WHERE t.expiration_date = s.last_used_at + interval '365 days'
              AND s.absolute_expires_at = t.expiration_date
            """
        );
        extended.Should().Equal("active/valid");
    }
}
