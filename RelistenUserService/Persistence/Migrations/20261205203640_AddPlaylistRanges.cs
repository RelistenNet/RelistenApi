using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RelistenUserService.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPlaylistRanges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "crossfade_ms",
                schema: "user_data",
                table: "playlists",
                type: "integer",
                nullable: false,
                defaultValue: 4000
            );

            migrationBuilder.AddColumn<int>(
                name: "end_ms",
                schema: "user_data",
                table: "playlist_entries",
                type: "integer",
                nullable: true
            );

            migrationBuilder.AddColumn<int>(
                name: "start_ms",
                schema: "user_data",
                table: "playlist_entries",
                type: "integer",
                nullable: true
            );

            migrationBuilder.AddCheckConstraint(
                name: "ck_playlists_crossfade",
                schema: "user_data",
                table: "playlists",
                sql: "crossfade_ms BETWEEN 0 AND 12000"
            );

            migrationBuilder.AddCheckConstraint(
                name: "ck_playlist_entries_range",
                schema: "user_data",
                table: "playlist_entries",
                sql: "CASE WHEN track_id IS NULL THEN start_ms IS NULL AND end_ms IS NULL ELSE (start_ms IS NULL OR start_ms >= 0) AND (end_ms IS NULL OR end_ms - coalesce(start_ms, 0) >= 5000) END"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Stored revisions carry ranges and crossfades that the earlier build's strict
            // envelope reader rejects, and dropping the columns would lose authors' edits.
            throw new NotSupportedException(
                "Playlist ranges and their revisions must be preserved. Roll forward instead."
            );
        }
    }
}
