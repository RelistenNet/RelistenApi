using SimpleMigrations;

namespace Migrations;

[Migration(42, "Register catalog integrations and their v4 client keys")]
public sealed class ClientKeys : SqlFileMigration
{
    protected override void Up() => ExecuteSqlFile("042_client_keys.sql");
}
