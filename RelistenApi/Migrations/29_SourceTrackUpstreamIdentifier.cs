using SimpleMigrations;

namespace Migrations;

[Migration(29, "Preserve track identities across Phish.in audio replacements")]
public sealed class SourceTrackUpstreamIdentifier : SqlFileMigration
{
    public SourceTrackUpstreamIdentifier()
    {
        UseTransaction = false;
    }

    protected override void Up()
    {
        // Keep the column's table lock separate from the concurrent index build and backfill.
        ExecuteSqlFile("029_source_track_upstream_identifier.sql");

        using var invalidIndex = CreateCommand(
            """
            SELECT EXISTS (
                SELECT 1 FROM pg_index
                WHERE indexrelid = to_regclass('public.source_tracks_source_upstream_identifier_idx')
                  AND NOT indisvalid
            )
            """,
            null
        );
        if ((bool)invalidIndex.ExecuteScalar()!)
        {
            Execute("DROP INDEX CONCURRENTLY public.source_tracks_source_upstream_identifier_idx");
        }

        ExecuteSqlFile("029_source_track_upstream_identifier_index.sql");
        ExecuteSqlFile("029_backfill_phishin_track_upstream_identifiers.sql");
    }
}
