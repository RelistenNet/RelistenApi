using SimpleMigrations;

namespace Migrations;

[Migration(36, "Distinguish recording types from the soundboard filter")]
public sealed class RecordingType : SqlFileMigration
{
    protected override void Up() =>
        Execute(
            """
            ALTER TABLE public.sources ADD COLUMN recording_type text NOT NULL DEFAULT 'unknown'
                CHECK (recording_type IN ('SBD','AUD','Matrix','FM','unknown'))
            """
        );
}
