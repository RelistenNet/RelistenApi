using SimpleMigrations;

namespace Migrations;

[Migration(34, "Reviewed Archive recording credits")]
public sealed class ArchiveItemDecisions : SqlFileMigration
{
    protected override void Up() => ExecuteSqlFile("034_archive_item_decisions.sql");
}
