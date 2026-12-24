using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Relisten.Import;
using Relisten.Import.Archive;
using Relisten.Normalization;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;
using Relisten.Normalization.Titles;
using File = Relisten.Vendor.ArchiveOrg.Metadata.File;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
internal class TestRecordingProposal
{
    [Test]
    public void ASectionDisputeDoesNotVetoTheTitleFromTheFile()
    {
        const string file = "10 Second Set Intro.mp3";
        var input = RecordingInput.PhishIn("item", "2017-09-01", "") with
        {
            Files = [new RecordingFile(1, file, 85, file)],
        };
        var dispute = new Conflict(
            "section",
            1,
            "Set 2",
            "Set 2",
            "Different start",
            new Evidence("notes", 21, "SET TWO")
        );
        var proposal = RecordingProposal.From(
            RecordingExtractor.Parse(input),
            null,
            true,
            input,
            RecordingTitles.TextOnly
        ) with
        {
            Review = [dispute],
        };
        var playback = new ArchivePlayback(1, new File { name = file }, null, file, 85);

        proposal.Edits([playback]).Titles.Single().Title.Should().Be("Second Set Intro");

        var competing = proposal with
        {
            Review = [dispute, dispute with { Field = "title", Proposed = "Reba" }],
        };
        competing.Edits([playback]).Titles.Should().BeEmpty();
    }

    [Test]
    public void RestoreTheCitedSegueWhenExpandingACachedSheetTitle()
    {
        var song = SongId.New();
        var vocabulary = new SongVocabulary(
            1,
            "Phish",
            "phish",
            [new(song, "The Oh Kee Pa Ceremony", null)],
            new Dictionary<string, SongId> { ["oh kee pa"] = song }
        );
        var input = RecordingInput.PhishIn("item", "2016-06-28", "");
        var proposal = RecordingProposal.From(
            RecordingExtractor.Parse(input),
            null,
            true,
            input,
            RecordingTitles.TextOnly
        ) with
        {
            Setlist = [new("OH KEE PA", 1, null, new Evidence("sheet.txt", 12, "OH KEE PA >"))],
        };
        var playback = new ArchivePlayback(1, new File { name = "t01.mp3" }, null, "OH KEE PA", 92);

        proposal
            .Edits([playback], vocabulary)
            .Titles.Single()
            .Title.Should()
            .Be("The Oh Kee Pa Ceremony >");
        proposal.Edits([playback]).Titles.Single().Title.Should().Be("OH KEE PA >");
    }

    [TestCase("Set2T04GoldenAge>.mp3", "Golden Age", "04. Golden Age> [2]", "Golden Age >")]
    [TestCase("Set2T04DarkStar>.mp3", "Dark Star", "04. Dark Star →", "Dark Star →")]
    [TestCase(
        "02Wolfman'sBrother.mp3",
        "Wolfman's Brother",
        "02. Wolfman's Brother",
        "Wolfman's Brother"
    )]
    [TestCase("Set1T02TheMomaDance.mp3", "The Moms Dance", "02. The Moms Dance", null)]
    [TestCase("Set1T02DarkStar(acoustic).mp3", "Dark Star", "02. Dark Star", null)]
    [TestCase("Set1T027Below.mp3", "Below", "02. Below", null)]
    [TestCase("Set1T02.Verse2Jam.mp3", "Jam", "02. Jam", null)]
    [TestCase("Set1T02DarkStar>Space.mp3", "Space", "02. Space", null)]
    public void ReadJoinedFilenameOnlyWhenTheLinkedNotesAccountForTheWholeName(
        string file,
        string printed,
        string quote,
        string? expected
    )
    {
        var evidence = new Evidence("metadata.description", 26, quote);
        var input = RecordingInput.PhishIn("item", "2023-08-26", "");
        var proposal = RecordingProposal.From(
            RecordingExtractor.Parse(input),
            null,
            true,
            input,
            RecordingTitles.TextOnly
        ) with
        {
            Setlist = [new(printed, 2, "Set 2", evidence)],
            Review = [new("title", 2, file, printed, "Different names", evidence)],
        };
        ArchivePlayback[] playback =
        [
            new(1, new File { name = "t01.mp3" }, null, "Intro", 60),
            new(2, new File { name = file }, null, file, 332),
        ];

        proposal
            .Edits(playback)
            .Titles.Select(t => t.Title)
            .SingleOrDefault()
            .Should()
            .Be(expected);
    }

    [Test]
    public void ADirectSheetFillKeepsTheSegueFromTheFilename()
    {
        var input = new ArchiveRecording(
            "test",
            """
            {
                "metadata": {"identifier":"test","date":"2023-08-26","description":"01. Dark Star<br>02. Samson<br>03. Fire"},
                "files":[
                    {"name":"show.d1t01DarkStar>.mp3","format":"VBR MP3","length":"230"},
                    {"name":"show.d1t02Samson.mp3","format":"VBR MP3","length":"152"},
                    {"name":"show.d1t03Fire.mp3","format":"VBR MP3","length":"284"}
                ]
            }
            """
        ).Read(new Dictionary<string, string>());

        var proposal = RecordingProposal.From(
            RecordingExtractor.Parse(input),
            null,
            true,
            input,
            RecordingTitles.TextOnly
        );
        var playback = input
            .Files.Select(t => new ArchivePlayback(
                t.Position,
                new File { name = t.Name },
                null,
                t.Title,
                t.Seconds
            ))
            .ToArray();

        proposal
            .Edits(playback)
            .Titles.Single(t => t.Position == 1)
            .Title.Should()
            .Be("Dark Star >");
    }

    [TestCase("Rise > Rise", true)]
    [TestCase("Drums with Oteil", true)]
    [TestCase("Rise > Drums", false)]
    public void ProtectExistingSongLinksWhenPublishing(string title, bool blocked)
    {
        var rise = SongId.New();
        var vocabulary = new SongVocabulary(
            1,
            "Artist",
            "artist",
            [new(rise, "Rise", null), new(SongId.New(), "Drums", null)],
            new Dictionary<string, SongId>()
        );
        var track = new CatalogueTrack(Guid.NewGuid(), null, TitleParser.Parse(title, 1))
        {
            Existing = [new("rise", rise, true, 0.95f, TrackBasis.SongName)],
        };
        PublishedSongs.UnsafeChanges(vocabulary, [track]).Contains(track.Uuid).Should().Be(blocked);
        PublishedSongs
            .UnsafeChanges(vocabulary, [track], [track.Uuid])
            .Should()
            .Contain(track.Uuid);
    }

    [TestCase(TrackBasis.SongName, "Rise", true)]
    [TestCase(TrackBasis.Ruling, "Rise", false)]
    [TestCase(TrackBasis.Alias, "Shade", false)]
    public void OnlyDerivedLinksMayFollowTheSameSongToAnotherFile(
        string basis,
        string title,
        bool allowed
    )
    {
        var rise = SongId.New();
        var vocabulary = new SongVocabulary(
            1,
            "Artist",
            "artist",
            [new(rise, "Rise", null), new(SongId.New(), "Shade", null)],
            new Dictionary<string, SongId>()
        );
        var current = new PublishedSongs.CurrentTrack(Guid.NewGuid(), 1, 1, "Rise", false);
        var next = new PublishedSongs.CurrentTrack(Guid.NewGuid(), 2, 2, "t02.mp3", false);
        var links = new[] { new ExistingPart("rise", rise, true, 1f, basis) }.ToLookup(_ =>
            current.Id
        );
        var edits = new ArchiveEdits([new(2, title)], []);
        ArchivePlayback[] files =
        [
            new(1, new File { name = "t01.mp3" }, null, "t01.mp3", 80),
            new(2, new File { name = "t02.mp3" }, null, "t02.mp3", 300),
        ];
        PublishedSongs
            .PreservesSequence(vocabulary, [current, next], links, edits, files)
            .Should()
            .Be(allowed);
    }

    private const string InlineFirstSet = "SET 1: Ghost -> Water in the Sky, Reba > Character Zero";

    private static RecordingInput SoundcheckTape(string firstSet)
    {
        var notes = $"""
            SOUNDCHECK: Funky Bitch
            {firstSet}
            SET 2: My Soul > Chalk Dust Torture, Roggae, Harry Hood
            ENCORE: Dirt, Limb By Limb
            """;
        string[] songs =
        [
            "Soundcheck (Funky Bitch)",
            "Ghost",
            "Water In The Sky",
            "Reba",
            "Character Zero",
            "My Soul",
            "Chalk Dust Torture",
            "Roggae",
            "Harry Hood",
            "Dirt",
            "Limb By Limb",
        ];
        return RecordingInput.PhishIn("tape", "1998-10-15", notes) with
        {
            Files = songs
                .Select((song, i) => new RecordingFile(i + 1, $"{i + 1:D2} {song}.mp3", 300, song))
                .ToArray(),
        };
    }

    [TestCase(InlineFirstSet, "SET 1: Ghost")]
    [TestCase("SET 1:\nGhost\nWater in the Sky\nReba\nCharacter Zero", "SET 1:")]
    public void PrintedOpenerConfirmsTheFirstSetAfterASoundcheck(string opener, string citation)
    {
        var result = RecordingExtractor.Parse(SoundcheckTape(opener));

        var firstSet = result.Sets.Single(s => s.Label == "Set 1");
        firstSet.HeadingMatch.Should().Be(HeadingMatch.ExistingTitle);
        firstSet.Support!.Evidence.Quote.Should().StartWith(citation);
    }

    [Test]
    public void CachedOpenerMustMatchTheOriginalTitleToPublishTheWholeLayout()
    {
        var input = SoundcheckTape(InlineFirstSet);
        var result = RecordingExtractor.Parse(input);

        // Older proposals kept the linked printed list, but only cited file 1 for the jump.
        var proposal = RecordingProposal.From(result, null, true, input, RecordingTitles.TextOnly);
        var cached = JsonSerializer.Deserialize<RecordingProposal>(
            JsonSerializer.Serialize(proposal)
        )!;
        cached.Sets[1] = new SetStart("Set 1", 2, cached.Sets[0].Support);
        var playback = input
            .Files.Select(f => new ArchivePlayback(
                f.Position,
                new File { name = f.Name },
                null,
                f.Title,
                f.Seconds
            ))
            .ToArray();
        var edits = cached.Edits(playback, publishTitles: false);

        edits
            .Sets.Select(s => (s.Label, s.StartTrack))
            .Should()
            .Equal(("Soundcheck", 1), ("Set 1", 2), ("Set 2", 6), ("Encore", 10));
        edits.Sets[1].Support!.Evidence.Quote.Should().StartWith("SET 1: Ghost");

        playback[1] = playback[1] with { Title = "Tuning" };
        cached.Edits(playback).Sets.Should().BeEmpty();
    }

    [TestCase("SET 1: ???, Ghost > Reba")]
    [TestCase("SET 1: Soundcheck Jam, Ghost > Reba")]
    [TestCase("Ghost > Reba")]
    public void ALinkedSongNeedsAPrintedHeadingAndMustBeFirst(string quote)
    {
        var inferred = new SetStart(
            "Set 1",
            2,
            new Support(
                Confidence.Likely,
                "After soundcheck",
                new Evidence("audio", 1, "Soundcheck")
            )
        );
        var song = new PrintedSong("Ghost", 2, "Set 1", new Evidence("notes", 3, quote));

        var start = RecordingTitles.TextOnly.ConfirmHeading(inferred, [song], "Ghost");

        start.HeadingMatch.Should().BeNull();
    }

    [TestCase(StartBasis.LocatedHeading, StartBasis.ModelHeading, 2)]
    [TestCase(StartBasis.LocatedHeading, StartBasis.LocatedHeading, null)]
    [TestCase(StartBasis.Summary, StartBasis.Summary, null)]
    [TestCase(null, StartBasis.ModelHeading, 3)]
    public void PublishResolvedHeadingsIncludingModelOnlyReadings(
        StartBasis? parserBasis,
        StartBasis modelBasis,
        int? expected
    )
    {
        var files = new[] { "Reba", "Cavern", "Halley's Comet" }
            .Select((song, i) => new RecordingFile(i + 1, $"t0{i + 1}.mp3", 300, song))
            .ToArray();
        var input = new RecordingInput(
            "item",
            "Phish",
            "2010-06-18",
            null,
            null,
            null,
            null,
            null,
            null,
            files,
            []
        );
        var result = RecordingExtractor.Parse(input);
        var sheet = new Support(
            Confidence.Exact,
            "Set 2 before Cavern",
            new Evidence("show.txt", 2, "Set 2")
        );
        var summary = new Support(
            Confidence.Likely,
            "Set 2 before Halley's Comet",
            new Evidence("description", 3, "Set 2")
        );
        var review = new List<Conflict>();
        var claims = new List<StartClaim>
        {
            new(
                "Set 2",
                3,
                summary,
                modelBasis,
                HeadingMatch: modelBasis == StartBasis.Summary
                    ? HeadingMatch.ExistingTitle
                    : HeadingMatch.Model
            ),
        };
        if (parserBasis != null)
        {
            claims.Add(
                new(
                    "Set 2",
                    2,
                    sheet,
                    parserBasis.Value,
                    HeadingMatch: HeadingMatch.NumberedSequence
                )
            );
        }

        var sets = new SetPlacement(result.Tracks.ToArray(), review).Resolve(claims);
        var proposal = RecordingProposal.From(
            result with
            {
                Sets = sets,
                Review = review,
            },
            null,
            true,
            input,
            RecordingTitles.TextOnly
        );
        var playback = files
            .Select(f => new ArchivePlayback(
                f.Position,
                new File { name = f.Name },
                null,
                f.Title,
                f.Seconds
            ))
            .ToArray();

        if (parserBasis != null)
        {
            review.Should().Contain(c => c.Field == "section");
        }
        proposal
            .Edits(playback)
            .Sets.Select(s => s.StartTrack)
            .Should()
            .Equal(expected is int position ? [1, position] : []);
    }

    [Test]
    public void PublishATimedCorrectionWhenTheDisplacedSongIsOnAnotherFile()
    {
        var input = RecordingInput.PhishIn("item", "1995-12-02", "") with
        {
            Files =
            [
                new RecordingFile(1, "d1t01.mp3", 92, "Crowd"),
                new RecordingFile(2, "d1t04.mp3", 292, "Help on the Way"),
                new RecordingFile(3, "d1t02.mp3", 224, "Track 3"),
                new RecordingFile(4, "d1t03.mp3", 324, "Track 4"),
            ],
            Documents =
            [
                new RecordingText(
                    "sheet.txt",
                    "CD 1\nCrowd   1.32\nHelp on the Way   3.44\nSlipknot   5.24\nSmokestack Lightning   4.52"
                ),
            ],
        };
        var playback = input
            .Files.Select(f => new ArchivePlayback(
                f.Position,
                new File { name = f.Name },
                null,
                f.Title,
                f.Seconds
            ))
            .ToArray();
        var result = RecordingExtractor.Parse(input);
        var edits = RecordingProposal
            .From(result, null, true, input, RecordingTitles.TextOnly)
            .Edits(playback);
        edits.Titles.Should().Contain(t => t.Position == 2 && t.Title == "Smokestack Lightning");
    }
}
