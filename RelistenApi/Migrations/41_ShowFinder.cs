using Relisten.Catalog;
using Relisten.Normalization;
using SimpleMigrations;

namespace Migrations;

[Migration(41, "Show Finder recording statistics and performance edges")]
public sealed class ShowFinder : SqlFileMigration
{
    protected override void Up() =>
        Execute(
            NormalizationSql
                .Read("041_show_finder.sql")
                .Replace("{{source_order}}", CatalogSourceRanking.OrderBy("s"))
        );
}
