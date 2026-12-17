using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace RelistenUserService.Persistence.Migrations;

[DbContext(typeof(AccountsDbContext))]
[Migration("20261217163000_ExtendNativeSessions")]
public sealed class ExtendNativeSessions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql(
            """
            ALTER TABLE identity.native_sessions ADD COLUMN revocation_reason text;

            CREATE TABLE identity.refresh_retries (
                authorization_id uuid PRIMARY KEY
                    REFERENCES identity.native_sessions(authorization_id) ON DELETE CASCADE,
                protected_response bytea NOT NULL
            );

            -- Preserve the old inactivity cutoff for sessions that already timed out.
            UPDATE identity.native_sessions
            SET absolute_expires_at = last_used_at + interval '90 days'
            WHERE revoked_at IS NULL AND absolute_expires_at > now()
              AND last_used_at <= now() - interval '90 days';

            -- OpenIddict restores reference token expiry from the database. Extend only
            -- the current credential of a still-active grant, never a spent token.
            WITH extended AS (
                UPDATE identity.native_sessions s
                SET absolute_expires_at = s.last_used_at + interval '365 days'
                FROM identity.users u, identity.openiddict_authorizations a
                WHERE s.user_id = u.id AND u.status = 'active'
                  AND s.security_version = u.security_version
                  AND s.authorization_id = a.id AND a.status = 'valid'
                  AND s.revoked_at IS NULL AND s.absolute_expires_at > now()
                  AND s.last_used_at > now() - interval '90 days'
                RETURNING s.authorization_id, s.absolute_expires_at
            )
            UPDATE identity.openiddict_tokens t
            SET expiration_date = e.absolute_expires_at
            FROM extended e
            WHERE t.authorization_id = e.authorization_id
              AND t.type = 'urn:ietf:params:oauth:token-type:refresh_token'
              AND t.status = 'valid' AND t.expiration_date > now();
            """
        );

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Roll back the service without shortening live sessions.");
}
