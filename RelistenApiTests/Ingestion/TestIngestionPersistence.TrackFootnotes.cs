using Dapper;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Relisten.Api.Models;

namespace RelistenApiTests.Ingestion;

public partial class TestIngestionPersistence
{
    [Test]
    public async Task TrackFootnotesFollowNotesOnlyUpdatesAndClearOnTitleEdits()
    {
        using var settings = EnableNotes();
        var notes = "01. Fee [1] >\n[1] Trey on megaphone";
        upstream.Respond = uri =>
        {
            if (!uri.AbsolutePath.StartsWith("/metadata/"))
            {
                return Listing;
            }
            var data = JObject.Parse(Metadata("Fee [1] >"));
            data["metadata"]!["notes"] = notes;
            return data.ToString();
        };
        await Refresh();
        (await ReadFootnotes()).Should().Equal(new TrackFootnote("[1]", "Trey on megaphone", 4, 3));
        notes = "01. Fee [1] >\n[1] No megaphone";
        await Refresh();
        (await ReadFootnotes()).Single().Text.Should().Be("No megaphone");
        notes = "";
        await Refresh();
        (await ReadFootnotes()).Should().BeEmpty();
        notes = "01. Fee [1] >\n[1] First performance";
        await Refresh();
        (await ReadFootnotes()).Should().ContainSingle();
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                "UPDATE source_tracks SET title='Local title' WHERE artist_id=@artistId",
                new { artistId }
            )
        );
        (await ReadFootnotes()).Should().BeEmpty();
        await Refresh();
        (await ReadFootnotes()).Should().BeEmpty();

        async Task Refresh()
        {
            (await Import(item: RecordingId)).FailedItems.Should().Be(0);
        }
    }

    [Test]
    public async Task PhishInFootnotesAnchorToTheNativeTitle()
    {
        await ConfigureProvider("phish.in", 2);
        upstream.Respond = uri =>
            ProviderFixtures
                .Response("phish.in", uri)
                .Replace("Fixture notes", "01. Fixture Song*\\n* With a guest");
        await Import();
        (await ReadFootnotes()).Should().Equal(new TrackFootnote("*", "With a guest", 12, 0));
    }

    private Task<TrackFootnote[]> ReadFootnotes() =>
        db.WithWriteConnection(async c =>
            (
                await c.QueryFirstAsync<SourceTrack>(
                    "SELECT * FROM source_tracks WHERE artist_id=@artistId AND NOT is_orphaned ORDER BY id LIMIT 1",
                    new { artistId }
                )
            ).TrackFootnotes
        );
}
