using System;
using SimpleMigrations;

namespace Migrations;

[Migration(31, "List existing artists by plays and promotion")]
public sealed class ArtistListingPass : SqlFileMigration
{
    protected override void Up()
    {
        using var command = CreateCommand(ReadEmbedded("031_artist_listing_pass.sql"), null);
        var listed = command.ExecuteNonQuery();
        Console.WriteLine($"Listed {listed} existing artists.");
    }
}
