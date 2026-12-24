using System.Security.Cryptography;
using System.Text;
using Dapper;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Relisten.Api.Models;

namespace RelistenApiTests.Ingestion;

public partial class TestIngestionPersistence
{
    // Keep the complete notes and track order, including competing definitions.
    // The HTTP fixture serves the text separately so checksums, decoding, placement
    // and a cached reimport all run through the same path as an archive.org refresh.
    [TestCase("um2003-04-18.shnf", 6, "**", "w/Welcome to the Jungle tease")]
    [TestCase("um2003-04-18.shnf", 19, "**", "first time played, James Brown")]
    [TestCase("moe1999-10-31.flac16", 6, "^", "With DJ Logic on turntables.")]
    [TestCase("bnr2011-06-11.housematrix", 12, "$", "with Jesse Barnes on guitar (no Bert)")]
    [TestCase(
        "furthur2013-10-05.145804.sbd.flac1644",
        15,
        "^",
        "With Neal Casal",
        null,
        "Jonathan Wilson"
    )]
    [TestCase("sts9-2002-03-01.shnf", 10, "*", "w/extended drum jam at end")]
    [TestCase(
        "ymsb2004-08-06.flacf",
        13,
        "***",
        "w/All members of Bela Fleck And The Flecktones, Yonder Mountain String Band and Keller Williams"
    )]
    [TestCase(
        "gd1973-09-12.163549.aud.lamarre.vernon.sirmick.flac16",
        15,
        "*",
        "Martin Fierro - Saxophone · Joe Ellis - Trumpet"
    )]
    [TestCase(
        "dso2026-05-23.flac24",
        9,
        "*",
        "dark star orchestra2026-05-23nak.300's.Thornville,Oh.txt — w/ Jennifer Hartswick-trombone\narchive.org description — w/ Jennifer Hartswick-trumpet"
    )]
    [TestCase("Moe2003-02-18shn", 6, "*", "First time played. (Jimi Hendrix)")]
    [TestCase("gd1990-07-10.150396.mtx.tobin.flac16", 1, "*", "Bruce Hornsby - Accordion")]
    [TestCase(
        "gd1978-09-16.165798.remastered.107305.Cairo-Egypt.sony.ecm280.acetboy.flac16",
        11,
        "*",
        "Hamza El Din - Vocals, Percussion"
    )]
    [TestCase(
        "gd1986-12-30.138870.nak300.damico.flac1644",
        18,
        "**",
        "W members of the Nevelle Brothers.",
        "Iko Iko"
    )]
    public async Task ImportCompleteFootnoteDocuments(
        string item,
        int position,
        string marker,
        string text,
        string? song = null,
        string? otherGuest = null
    )
    {
        using var settings = EnableNotes();
        if (song != null)
        {
            await SeedRecordingSongs(song);
        }

        var path = Path.Combine(
            TestContext.CurrentContext.TestDirectory,
            "Fixtures",
            "footnotes",
            item + ".json"
        );
        var root = JObject.Parse(await File.ReadAllTextAsync(path));
        var attachments = (JObject)root["attachments"]!;
        root.Remove("attachments");
        upstream.Respond = uri =>
            uri.Segments[1] switch
            {
                "download/" => (string)attachments[Uri.UnescapeDataString(uri.Segments.Last())]!,
                "metadata/" => root.ToString(),
                _ => Listing.Replace(RecordingId, item),
            };

        async Task<TrackFootnote[]> Refresh()
        {
            (await Import(item: item)).FailedItems.Should().Be(0);
            return await db.WithWriteConnection(async c =>
                (
                    await c.QuerySingleAsync<SourceTrack>(
                        "SELECT * FROM source_tracks WHERE artist_id=@artistId AND NOT is_orphaned AND track_position=@position",
                        new { artistId, position }
                    )
                ).TrackFootnotes
            );
        }

        var first = await Refresh();
        first.Should().ContainSingle(n => n.Marker == marker && n.Text == text);
        if (otherGuest != null)
        {
            first.Should().ContainSingle(n => n.Text != null && n.Text.Contains(otherGuest));
        }
        (await Refresh()).Should().Equal(first);
    }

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
        (await ReadFootnotes()).Single().Text.Should().Be("With a guest");
        truncated = false;
        (await Refresh()).Should().BeNull("the missing text has its own retry time");
        (await ReadFootnotes()).Single().Text.Should().Be("With a guest");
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
