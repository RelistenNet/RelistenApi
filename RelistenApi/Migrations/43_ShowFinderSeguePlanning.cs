using Relisten.Normalization;
using SimpleMigrations;

namespace Migrations;

[Migration(43, "Plan Show Finder segue lookups per track")]
public sealed class ShowFinderSeguePlanning : SqlFileMigration
{
    protected override void Up() =>
        Execute(NormalizationSql.Read("043_show_finder_segue_planning.sql"));
}
