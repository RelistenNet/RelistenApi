using Relisten.Normalization;
using SimpleMigrations;

namespace Migrations;

[Migration(32, "Archive intake")]
public sealed class ArchiveIntake : SqlFileMigration
{
    protected override void Up()
    {
        Execute(NormalizationSql.Read("032_artist_labels.sql"));
        ExecuteSqlFile("032_archive_intake.sql");
    }
}
