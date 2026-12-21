using SimpleMigrations;

namespace Migrations;

[Migration(38, "Persistent short links for playable tracks")]
public sealed class TrackLinks : SqlFileMigration
{
    public TrackLinks()
    {
        UseTransaction = false;
    }

    protected override void Up()
    {
        ExecuteSqlFile("038_track_links.sql");

        // An interrupted concurrent build can leave an invalid index behind.
        // Release the column lock before scanning the existing catalog.
        using var invalid = CreateCommand(
            """
            SELECT EXISTS (SELECT FROM pg_index
                WHERE indexrelid=to_regclass('public.source_tracks_short_id_key') AND NOT indisvalid)
            """,
            null
        );
        if ((bool)invalid.ExecuteScalar()!)
        {
            Execute("DROP INDEX CONCURRENTLY public.source_tracks_short_id_key");
        }
        Execute(
            """
            CREATE UNIQUE INDEX CONCURRENTLY IF NOT EXISTS source_tracks_short_id_key
            ON public.source_tracks(short_id) WHERE short_id IS NOT NULL
            """
        );
    }
}
