using SimpleMigrations;

namespace Migrations;

[Migration(30, "Artist listing levels")]
public sealed class ArtistListing : SqlFileMigration
{
    protected override void Up() => ExecuteSqlFile("030_artist_listing.sql");
}
