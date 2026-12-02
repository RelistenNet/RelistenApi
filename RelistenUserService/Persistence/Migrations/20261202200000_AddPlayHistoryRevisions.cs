using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace RelistenUserService.Persistence.Migrations;

[DbContext(typeof(AccountsDbContext))]
[Migration("20261202200000_AddPlayHistoryRevisions")]
public sealed class AddPlayHistoryRevisions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql(
            """
            CREATE TABLE user_data.play_history_states (
                user_id text PRIMARY KEY REFERENCES identity.users(id) ON DELETE CASCADE,
                revision bigint NOT NULL
            );

            ALTER TABLE user_data.plays ADD COLUMN history_revision bigint NOT NULL DEFAULT 0;

            CREATE INDEX ix_plays_user_history_revision ON user_data.plays
                (user_id, history_revision, play_id, qualified_at);
            """
        );

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException(
            "Preserve play history revisions when rolling back the service."
        );
}
