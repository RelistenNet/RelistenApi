using SimpleMigrations;

namespace Migrations;

[Migration(44, "Store nightly collection popularity")]
public sealed class CollectionPopularity : SqlFileMigration
{
    protected override void Up() => ExecuteSqlFile("044_collection_popularity.sql");
}
