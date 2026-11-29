using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RelistenUserService.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GrantWebAccountManagementCapabilities : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_sessions_web_shape",
                schema: "identity",
                table: "sessions");

            // Existing web sessions gain the account-management capabilities too, so no
            // one has to sign in again to rename or delete.
            migrationBuilder.Sql(
                "UPDATE identity.sessions SET capabilities = 31 WHERE purpose = 'web' AND capabilities = 7;"
            );

            migrationBuilder.AddCheckConstraint(
                name: "ck_sessions_web_shape",
                schema: "identity",
                table: "sessions",
                sql: "purpose <> 'web'\nOR (\n    auth_sso_session_id IS NOT NULL\n    AND web_origin IS NOT NULL\n    AND capabilities = 31\n)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_sessions_web_shape",
                schema: "identity",
                table: "sessions");

            migrationBuilder.Sql(
                "UPDATE identity.sessions SET capabilities = 7 WHERE purpose = 'web' AND capabilities = 31;"
            );

            migrationBuilder.AddCheckConstraint(
                name: "ck_sessions_web_shape",
                schema: "identity",
                table: "sessions",
                sql: "purpose <> 'web'\nOR (\n    auth_sso_session_id IS NOT NULL\n    AND web_origin IS NOT NULL\n    AND capabilities = 7\n)");
        }
    }
}
