using Relisten.Normalization;
using SimpleMigrations;

namespace Migrations;

[Migration(39, "Resolve dated official venue names for catalog and admin")]
public sealed class VenueNamePeriods : SqlFileMigration
{
    protected override void Up() => Execute(NormalizationSql.Read("039_venue_name_periods.sql"));
}
