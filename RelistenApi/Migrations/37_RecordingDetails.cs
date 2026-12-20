using SimpleMigrations;

namespace Migrations;

[Migration(37, "Source recording details and supporting excerpts")]
public sealed class RecordingDetails : SqlFileMigration
{
    protected override void Up() =>
        Execute("ALTER TABLE public.sources ADD COLUMN recording_details jsonb");
}
