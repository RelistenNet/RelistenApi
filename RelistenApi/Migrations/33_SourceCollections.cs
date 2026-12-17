using SimpleMigrations;

namespace Migrations;

[Migration(33, "Archive collection names on sources")]
public sealed class SourceCollections : SqlFileMigration
{
    protected override void Up()
    {
        Execute("ALTER TABLE public.sources ADD COLUMN upstream_collections text[]");
    }
}
