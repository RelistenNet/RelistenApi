using SimpleMigrations;

namespace Migrations;

[Migration(35, "Recording metadata extracted from provider notes")]
public sealed class RecordingMetadata : SqlFileMigration
{
    protected override void Up() =>
        Execute(
            """
            CREATE TABLE public.source_recording_metadata (
                source_uuid uuid PRIMARY KEY REFERENCES public.sources(uuid) ON DELETE CASCADE,
                request_key text,
                reply text,
                fingerprint text,
                result jsonb,
                applied jsonb,
                attempts integer NOT NULL DEFAULT 0,
                retry_at timestamptz,
                failure text,
                CHECK ((request_key IS NULL) = (reply IS NULL)),
                CHECK ((fingerprint IS NULL) = (result IS NULL))
            )
            """
        );
}
