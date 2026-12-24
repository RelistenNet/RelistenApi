using System.Security.Cryptography;
using System.Text;
using Dapper;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Relisten.Api.Models;

namespace RelistenApiTests.Ingestion;

public partial class TestIngestionPersistence
{
    [Test]
    public async Task DoNotRedownloadSheetsExcludedFromThePublicCache()
    {
        using var settings = EnableNotes();
        var metadata = SheetMetadata();
        var files = (JArray)metadata["files"]!;
        files.RemoveAt(files.Count - 1);
        var sheets = new Dictionary<string, string>
        {
            ["1991-09-22.txt"] = Sheet,
            ["2000-01-01.txt"] = "Taped by Jane Smith",
        };
        foreach (var (name, text) in sheets)
        {
            files.Add(
                JObject.FromObject(
                    new
                    {
                        name,
                        source = "original",
                        md5 = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text))),
                    }
                )
            );
        }

        var downloads = 0;
        upstream.Respond = uri =>
        {
            if (uri.AbsolutePath.StartsWith("/download/"))
            {
                Interlocked.Increment(ref downloads);
                return sheets[uri.Segments.Last()];
            }
            return uri.AbsolutePath.StartsWith("/metadata/") ? metadata.ToString() : Listing;
        };

        await Import(item: RecordingId);
        await Import(item: RecordingId);
        downloads.Should().Be(2);
        (await RecordingNotesRow())
            .Transfer.Should()
            .BeNullOrEmpty("the sheet is for another night");
    }

    [Test]
    public async Task ArchiveTextSurvivesAProposalUpgradeAndFollowsTheFileDigest()
    {
        using var settings = EnableNotes("Combined");
        var metadata = SheetMetadata();
        metadata["files"]![0]!["title"] = "Bertha *";
        var file = metadata["files"]!.Last!;
        var sheet =
            Sheet.Replace("Bertha", "Bertha *") + "\n* With a guest\nContact joe@example.com";
        var downloads = 0;
        var truncated = false;
        upstream.Respond = uri =>
        {
            if (uri.AbsolutePath.StartsWith("/download/"))
            {
                Interlocked.Increment(ref downloads);
                return truncated ? "truncated" : sheet;
            }
            return uri.AbsolutePath.StartsWith("/metadata/") ? metadata.ToString() : Listing;
        };

        async Task<string?> Refresh()
        {
            file["md5"] = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(sheet)));
            (await Import(item: RecordingId)).FailedItems.Should().Be(0);
            return await db.WithWriteConnection(c =>
                c.QuerySingleAsync<string?>(
                    "SELECT m.text_files->0->>'Text' FROM source_recording_metadata m JOIN sources s ON s.uuid=m.source_uuid WHERE s.artist_id=@artistId",
                    new { artistId }
                )
            );
        }

        await Refresh();
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                "UPDATE source_recording_metadata SET text_files=NULL WHERE source_uuid IN (SELECT uuid FROM sources WHERE artist_id=@artistId)",
                new { artistId }
            )
        );
        truncated = true;
        (await Refresh()).Should().BeNull();
        truncated = false;
        (await Refresh()).Should().BeNull("the missing text has its own retry time");
        await QueueRecordings();
        (await Refresh()).Should().Be(sheet);
        (await ReadFootnotes()).Single().Text.Should().Be("With a guest");
        recordingModel.Calls.Should().Be(1);

        // A worker predating the text cache can refresh the proposal but
        // leave another revision's originals behind.
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                """
                UPDATE source_recording_metadata SET text_files=jsonb_set(text_files,'{0,Md5}','"stale"')
                WHERE source_uuid IN (SELECT uuid FROM sources WHERE artist_id=@artistId)
                """,
                new { artistId }
            )
        );
        (await Refresh()).Should().Be(sheet);
        downloads.Should().Be(4);
        recordingModel.Calls.Should().Be(1);

        metadata["metadata"]!["taper"] = "Updated credit";
        await Refresh();
        downloads.Should().Be(4);

        // No printed input survives a metadata savepoint rollback.
        // Do not treat it as a deletion of the original notes.
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                "ALTER TABLE source_recording_metadata ADD CONSTRAINT fail_text_write CHECK(text_files IS NULL) NOT VALID"
            )
        );
        try
        {
            metadata["metadata"]!["taper"] = "Changed credit";
            await Refresh();
            (await ReadFootnotes()).Single().Text.Should().Be("With a guest");
        }
        finally
        {
            await db.WithWriteConnection(c =>
                c.ExecuteAsync(
                    "ALTER TABLE source_recording_metadata DROP CONSTRAINT fail_text_write"
                )
            );
        }

        recordingModel.Reject = true;
        sheet = sheet.Replace("With a guest", "With two guests");
        await Refresh();
        (await ReadFootnotes()).Single().Text.Should().Be("With two guests");

        // A contact-only edit changes the file but not the failed model request.
        var calls = recordingModel.Calls;
        sheet = sheet.Replace("joe@example.com", "jane@example.com");
        (await Refresh()).Should().Be(sheet);
        recordingModel.Calls.Should().Be(calls);

        RecordingConfig["RecordingMetadata:Mode"] = "Off";
        file.Remove();
        (await Refresh()).Should().BeNull();
        (await ReadFootnotes()).Should().BeEmpty();
    }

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
