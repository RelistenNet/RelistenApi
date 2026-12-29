using FluentAssertions;
using NUnit.Framework;
using Relisten.Api.Models;
using Relisten.Import;
using Relisten.Normalization.Recordings;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
internal class TestTrackFootnotes
{
    [TestCase("Ringo--> &")]
    [TestCase(@"Willie The Pimp -> \#&@")]
    public void AttachThePrintedReferenceAfterACompleteTransition(string title)
    {
        var reader = new TrackFootnotes(title + "\n& Voodoo Chile teases", null, []);
        var notes = reader.Read([(1, title)]).Single();
        notes
            .Where(n => n.Text != null)
            .Should()
            .Equal(new TrackFootnote("&", "Voodoo Chile teases", title.IndexOf('&'), 1));
    }

    [Test]
    public void KeepTheLiteralMarkerWhenAnotherListGivesTheSameCredit()
    {
        var reader = new TrackFootnotes(
            "Bird Song *\n* With Airto",
            null,
            [new PrintedSong("Bird Song", 1, null, new Evidence("show.txt", 1, "Bird Song @"))],
            [new("show.txt", "Bird Song @\n@ w/ Airto")]
        );
        reader
            .Read([(1, "Bird Song @")])
            .Single()
            .Should()
            .Equal(new TrackFootnote("@", "w/ Airto", 10, 1));
    }

    [Test]
    public void AnUndefinedDescriptionMarkerDoesNotHideTheLinkedSheetsCredit()
    {
        var reader = new TrackFootnotes(
            "Bird Song *",
            null,
            [new PrintedSong("Bird Song", 1, null, new Evidence("show.txt", 1, "Bird Song @"))],
            [new("show.txt", "Bird Song @\n@ Acoustic")]
        );
        reader
            .Read([(1, "Bird Song")])
            .Single()
            .Should()
            .Equal(new TrackFootnote("@", "Acoustic", 9, 0));
    }

    [Test]
    public void CreditBothMusiciansOnceWhenTheSheetReversesTheRoster()
    {
        var reader = new TrackFootnotes(
            "Blues Away *\nMartin Fierro - Saxophone *\nJoe Ellis - Trumpet *",
            "- Joe Ellis - trumpet and Martin Fierro - saxophone *",
            [],
            [new("show.txt", "Blues Away *\n- Joe Ellis - trumpet and Martin Fierro - saxophone *")]
        );
        reader
            .Read([(1, "Blues Away *")])
            .Single()
            .Single()
            .Text.Should()
            .Be("Martin Fierro - Saxophone · Joe Ellis - Trumpet");
    }

    [Test]
    public void DoNotInferAgreementFromSimilarNamesOrIdenticalInstruments()
    {
        var reader = new TrackFootnotes(
            "Scarlet *",
            null,
            [],
            [
                new("show.txt", "Scarlet *\n* With Rolf Witt on mandolin"),
                new("other.txt", "Scarlet *\n* With Ralph Witt on mandolin"),
            ]
        );
        reader
            .Read([(1, "Scarlet *")])
            .Single()
            .Should()
            .Equal(
                new TrackFootnote(
                    "*",
                    "show.txt — With Rolf Witt on mandolin\nother.txt — With Ralph Witt on mandolin",
                    8,
                    1
                )
            );
    }

    [Test]
    public void MatchRepeatedSymbolsWithinEachPrintedSet()
    {
        const string sheet =
            "Set 1\nDisease *\n* Unfinished.\nSet 2\nPossum *\n* With a blues tease\nSet 3\nJam *\n* Unfinished.";
        var reader = new TrackFootnotes(sheet, null, []);
        reader
            .Read([(1, "Disease *"), (2, "Possum"), (3, "Jam *")])
            .SelectMany(n => n)
            .Select(n => n.Text)
            .Should()
            .Equal("Unfinished.", "With a blues tease", "Unfinished.");
    }

    [Test]
    public void OnlyTheMarkedReturnGetsTheGuestList()
    {
        const string sheet = "Jam\nCassidy > Jam *\n* with Evan on trombone\n* with Jon on trumpet";
        var reader = new TrackFootnotes(null, null, [], [new("show.txt", sheet)]);
        var notes = reader.Read([(1, "Jam"), (2, "Cassidy > Jam *")]);
        notes[0].Should().BeEmpty();
        notes[1].Single().Text.Should().Be("with Evan on trombone · with Jon on trumpet");
    }

    [Test]
    public void SeparateTwoTeasesOnOneLineOnlyWhenBothSymbolsAreCited()
    {
        var reader = new TrackFootnotes(
            "Jam*^ >\n*TYS tease Jimmy Herring, ^ Coconut tease DA Schools",
            null,
            []
        );
        reader
            .Read([(1, "Jam*^ >")])
            .Single()
            .Select(n => n.Text)
            .Should()
            .Equal("TYS tease Jimmy Herring", "Coconut tease DA Schools");
    }

    [Test]
    public void ReadSpliceBeforeTheSongsAndBulletWithATrailingMarker()
    {
        const string sheet =
            "* Last 5:47 spliced in from Nak 700\nFire *\nPolka %\n- Played during a tech problem. %";
        var reader = new TrackFootnotes(sheet, null, []);
        reader
            .Read([(1, "Fire *"), (2, "Polka %")])
            .SelectMany(n => n)
            .Select(n => n.Text)
            .Should()
            .Equal("Last 5:47 spliced in from Nak 700", "Played during a tech problem.");
    }

    [Test]
    public void MatchEachGuestByTheMarkerBetweenNameAndInstruments()
    {
        var reader = new TrackFootnotes(
            "Fire ^\nBroken Arrow *\nSit Ins:\nGrahame Lesh * Guitar, Vocals\nTrey Anastasio ^ Guitar, Vocals",
            null,
            []
        );
        reader
            .Read([(1, "Fire ^"), (2, "Broken Arrow *")])
            .SelectMany(n => n)
            .Select(n => n.Text)
            .Should()
            .Equal("Trey Anastasio - Guitar, Vocals", "Grahame Lesh - Guitar, Vocals");
    }

    [Test]
    public void DoNotMergeCreditsFromDifferentCopies()
    {
        var reader = new TrackFootnotes(
            "White Rabbit ^\nEugenia Brennan- Vocals ^",
            null,
            [],
            [new("show.txt", "White Rabbit ^\nEugena - Vocals ^")]
        );
        reader.Read([(1, "White Rabbit ^")]).Single().Single().Text.Should().Be("Eugena - Vocals");
    }

    [TestCase("")]
    [TestCase("\nJane Doe - Guitar *")]
    public void KeepSharedCreditsWithinOneSet(string secondRoster)
    {
        var reader = new TrackFootnotes(
            "Fire *\nBird Song *",
            null,
            [],
            [
                new(
                    "show.txt",
                    "Set I\nFire *\nJoe Ellis - Trumpet *\nSet II\nBird Song *" + secondRoster
                ),
            ]
        );
        reader
            .Read([(1, "Fire *"), (2, "Bird Song *")])
            .SelectMany(n => n)
            .Select(n => n.Text)
            .Should()
            .Equal(null, null);
    }

    [Test]
    public void AddASecondMusicianToAnExistingCredit()
    {
        var reader = new TrackFootnotes(
            "Eyes *\nMartin Fierro - Saxophone *\n\nJoe Ellis - Trumpet *",
            null,
            []
        );
        reader
            .Read([(1, "Eyes *")])
            .Single()
            .Single()
            .Text.Should()
            .Be("Martin Fierro - Saxophone · Joe Ellis - Trumpet");
    }

    [Test]
    public void APlayerCanSwitchInstrumentsBetweenMarkedSongs()
    {
        var reader = new TrackFootnotes(
            "Drums $\nIko Iko *\nWilliam Green - Drums $, Percussion *\nBrian Stoltz - Guitar * $",
            null,
            []
        );
        reader
            .Read([(1, "Drums $"), (2, "Iko Iko *")])
            .SelectMany(n => n)
            .Select(n => n.Text)
            .Should()
            .Equal(
                "William Green - Drums · Brian Stoltz - Guitar",
                "William Green - Percussion · Brian Stoltz - Guitar"
            );
    }

    [Test]
    public void ADuplicateSourceInvalidatesOnlyItsOwnKey()
    {
        var reader = new TrackFootnotes(
            "Bird Song ^ #\nSource Key:\n^ Church Audio > iPhone\n\n# Video\n# Alternate\nLineage Key:\n^ Lineage: iPhone > WAV\n# Lineage: Video > FLAC",
            null,
            []
        );
        reader
            .Read([(1, "Bird Song ^ #")])
            .Single()
            .Select(n => n.Text)
            .Should()
            .Equal("Church Audio > iPhone · Lineage: iPhone > WAV", null);
    }

    [Test]
    public void ReadTheEntireWrappedCreditButStopBeforeTheNextNote()
    {
        var reader = new TrackFootnotes(
            "Hood ***\n*** With guests on fiddle and\nThe Band (Jane - guitar,\nJohn - bass)\n**** with all guests",
            null,
            []
        );
        reader
            .Read([(1, "Hood ***")])
            .Single()
            .Single()
            .Text.Should()
            .Be("With guests on fiddle and The Band (Jane - guitar, John - bass)");
    }

    [Test]
    public void AbbreviatedGuestCreditsAgreeAcrossSheets()
    {
        var reader = new TrackFootnotes(
            null,
            null,
            [],
            [
                new("one.txt", "Fire *\n* w/ Steve Miller"),
                new("two.txt", "Fire *\n* With Steve Miller"),
            ]
        );
        reader
            .Read([(1, "Fire *")])
            .Single()
            .Single()
            .Text.Should()
            .BeOneOf("With Steve Miller", "w/ Steve Miller");
    }

    [Test]
    public void FinishAChainThatWasTruncatedAtASegue()
    {
        var reader = new TrackFootnotes(
            "Chainsaw City *\n* raps include Major Tom > The Chain >",
            null,
            [],
            [
                new(
                    "show.txt",
                    "Chainsaw City *\n* raps include Major Tom > The Chain > Crabwalk and more mixed in"
                ),
            ]
        );
        reader
            .Read([(1, "Chainsaw City *")])
            .Single()
            .Single()
            .Text.Should()
            .Be("raps include Major Tom > The Chain > Crabwalk and more mixed in");
    }

    [Test]
    public void ReadTheNameWhenASitInCreditContinuesOnTheNextLine()
    {
        var reader = new TrackFootnotes(
            "Crusin' *\n* Vocal Sit In",
            null,
            [],
            [new("show.txt", "Crusin' *\n* Vocal Sit In\nErica Falls Of Galactic")]
        );
        reader
            .Read([(1, "Crusin' *")])
            .Single()
            .Single()
            .Text.Should()
            .Be("Vocal Sit In Erica Falls Of Galactic");
    }

    [TestCase("With a Rainy Day Women #12 & 35 tease")]
    [TestCase("Recorder cut out briefly :(")]
    [TestCase("Acoustic, without microphones.")]
    [TestCase("Originally recorded by The Pixies.")]
    [TestCase("Acoustic off-stage, source is SP-CMC-4 > CA-BB > Tascam DR-07")]
    [TestCase("Soundboard technical difficulty @ 6:08 on d1tr02")]
    public void KeepTheTapersExplanationEvenWhenItDescribesTheRecording(string note)
    {
        var reader = new TrackFootnotes($"Hot Water ^\n^ {note}", null, []);
        reader.Read([(1, "Hot Water ^")]).Single().Single().Text.Should().Be(note);
    }

    [TestCase(null, "Originally recorded by The Pixies.")]
    [TestCase("Fee *\n* Tape flip at 2:31", "Tape flip at 2:31")]
    public void FillFromASeparateCreditWithoutDisplacingARepair(string? sheet, string expected)
    {
        var reader = new TrackFootnotes(
            "Fee *",
            "* Originally recorded by The Pixies.",
            [],
            sheet == null ? [] : [new("show.txt", sheet)]
        );
        reader.Read([(1, "Fee *")]).Single().Single().Text.Should().Be(expected);
    }

    [Test]
    public void DistinguishAMarkedSongFromAnEarlierTransferStep()
    {
        var reader = new TrackFootnotes(
            "Ricky Marten * >",
            null,
            [],
            [
                new(
                    "show.txt",
                    "Transfer: DAT > WaveLab * > WAV\n* WaveLab 6.0, both channels boosted\nRicky Marten * >\n* with a Brent Black jam"
                ),
            ]
        );
        reader
            .Read([(1, "Ricky Marten * >")])
            .Single()
            .Single()
            .Text.Should()
            .Be("with a Brent Black jam");
    }

    [Test]
    public void ReadNumberedGuestCreditsAboveTheSongsButIgnoreRecordingComments()
    {
        var reader = new TrackFootnotes(
            "Wang Dang Doodle [1] *",
            null,
            [],
            [
                new(
                    "show.txt",
                    "-- [1] w/Clarence Clemons on sax\n* With permission from the band\nWang Dang Doodle [1] *"
                ),
            ]
        );
        reader
            .Read([(1, "Wang Dang Doodle [1] *")])
            .Single()
            .Select(n => n.Text)
            .Should()
            .Equal("w/Clarence Clemons on sax", null);
    }

    [Test]
    public void KeepANamedGroupCreditWhenTheRosterContinuesBelow()
    {
        var reader = new TrackFootnotes(
            "Julius *\n* w/ The Cosmic Country Horns:\nCarl Gerhard - trumpet\nMichael Ray - trumpet",
            null,
            []
        );
        reader
            .Read([(1, "Julius *")])
            .Single()
            .Single()
            .Text.Should()
            .Be("w/ The Cosmic Country Horns");
    }

    [Test]
    public void OnlyReadAnUnpairedClosingBracketBelowItsReferenceAndExcludePlayableSongs()
    {
        var reader = new TrackFootnotes(
            "1] With Jane Doe\nTube [1]\nWilson [2]\nFee [3]\n2] Jo Lampert as Errand Wolfe\n3] Sample in a Jar",
            null,
            []
        );
        reader
            .Read([(1, "Tube [1]"), (2, "Wilson [2]"), (3, "Fee [3]"), (4, "Sample in a Jar")])
            .SelectMany(n => n)
            .Select(n => n.Text)
            .Should()
            .Equal(null, "Jo Lampert as Errand Wolfe", null);
    }

    [Test]
    public void PreferAnExplicitCreditAndNeverCarryItIntoALaterSet()
    {
        var reader = new TrackFootnotes(
            "Bird Song *\nDeal *",
            null,
            [],
            [
                new(
                    "show.txt",
                    "* With Jane Doe\nSet 1\nBird Song *\n* w/ Jane Doe on vocals\nSet 2\nDeal *"
                ),
            ]
        );
        reader
            .Read([(1, "Bird Song *"), (2, "Deal *")])
            .SelectMany(n => n)
            .Select(n => n.Text)
            .Should()
            .Equal("w/ Jane Doe on vocals", null);
    }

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
    [TestCase("\n* Acoustic # Solo\nSet 2\nDrums *\n* With Airto # Solo", null)]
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
    public void PreferAReviewedCreditOnlyWhileBothReadingsMatch()
    {
        string? Explain(string version)
        {
            var reader = new TrackFootnotes(
                null,
                null,
                [],
                [
                    new("show.txt", "Drums *\n* Matthew Kelly - Harmonica"),
                    new("alt.txt", $"Drums *\n* {version}"),
                ]
            );
            return reader.Read([(1, "Drums *")]).Single().Single().Text;
        }

        Explain("With Matt Kelly on harmonica").Should().Be("Matthew Kelly - Harmonica");
        Explain("With Matt Kelly on guitar")
            .Should()
            .Be("show.txt — Matthew Kelly - Harmonica\nalt.txt — With Matt Kelly on guitar");
    }

    [Test]
    public void AttributeCompetingReadingsOnceAndKeepExplicitCredits()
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
            .Equal("first.txt — Acoustic\nsecond.txt — Debut", "With Airto");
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
                    "Bird Song *\nCasey Jones *\nDeal *\n* Bird Song - mic cable drop out at 1:28\n* cut at end of Casey Jones (d4t07) patched at 2:31"
                ),
            ]
        );
        reader
            .Read([(1, "Bird Song *"), (2, "Casey Jones *"), (3, "Deal *")])
            .SelectMany(n => n)
            .Select(n => n.Text)
            .Should()
            .Equal(
                "Bird Song - mic cable drop out at 1:28",
                "cut at end of Casey Jones (d4t07) patched at 2:31",
                null
            );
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
