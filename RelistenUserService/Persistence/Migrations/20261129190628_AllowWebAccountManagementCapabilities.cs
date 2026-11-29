using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RelistenUserService.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AllowWebAccountManagementCapabilities : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_sessions_web_shape",
                schema: "identity",
                table: "sessions");

            migrationBuilder.AddCheckConstraint(
                name: "ck_sessions_web_shape",
                schema: "identity",
                table: "sessions",
                sql: "purpose <> 'web'\nOR (\n    auth_sso_session_id IS NOT NULL\n    AND web_origin IS NOT NULL\n    AND capabilities IN (7, 31)\n)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Sessions issued with the account-management capabilities fall back to
            // the earlier set, which the restored constraint allows.
            migrationBuilder.Sql(
                "UPDATE identity.sessions SET capabilities = 7 WHERE purpose = 'web' AND capabilities = 31;"
            );

            migrationBuilder.DropCheckConstraint(
                name: "ck_sessions_web_shape",
                schema: "identity",
                table: "sessions");

            migrationBuilder.AddCheckConstraint(
                name: "ck_sessions_web_shape",
                schema: "identity",
                table: "sessions",
                sql: "purpose <> 'web'\nOR (\n    auth_sso_session_id IS NOT NULL\n    AND web_origin IS NOT NULL\n    AND capabilities = 7\n)");
        }
    }
}
