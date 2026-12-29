using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using FluentAssertions;
using NUnit.Framework;
using Relisten.Import.Archive;
using Relisten.Normalization.Recordings;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
public class TestArchiveRecording
{
    [TestCase("2010-10-10", "2010-10-21", null)]
    [TestCase("2010-10-22", "2010-10-22", "2010-10-10")]
    public void OnlyTheReviewedDateResolvesTheConflictWithTheTitle(
        string upstreamDate,
        string expectedDate,
        string? conflict
    )
    {
        var item = new ArchiveRecording(
            "commonprayer2010-10-10.acidjack",
            $$"""
            {
              "metadata": {
                "identifier":"commonprayer2010-10-10.acidjack",
                "title":"Common Prayer on 2010-10-10","date":"{{upstreamDate}}"
              },
              "files": [{"name":"01.mp3","format":"VBR MP3","length":"87"}]
            }
            """
        );

        var input = item.Read(new Dictionary<string, string>());

        input.Date.Should().Be(expectedDate);
        input.ConflictingDate.Should().Be(conflict);
    }

    [Test]
    public void SeparatesDisguisedContactInfoFromTheCreditAndVenue()
    {
        ArchiveRecording
            .Clean(
                "Mixed by June at The Fillmore\nContact june at tapesdotorg or june [at] tapes [dot] org"
            )
            .Should()
            .Be("Mixed by June at The Fillmore\nContact [removed] or [removed]");
    }

    [Test]
    public void ReadsPlaybackFilesWithOriginalTagsAndPreservesTheSourcesOfTheText()
    {
        var item = new ArchiveRecording(
            "test",
            """
            {
              "metadata": {
                "identifier":"test","creator":["One","Two"],"date":"2001-10-31",
                "collection":["etree","fav-account"],"description":"Set I<br>Jack &amp; Jill"
              },
              "files": [
                {"name":"d2t01.mp3","format":"VBR MP3","length":"01:34:57","original":"d2t01.flac"},
                {"name":"d2t01.flac","format":"Flac","title":"Second Set"},
                {"name":"d1t01.mp3","format":"VBR MP3","length":"87.6","title":"Intro"},
                {"name":"d1t02.mp3","format":"VBR MP3","length":"05:29"},
                {"name":"no-duration.mp3","format":"VBR MP3"},
                {"name":"show.txt","source":"original","format":"Metadata","size":"238"},
                {"name":"song.flac_meta.txt","source":"original","format":"Metadata"},
                {"name":"show.ffp.txt","source":"original"},
                {"name":"other.txt","source":"derivative"}
              ]
            }
            """
        );
        var recording = item.Read(
            new Dictionary<string, string>
            {
                ["show.txt"] =
                    "Taped by June <june@example.com>\r\nUploader (june<.>example.com)\r\nSet II",
                ["other.txt"] = "Different order",
                ["song.flac_meta.txt"] = "X-Archive-Size-Hint: 113200\nAuthorization: sample",
            }
        );

        recording.Artist.Should().Be("One, Two");
        item.Collections.Should().Equal("etree");
        item.Attachments.Should().ContainSingle().Which.Name.Should().Be("show.txt");
        recording
            .Files.Select(f => (f.Position, f.Title, f.Seconds))
            .Should()
            .Equal((1, "Intro", 88), (2, "d1t02.mp3", 329), (3, "Second Set", 5697));
        recording.Documents.Select(d => d.Name).Should().Equal("metadata.description", "show.txt");
        recording.Documents[0].Text.Should().Be("Set I\nJack & Jill");
        recording
            .Documents[1]
            .Text.Should()
            .Be("Taped by June <[removed]>\nUploader ([removed])\nSet II");
    }

    [Test]
    public void FollowsTheSameSongsAndDurationsWhenThePlayableCutJoinsTwoOriginals()
    {
        // The MP3s combine the first two originals. Archive still associates
        // each tNN.mp3 with tNN.flac, including the stale numbers at the encore.
        var item = new ArchiveRecording(
            "retracked",
            """
            {
              "metadata":{"identifier":"retracked","description":"01 Opening\n02 Trigger\n03 Crystal Frontier\n04 Encore Break\nEncore:\n05 Convict Pool (1)\n06 Güero Canelo\n07 Fiesta\n(1) Joey solo"},
              "files":[
                {"name":"t01.mp3","format":"VBR MP3","original":"t01.flac","length":"671","title":"Trigger"},
                {"name":"t02.mp3","format":"VBR MP3","original":"t02.flac","length":"420","title":"Crystal Frontier"},
                {"name":"t03.mp3","format":"VBR MP3","original":"t03.flac","length":"76","title":"Encore Break"},
                {"name":"t04.mp3","format":"VBR MP3","original":"t04.flac","length":"262","title":"Convict Pool"},
                {"name":"t05.mp3","format":"VBR MP3","original":"t05.flac","length":"366","title":"Güero Canelo"},
                {"name":"t06.mp3","format":"VBR MP3","original":"t06.flac","length":"481","title":"Fiesta"},
                {"name":"t07.mp3","format":"VBR MP3","original":"t07.flac","length":"264","title":"Fiesta"},
                {"name":"t01.flac","format":"Flac","length":"356","title":"Opening"},
                {"name":"t02.flac","format":"Flac","length":"315","title":"Trigger"},
                {"name":"t03.flac","format":"Flac","length":"420","title":"Crystal Frontier"},
                {"name":"t04.flac","format":"Flac","length":"75.93","title":"Encore Break"},
                {"name":"t05.flac","format":"Flac","length":"261.51","title":"Convict Pool"},
                {"name":"t06.flac","format":"Flac","length":"366.13","title":"Güero Canelo"},
                {"name":"t07.flac","format":"Flac","length":"264","title":"Fiesta"}
              ]
            }
            """
        );

        var input = item.Read(new Dictionary<string, string>());
        var result = RecordingExtractor.Parse(input);

        result.Sets.Single(s => s.Label == "Encore").StartTrack.Should().Be(4);
        result.Setlist.Single(s => s.Title == "Convict Pool").Track.Should().Be(4);
        result.Tracks[4].Title.Should().Be("Güero Canelo");
    }

    [TestCase("", true)]
    [TestCase("1991-09-22", false)]
    public void KeepsTheOtherNightsSheetForReviewAndUsesItOnlyForAMultiDateRecording(
        string secondDate,
        bool exclude
    )
    {
        var item = new ArchiveRecording(
            "band1991-08-14",
            $$"""
            {
              "metadata":{"identifier":"band1991-08-14","date":"1991-08-14"},
              "files":[
                {"name":"t01.mp3","format":"VBR MP3","length":"88"},
                {"name":"{{secondDate}}t02.mp3","format":"VBR MP3","length":"92"},
                {"name":"1991-09-22.txt","source":"original"},
                {"name":"1991-08-14.txt","source":"original"}
              ]
            }
            """
        );
        var input = item.Read(
            new Dictionary<string, string>
            {
                ["1991-09-22.txt"] = "Venue: Boston Garden\nRecorded by Sam",
                ["1991-08-14.txt"] = "Venue: Cal Expo\nRecorded by June",
            }
        );

        input.Documents.Should().HaveCount(2);
        var result = RecordingExtractor.Parse(input);
        result
            .Recording.Credits.Select(c => c.Name)
            .Should()
            .BeEquivalentTo(exclude ? new[] { "June" } : new[] { "Sam", "June" });
        if (exclude)
        {
            input.Documents[0].ExcludedReason.Should().Contain("1991-09-22");
            result.Venue.Should().Be("Cal Expo");
            result.Review.Should().BeEmpty();
        }
    }

    [Test]
    public void CompleteTrackTagsCanResolveASkippedFilenameWithoutResortingPlayback()
    {
        var item = new ArchiveRecording(
            "band1992-04-06",
            """
            {
              "metadata":{"identifier":"band1992-04-06","date":"1992-04-06","description":"01 Fire<br>02 Ice<br>03 Rain"},
              "files":[
                {"name":"Track04.mp3","track":"03/03","format":"VBR MP3","length":"337"},
                {"name":"Track01.mp3","track":"01","format":"VBR MP3","length":"284"},
                {"name":"Track03.mp3","track":"02","format":"VBR MP3","length":"256"}
              ]
            }
            """
        );

        var result = RecordingExtractor.Parse(item.Read(new Dictionary<string, string>()));

        result
            .Tracks.Select(t => (t.File, t.Title))
            .Should()
            .Equal(("Track01.mp3", "Fire"), ("Track03.mp3", "Ice"), ("Track04.mp3", "Rain"));
    }

    [Test]
    public void AContradictoryDateStaysVisible()
    {
        var item = new ArchiveRecording(
            "phish1997-02-22",
            """
            {
              "metadata":{"identifier":"phish1997-02-22","title":"Phish - 1997-02-22 - Rome","date":"1997-02-21"},
              "files":[{"name":"t01.mp3","format":"VBR MP3","length":"308","title":"Stash"}]
            }
            """
        );

        var result = RecordingExtractor.Parse(item.Read(new Dictionary<string, string>()));

        result.Date.Should().Be("1997-02-21");
        result.Review.Should().Contain(c => c.Field == "date" && c.Proposed == "1997-02-22");
    }

    [TestCase("[]")]
    [TestCase("""[{"name":"t01.mp3","format":"VBR MP3","length":"bad time"}]""")]
    public void AnUnplayableResponseMustFailBeforeItCanBeCached(string files)
    {
        var json = $$"""{"metadata":{"identifier":"item"},"files":{{files}} }""";

        var read = () => new ArchiveRecording("item", json);

        read.Should().Throw<InvalidDataException>();
    }

    [TestCase("ETag: example\r\nx-archive-queue-derive: 0\r\nAuthorization: sample")]
    [TestCase("ETag: example\u2028\u00a0Authorization: sample")]
    public void UploadHeadersDoNotBecomeRecordingNotesEvenWhenRenamed(string headers)
    {
        var item = new ArchiveRecording(
            "test",
            """
            {"metadata":{"identifier":"test"},"files":[
              {"name":"song.mp3","format":"VBR MP3","length":"23"},
              {"name":"notes.txt","source":"original"}
            ]}
            """
        );

        var input = item.Read(new Dictionary<string, string> { ["notes.txt"] = headers });

        input.Documents.Should().BeEmpty();
    }

    [Test]
    public void AcceptsTradingTextButRejectsBinaryOrStaleDownloads()
    {
        var file = new ArchiveTextFile("transfer.txt", null);
        byte[] tradingText = [.. "Don"u8, 0x92, .. "t Ease Me In"u8];
        file.Decode(tradingText).Should().Be("Don’t Ease Me In");
        file.Decode(@"{\rtf1\ansi Set II\par Scarlet Begonias}"u8.ToArray())
            .Trim()
            .Should()
            .Contain("Scarlet Begonias");

        var unfinished = @"{\rtf1\ansi Set 2\par Morning Dew"u8.ToArray();
        var verified = file with
        {
            Md5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(unfinished)),
        };
        verified.Decode(unfinished).Should().Contain("Morning Dew");
        Action unverified = () => file.Decode(unfinished);
        unverified.Should().Throw<InvalidDataException>();

        Action binary = () => file.Decode([1, 0, 3, 4]);
        Action stale = () => (file with { Md5 = new string('0', 32) }).Decode(tradingText);
        binary.Should().Throw<InvalidDataException>();
        stale.Should().Throw<InvalidDataException>();
    }

    [Test]
    public void MixedEncodingInAFingerprintDoesNotHideTheTrackList()
    {
        byte[] mixed =
        [
            .. "01 The Highway\n02 Count Me Out\nFLAC fingerprint:\n\0\0\0"u8,
            .. Encoding.Unicode.GetBytes("d1t01.flac:abcdef0123456789"),
            (byte)'\r',
        ];
        var sheet = new ArchiveTextFile(
            "show.txt",
            Convert.ToHexString(System.Security.Cryptography.MD5.HashData(mixed))
        );

        sheet.Decode(mixed).Should().Contain("02 Count Me Out\nFLAC fingerprint:\nd1t01.flac:");
        Action unverified = () => (sheet with { Md5 = null }).Decode(mixed);
        unverified.Should().Throw<InvalidDataException>();
    }

    [Test]
    public void WordRunsStayOnTheirSourceLinesAndNestedParagraphsAreRejected()
    {
        var sheet = new ArchiveTextFile("list.docx", null);
        var bytes = Document(
            "<w:p><w:r><w:t>Set </w:t><w:t>II</w:t></w:r></w:p><w:p><w:r><w:t>Eyes</w:t></w:r></w:p>"
        );
        sheet.Decode(bytes).Should().Be("Set II\nEyes");

        Action nested = () => sheet.Decode(Document("<w:p><w:p><w:t>Intro</w:t></w:p></w:p>"));
        nested.Should().Throw<InvalidDataException>();
    }

    private static byte[] Document(string paragraphs)
    {
        using var data = new MemoryStream();
        using (var archive = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var output = archive.CreateEntry("word/document.xml").Open();
            output.Write(
                Encoding.UTF8.GetBytes(
                    $"""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>{paragraphs}</w:body></w:document>"""
                )
            );
        }

        return data.ToArray();
    }
}
