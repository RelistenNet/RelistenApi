using FluentAssertions;
using NUnit.Framework;
using Relisten.Api.Models;
using Relisten.Import;
using Relisten.Normalization.Recordings;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
internal class TestTrackFootnotes
{
    [Test]
    public void DoNotReplaceAGuestCreditWithAHeaderAboutTheWholeRecording()
    {
        var reader = new TrackFootnotes(
            null,
            "* With Michael Wheeler on harmonica",
            [
                new PrintedSong(
                    "Old Folks Boogie",
                    9,
                    null,
                    new Evidence("show.txt", 2, "Old Folks Boogie*")
                ),
            ],
            [
                new(
                    "show.txt",
                    "* Includes an interview with Lowell George\nOld Folks Boogie*\nMichael Wheeler(*), John Call(**)"
                ),
            ]
        );
        reader
            .Read([(9, "Old Folks Boogie*")])
            .Single()
            .Single()
            .Text.Should()
            .Be("With Michael Wheeler on harmonica");
    }

    [TestCase("\n* Acoustic", "Acoustic")]
    [TestCase("", null)]
    public void ALinkedSongUsesItsOwnSheetWhenMetadataMarksAnotherSong(
        string definition,
        string? expected
    )
    {
        var reader = new TrackFootnotes(
            "Drums *\n* With Airto",
            null,
            [new PrintedSong("Bird Song", 1, null, new Evidence("show.txt", 1, "Bird Song *"))],
            [new("show.txt", "Bird Song *" + definition)]
        );
        reader
            .Read([(1, "Bird Song *"), (2, "Drums *")])
            .SelectMany(n => n)
            .Select(n => n.Text)
            .Should()
            .Equal(expected, "With Airto");
    }

    [Test]
    public void AStandaloneSheetCanExplainOnlyTheSongNamedInARepair()
    {
        var reader = new TrackFootnotes(
            null,
            null,
            [],
            [new("show.txt", "Bird Song *\nDeal *\n* Bird Song - clipping at 1:28")]
        );
        var notes = reader.Read([(1, "Bird Song *"), (2, "Deal *")]);
        notes[0].Single().Text.Should().Be("Bird Song - clipping at 1:28");
        notes[1].Should().BeEmpty();
    }

    [Test]
    public void MatchDefinitionsToTheMarkedSongOnTheirOwnSheet()
    {
        var reader = new TrackFootnotes(
            "Drums *\nSpace **\nBird Song *",
            null,
            [],
            [
                new("show.txt", "Drums *\nSpace **\nNotes: * With Airto ** With Flora"),
                new("other.txt", "Bird Song *\n* Acoustic"),
                new("unrelated.txt", "* First performance"),
                new("another-date.txt", "Drums *\n* With a guest", "Wrong show"),
            ]
        );
        reader
            .Read([(1, "Drums *"), (2, "Space **"), (3, "Bird Song *")])
            .SelectMany(n => n)
            .Select(n => n.Text)
            .Should()
            .Equal("With Airto", "With Flora", "Acoustic");
    }

    [Test]
    public void LeaveConflictingSheetsUnresolvedAndKeepExplicitCredits()
    {
        var reader = new TrackFootnotes(
            "Drums * @\n@ With Airto",
            null,
            [],
            [
                new("first.txt", "Drums * @\n* Acoustic\n@ With Flora"),
                new("second.txt", "Drums *\n* Debut"),
            ]
        );
        reader
            .Read([(1, "Drums * @")])
            .Single()
            .Select(n => n.Text)
            .Should()
            .Equal(null, "With Airto");
    }

    [Test]
    public void RepeatedSongsNeedAnExactCitationOnThisFile()
    {
        var reader = new TrackFootnotes(
            null,
            null,
            [new PrintedSong("Dark Star", 2, null, new Evidence("show.txt", 2, "Dark Star *"))],
            [new("show.txt", "Dark Star\nDark Star *\n* Tape flip at 3:21")]
        );
        var notes = reader.Read([(1, "Dark Star *"), (2, "Dark Star *")]);
        notes[0].Single().Text.Should().BeNull();
        notes[1].Single().Text.Should().Be("Tape flip at 3:21");
    }

    [Test]
    public void ReusedRepairMarkerNamesEachAffectedSong()
    {
        var reader = new TrackFootnotes(
            "Bird Song *\nCasey Jones *\nDeal *",
            null,
            [],
            [
                new(
                    "show.txt",
                    "Bird Song *\nCasey Jones *\nDeal *\n* Bird Song - clipping at 1:28\n* Casey Jones - patch at 2:31"
                ),
            ]
        );
        reader
            .Read([(1, "Bird Song *"), (2, "Casey Jones *"), (3, "Deal *")])
            .SelectMany(n => n)
            .Select(n => n.Text)
            .Should()
            .Equal("Bird Song - clipping at 1:28", "Casey Jones - patch at 2:31", null);
    }

    [Test]
    public void UTF16OffsetsDistinguishRepeatedNamesAndLiteralPunctuation()
    {
        const string title = "🎸 Samson & Delilah @ -> Jam @@ -> Samson & Delilah @";
        var reader = new TrackFootnotes(null, title + "\n@ With a guest\n@@ First time played", []);
        reader
            .Read([(1, title)])
            .Single()
            .Should()
            .Equal(
                new TrackFootnote("@", "With a guest", title.IndexOf('@'), 1),
                new TrackFootnote(
                    "@@",
                    "First time played",
                    title.IndexOf("@@", System.StringComparison.Ordinal),
                    2
                ),
                new TrackFootnote("@", "With a guest", title.LastIndexOf('@'), 1)
            );
    }

    [Test]
    public void KeepEachReferenceWhenOneDefinitionIsAmbiguous()
    {
        const string title = "Golden Age [1][3]>";
        var reader = new TrackFootnotes(
            title + "\n[1] Trey on mini drum kit",
            "[3] No Quarter tease\n[3] Dixie tease",
            []
        );
        reader
            .Read([(1, title)])
            .Single()
            .Should()
            .Equal(
                new TrackFootnote("[1]", "Trey on mini drum kit", 11, 3),
                new TrackFootnote("[3]", null, 14, 3)
            );
    }

    [Test]
    public void DoNotPublishAnIncompleteCreditOrAClosingMarker()
    {
        const string title = "Shine On * **";
        var reader = new TrackFootnotes(
            title
                + "\n* Featuring guest vocalists:\nJane and Sam\n** Played through the\n audience **",
            null,
            []
        );
        reader
            .Read([(1, title)])
            .Single()
            .Select(n => n.Text)
            .Should()
            .Equal(null, "Played through the audience");
    }

    [Test]
    public void KeepSheetOrderForTwoNotesAtTheSameInsertionPoint()
    {
        var reader = new TrackFootnotes(
            "<div>07 Shine Your Blues^*</div><div>^=w/ Leftover Salmon</div><div>* Debut</div>",
            null,
            []
        );
        reader
            .Read([(7, "Shine Your Blues")])
            .Single()
            .Should()
            .Equal(
                new TrackFootnote("^", "w/ Leftover Salmon", 16, 0),
                new TrackFootnote("*", "Debut", 16, 0)
            );
        reader
            .Read([(7, "Shine Your Blues *")])
            .Single()
            .Should()
            .Equal(
                new TrackFootnote("^", "w/ Leftover Salmon", 16, 0),
                new TrackFootnote("*", "Debut", 17, 1)
            );
        reader
            .Read([(7, "Shine Your Blues"), (8, "Shine Your Blues >")])
            .SelectMany(x => x)
            .Should()
            .BeEmpty();
    }

    [Test]
    public void DoNotCombineDifferentRunsOfTheSameSymbol()
    {
        var reader = new TrackFootnotes(
            "Feel The Pressure** [1][2]\n** Dream Weaver tease\n[1] Solo\n[2] Debut",
            null,
            []
        );
        reader
            .Read([(1, "Feel The Pressure* [1]")])
            .Single()
            .Should()
            .Equal(
                new TrackFootnote("[2]", "Debut", 17, 0),
                new TrackFootnote("[1]", "Solo", 19, 3)
            );
    }

    [Test]
    public void StandaloneEqualsCanBeACreditButAnArrowCannot()
    {
        const string title = "Watson Blues= => Soldier's Joy=";
        var reader = new TrackFootnotes(title + "\n= with Wyatt Ellis", null, []);
        reader
            .Read([(1, title)])
            .Single()
            .Select(n => n.Start)
            .Should()
            .Equal(12, title.Length - 1);
    }

    [Test]
    public void InsertAfterLiteralPunctuationAndIgnoreSheetTimings()
    {
        var reader = new TrackFootnotes(
            "01. Slipknot! @ -> [03:00]\n02. Jam in F#\n@ With Trey\n# With Mike",
            null,
            []
        );
        var notes = reader.Read([(1, "Slipknot! ->"), (2, "Jam in F")]);
        notes[0].Should().Equal(new TrackFootnote("@", "With Trey", 9, 0));
        notes[1].Should().BeEmpty();
    }

    [TestCase("Slipknot! ~> Jam in F#")]
    [TestCase("Song #2 > 100%")]
    [TestCase("*crowd*")]
    [TestCase("A New World *live debut* >")]
    [TestCase("3 is the Magic #")]
    [TestCase("C++")]
    [TestCase("Jam > C#")]
    public void DoNotHidePunctuationAsUnresolvedMarkers(string title)
    {
        new TrackFootnotes(title, null, []).Read([(1, title)]).Single().Should().BeEmpty();
    }
}
