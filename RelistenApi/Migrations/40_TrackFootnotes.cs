using SimpleMigrations;

namespace Migrations;

[Migration(40, "Taper footnotes on playable tracks")]
public sealed class TrackFootnotes : SqlFileMigration
{
    // A curator or older importer can edit a title without using the footnote
    // reader. No offsets for the previous string may survive that write.
    protected override void Up() =>
        Execute(
            """
            ALTER TABLE public.source_tracks ADD COLUMN footnotes jsonb;
            ALTER TABLE public.source_recording_metadata ADD COLUMN text_files jsonb;

            CREATE FUNCTION public.clear_track_footnotes() RETURNS trigger
            LANGUAGE plpgsql AS $$
            BEGIN
                NEW.footnotes := NULL;
                RETURN NEW;
            END;
            $$;

            CREATE TRIGGER clear_track_footnotes BEFORE UPDATE OF title ON public.source_tracks
            FOR EACH ROW WHEN (OLD.footnotes IS NOT NULL AND OLD.title IS DISTINCT FROM NEW.title)
            EXECUTE FUNCTION public.clear_track_footnotes();
            """
        );
}
