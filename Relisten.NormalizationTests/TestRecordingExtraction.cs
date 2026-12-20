using FluentAssertions;
using Relisten.Normalization;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;

namespace Relisten.NormalizationTests;

[TestFixture]
public class TestRecordingExtraction
{
    private static RecordingInput Tape(
        string sheet,
        params (string Name, int Length, string? Title)[] files
    ) =>
        new(
            "item",
            "Artist",
            "1993-09-30",
            null,
            null,
            null,
            null,
            null,
            null,
            files
                .Select((f, i) => new RecordingFile(i + 1, f.Name, f.Length, f.Title ?? f.Name))
                .ToArray(),
            [new RecordingText("show.txt", sheet)]
        );

    private sealed class Answer(string json) : ICatalogueModel
    {
        public string ModelId => "test";

        public Task<ModelReply> CompleteAsync(
            string instructions,
            string data,
            string schemaName,
            string schemaJson,
            CancellationToken cancellationToken
        ) => Task.FromResult(new ModelReply(json, 0, 0));
    }

    [Test]
    public void ALinkedOriginalCanRepairAnEmptyTagOnlyForTheSameCut()
    {
        var tape = Tape(
            "",
            ("d1t01.mp3", 290, "Track 1"),
            ("d1t02.mp3", 350, null),
            ("d1t03.mp3", 322, null),
            ("d1t04.mp3", 341, "Cassidy")
        );
        var originals = new[]
        {
            new OriginalAudio("d1t01.flac", "01 Sugar Hill", 291),
            new OriginalAudio("d1t02.flac", "Loser", 323),
            new OriginalAudio("d1t03.flac", "Track 03", 322),
            new OriginalAudio("d1t04.flac", "Big River", 341),
        };
        var result = RecordingExtractor.Parse(
            tape with
            {
                Files = tape.Files.Select((t, i) => t with { Original = originals[i] }).ToArray(),
            }
        );

        result.Tracks.Select(t => t.Title).Should().Equal("Sugar Hill", null, null, "Cassidy");
        result.Tracks[0].Support!.Evidence.Source.Should().Be("d1t01.flac");
        result.Tracks[0].Support!.Evidence.Quote.Should().Be("01 Sugar Hill");
        result.Tracks[0].OriginalTitle.Should().Be("Track 1");
    }

    [Test]
    public void AShiftedColumnOfTimesDoesNotOverrideAnOtherwiseMatchingNumberedDisc()
    {
        var tape = Tape(
            """
            Disc 1
            01: Intro
            02: Dark Star   00:31
            03: El Paso     08:40
            04: Deal        05:00
            05: Sugar Magnolia    07:13
            06: Playing           10:00
            07: Eyes              08:50
            08: He's Gone         07:00
            09: Stella Blue       07:23
            """,
            ("d1t01.mp3", 31, null),
            ("d1t02.mp3", 520, null),
            ("d1t03.mp3", 300, null),
            ("d1t04.mp3", 227, null),
            ("d1t05.mp3", 433, null),
            ("d1t06.mp3", 600, null),
            ("d1t07.mp3", 530, null),
            ("d1t08.mp3", 420, null),
            ("d1t09.mp3", 443, null)
        );

        var result = RecordingExtractor.Parse(tape);
        result
            .Tracks.Take(4)
            .Select(t => t.Title)
            .Should()
            .Equal("Intro", "Dark Star", "El Paso", "Deal");
        result.Tracks[1].Support!.Confidence.Should().Be(Confidence.Likely);
    }

    [Test]
    public void AliasesAgreeButDifferentSongsStayInReview()
    {
        var song = new CatalogueSong(
            SongId.New(),
            "Mississippi Half-Step Uptown Toodleloo",
            SongKind.Song
        );
        var titles = new RecordingTitles(
            new SongLookup(
                [song],
                new Dictionary<string, SongId>
                {
                    [TitleNormalizer.Normalize("Mississippi Half Step")] = song.Id,
                }
            )
        );
        var input = Tape(
            "d1t01 Mississippi Half-Step Uptown Toodleloo\nd1t02 Fee",
            ("d1t01.mp3", 320, "Mississippi Half Step"),
            ("d1t02.mp3", 272, "Free")
        );

        var result = RecordingExtractor.Parse(input, titles);

        result.Tracks[0].Parts.Single().SongId.Should().Be(song.Id);
        result.Tracks[1].Title.Should().Be("Free");
        result.Review.Should().ContainSingle().Which.Proposed.Should().Be("Fee");
    }

    [Test]
    public void AJoinedSongAfterAnExtraFileCannotMoveThePrintedIntro()
    {
        var input = Tape(
            """
            Set 1:
            01 Deal
            Set 2:
            01 Intro
            02 Help On The Way >
            03 Slipknot!
            04 Franklin's Tower
            Encore:
            05 One More Saturday Night
            """,
            ("s1t01.mp3", 547, "Deal"),
            ("s2t01.mp3", 12, "Dead Air"),
            ("s2t02.mp3", 53, "Intro"),
            ("s2t03.mp3", 536, "Help on the Way > Slipknot"),
            ("s2t04.mp3", 926, "Franklin's Tower"),
            ("s2t05.mp3", 256, "One More Saturday Night")
        );

        var result = RecordingExtractor.Parse(input);

        result.Sets.Select(s => s.StartTrack).Should().Equal(1, 3, 6);
        result.Setlist.Select(s => s.Track).Should().Equal(1, 3, 4, 4, 5, 6);
    }

    [Test]
    public void AJoinedTagCanLeaveTheLastTitleOneFileEarly()
    {
        var input = Tape(
            """
            Set 2:
            Samba In The Rain
            He's Gone
            Drums
            Space
            China Doll
            Sugar Magnolia
            Encore:
            Lucy In The Sky With Diamonds
            """,
            ("s2t01.mp3", 448, "Samba In The Rain"),
            ("s2t02.mp3", 1021, "He's Gone > Drums"),
            ("s2t03.mp3", 916, "Space"),
            ("s2t04.mp3", 813, "China Doll"),
            ("s2t05.mp3", 336, "Sugar Magnolia"),
            ("s2t06.mp3", 620, "Lucy In The Sky With Diamonds"),
            ("s2t07.mp3", 357, null)
        );

        var result = RecordingExtractor.Parse(input);

        result.Sets.Single(s => s.Label == "Encore").StartTrack.Should().Be(7);
        result.Tracks[6].Title.Should().Be("Lucy In The Sky With Diamonds");
        result.Review.Should().Contain(r => r.Proposed == "Sugar Magnolia");
    }

    [Test]
    public void TwoEncodingsOfOneTrackKeepBothPlaybackPositionsAndOnlyOneJump()
    {
        var input = Tape(
            """
            Disc 1
            01 First Song
            02 Second Song
            Encore
            03 Final Song
            """,
            ("d1t01_vbr.mp3", 181, null),
            ("d1t01.mp3", 182, null),
            ("d1t02_vbr.mp3", 300, "Second Song"),
            ("d1t02.mp3", 300, null),
            ("d1t03_vbr.mp3", 216, null),
            ("d1t03.mp3", 216, null)
        );

        var result = RecordingExtractor.Parse(input);

        result
            .Tracks.Select(t => t.Title)
            .Should()
            .Equal(
                "First Song",
                "First Song",
                "Second Song",
                "Second Song",
                "Final Song",
                "Final Song"
            );
        result
            .Sets.Should()
            .ContainSingle(s => s.Label == "Encore")
            .Which.StartTrack.Should()
            .Be(5);
        result.Setlist.Select(s => s.Track).Should().Equal(1, 3, 5);
    }

    [Test]
    public void IdenticalFoldersRepeatTheNumberedSongsButNotAShiftedTagOrAnEncoreJump()
    {
        var input = Tape(
            "01 Intro\n02 Waves\n03 Crowd\n04 Fire (e)",
            ("copy/band01.mp3", 38, "June 2020"),
            ("copy/band02.mp3", 264, "Intro"),
            ("copy/band03.mp3", 85, "Waves"),
            ("copy/band04.mp3", 404, "Fire"),
            ("band01.mp3", 38, null),
            ("band02.mp3", 263, null),
            ("band03.mp3", 85, null),
            ("band04.mp3", 405, null)
        );

        var result = RecordingExtractor.Parse(input);

        result.Tracks[1].OriginalTitle.Should().Be("Intro");
        result.Review.Should().Contain(c => c.Track == 2 && c.Proposed == "Waves");
        result
            .Tracks.Skip(4)
            .Select(t => t.Title)
            .Should()
            .Equal("Intro", "Waves", "Crowd", "Fire");
        result
            .Sets.Where(s => s.Label.StartsWith("Encore"))
            .Select(s => s.StartTrack)
            .Should()
            .Equal(4);
    }

    [Test]
    public void ASeparatePerformersFilesDoNotConsumeTheHeadlinersList()
    {
        var input = Tape(
            "Rain\nRipple\nLight\nBird Song",
            ("Opener t01.mp3", 348, "Track 01"),
            ("Opener t02.mp3", 420, "Track 02"),
            ("Artist t01.mp3", 188, null),
            ("Artist t02.mp3", 251, null),
            ("Artist t03.mp3", 365, null),
            ("Artist t04.mp3", 553, null)
        );

        var result = RecordingExtractor.Parse(input);

        result
            .Tracks.Select(t => t.Title)
            .Should()
            .Equal(null, null, "Rain", "Ripple", "Light", "Bird Song");
    }

    [Test]
    public void ASecondShowSummaryCannotDisplaceTheNumberedFiller()
    {
        var result = RecordingExtractor.Parse(
            Tape(
                """
                Disk 3
                Encore
                01) Sleeping Monkey
                02) Rocky Top
                Filler - 10-15-86 Hunt's, Burlington, VT Set 3/E
                3: Run Like an Antelope, Sanity, Anarchy (0:23)
                E: Clod
                03) Run Like An Antelope
                04) Sanity
                05) Anarchy in the UK
                06) Clod
                """,
                ("d3t01.mp3", 400, "Sleeping Monkey"),
                ("d3t02.mp3", 230, "Rocky Top"),
                ("d3t03.mp3", 556, null),
                ("d3t04.mp3", 323, null),
                ("d3t05.mp3", 35, null),
                ("d3t06.mp3", 449, null)
            )
        );

        result
            .Tracks.Skip(2)
            .Select(t => t.Title)
            .Should()
            .Equal("Run Like An Antelope", "Sanity", "Anarchy in the UK", "Clod");
        result.Sets.Should().Contain(s => s.Label == "Filler" && s.StartTrack == 3);
        ShowEnricher.ComparisonIssue(result).Should().NotBeNull();
    }

    [Test]
    public void ATrackListCanEndWithANumericSongFollowedByFootnotes()
    {
        var result = RecordingExtractor.Parse(
            Tape(
                """
                Artist
                1993-09-30
                Austin, TX

                Total Eclipse of the Heart
                Rain
                Light
                #41
                #1 with a guest
                Total running time 35:38
                """,
                ("t01.mp3", 510, null),
                ("t02.mp3", 458, null),
                ("t03.mp3", 525, null),
                ("t04.mp3", 645, null)
            )
        );

        result
            .Tracks.Select(t => t.Title)
            .Should()
            .Equal("Total Eclipse of the Heart", "Rain", "Light", "#41");
    }

    [TestCase("Tuning", 1)]
    [TestCase("Intro", 1)]
    [TestCase("Fire", 3)]
    public void OnlyLeadInsBeforeTheFirstPrintedSetBelongToThatSet(string preceding, int start)
    {
        var tracks = RecordingExtractor
            .Parse(
                Tape(
                    "",
                    ("t01.mp3", 20, "Crowd"),
                    ("t02.mp3", 35, preceding),
                    ("t03.mp3", 300, "Bertha"),
                    ("t04.mp3", 240, "Deal")
                )
            )
            .Tracks.ToArray();
        var heading = new Support(
            Confidence.Exact,
            "Printed heading",
            new Evidence("show.txt", 3, "Set 1")
        );
        var sets = new SetPlacement(tracks, []).Resolve([
            new StartClaim(
                "Set 1",
                3,
                heading,
                StartBasis.LocatedHeading,
                HeadingMatch: HeadingMatch.Duration
            ),
        ]);

        sets.Single(s => s.Label == "Set 1").StartTrack.Should().Be(start);
        sets.Any(s => s.Label == "Soundcheck").Should().Be(start > 1);
    }

    [Test]
    public void ASeparatelyLabeledSoundcheckBeforeAnUnnumberedSetUsesFileZero()
    {
        var result = RecordingExtractor.Parse(
            Tape(
                "Soundcheck\nFire\nSet One\nRain\nIce\nSet Two\nLight",
                ("t00.mp3", 350, null),
                ("t01.mp3", 524, null),
                ("t02.mp3", 1393, null),
                ("t03.mp3", 430, null)
            )
        );

        result.Tracks.Select(t => t.Title).Should().Equal("Fire", "Rain", "Ice", "Light");
        result
            .Sets.Select(s => (s.Label, s.StartTrack))
            .Should()
            .Equal(("Soundcheck", 1), ("Set 1", 2), ("Set 2", 4));
    }

    [Test]
    public void ASeparatelyNumberedSoundcheckCanPlayAfterTheMainShow()
    {
        var result = RecordingExtractor.Parse(
            Tape(
                """
                Disc 1
                Sound Check
                1. Rip It Up
                2. Blue Suede Shoes
                Disc 2
                Set 1
                The Promised Land
                Sugaree
                Disc 3
                Set 2
                Row Jimmy
                Morning Dew
                Comments from the taper
                """,
                ("d1t01.mp3", 231, null),
                ("d1t02.mp3", 444, null),
                ("d2t01.mp3", 549, null),
                ("d2t02.mp3", 676, null),
                ("sndchkt01.mp3", 188, null),
                ("sndchkt02.mp3", 252, null)
            )
        );

        result
            .Tracks.Select(t => t.Title)
            .Should()
            .Equal(
                "The Promised Land",
                "Sugaree",
                "Row Jimmy",
                "Morning Dew",
                "Rip It Up",
                "Blue Suede Shoes"
            );
        result
            .Sets.Select(s => (s.Label, s.StartTrack))
            .Should()
            .Equal(("Set 1", 1), ("Set 2", 3), ("Soundcheck", 5));
        result.Setlist.Select(s => s.Track).Should().Equal(5, 6, 1, 2, 3, 4);
    }

    [Test]
    public void ASecondListConfirmsThatTheSheetSkippedANumberBeforeTheEncore()
    {
        var tape = Tape(
            "Set 2\ns2t01 Drums\ns2t02 Sugar Magnolia\nEncore:\ns2t04 Alabama Getaway >\ns2t05 Brokedown Palace",
            ("s2t01.mp3", 320, "Drums"),
            ("s2t02.mp3", 601, "Sugar Magnolia"),
            ("s2t03.mp3", 313, null),
            ("s2t04.mp3", 264, null)
        );
        var description = new RecordingText(
            "metadata.description",
            "Set 2\nDrums\nSugar Magnolia\nAlabama Getaway >\nBrokedown Palace"
        );

        var result = RecordingExtractor.Parse(
            tape with
            {
                Documents = [.. tape.Documents, description],
            }
        );

        result.Sets.Should().Contain(s => s.Label == "Encore" && s.StartTrack == 3);
        result.Tracks[2].Title.Should().Be("Alabama Getaway");
        result.Tracks[3].Title.Should().Be("Brokedown Palace");
    }

    [Test]
    public void APrintedLocationCannotPadAPartialSongListToTheFileCount()
    {
        var input = Tape(
            "summer festival\nraleigh nc.\n\nCassidy\nRipple",
            ("t01.mp3", 68, null),
            ("t02.mp3", 300, null),
            ("t03.mp3", 213, null),
            ("t04.mp3", 247, null)
        ) with
        {
            Location = "Raleigh, NC",
        };

        var result = RecordingExtractor.Parse(input);

        result.Tracks.Should().OnlyContain(t => t.Title == null);
    }

    [Test]
    public void AnAllCapsSongEndingInARegionCodeIsNotAConflictingCity()
    {
        var input = Tape(
            "RIPPLE\nLEAN ON ME\nDEAL\nBERTHA",
            ("t01.mp3", 251, null),
            ("t02.mp3", 208, null),
            ("t03.mp3", 234, null),
            ("t04.mp3", 325, null)
        ) with
        {
            Location = "Raleigh, NC",
        };

        var result = RecordingExtractor.Parse(input);

        result.Tracks[1].Title.Should().Be("LEAN ON ME");
        result.Venue.Should().BeNull();
    }

    [Test]
    public void APlainListCanStartAfterTheMicrophonesAndEndWithAnInlineEncore()
    {
        var input = Tape(
            "St. Louis, MO\nAKG C460 > V2 > Tascam DA-P1\nJam\nShakedown Street >\nFire On The Mountain\nEncore: Ripple",
            ("t01.mp3", 132, null),
            ("t02.mp3", 570, null),
            ("t03.mp3", 450, null),
            ("t04.mp3", 241, null)
        );

        var result = RecordingExtractor.Parse(input);

        result
            .Tracks.Select(t => t.Title)
            .Should()
            .Equal("Jam", "Shakedown Street", "Fire On The Mountain", "Ripple");
        result.Sets.Should().Contain(s => s.Label == "Encore" && s.StartTrack == 4);
        result.Recording.Kind.Should().Be("AUD");
    }

    [Test]
    public void ASetReferenceInTransferNotesDoesNotHideTheNumberedSongList()
    {
        var input = Tape(
            """
            Set 2: SBD > DAT
            - Set 2 files renamed to match the original transfer
            - Tracked again last week
            Set 1:
            01. Rain
            02. Fire
            Set 2:
            03. Tuning
            04. Ripple
            """,
            ("t01.mp3", 204, null),
            ("t02.mp3", 352, null),
            ("t03.mp3", 48, null),
            ("t04.mp3", 189, null)
        );

        var result = RecordingExtractor.Parse(input);

        result.Tracks.Select(t => t.Title).Should().Equal("Rain", "Fire", "Tuning", "Ripple");
        result.Sets.Last().StartTrack.Should().Be(3);
    }

    [Test]
    public void ABylineAboveSetOneCannotFillTheGapLeftByAnUnlistedTrack()
    {
        var input = Tape(
            "Presented by the festival\nSet One\nRain\nFire\nSet Two\nWaves\nGhost",
            ("t01.mp3", 185, null),
            ("t02.mp3", 300, null),
            ("t03.mp3", 325, null),
            ("t04.mp3", 85, null),
            ("t05.mp3", 204, null)
        );

        var result = RecordingExtractor.Parse(input);

        result.Setlist.Select(s => s.Title).Should().Equal("Rain", "Fire", "Waves", "Ghost");
        result.Tracks.Should().OnlyContain(t => t.Title == null);
    }

    [Test]
    public void APrintedHeadingCanConfirmAFileNumberRestartWithoutDiscLabels()
    {
        var input = Tape(
            "Set One\n1. Rain\n2. Fire\n3. Ghost\nSet Two\n4. Free\n5. Light\n6. Waves",
            ("first-01.mp3", 234, null),
            ("first-02.mp3", 211, null),
            ("first-03.mp3", 414, null),
            ("second-01.mp3", 255, null),
            ("second-02.mp3", 296, null),
            ("second-03.mp3", 315, null)
        );

        var result = RecordingExtractor.Parse(input);

        result
            .Tracks.Select(t => t.Title)
            .Should()
            .Equal("Rain", "Fire", "Ghost", "Free", "Light", "Waves");
        result.Sets.Last().Should().Match<SetStart>(s => s.Label == "Set 2" && s.StartTrack == 4);
    }

    [Test]
    public void AHeadingAloneCannotTurnScrambledFileNumbersIntoTwoSetsInOrder()
    {
        var input = Tape(
            "Set One\n1. Rain\n2. Fire\n3. Ghost\nSet Two\n4. Free\n5. Light\n6. Waves",
            ("first-01.mp3", 234, null),
            ("first-03.mp3", 414, null),
            ("first-04.mp3", 355, null),
            ("second-01.mp3", 255, null),
            ("second-02.mp3", 296, null),
            ("second-03.mp3", 315, null)
        );

        var result = RecordingExtractor.Parse(input);

        result.Tracks[1].Title.Should().NotBe("Fire");
    }

    [Test]
    public void APrintedIndexSeparatesFilesEvenWhenSongTitlesContainCommasAndSegues()
    {
        var result = RecordingExtractor.Parse(
            Tape(
                "{1}Runaway Jim(6:10){2}My Friend, My Friend > Ghost(10:42),{3}E:Fire(4:33)",
                ("t01.mp3", 370, null),
                ("t02.mp3", 642, null),
                ("t03.mp3", 273, null)
            )
        );

        result
            .Tracks.Select(t => t.Title)
            .Should()
            .Equal("Runaway Jim", "My Friend, My Friend > Ghost", "Fire");
        result.Sets.Single(s => s.Label == "Encore").StartTrack.Should().Be(3);
    }

    [Test]
    public void AnAmbiguousEndingDoesNotDiscardTheConsecutiveOpeningTracks()
    {
        var result = RecordingExtractor.Parse(
            Tape(
                "01. Fire\n\uFEFF02. Rain\n03. Ghost\n04. Waves\nEncore\n06. Free\n07. Light",
                ("t01.mp3", 223, null),
                ("t02.mp3", 211, null),
                ("t03.mp3", 414, null),
                ("t04.mp3", 255, null),
                ("t05.mp3", 296, null),
                ("t06.mp3", 315, null)
            )
        );

        result
            .Tracks.Select(t => t.Title)
            .Should()
            .Equal("Fire", "Rain", "Ghost", "Waves", null, null);
        result
            .Setlist.TakeLast(2)
            .Select(t => (t.Title, t.Track))
            .Should()
            .Equal(("Free", (int?)null), ("Light", null));
        result.Sets.Should().NotContain(s => s.Label == "Encore");
    }

    [Test]
    public void OneMistypedNumberDoesNotDiscardAnOtherwiseCompleteList()
    {
        var input = Tape(
            "01. Rain\n02. Fire\n03. Ghost\n03. Free\n05. Light\n06. Waves",
            ("t01.mp3", 234, null),
            ("t02.mp3", 211, null),
            ("t03.mp3", 414, null),
            ("t04.mp3", 255, null),
            ("t05.mp3", 296, null),
            ("t06.mp3", 315, null)
        );

        var result = RecordingExtractor.Parse(input);

        result
            .Tracks.Select(t => t.Title)
            .Should()
            .Equal("Rain", "Fire", "Ghost", "Free", "Light", "Waves");
        result.Tracks[3].Support!.Confidence.Should().Be(Confidence.Likely);
        result.Setlist[3].Evidence.Quote.Should().Be("03. Free");
    }

    [Test]
    public void ARepeatedNumberDoesNotMoveAnExplicitEncoreOntoTheChant()
    {
        var input = Tape(
            """
            Set II
            04. Sugar Magnolia   8:35
            05. Chant   1:01
            Encore
            05. Brokedown Palace   5:42
            """,
            ("t04.mp3", 515, null),
            ("t05.mp3", 61, "Crowd"),
            ("t06.mp3", 342, null)
        );

        var result = RecordingExtractor.Parse(input);

        result.Sets.Should().Contain(s => s.Label == "Encore" && s.StartTrack == 3);
        result.Tracks[2].Title.Should().Be("Brokedown Palace");
    }

    [Test]
    public void ExpandsAMedleyAndRepairsJunkWithoutChangingPlaybackOrder()
    {
        var input = Tape(
            "d1t01.flac: Tuning\nd1t02.flac: Eyes > Drums > Space",
            ("d1t02.mp3", 456, "Gypsy Medley"),
            ("d1t01.mp3", 61, "overall compression ratio)")
        );

        var result = RecordingExtractor.Parse(input);

        result.Tracks.Select(t => t.Title).Should().Equal("Eyes > Drums > Space", "Tuning");
        result.Tracks[0].Parts.Select(p => p.Title).Should().Equal("Eyes", "Drums", "Space");
        result.Tracks[0].OriginalTitle.Should().Be("Gypsy Medley");
        result.Setlist.Select(s => s.Track).Should().Equal(2, 1);
    }

    [Test]
    public void UnnamedTracksCanLocateASongEvenWithAnExtraFileAtTheEnd()
    {
        var input = Tape(
            "Set 1\nTrack 01\nTrack 02 >\nEyes of the World\nTrack 04\nTrack 05",
            ("t01.mp3", 224, null),
            ("t02.mp3", 408, null),
            ("t03.mp3", 573, null),
            ("t04.mp3", 280, null),
            ("t05.mp3", 360, null),
            ("t06.mp3", 302, null)
        );

        var result = RecordingExtractor.Parse(input);

        result
            .Tracks.Select(t => t.Title)
            .Should()
            .Equal(null, null, "Eyes of the World", null, null, null);
        result.Tracks[2].Support!.Confidence.Should().Be(Confidence.Likely);
    }

    [TestCase("Clover, ? (with guests), Fire", "?")]
    [TestCase("Set 1: Clover > ? (with Bob Weir) > Fire", "Bob Weir")]
    public async Task AnUnidentifiedSongOccupiesAFileOnlyWhenTheSheetSupportsThatGap(
        string sheet,
        string proposed
    )
    {
        var input = Tape(
            sheet,
            ("t01.mp3", 302, null),
            ("t02.mp3", 495, null),
            ("t03.mp3", 361, null)
        );
        var answer = new Answer(
            $$$"""
            {"titles":[{"file":1,"title":"Clover","line":1},
                       {"file":2,"title":"{{{proposed}}}","line":1},
                       {"file":3,"title":"Fire","line":1}],"sections":[],"facts":[]}
            """
        );

        var supported = await RecordingExtractor.CompareAsync(input, answer);
        var unsupported = await RecordingExtractor.CompareAsync(
            input with
            {
                Documents = [new RecordingText("show.txt", "Clover, Fire")],
            },
            answer
        );

        supported.Model.Tracks.Select(t => t.Title).Should().Equal("Clover", null, "Fire");
        unsupported.Model.Tracks[2].Title.Should().BeNull();
    }

    [Test]
    public void AnUnknownEncoreSongIsNotTheBreak()
    {
        var input = Tape(
            "01. Deal\n02. Encore: ? (with guest)\n03. Ripple",
            ("t01.mp3", 230, null),
            ("t02.mp3", 120, null),
            ("t03.mp3", 270, null)
        );

        RecordingExtractor
            .Parse(input)
            .Tracks.Select(t => t.Title)
            .Should()
            .Equal("Deal", null, "Ripple");
    }

    [Test]
    public async Task InlineSongNumbersDoNotSplitAnEncore()
    {
        var input = Tape(
            "01. Deal\n02. Crowd\n03. E1: Rain >\n04. E2: Ice >\n05. E3: Fire",
            ("t01.mp3", 230, "Deal"),
            ("t02.mp3", 120, null),
            ("t03.mp3", 270, "E1: Rain >"),
            ("t04.mp3", 250, "E2: Ice >"),
            ("t05.mp3", 245, "E3: Fire")
        );
        var answer = new Answer(
            """
            {"titles":[],"sections":[{"file":4,"label":"Encore 2","line":4},
             {"file":5,"label":"Encore 3","line":0}],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result
            .Combined.Sets.Where(s => s.Label.StartsWith("Encore"))
            .Select(s => s.Label)
            .Should()
            .Equal("Encore");
    }

    [Test]
    public async Task APrintedQuestionMarkDoesNotAccountForAnAdditionalMissingSong()
    {
        var input = Tape(
            "Set 1\nFire\n?\nIce\nRain\nWind",
            ("t01.mp3", 270, null),
            ("t02.mp3", 420, null),
            ("t03.mp3", 245, null),
            ("t04.mp3", 230, null)
        );
        var answer = new Answer(
            """
            {"titles":[{"file":1,"title":"Fire","line":2},
                       {"file":2,"title":"?","line":3},
                       {"file":3,"title":"Ice","line":4},
                       {"file":4,"title":"Wind","line":6}],"sections":[],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Combined.Tracks[3].Title.Should().BeNull();
    }

    [Test]
    public async Task TheSongAndItsSeparateApplauseTimeBelongToOneFile()
    {
        var input = Tape(
            "Disc 1\n01. Sugaree [9:14] [1:02]\n02. Deal [5:40] [0:31]",
            ("d1t01.mp3", 616, null),
            ("d1t02.mp3", 371, null)
        );
        var answer = new Answer(
            """
            {"titles":[{"file":1,"title":"Sugaree","line":2},{"file":2,"title":"Deal","line":3}],
             "sections":[],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Parser.Tracks.Select(t => t.Title).Should().Equal("Sugaree", "Deal");
        result.Model.Tracks.Select(t => t.Title).Should().Equal("Sugaree", "Deal");
    }

    [TestCase(32, "Eyes of the World")]
    [TestCase(294, null)]
    public void AnExtraFileOnlyPositionsSongsWhenItsLengthDistinguishesItFromTheMusic(
        int firstSeconds,
        string? secondTitle
    )
    {
        var input = Tape(
            "Disc 1\nSet One\nEyes of the World\nStella Blue\nBox of Rain",
            ("d1t01.mp3", firstSeconds, null),
            ("d1t02.mp3", 573, null),
            ("d1t03.mp3", 280, null),
            ("d1t04.mp3", 360, null)
        );

        RecordingExtractor.Parse(input).Tracks[1].Title.Should().Be(secondTitle);
    }

    [Test]
    public async Task BlankRowsCountAcrossSetRestartsEvenWhenTagsAndLunaSkipThem()
    {
        var input = Tape(
            "01 Fire\n02\n03 Sky\n04 Ice\n05\n06 Rain\n07 Sun\n08 Moon",
            ("s1t01.mp3", 230, "Fire"),
            ("s1t02.mp3", 315, null),
            ("s1t03.mp3", 321, "Ice"),
            ("s1t04.mp3", 362, null),
            ("s2t01.mp3", 288, "Sun"),
            ("s2t02.mp3", 310, "Moon"),
            ("s2t03.mp3", 275, null),
            ("s2t04.mp3", 305, null)
        );
        var answer = new Answer(
            """
            {"titles":[{"file":2,"title":"Sky","line":3},{"file":4,"title":"Rain","line":6}],
             "sections":[],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        foreach (var reading in new[] { result.Parser, result.Combined })
        {
            reading.Tracks[1].Title.Should().BeNull();
            reading.Tracks[2].Title.Should().Be("Ice");
            reading.Tracks[3].Title.Should().Be("Ice");
            reading.Review.Should().Contain(c => c.Track == 3 && c.Proposed == "Sky");
        }
        result.Proposals.Should().OnlyContain(p => p.WithheldReason != null);
    }

    [Test]
    public async Task AContradictoryFileCodeBeatsACompleteCountAndAModelGuess()
    {
        var input = Tape(
            "d1t01 Alpha\nd1t02 Beta",
            ("d1t03.mp3", 221, null),
            ("d1t04.mp3", 302, null)
        );
        var answer = new Answer(
            """
            {"titles":[{"file":1,"title":"Alpha","line":1},{"file":2,"title":"Beta","line":2}],
            "sections":[],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        foreach (var method in new[] { result.Parser, result.Model, result.Combined })
        {
            method.Tracks.Should().OnlyContain(t => t.Title == null);
            method.Setlist.Select(s => s.Title).Should().Equal("Alpha", "Beta");
            method.Setlist.Should().OnlyContain(s => s.Track == null);
        }
    }

    [TestCase("t01 Fire\nt02 Ice\nt03 Rain", "t", 1)]
    [TestCase("Disc 1\n01 Fire\n02 Ice\n03 Rain", "d1t", 2)]
    public async Task AGapInTheAudioNumbersDoesNotShiftTheRestOfTheSongs(
        string sheet,
        string prefix,
        int line
    )
    {
        var input = Tape(
            sheet,
            ($"{prefix}01.mp3", 303, null),
            ($"{prefix}03.mp3", 299, null),
            ($"{prefix}04.mp3", 327, null)
        );
        var answer = new Answer(
            $$"""
            {"titles":[{"file":1,"title":"Fire","line":{{line}}},{"file":2,"title":"Ice","line":{{line
                + 1}}},
            {"file":3,"title":"Rain","line":{{line + 2}}}],"sections":[],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Model.Tracks.Select(t => t.Title).Should().Equal("Fire", null, null);
        result.Combined.Tracks.Select(t => t.Title).Should().Equal("Fire", "Rain", null);
        result.Combined.Setlist.Select(t => t.Track).Should().Equal(1, null, 2);
    }

    [Test]
    public async Task ANamePrintedInTheVenueHeadingCanStillBeASongOnAnotherLine()
    {
        var input = Tape(
            "The River\nAustin, TX\n\nThe River",
            ("t01.mp3", 26, null),
            ("t02.mp3", 345, null)
        );
        var answer = new Answer(
            """
            {"titles":[{"file":1,"title":"The River","line":1},
                       {"file":2,"title":"The River","line":3}],"sections":[],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Combined.Venue.Should().Be("The River");
        result.Combined.Tracks.Select(t => t.Title).Should().Equal(null, "The River");
        result.Combined.Setlist.Should().ContainSingle().Which.Evidence.Line.Should().Be(4);
    }

    [Test]
    public async Task AFullModelAnswerCannotShiftSongsOverAMissingFirstFile()
    {
        var input = Tape(
            "Set I\nFire\nIce\nRain\nSet II\nLight\nSky",
            ("d1t02.mp3", 305, null),
            ("d1t03.mp3", 299, null),
            ("d2t01.mp3", 327, null),
            ("d2t02.mp3", 340, null)
        );
        var answer = new Answer(
            """
            {"titles":[{"file":1,"title":"Fire","line":2},{"file":2,"title":"Ice","line":3},
             {"file":3,"title":"Rain","line":4},{"file":4,"title":"Light","line":6}],
             "sections":[{"file":4,"label":"Set 2","line":5}],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Model.Tracks.Should().OnlyContain(t => t.Title == null);
        result.Combined.Tracks.Select(t => t.Title).Should().Equal("Ice", "Rain", "Light", "Sky");
        result.Combined.Setlist.First().Track.Should().BeNull();
        result.Combined.Sets.Select(s => s.StartTrack).Should().Equal(1, 3);
    }

    [Test]
    public void EqualCountsDoNotEraseAMissingDiscOpener()
    {
        var input = Tape(
            "Disc 1\n01 Fire\n02 Ice\n03 Rain\n04 Light",
            ("d1t02.mp3", 305, null),
            ("d1t03.mp3", 299, null),
            ("d1t04.mp3", 327, null),
            ("d1t05.mp3", 330, null)
        );

        RecordingExtractor
            .Parse(input)
            .Tracks.Select(t => t.Title)
            .Should()
            .Equal("Ice", "Rain", "Light", null);
    }

    [Test]
    public void AMissingOpeningCannotShiftANamedSetAcrossTheSetBoundary()
    {
        var input = Tape(
            "Set I\nFire\nIce\nSet II\nRain\nLight\nSky",
            ("s1t02.mp3", 305, null),
            ("s1t03.mp3", 299, null),
            ("s2t01.mp3", 327, null),
            ("s2t02.mp3", 340, null)
        );

        var result = RecordingExtractor.Parse(input);

        result.Sets.Should().NotContain(s => s.Label == "Set 2" && s.StartTrack == 2);
        result.Tracks[1].Title.Should().NotBe("Rain");
    }

    [Test]
    public async Task AnUnnumberedListCannotFillAcrossAMissingFile()
    {
        var input = Tape(
            "Set One\nRain\nLight\nIce\nFire",
            ("Venue01.mp3", 310, null),
            ("Venue02.mp3", 367, null),
            ("Venue03.mp3", 423, null),
            ("Venue05.mp3", 590, null)
        );
        var answer = new Answer(
            """
            {"titles":[{"file":1,"title":"Rain","line":2},{"file":2,"title":"Light","line":3},
             {"file":3,"title":"Ice","line":4},{"file":4,"title":"Fire","line":5}],
             "sections":[],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        foreach (var method in new[] { result.Parser, result.Model, result.Combined })
        {
            method.Tracks.Select(t => t.Title).Should().Equal("Rain", "Light", "Ice", null);
            method.Setlist.Last().Title.Should().Be("Fire");
            method.Setlist.Last().Track.Should().BeNull();
        }
    }

    [Test]
    public async Task AFullModelAnswerCanStillSkipASongInOneSet()
    {
        var input = Tape(
            """
            Set the First:
            01 Fire
            02 Ice
            03 Rain
            Set the Second:
            01 Sky
            02 Clouds
            03 Thunder
            04 Snow
            """,
            ("s1t01.mp3", 303, null),
            ("s1t02fixed.mp3", 321, null),
            ("s1t03.mp3", 376, null),
            ("s2t01.mp3", 299, null),
            ("s2t02.mp3", 371, null),
            ("s2t03.mp3", 289, null)
        );
        var answer = new Answer(
            """
            {"titles":[{"file":1,"title":"Fire","line":2},{"file":2,"title":"Ice","line":3},
            {"file":3,"title":"Rain","line":4},{"file":4,"title":"Sky","line":6},
            {"file":5,"title":"Clouds","line":7},{"file":6,"title":"Snow","line":9}],
            "sections":[],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Parser.Tracks.Take(3).Select(t => t.Title).Should().Equal("Fire", "Ice", "Rain");
        result.Combined.Tracks.Skip(3).Should().OnlyContain(t => t.Title == null);
        result
            .Combined.Setlist.Skip(3)
            .Select(s => s.Title)
            .Should()
            .Equal("Sky", "Clouds", "Thunder", "Snow");
        result.Combined.Setlist.Skip(3).Should().OnlyContain(s => s.Track == null);
        result.Proposals.Single(p => p.Position == 5).WithheldReason.Should().NotBeNull();
    }

    [TestCase("AKG 483 (12 ft behind SBD) > Zoom F3", "AUD")]
    [TestCase("Schoeps MK4 [DIN/SBD] > Sony PCM-M10 > WAV", "AUD")]
    [TestCase("SBD Stereo XLR/AKG460 > MixPre 6", "Matrix")]
    [TestCase("SBD patch -> Sony MZ-R50", "SBD")]
    [TestCase("Stereo FOH + Zoom H5 X/Y stage lip", "Matrix")]
    [TestCase("Zoom H2 (midway between stage and soundboard)", "AUD")]
    [TestCase("Realistic PZM Mics + Soundboard > DA-P1 > DAT", "Matrix")]
    [TestCase("SBD + stereo pair (cards, DIN) > recorder", "Matrix")]
    [TestCase("Stage split of instruments and vocals + onstage omnis", "Matrix")]
    [TestCase("SBD > SD cards > FLAC", "SBD")]
    [TestCase("Schoeps > recorder + [CF card patch] SBD > recorder", "Matrix")]
    [TestCase("SBD + AUD > WAV", "Matrix")]
    [TestCase("SBD > AKG 414 > Zoom F3", "Matrix")]
    [TestCase("SBD > CA-9200 > Sony D50", "SBD")]
    [TestCase("AKG 414 > Behringer X32 > Zoom F3", null)]
    [TestCase("Stereo board channels + two ambient microphones", "Matrix")]
    [TestCase("Matrix of SBD and Neumann KM140 > DAT", "Matrix")]
    [TestCase("Tascam DR-07 (internals) > WAV", "AUD")]
    [TestCase("Zoom H6 mounted on mic stand, SR SBD", "AUD")]
    [TestCase("2 microphones + 1SBD > Zoom H6", "Matrix")]
    [TestCase("Tascam DR-07 > WAV", null)]
    [TestCase("DSBD > DAT", "SBD")]
    [TestCase("FM Broadcast > cassette", "FM")]
    [TestCase("Soundboard FM broadcast > home stereo > cassette", "FM")]
    [TestCase("FM? > cassette", null)]
    [TestCase("AM/FM cassette recorder with supplied mic", "AUD")]
    [TestCase("DAT > CD > FLAC", null)]
    [TestCase("SBD? AUD?", null)]
    [TestCase("No SBD available", null)]
    public void TypeDescribesTheSignalThatWasRecorded(string source, string? expected)
    {
        var input = Tape("", ("t01.mp3", 300, "Fire")) with { Source = source };

        RecordingExtractor.Parse(input).Recording.Kind.Should().Be(expected);
    }

    [Test]
    public async Task ACorruptModelValueCannotInvalidateTheWholeRecording()
    {
        var input = Tape(
            "SBD + AKG 460 -> V3\nFirst verse missing.\nNo other flaws noted.",
            ("t01.mp3", 300, "Fire")
        );
        var answer = new Answer(
            """
            {"titles":[],"sections":[],"facts":[
                {"field":"equipment","value":"AKG 460 -\u0000> V3","line":1},
                {"field":"defect","value":"First verse missing.","line":2}]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Model.Recording.Equipment.Should().BeNull();
        result.Model.Recording.Issues.Should().ContainSingle();
    }

    [Test]
    public async Task ALevelAdjustmentAndANegatedFaultDoNotDescribeADefect()
    {
        var input = Tape(
            "Some level adjustments during the first song.\nNo known flaws.\nNo cuts, but there is a dropout in track two.",
            ("t01.mp3", 300, "Fire")
        );
        var answer = new Answer(
            """
            {"titles":[],"sections":[],"facts":[
                {"field":"defect","value":"level adjustments","line":1},
                {"field":"defect","value":"No known flaws","line":2},
                {"field":"defect","value":"dropout","line":3}]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result
            .Combined.Recording.Issues.Should()
            .ContainSingle()
            .Which.Evidence.Line.Should()
            .Be(3);
    }

    [Test]
    public void ADiscussionOfOtherRecordingsDoesNotDescribeThisMix()
    {
        var input = Tape(
            "Source: Onstage microphones > DAT\nBoth the soundboard and audience sources are missing the intro.",
            ("t01.mp3", 310, "Jam")
        );

        RecordingExtractor.Parse(input).Recording.Kind.Should().Be("AUD");
    }

    [Test]
    public async Task AStationOrAnUnconfirmedRigCannotClassifyTheRecording()
    {
        var input = Tape(
            "WBEX 99.9 FM, Athens GA\nUsually an SBD/AUD blend",
            ("t01.mp3", 300, "Light")
        ) with
        {
            Source = "Web signal > Tascam DR-07",
        };
        var answer = new Answer(
            """
            {"titles":[],"sections":[],"facts":[
                {"field":"kind","value":"FM","line":1},
                {"field":"kind","value":"Matrix","line":2}]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Combined.Recording.Kind.Should().BeNull();
        result.Combined.Review.Should().NotContain(c => c.Field == "kind");
    }

    [TestCase("Early: AUD > DAT; Late: SBD + AUD > MixPre", "Matrix")]
    [TestCase("AUD (second set is SBD + audience mics)", "Matrix")]
    [TestCase("Set 1: AUD > DAT & Set 2: SBD > DAT", "SBD")]
    [TestCase("Set 1: SBD > DAT / Set 2: AUD > DAT", "AUD")]
    public void SeparatePartsDoNotConstituteAMatrix(string source, string second)
    {
        var input = Tape("", ("t01.mp3", 300, "Fire")) with { Source = source };

        var result = RecordingExtractor.Parse(input);

        result.Recording.Kind.Should().BeNull();
        result.Review.Should().Contain(c => c.Field == "kind" && c.Proposed == second);
    }

    [Test]
    public async Task ABoardLocationAndAnAudienceMatrixDoNotImplyABoardFeed()
    {
        var input = Tape(
            "Location - SBD\nSource: 4 Mic AUD Matrix\nAKG 460 + Schoeps MK41 > Zoom F8",
            ("t01.mp3", 300, "Fire")
        );
        var answer = new Answer(
            """
            {"titles":[],"sections":[],"facts":[
                {"field":"kind","value":"SBD","line":1},
                {"field":"kind","value":"Matrix","line":2}]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Combined.Recording.Kind.Should().Be("AUD");
        result.Combined.Recording.Mix.Should().Be("4 Mic AUD Matrix");
        result.Combined.Recording.Position.Should().Be("SBD");
        result.Combined.Review.Should().NotContain(c => c.Field == "kind");
    }

    [Test]
    public void TheTapersMicMixExplainsAGenericMatrixTag()
    {
        var input = Tape("Source: 4 Mic AUD Matrix", ("t01.mp3", 305, "Deal")) with
        {
            Source = "Matrix",
        };

        var recording = RecordingExtractor.Parse(input).Recording;

        recording.Kind.Should().Be("AUD");
        recording.Mix.Should().Be("4 Mic AUD Matrix");
        recording.Source.Should().Be("Matrix");
    }

    [Test]
    public void ARepairIsEvidenceForAPatchAndDoesNotMakeTheTapeAMatrix()
    {
        const string source = "SBD > master reel with AUD patch for missing minute";
        var input = Tape("", ("t01.mp3", 300, "Fire")) with { Source = source };

        var recording = RecordingExtractor.Parse(input).Recording;

        recording.Kind.Should().Be("SBD");
        recording.Issues.Should().ContainSingle().Which.Kind.Should().Be("patch");
    }

    [TestCase("Master soundboard and audience tapes > DAT", "SBD", true)]
    [TestCase("Master soundboard and audience tapes > DAT", "SBD", false)]
    [TestCase("Master soundboard and audience tapes > mixdown > DAT", "Matrix", true)]
    public void DistinguishesTheTapesUsedForRepairsFromAContinuousBlend(
        string lineage,
        string expected,
        bool tagged
    )
    {
        const string primary = "Soundboard recording, patched";
        var heading = tagged ? "" : $"Source: {primary}\n";
        var input = Tape(
            $"{heading}Lineage: {lineage}\nPatch tape covers 1:20 to 1:55 during Deal.",
            ("t01.mp3", 355, "Deal")
        ) with
        {
            Source = tagged ? primary : null,
            Lineage = lineage,
        };

        var recording = RecordingExtractor.Parse(input).Recording;

        recording.Kind.Should().Be(expected);
        recording.Issues.Should().ContainSingle().Which.Description.Should().Contain("1:20");
    }

    [TestCase("Original board mix from Jim.", "SBD")]
    [TestCase("The sources were mixed in post.", "Matrix")]
    public async Task ASeparatePatchSourceExplainsTheSecondFeed(string note, string expected)
    {
        var input = Tape(
            $"SBD Source: SBD > DAT\nAUD Source: Neumann KM184 > DAT\nAudience patch at d2t04 0:00 through 0:56.\n{note}",
            ("t01.mp3", 355, "Deal")
        ) with
        {
            Source = "SBD > DAT",
        };

        var answer = new Answer(
            """
            {"titles":[],"sections":[],"facts":[{"field":"kind","value":"AUD","line":2},
            {"field":"equipment","value":"Neumann KM184","line":2}]}
            """
        );
        var result = (await RecordingExtractor.CompareAsync(input, answer)).Combined;

        result.Recording.Kind.Should().Be(expected);
        if (expected == "SBD")
        {
            result.Recording.Equipment.Should().BeNull();
        }
        result.Recording.Issues.Should().ContainSingle().Which.Description.Should().Contain("0:56");
        result.Review.Should().NotContain(c => c.Field == "kind");
    }

    [TestCase("The sources were mixed in post.", "Matrix")]
    [TestCase("WAV > editor (mix, resample) > FLAC", "Matrix")]
    [TestCase("Transfer: Source 1 + Source 2 > editor > FLAC", "Matrix")]
    [TestCase("They are separate recordings.", null)]
    [TestCase("These sources were never mixed together.", null)]
    [TestCase("Original board mix from Jim.", null)]
    public void TwoInputsNeedEvidenceOfAMix(string note, string? expected)
    {
        var tape = Tape(
            $"Source 1: SBD > DAT\nSource 2: Schoeps MK4 > DAT\n{note}",
            ("t01.mp3", 300, "Fire")
        );

        var result = RecordingExtractor.Parse(tape);

        result.Recording.Kind.Should().Be(expected);
        result.Review.Any(c => c.Field == "kind").Should().Be(expected == null);
    }

    [Test]
    public async Task AnAlternateMatrixLinkDoesNotChangeTheFeedWeHave()
    {
        var tape = Tape(
            "SBD matrix recording here:\nhttps://example.org/other",
            ("t01.mp3", 301, "Fire")
        ) with
        {
            Source = "Schoeps MK4 > Zoom F6",
        };
        var answer = new Answer(
            """
            {"titles":[],"sections":[],"facts":[{"field":"kind","value":"Matrix","line":1}]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(tape, answer);

        result.Combined.Recording.Kind.Should().Be("AUD");
        result.Combined.Recording.Mix.Should().BeNull();
    }

    [Test]
    public void SourceTagSuppliesCaptureHardwareAndPlacementWithoutLosingTheOriginalChain()
    {
        const string source = "DPA 4022 (FOB, row 9) > MixPre-6 > WAV > FLAC";
        var input = Tape("", ("t01.mp3", 305, "Bird Song")) with { Source = source };

        var recording = RecordingExtractor.Parse(input).Recording;

        recording.Source.Should().Be(source);
        recording.Equipment.Should().Be("DPA 4022 (FOB, row 9) > MixPre-6");
        recording.Position.Should().Be("FOB, row 9");
        recording.Evidence["equipment"].Should().Be(new Evidence("metadata.source", 0, source));
        recording.Evidence["position"].Should().Be(recording.Evidence["equipment"]);
    }

    [Test]
    public void ATransferDeckIsNotTheMicrophoneRigAndAnArrayPatternIsNotAPlace()
    {
        var input = Tape(
            "Transfer: Sony R500 > Tascam DA-3000 > WAV\nSchoeps MK4 (DIN) -> Sonosax SX-R4+\n01 Front Row",
            ("t01.mp3", 245, "Front Row")
        );

        var recording = RecordingExtractor.Parse(input).Recording;

        recording.Equipment.Should().Be("Schoeps MK4 (DIN) -> Sonosax SX-R4+");
        recording.Evidence["equipment"].Line.Should().Be(2);
        recording.Position.Should().BeNull();
    }

    [Test]
    public async Task APlaybackChainAndASeparatePatchCannotSupplyTheMainRecordingSetup()
    {
        var tape = Tape(
            "Source: SBD > DAT > Sony R500 > Sound Devices 722\nPatch: AKG 460 (FOB) > Zoom F3\nLocation: Athens, GA",
            ("t01.mp3", 328, "Morning Dew")
        );
        var answer = new Answer(
            """
            {"titles":[],"sections":[],"facts":[
                {"field":"equipment","value":"Sony R500","line":1},
                {"field":"position","value":"FOB","line":2}]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(tape, answer);

        result.Combined.Recording.Equipment.Should().BeNull();
        result.Combined.Recording.Position.Should().BeNull();
        result.Combined.Recording.Kind.Should().Be("SBD");
    }

    [Test]
    public async Task ToolsAreNotContributorsAndALiveFeedIsNotARepair()
    {
        var input = Tape(
            "Transfer: Zoom H4n\nMastered in Adobe Audition\nThanks to the engineer for the SBD patch.\nRemastered by Riverside Studio (summer 2021)",
            ("t01.mp3", 305, "Bird Song")
        );
        var answer = new Answer(
            """
            {"titles":[],"sections":[],"facts":[
                {"field":"transfer","value":"Zoom H4n","line":1},
                {"field":"mastering","value":"Adobe Audition","line":2},
                {"field":"patch","value":"SBD patch","line":3},
                {"field":"mastering","value":"Remastered by Riverside Studio (summer 2021)","line":4}]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result
            .Combined.Recording.Credits.Should()
            .ContainSingle()
            .Which.Name.Should()
            .Be("Riverside Studio");
        result.Combined.Recording.Issues.Should().BeEmpty();
    }

    [Test]
    public void AShorterCreditDoesNotAddAPersonAndACombinedVenueCanSupplyTheCity()
    {
        var input = Tape("Taped by Tony D\nTransferred by Jamie", ("t01.mp3", 300, "Intro")) with
        {
            Venue = "Kohl Center, Madison, WI",
            Taper = "Tony DeStefanis",
            Transferer = "Unknown",
        };

        var result = RecordingExtractor.Parse(input);
        result.Venue.Should().Be(input.Venue);
        result.Location.Should().Be("Madison, WI");
        result
            .Recording.Credits.Select(c => (c.Role, c.Name))
            .Should()
            .Equal(("taper", "Tony DeStefanis"), ("transfer", "Jamie"));
    }

    [Test]
    public async Task PatchSheetDoesNotCreditTheWholeRecordingOrHideTheNextDocument()
    {
        var input = Tape("", ("t01.mp3", 210, "Bird Song")) with
        {
            Documents =
            [
                new RecordingText(
                    "show.txt",
                    "Encore from a different source:\nSet 2\nTaped by: Jane Smith"
                ),
                new RecordingText("transfer.txt", "Transferred by: Bob Jones"),
            ],
        };
        var answer = new Answer(
            """
            {"titles":[],"sections":[],"facts":[{"field":"taper","value":"Jane Smith","line":3}]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result
            .Combined.Recording.Credits.Select(c => (c.Role, c.Name))
            .Should()
            .Equal(("transfer", "Bob Jones"));
    }

    [Test]
    public async Task ALocationReadingDropsSentencePunctuationAndKeepsTheOriginalLine()
    {
        var input = Tape("City: Atlanta, GA.", ("t01.mp3", 221, "Bird Song"));
        var answer = new Answer(
            """
            {"titles":[],"sections":[],"facts":[{"field":"location","value":"Atlanta, GA.","line":1}]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Model.Location.Should().Be("Atlanta, GA");
        result.Readings.Model.Single().Evidence.Quote.Should().Be("City: Atlanta, GA.");
        result.Parser.Location.Should().Be(result.Model.Location);
        result.Combined.Review.Should().BeEmpty();
    }

    [Test]
    public async Task ReviewRetainsAgreementAndAlternativesBeforeTagsWin()
    {
        var input = Tape(
            "Taped by Jamie\nLineage: DAT > WAV\nVenue: Other Hall",
            ("t01.mp3", 221, "Bird Song")
        ) with
        {
            Taper = "Jamie",
            Lineage = "DAT > WAV > FLAC",
            Venue = "Main Hall",
        };
        var answer = new Answer(
            """
            {"titles":[],"sections":[],"facts":[{"field":"venue","value":"Other Hall","line":3}]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Combined.Recording.Credits.Should().ContainSingle().Which.Name.Should().Be("Jamie");
        result
            .Readings.Parser.Should()
            .Contain(r => r.Field == "taper" && r.MatchesArchive == true);
        result.Combined.Recording.Lineage.Should().Be("DAT > WAV > FLAC");
        result
            .Readings.Parser.Should()
            .Contain(r =>
                r.Field == "lineage" && r.Value == "DAT > WAV" && r.MatchesArchive == false
            );
        result.Combined.Venue.Should().Be("Main Hall");
        result
            .Readings.Model.Should()
            .ContainSingle()
            .Which.Should()
            .Be(
                new FieldReading(
                    "venue",
                    "Other Hall",
                    new Evidence("show.txt", 3, "Venue: Other Hall"),
                    false
                )
            );
    }

    [Test]
    public async Task AReferenceMustSupportTheSpecificClaim()
    {
        var input = Tape(
            "Set 2\nThanks to Alex\nSBD patch on track 2\nRecorded by Jamie. Transferred by Chris. Thanks to Sam.",
            ("t01.mp3", 221, "Bird Song"),
            ("t02.mp3", 304, "Truckin'")
        ) with
        {
            Source = "Audience",
        };
        var answer = new Answer(
            """
            {"titles":[],"sections":[{"file":2,"label":"Encore","line":1}],
             "facts":[{"field":"taper","value":"Alex","line":2},{"field":"kind","value":"SBD","line":3},
                {"field":"taper","value":"Jamie","line":4},{"field":"taper","value":"Chris","line":4},
                {"field":"transfer","value":"Jamie","line":4},{"field":"taper","value":"Sam","line":4},
                {"field":"patch","value":"SBD patch on track 2","line":3}]}
            """
        );

        var comparison = await RecordingExtractor.CompareAsync(input, answer);
        var result = comparison.Model;

        result.Sets.Should().BeEmpty();
        result.Recording.Kind.Should().Be("AUD");
        result.Recording.Issues.Should().ContainSingle().Which.Kind.Should().Be("patch");
        result.Recording.Credits.Should().ContainSingle().Which.Name.Should().Be("Jamie");
        comparison
            .Combined.Recording.Credits.Select(c => (c.Role, c.Name))
            .Should()
            .BeEquivalentTo(new[] { ("taper", "Jamie"), ("transfer", "Chris") });
    }

    [TestCase("{0}.wav: Verify OK, wrote 95525083 bytes, ratio=0.654")]
    [TestCase("{0}.flac: tested ok (file is decodable without error).")]
    [TestCase("{0}.flac: successfully fixed/rewritten to '{0}-fixed.flac'.")]
    [TestCase("{0}.flac:ffa12345678bcdef1234567890abcde f")]
    [TestCase("{0}.flac: Compiled by Chris ([removed])")]
    [TestCase("DR18  -0.11 dB   -20.92 dB   5:16  {0}-Live")]
    public void EncodingLogsAndRecordingCreditsAreNotSongsEvenWhenEveryFileMatches(string format)
    {
        var tape = Tape(
            """
            Recorded by Pat
            Stage lip ORTF
            Schoeps MK4 > recorder
            Jamie - Bass
            Jules - Drums
            """,
            ("s1t01.mp3", 224, null),
            ("s1t02.mp3", 236, null),
            ("s1t03.mp3", 337, null),
            ("s1t04.mp3", 442, null)
        );
        var log = string.Join(
            "\n",
            tape.Files.Select(f => string.Format(format, Path.GetFileNameWithoutExtension(f.Name)))
        );

        var result = RecordingExtractor.Parse(
            tape with
            {
                Documents = [.. tape.Documents, new RecordingText("encode.txt", log)],
            }
        );

        result.Tracks.Should().OnlyContain(t => t.Title == null);
        result.Setlist.Should().BeEmpty();
    }

    [Test]
    public void ExportedFileColumnsAreEvidenceButOnlyTheSongGoesInTheTitle()
    {
        var result = RecordingExtractor.Parse(
            Tape(
                """
                01. Intro.WAV4.4 MB<img src="icon.png" />
                02. Help On The Way     show.d1t02.shn
                03. Slipknot!.wav
                """,
                ("d1t01.mp3", 90, null),
                ("d1t02.mp3", 250, null),
                ("d1t03.mp3", 230, null)
            )
        );

        result.Tracks.Select(t => t.Title).Should().Equal("Intro", "Help On The Way", "Slipknot!");
        result.Tracks[1].Support!.Evidence.Quote.Should().Contain("show.d1t02.shn");
    }

    [Test]
    public async Task ARecorderCodeAndALyricHintDoNotNameASong()
    {
        var tape = Tape(
            """
            01. dw2023-08-18dpa4022-01
            02. unknown (wilmington, washington, detroit city)
            03. Unknown Legend
            04. Unknown 'we stand in line...' [04:03]
            05. unknown Eddie Hazel song
            """,
            ("t01.mp3", 321, null),
            ("t02.mp3", 260, null),
            ("t03.mp3", 217, null),
            ("t04.mp3", 243, null),
            ("t05.mp3", 530, null)
        );
        var answer = new Answer(
            """
            {"titles":[{"file":1,"title":"dw2023-08-18dpa4022-01","line":1},
            {"file":2,"title":"unknown (wilmington, washington, detroit city)","line":2},
            {"file":4,"title":"we stand in line","line":4},
            {"file":5,"title":"unknown Eddie Hazel song","line":5}],"sections":[],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(tape, answer);

        result
            .Combined.Tracks.Select(t => t.Title)
            .Should()
            .Equal(null, null, "Unknown Legend", null, null);
        result.Proposals.Should().OnlyContain(p => p.WithheldReason != null);
    }

    [TestCase("Fire", 1, "Fire", 1)]
    [TestCase("Cassidy", 2, "Fire", 1)]
    public async Task CountingCitationsCannotPlaceRepeatedOrReversedRows(
        string first,
        int a,
        string second,
        int b
    )
    {
        var input = Tape(
            "Fire\nCassidy\nAlabama",
            ("t01.mp3", 310, null),
            ("t02.mp3", 315, null),
            ("t03.mp3", 330, null)
        );
        var answer = new Answer(
            $$"""
            {"titles":[{"file":1,"title":"{{first}}","line":{{a}}},{"file":2,"title":"{{second}}","line":{{b}}},
            {"file":3,"title":"Alabama","line":3}],"sections":[],"facts":[]}
            """
        );
        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Model.Tracks.Select(t => t.Title).Should().Equal(null, null, "Alabama");
        result.Proposals.Count(t => t.WithheldReason != null).Should().Be(2);
        var printed = a == b ? new[] { "Fire", "Alabama" } : new[] { "Fire", "Cassidy", "Alabama" };
        result.Model.Setlist.Select(t => t.Title).Should().Equal(printed);
    }

    [Test]
    public async Task ASetOutroIsNeitherAHeadingNorAJump()
    {
        var input = Tape(
            "01 Cassidy\n02 Set II Outro",
            ("t01.mp3", 310, "Cassidy"),
            ("t02.mp3", 90, "Set II Outro")
        );
        var answer = new Answer(
            """
            {"titles":[],"sections":[{"file":2,"label":"Set II","line":2}],"facts":[]}
            """
        );

        var comparison = await RecordingExtractor.CompareAsync(input, answer);

        comparison.Combined.Sets.Should().BeEmpty();
        comparison.SectionProposals.Single().WithheldReason.Should().NotBeNull();
    }

    [Test]
    public async Task AModelJumpCannotSkipItsOwnNumberedOpener()
    {
        var input = Tape(
            "01 Fire\nEncore\n02 Cassidy\n03 Alabama",
            ("t01.mp3", 310, null),
            ("t02.mp3", 315, null),
            ("t03.mp3", 330, null)
        );
        var answer = new Answer(
            """
            {"titles":[{"file":1,"title":"Fire","line":1},{"file":2,"title":"Cassidy","line":3},
            {"file":3,"title":"Alabama","line":4}],"sections":[{"file":3,"label":"Encore","line":2}],"facts":[]}
            """
        );
        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Model.Sets.Should().NotContain(s => s.StartTrack == 3);
        result.SectionProposals.Single().WithheldReason.Should().NotBeNull();
        result.Combined.Sets.Single(s => s.Label == "Encore").StartTrack.Should().Be(2);
    }

    [Test]
    public void AnExplicitTrackCodeKeepsNumericSongsInTheTitle()
    {
        var tape = Tape(
            "",
            ("ph2022-06-05d1t01_46_Days.mp3", 361, null),
            ("ph2022-06-05d1t02-555.mp3", 422, null),
            ("ph2022-06-05d1t03-04.mp3", 422, null)
        );

        var result = RecordingExtractor.Parse(tape);

        result.Tracks.Select(t => t.Title).Should().Equal("46 Days", "555", null);
        TrackCode.FromFile(tape.Files[1].Name).Should().Be(new TrackCode(1, null, 2));
    }

    [TestCase("Set 1\nFire\nCassidy\nAlabama", "Set 1\nFire\nWharf Rat\nAlabama")]
    [TestCase("01 Fire\n02 Grace\n03 Alabama", "01 Fire\n02 Amazing Grace\n03 Alabama")]
    [TestCase("01 Fire\n02 Rain\n03 Alabama", "01 Fire\n02 Pain\n03 Alabama")]
    [TestCase(
        "01 Fire\n02 St. Stephen\n03 Alabama",
        "01 Fire\n02 St. Stephen > The Eleven\n03 Alabama"
    )]
    public void DocumentOrderCannotSettleConflictingNames(string first, string second)
    {
        var input = Tape(
            "",
            ("t01.mp3", 303, null),
            ("t02.mp3", 307, null),
            ("t03.mp3", 256, null)
        );
        RecordingText[] notes = [new("metadata.description", first), new("show.txt", second)];
        foreach (var documents in new[] { notes, notes.Reverse().ToArray() })
        {
            var result = RecordingExtractor.Parse(input with { Documents = documents });

            result.Tracks.Select(t => t.Title).Should().Equal("Fire", null, "Alabama");
            result.Review.Count(r => r.Field == "title" && r.Track == 2).Should().Be(2);
        }
    }

    [Test]
    public void AnIdenticalListWithoutSegueMarksCannotFlattenAMedley()
    {
        var tape = Tape(
            "",
            ("t01.mp3", 303, null),
            ("t02.mp3", 407, null),
            ("t03.mp3", 306, null)
        ) with
        {
            Documents =
            [
                new("metadata.description", "01 Cassidy\n02 Martian Monster The Wedge\n03 Rain"),
                new("show.txt", "01 Cassidy\n02 Martian Monster > The Wedge\n03 Rain"),
            ],
        };

        var track = RecordingExtractor.Parse(tape).Tracks[1];

        track.Title.Should().Be("Martian Monster > The Wedge");
        track.Parts.Select(part => part.Title).Should().Equal("Martian Monster", "The Wedge");
    }

    [Test]
    public void MatchingTimesLocateTheFileButCannotSettleTwoNames()
    {
        var tape = Tape(
            "",
            ("t01.mp3", 303, null),
            ("t02.mp3", 307, null),
            ("t03.mp3", 256, null)
        ) with
        {
            Documents =
            [
                new(
                    "metadata.description",
                    "1. Opening [5:03]\n2. Sundowning [5:07]\n3. Finale [4:16]"
                ),
                new("show.txt", "1. Opening [5:03]\n2. Sweet Memories [5:07]\n3. Finale [4:16]"),
            ],
        };

        var result = RecordingExtractor.Parse(tape);

        result.Tracks.Select(t => t.Title).Should().Equal("Opening", null, "Finale");
        result.Setlist.Select(s => s.Track).Should().Equal(1, null, 3);
        result
            .Review.Where(r => r.Track == 2)
            .Select(r => r.Proposed)
            .Should()
            .BeEquivalentTo("Sundowning", "Sweet Memories");

        var other = Tape(
            "",
            ("1.mp3", 303, "Opening"),
            ("2.mp3", 307, "Sunshine"),
            ("3.mp3", 256, "Finale")
        );
        var peer = new ArchiveTake(
            1,
            1,
            RecordingExtractor.Parse(other with { Identifier = "peer" })
        );
        var enriched = ShowEnricher.Enrich([new ArchiveTake(1, 1, result), peer])[0];

        enriched.Tracks[1].Title.Should().BeNull();
        enriched
            .Review.Should()
            .Contain(c => c.OtherIdentifier == "peer" && c.Proposed == "Sunshine");
    }

    [Test]
    public void TheSecondMixCanReuseNamesOnlyWhenAllDurationsAgree()
    {
        var tape = Tape(
            "",
            ("mix1t01.mp3", 240, "Althea"),
            ("mix1t02.mp3", 36, "Tuning"),
            ("mix1t03.mp3", 142, "Deal"),
            ("mix1t04.mp3", 285, "Brokedown Palace"),
            ("mix2t01.mp3", 240, null),
            ("mix2t02.mp3", 36, null),
            ("mix2t03.mp3", 142, null),
            ("mix2t04.mp3", 285, null)
        );

        var result = RecordingExtractor.Parse(tape);
        result
            .Tracks.Skip(4)
            .Select(t => t.Title)
            .Should()
            .Equal("Althea", "Tuning", "Deal", "Brokedown Palace");
        result.Sets.Should().BeEmpty();

        var different = tape with
        {
            Files = [.. tape.Files.Take(7), tape.Files[7] with { Seconds = 301 }],
        };
        RecordingExtractor.Parse(different).Tracks[4].Title.Should().BeNull();
    }

    [Test]
    public void AGapOnOneCassetteSideDoesNotShiftLaterSongs()
    {
        var input = Tape(
            "1. Red\n2. Blue\n3. Green\n4. Gold\n5. Silver",
            ("tape-a01.mp3", 190, null),
            ("tape-a03.mp3", 299, null),
            ("tape-b01.mp3", 230, null),
            ("tape-b02.mp3", 387, null)
        );

        var result = RecordingExtractor.Parse(input);

        result.Tracks.Select(t => t.Title).Should().Equal("Red", "Green", "Gold", "Silver");
        result.Setlist.Select(t => t.Track).Should().Equal(1, null, 2, 3, 4);
    }

    [Test]
    public async Task APrintedSequenceCanFollowTheTapeSidesEvenWhenSideBPlaysFirst()
    {
        var tape = Tape(
            "1) Intro\n2) Bertha\n3) Deal\n4) Althea\n5) Stella Blue",
            ("show-b01.mp3", 260, null),
            ("show-b02.mp3", 345, null),
            ("show-a01.mp3", 21, null),
            ("show-a02.mp3", 320, null),
            ("show-a03.mp3", 235, null)
        );
        var response = new Answer(
            """
            {"titles":[{"file":1,"title":"Intro","line":1}],"sections":[],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(tape, response);

        result.Model.Tracks[0].Title.Should().BeNull();
        result
            .Combined.Tracks.Select(t => t.Title)
            .Should()
            .Equal("Althea", "Stella Blue", "Intro", "Bertha", "Deal");
        result.Combined.Setlist.Select(t => t.Track).Should().Equal(3, 4, 5, 1, 2);
    }

    [Test]
    public void TheMainShowCanFollowANamedSetWithoutCountingADiscChange()
    {
        var tape = Tape(
            "VIP Acoustic Set:\n01. Bird Song\n02. Ripple\nSet 1/2\n03. Intro\n04. Deal\nSet One continued:\n05. Bertha\nSet 2/2\n06. Shakedown Street",
            ("t01.mp3", 245, "Bird Song"),
            ("t02.mp3", 253, "Ripple"),
            ("t03.mp3", 30, "Intro"),
            ("t04.mp3", 280, "Deal"),
            ("t05.mp3", 307, "Bertha"),
            ("t06.mp3", 655, "Shakedown Street")
        );

        var sets = RecordingExtractor.Parse(tape).Sets;

        sets.Select(s => (s.Label, s.StartTrack))
            .Should()
            .Equal(("VIP Acoustic Set", 1), ("Set 1", 3), ("Set 2", 6));
    }

    [Test]
    public void AParenthesizedEncoreMarkerStartsAfterTheBanter()
    {
        var tape = Tape(
            "[01] Deal (04:00.02)\n[02] Encore break/banter (01:00.00)\n[03] (E)Quinn the Eskimo (03:30.10)",
            ("t01.mp3", 240, null),
            ("t02.mp3", 60, null),
            ("t03.mp3", 210, null)
        );

        var result = RecordingExtractor.Parse(tape);

        result.Tracks[2].Title.Should().Be("Quinn the Eskimo");
        result.Sets.Select(s => s.StartTrack).Should().Equal(1, 3);
    }

    [Test]
    public void NamedFilesAnchorTwoInterleavedDiscsWithRepeatedNumbers()
    {
        var result = RecordingExtractor.Parse(
            Tape(
                "Set 1\n01. Pickin Up The Pieces\n02. Blight\nSet 2\n01. She Caught The Katy\n02. Better Off",
                ("t01 - Pickin Up The Pieces.mp3", 240, "Pickin Up The Pieces"),
                ("t01 - She Caught The Katy.mp3", 310, "Blight"),
                ("t02 - Better Off.mp3", 220, "She Caught The Katy"),
                ("t02 - Blight.mp3", 280, "Better Off")
            )
        );
        result.Setlist.Select(s => s.Track).Should().Equal(1, 4, 2, 3);
    }

    [Test]
    public void DottedTimesConfirmTheDiscOrderWithoutReorderingThePlayer()
    {
        var tape = Tape(
            "CD 1\nCrowd   1.32\nHelp on the Way   3.44\nSlipknot   5.24\nSmokestack Lightning   4.52",
            ("d1t01.mp3", 92, "Crowd"),
            ("d1t04.mp3", 292, "Help on the Way"),
            ("d1t02.mp3", 224, null),
            ("d1t03.mp3", 324, null)
        );

        var result = RecordingExtractor.Parse(tape);

        result.Setlist.Select(s => s.Track).Should().Equal(1, 3, 4, 2);
        result
            .Tracks.Select(t => t.Title)
            .Should()
            .Equal("Crowd", "Smokestack Lightning", "Help on the Way", "Slipknot");
        result.Tracks[1].OriginalTitle.Should().Be("Help on the Way");
        result.Tracks[1].Action.Should().Be(TitleAction.CorrectShift);
        result.Tracks[1].Placement.Should().Be(HeadingMatch.Duration);
    }

    [Test]
    public void FootnotesOnDurationsLeaveOnlyThePrintedSongNames()
    {
        var tape = Tape(
            """
            D1T01: 555 04:36*
            D1T02: 07:43**
            D1T03: #41 [05:43]#
            ** Power outage during the first set
            """,
            ("d1t01.mp3", 276, null),
            ("d1t02.mp3", 463, null),
            ("d1t03.mp3", 343, null)
        );

        var result = RecordingExtractor.Parse(tape);

        result.Tracks.Select(t => t.Title).Should().Equal("555", null, "#41");
        result.Setlist.Select(s => s.Title).Should().Equal("555", "#41");
    }

    [Test]
    public async Task CueOffsetsAndGenericLabelsAreNotSongsEvenWhenEveryDurationMatches()
    {
        var tape = Tape(
            """
            1    1     00:00:00.00   00:05:20.01   00:05:20.01
            2    1     00:05:20.01   00:09:25.02   00:04:05.01
            3    1     00:09:25.02   00:13:52.03   00:04:27.01
            """,
            ("t01.mp3", 320, null),
            ("t02.mp3", 245, null),
            ("t03.mp3", 267, null)
        );
        var response = new Answer(
            """
            {"titles":[{"file":1,"title":"Track One","line":4},
                       {"file":2,"title":"00:05:20.01","line":2}],"sections":[],"facts":[]}
            """
        );
        var result = await RecordingExtractor.CompareAsync(
            tape with
            {
                Documents =
                [
                    .. tape.Documents,
                    new RecordingText("labels.txt", "01 Track One\n02 Track Two\n03 Track Three"),
                ],
            },
            response
        );

        result.Combined.Tracks.Should().OnlyContain(t => t.Title == null);
        result.Proposals.Should().OnlyContain(p => p.WithheldReason != null);
    }

    [Test]
    public void OnlyAConsecutiveSeriesSeparatesJoinedNumbersFromNames()
    {
        var tape = Tape(
            "",
            ("01Chameleon.mp3", 308, null),
            ("02Overture.mp3", 311, "Existing tag"),
            ("03Track03.mp3", 433, null)
        );

        var tracks = RecordingExtractor.Parse(tape).Tracks;
        tracks.Select(t => t.Title).Should().Equal("Chameleon", "Existing tag", null);
        tracks[0].Action.Should().Be(TitleAction.ReadFilename);

        var unrelated = tape with
        {
            Files = [tape.Files[0], tape.Files[1], tape.Files[2] with { Name = "77Track.mp3" }],
        };
        RecordingExtractor.Parse(unrelated).Tracks[0].Title.Should().BeNull();
    }

    [Test]
    public void AListOfLinksWithTheRightCountCannotSupplyTrackNames()
    {
        var tape = Tape(
            "band.com\nlisten\narchive.org/details/artist\nwatch",
            ("live_01_The_Wheel.mp3", 303, null),
            ("live_02_Unknown.mp3", 153, null),
            ("live_03_Deal.mp3", 481, null),
            ("live_04_I_Know_You_Rider.mp3", 424, null)
        );
        var result = RecordingExtractor.Parse(tape);

        result
            .Tracks.Select(t => t.Title)
            .Should()
            .Equal("The Wheel", null, "Deal", "I Know You Rider");
        result.Setlist.Should().BeEmpty();
    }

    [Test]
    public void RepeatedFileIndicesAreSeparateFromNumbersInASongName()
    {
        var input = Tape(
            "01 Jam\n02 46 Days\n03 Fire\n04 Ice",
            ("01 01 Jam.mp3", 313, null),
            ("02 46 Days.mp3", 302, null),
            ("03 03 Fire.mp3", 350, null),
            ("d2t01 04 Ice.mp3", 330, null)
        );

        var result = RecordingExtractor.Parse(input);

        result.Tracks.Select(t => t.Title).Should().Equal("Jam", "46 Days", "Fire", "Ice");
        result.Review.Should().NotContain(c => c.Field == "title");
    }

    [Test]
    public void AFileIndexDoesNotSwallowThePartNumberOfASong()
    {
        var tape = Tape(
            "",
            ("1.1 Little Things.mp3", 432, null),
            ("1.2 Blues for Brian.mp3", 514, null),
            ("03. Beneath a Sea of Stars Part 1 >.mp3", 490, null)
        );

        var tracks = RecordingExtractor.Parse(tape).Tracks;

        tracks
            .Select(t => t.Title)
            .Should()
            .Equal("Little Things", "Blues for Brian", "Beneath a Sea of Stars Part 1 >");
        tracks.Should().OnlyContain(t => t.Action == TitleAction.ReadFilename);
    }

    [Test]
    public void ASetMayContinueAcrossDiscsAndIncludeAnUnlistedTuningFile()
    {
        var tape = Tape(
            "Set I\nBertha\nDeal\nSet IIa\nEyes\nDrums\nDisc 3/Set IIb\nSpace\nStella Blue",
            ("s1t01.mp3", 375, "Bertha"),
            ("s1t02.mp3", 311, "Deal"),
            ("s2t01.mp3", 29, "Tuning"),
            ("s2t02.mp3", 543, "Eyes"),
            ("s2t03.mp3", 450, "Drums"),
            ("s2t04.mp3", 387, "Space"),
            ("s2t05.mp3", 467, "Stella Blue")
        );

        var sets = RecordingExtractor.Parse(tape).Sets;

        sets.Select(s => (s.StartTrack, s.Label)).Should().Equal((1, "Set 1"), (3, "Set 2"));
    }

    [Test]
    public void JoinedNumbersNeedAFileSequenceAndNeverImplyAnotherSet()
    {
        var tape = Tape(
            "101:Backwater Voodoo\n102:\n103:Lodi\n201:Dixie Chicken",
            ("101backwater voodoo.mp3", 350, null),
            ("102.mp3", 275, null),
            ("103lodi.mp3", 245, null),
            ("201dixie chicken.mp3", 400, null)
        );

        var result = RecordingExtractor.Parse(tape);

        result
            .Tracks.Select(t => t.Title)
            .Should()
            .Equal("Backwater Voodoo", null, "Lodi", "Dixie Chicken");
        result.Sets.Should().BeEmpty();
        result.Setlist.Select(s => s.Track).Should().Equal(1, 3, 4);
    }

    [TestCase("t01.mp3", "t02.mp3", "Set II: Scarlet Begonias")]
    [TestCase("s2t01.mp3", "s2t02.mp3", "Scarlet Begonias")]
    public void ARecordingCanBeginAtTheSecondSet(string first, string second, string tag)
    {
        var tape = Tape(
            "",
            (first, 729, tag),
            (second, 543, "Fire on the Mountain"),
            ("t03.mp3", 347, "Encore: Ripple")
        );

        var sets = RecordingExtractor.Parse(tape).Sets;

        sets.Select(s => (s.StartTrack, s.Label)).Should().Equal((1, "Set 2"), (3, "Encore"));
    }

    [Test]
    public void TransferNotesCannotMakeAnIncompleteListMatchTheFileCount()
    {
        var input = Tape(
            "Setlist:\nNotes Falling Slow\nDeal\nRipple\nLineage: DAT > PC > FLAC\nSome dropouts on the tape",
            ("t01.mp3", 302, null),
            ("t02.mp3", 414, null),
            ("t03.mp3", 210, null),
            ("t04.mp3", 530, null)
        );

        var result = RecordingExtractor.Parse(input);

        result.Setlist.Select(s => s.Title).Should().Equal("Notes Falling Slow", "Deal", "Ripple");
        result.Tracks[3].Title.Should().BeNull();
    }

    [Test]
    public async Task ShowNotesAfterAnInlineListCannotCountAsSongsAndShiftTheList()
    {
        var tape = Tape(
            """
            SET 1: Party Time, AC/DC Bag > 46 Days
            ENCORE: Character Zero > Slave to the Traffic Light
            This show featured the debut of a new arrangement.
            Trey teased San-Ho-Zay in 46 Days.
            """,
            ("t01.mp3", 31, null),
            ("t02.mp3", 421, null),
            ("t03.mp3", 368, null),
            ("t04.mp3", 543, null),
            ("t05.mp3", 58, null),
            ("t06.mp3", 347, null),
            ("t07.mp3", 603, null)
        );
        var answer = new Answer(
            """
            {"titles":[{"file":2,"title":"Party Time","line":1},
            {"file":3,"title":"AC/DC Bag","line":1},{"file":4,"title":"46 Days","line":1},
            {"file":6,"title":"Character Zero","line":2},
            {"file":7,"title":"Slave to the Traffic Light","line":2}],"sections":[],"facts":[]}
            """
        );

        var comparison = await RecordingExtractor.CompareAsync(tape, answer);

        comparison
            .Parser.Setlist.Select(s => s.Title)
            .Should()
            .Equal(
                "Party Time",
                "AC/DC Bag",
                "46 Days",
                "Character Zero",
                "Slave to the Traffic Light"
            );
        comparison.Combined.Tracks[0].Title.Should().BeNull();
        comparison.Combined.Tracks[1].Title.Should().Be("Party Time");
        comparison.Combined.Tracks[5].Title.Should().Be("Character Zero");
    }

    [Test]
    public async Task AShuffledSheetCannotPlaceTheMissingTitleOrItsSetStart()
    {
        var tape = Tape(
            "01. Saturn\n02. Mars\n03. Venus\nSet 2\n04. Neptune\n05. Moon\n06. Pluto\n07. Sun",
            ("t01.mp3", 293, "Moon"),
            ("t02.mp3", 290, "Sun"),
            ("t03.mp3", 392, "Mars"),
            ("t04.mp3", 383, null),
            ("t05.mp3", 350, "Venus"),
            ("t06.mp3", 299, "Saturn"),
            ("t07.mp3", 380, "Neptune")
        );

        var answer = new Answer(
            """
            {"titles":[{"file":1,"title":"Saturn","line":1},{"file":2,"title":"Mars","line":2},
            {"file":3,"title":"Venus","line":3},{"file":4,"title":"Neptune","line":5},
            {"file":5,"title":"Moon","line":6},{"file":6,"title":"Pluto","line":7},
            {"file":7,"title":"Sun","line":8}],"sections":[{"file":4,"label":"Set 2","line":4}],"facts":[]}
            """
        );

        var comparison = await RecordingExtractor.CompareAsync(tape, answer);

        foreach (var result in new[] { comparison.Parser, comparison.Model, comparison.Combined })
        {
            result.Tracks[3].Title.Should().BeNull();
            result.Review.Should().Contain(c => c.Track == 4 && c.Proposed == "Neptune");
            result.Setlist.Select(song => song.Track).Should().NotContain(4);
            result.Sets.Should().NotContain(s => s.StartTrack == 4);
        }
        comparison.SectionProposals.Single().WithheldReason.Should().NotBeNull();
    }

    [Test]
    public void ALengthReportCannotDisplaceSongsAndIsNotASetlist()
    {
        var input = Tape(
            "Set 1:\n1.01 Jam\n1.02 Me and My Uncle\nSet 2:\n2.01 Bird Song",
            ("t01.mp3", 111, null),
            ("t02.mp3", 215, null),
            ("t03.mp3", 404, null)
        );
        var report = new RecordingText(
            "analysis.txt",
            "Length: 1:51.32\nLength: 3:35.42\nLength: 6:44.00"
        );

        var result = RecordingExtractor.Parse(
            input with
            {
                Documents = [.. input.Documents, report],
            }
        );

        result.Tracks.Select(t => t.Title).Should().Equal("Jam", "Me and My Uncle", "Bird Song");
        result.Sets.Should().Contain(s => s.Label == "Set 2" && s.StartTrack == 3);
    }

    [Test]
    public void AShiftedOpenerKeepsTheMatchThatPlacesItsLeadIn()
    {
        var tape = Tape(
            "Set 1: Rain, Light\nSet 2: Fire, Ice",
            ("d1t01.mp3", 240, "Rain"),
            ("d1t02.mp3", 330, "Light"),
            ("d1t03.mp3", 45, "Fire"),
            ("d1t04.mp3", 310, "Ice"),
            ("d1t05.mp3", 420, null)
        );
        var list = new RecordingText(
            "tracks.txt",
            "01 Rain 4:00\n02 Light 5:30\n03 Tuning 0:45\n04 Fire 5:10\n05 Ice 7:00"
        );
        var result = RecordingExtractor.Parse(tape with { Documents = [.. tape.Documents, list] });
        var start = result.Sets.Single(s => s.Label == "Set 2");
        start.StartTrack.Should().Be(3);
        start.HeadingMatch.Should().Be(HeadingMatch.Duration);
    }

    [Test]
    public void AFileReportCanLocateAnOmittedSongWithoutOverwritingTheShiftedTags()
    {
        var tape = Tape(
            """
            d3t01 - The Wheel
            d3t02 - Morning Dew
            Encore:
            d3t03 - Johnny B. Goode
            d3t04 - Crowd
            shntool
            4:04.30 43112204 B --- -- ---xx flac 0.69 show.d3t01 - Wrong length.flac
            4:04.30 43112204 B --- -- ---xx flac 0.69 show.d3t02 - I Need A Miracle.flac
            13:13.62 140031068 B --- -- ---xx flac 0.66 show.d3t03 - Morning Dew.flac
            5:50.46 61848236 B --- -- ---xx flac 0.67 show.d3t04 - Johnny B. Goode.flac
            1:01.06 10774556 B --- -- ---xx flac 0.61 show.d3t05 - Crowd.flac
            """,
            ("show.d3t01.mp3", 283, "The Wheel"),
            ("show.d3t02.mp3", 244, "Morning Dew"),
            ("show.d3t03.mp3", 793, "Johnny B. Goode"),
            ("show.d3t04.mp3", 350, "Crowd"),
            ("show.d3t05.mp3", 61, null)
        );

        var result = RecordingExtractor.Parse(tape);

        result.Tracks[1].Title.Should().Be("Morning Dew");
        result.Tracks[4].Title.Should().Be("Crowd");
        result
            .Review.Where(c => c.Field == "title")
            .Select(c => (c.Track, c.Proposed))
            .Should()
            .BeEquivalentTo(
                new (int?, string)[]
                {
                    (2, "I Need A Miracle"),
                    (3, "Morning Dew"),
                    (4, "Johnny B. Goode"),
                }
            );
        result.Sets.Should().Contain(s => s.Label == "Encore" && s.StartTrack == 4);
        result.Setlist.Select(s => s.Track).Should().Equal(1, 3, 4, 5);
    }

    [Test]
    public void TimedFilenamesDistinguishTwoEncoresEvenWhenTheTagsMatchTheWrongList()
    {
        var tape = Tape(
            """
            01. Jam
            02. Sugar Magnolia
            Encore:
            03. The Weight
            3:00.00 31752044 B --- -- ---xx flac 0.62 01 Jam.flac
            7:03.25 74676044 B --- -- ---xx flac 0.52 02 Morning Dew.flac
            7:28.02 79027244 B --- -- ---xx flac 0.55 03 One More Saturday Night.flac
            6:45.44 71442044 B --- -- ---xx flac 0.54 04 Baby Blue.flac
            """,
            ("01 Jam.mp3", 180, "Jam"),
            ("02 Morning Dew.mp3", 423, "Sugar Magnolia"),
            ("03 One More Saturday Night.mp3", 448, "The Weight"),
            ("04 Baby Blue.mp3", 405, "Baby Blue")
        );
        var description = new RecordingText(
            "metadata.description",
            "Set II\nJam\nMorning Dew\nOne More Saturday Night\nEncore:\nBaby Blue"
        );

        var result = RecordingExtractor.Parse(
            tape with
            {
                Documents = [description, .. tape.Documents],
            }
        );

        result.Tracks[2].Title.Should().Be("The Weight");
        result
            .Review.Should()
            .Contain(c => c.Track == 3 && c.Proposed == "One More Saturday Night");
        result
            .Sets.Should()
            .ContainSingle(s => s.Label == "Encore")
            .Which.StartTrack.Should()
            .Be(4);
    }

    [Test]
    public void MissingFilesAtADiscChangeStayInThePrintedOrder()
    {
        var input = Tape(
            """
            (Set I)
            1. Ernie Mickey
            2. Nellie Jean
            3. Air of the Body
            4. My Room
            (Set II)
            1. Rhythmaning
            2. Torque
            (Encore)
            3. Dogs on Bikes
            """,
            ("d1t01.mp3", 349, null),
            ("d1t02.mp3", 318, null),
            ("d2t01.mp3", 259, null),
            ("d2t02.mp3", 480, null),
            ("d2t03.mp3", 629, null)
        );

        var result = RecordingExtractor.Parse(input);

        result.Setlist.Select(row => row.Track).Should().Equal(1, 2, null, null, 3, 4, 5);
        result.Tracks[2].Title.Should().Be("Rhythmaning");
        result.Sets.Select(s => s.StartTrack).Should().Equal(1, 3, 5);
    }

    [Test]
    public void ADiscRestartAlignsTheRemainingSongsAcrossADifferentDiscSplit()
    {
        var input = Tape(
            """
            Disc I
            1. Rockumal
            2. Funky Town
            3. Breathe
            Disc II
            1. Inhale
            2. Best Feeling
            3. Drive My Car
            Encore:
            4. Johnny B. Goode
            """,
            ("d1t01.mp3", 151, null),
            ("d1t02.mp3", 233, null),
            ("d2t01.mp3", 279, null),
            ("d2t02.mp3", 402, null),
            ("d3t01.mp3", 245, null),
            ("d3t02.mp3", 302, null)
        );

        var result = RecordingExtractor.Parse(input);

        result.Setlist.Select(s => s.Track).Should().Equal(null, null, null, 3, 4, 5, 6);
        result.Tracks[2].Title.Should().Be("Inhale");
        result.Sets.Last().Should().Match<SetStart>(s => s.Label == "Encore" && s.StartTrack == 6);
    }

    [Test]
    public async Task AnOutOfOrderDiscCannotBeLabeledByCountingThroughIt()
    {
        var input = Tape(
            "Intro, Light, Taste, Ghost, Encore: Free",
            ("d1t1.mp3", 45, null),
            ("d1t19.mp3", 530, null),
            ("d1t2.mp3", 286, null),
            ("d1t3.mp3", 530, null),
            ("d2t1.mp3", 342, null)
        );
        var answer = new Answer(
            """
            {"titles":[{"file":1,"title":"Intro","line":1},{"file":2,"title":"Light","line":1},
            {"file":3,"title":"Taste","line":1},{"file":4,"title":"Ghost","line":1},
            {"file":5,"title":"Free","line":1}],"sections":[{"file":5,"label":"Encore","line":1}],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result
            .Combined.Tracks.Select(t => t.Title)
            .Should()
            .Equal("Intro", null, null, null, "Free");
        result.Combined.Setlist.Select(s => s.Track).Should().Equal(1, null, null, null, 5);
        result.Proposals.Single(p => p.Position == 2).WithheldReason.Should().NotBeNull();
    }

    [Test]
    public async Task AShuffledDiscAndAnUnplacedSongMakeTheNextDiscAmbiguous()
    {
        var input = Tape(
            "Bird Song\nDeal\nChina Doll\nWharf Rat\nEncore: Ripple",
            ("d1t01.mp3", 532, null),
            ("d1t10.mp3", 332, null),
            ("d1t02.mp3", 460, null),
            ("d2t01.mp3", 382, null)
        );
        var answer = new Answer(
            """
            {"titles":[{"file":1,"title":"Bird Song","line":1},{"file":3,"title":"Deal","line":2},
            {"file":2,"title":"China Doll","line":3},{"file":0,"title":"Wharf Rat","line":4},
            {"file":4,"title":"Ripple","line":5}],"sections":[{"file":4,"label":"Encore","line":5}],
            "facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Combined.Tracks[3].Title.Should().BeNull();
        result.Combined.Sets.Should().NotContain(s => s.Label == "Encore");
        result.Combined.Setlist.Should().Contain(s => s.Title == "Ripple" && s.Track == null);
    }

    [Test]
    public async Task OneContinuousFileCanContainTheWholePrintedChain()
    {
        var input = Tape("Scarlet Begonias>Fire on the Mountain", ("t01.mp3", 1300, "Track 1"));
        var answer = new Answer(
            """
            {"titles":[{"file":1,"title":"Scarlet Begonias","line":1},
            {"file":0,"title":"Fire on the Mountain","line":1}],"sections":[],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result
            .Combined.Tracks.Single()
            .Title.Should()
            .Be("Scarlet Begonias > Fire on the Mountain");
        result.Combined.Setlist.Select(s => s.Track).Should().Equal(1, 1);
    }

    [Test]
    public void AnEncoreCanSpanLinesButShareOneFile()
    {
        var input = Tape(
            "Set I\nFreedom of the Road\nE: This Little Light of Mine->\nAmazing Grace",
            ("01 Freedom of the Road.mp3", 318, null),
            ("02 This Little Light of Mine- Amazing Grace.mp3", 246, null)
        );

        var result = RecordingExtractor.Parse(input);

        result
            .Tracks.Last()
            .Parts.Select(p => p.Title)
            .Should()
            .Equal("This Little Light of Mine", "Amazing Grace");
        result.Sets.Last().Should().Match<SetStart>(s => s.Label == "Encore" && s.StartTrack == 2);
    }

    [TestCase("Scarlet Begonias", 999)]
    [TestCase("Scarlet \0Begonias", 1)]
    public async Task AnUnsupportedPartCannotTurnAMedleyIntoASingleSong(string part, int line)
    {
        var input = Tape("01 Fire > Scarlet Begonias", ("t01.mp3", 437, null));
        var answer = new Answer(
            $$"""
            {"titles":[{"file":1,"title":"Fire","line":1},{"file":1,"title":{{System.Text.Json.JsonSerializer.Serialize(
                part
            )}},"line":{{line}}}],
            "sections":[],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Model.Tracks.Single().Title.Should().BeNull();
        result.Model.Setlist.Should().ContainSingle().Which.Track.Should().BeNull();
        result.Proposals.Single().WithheldReason.Should().NotBeNull();
    }

    [Test]
    public async Task ARepeatedSongWithAGuestFootnoteKeepsBothAppearances()
    {
        var input = Tape(
            "Set 1: Search¹ > Drums¹ > Search¹\n¹ with Sam on percussion",
            ("t01.mp3", 313, null),
            ("t02.mp3", 216, null),
            ("t03.mp3", 275, null)
        );
        var answer = new Answer(
            """
            {"titles":[{"file":1,"title":"Search","line":1},{"file":2,"title":"Drums","line":1},
             {"file":3,"title":"Search","line":1}],"sections":[],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Model.Tracks.Select(t => t.Title).Should().Equal("Search", "Drums", "Search");
        result.Model.Tracks.Last().Support!.Evidence.Quote.Should().Contain("Search¹");
    }

    [TestCase("Fire > Alabama > Rain", true)]
    [TestCase("Fire → Alabama → Rain", true)]
    [TestCase("Alabama → Dylan", false)]
    [TestCase("Fire > Dylan > Rain", false)]
    [TestCase("Fire Alabama > Rain", false)]
    public async Task AChainMustPreserveThePrintedSongsAndBoundaries(string title, bool supported)
    {
        var input = Tape("01 Fire > Alabama (Dylan) > Rain", ("t01.mp3", 530, null));
        var answer = new Answer(
            $$"""
            {"titles":[{"file":1,"title":"{{title}}","line":1}],"sections":[],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Model.Tracks.Single().Title.Should().Be(supported ? title : null);
    }

    [TestCase("01 Fire on the Mountain", "Fire", "on the Mountain", false)]
    [TestCase("01 Fire > Rain", "Rain", "Fire", false)]
    [TestCase("01 Fire¹ > Rain¹\n¹ with Sam on percussion", "Fire", "Rain", true)]
    public async Task SeparateTitlesForOneFileMustFollowThePrintedChain(
        string sheet,
        string first,
        string second,
        bool supported
    )
    {
        var input = Tape(sheet, ("t01.mp3", 530, null));
        var answer = new Answer(
            $$"""
            {"titles":[{"file":1,"title":"{{first}}","line":1},{"file":1,"title":"{{second}}","line":1}],
            "sections":[],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Model.Tracks.Single().Title.Should().Be(supported ? $"{first} > {second}" : null);
        result.Model.Setlist.Select(s => s.Title).Should().Equal(supported ? [first, second] : []);
    }

    [TestCase("Encore Break", 3)]
    [TestCase("Light", null)]
    public async Task AnInlineHeadingCanSkipApplauseButCannotCrossAKnownSong(
        string earlier,
        int? expected
    )
    {
        var input = Tape(
            "E: Fire",
            ("t01.mp3", 303, "Rain"),
            ("t02.mp3", 92, earlier),
            ("t03.mp3", 376, null)
        );
        var answer = new Answer(
            """
            {"titles":[{"file":3,"title":"Fire","line":1}],
             "sections":[{"file":2,"label":"Encore","line":1}],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Model.Tracks.Last().Title.Should().Be("Fire");
        (result.Combined.Sets.SingleOrDefault(s => s.Label == "Encore")?.StartTrack)
            .Should()
            .Be(expected);
    }

    [Test]
    public async Task TorontoAcousticEncoreFootnoteIncludesTheCrowd()
    {
        var input = Tape(
            "Cavern\nCrowd\nGinseng Sullivan*\nNellie Kane*\n*Encore was acoustic and without mics.",
            ("d2t09.mp3", 247, "Cavern"),
            ("d2t10.mp3", 84, "Crowd"),
            ("d2t11.mp3", 280, "Ginseng Sullivan"),
            ("d2t12.mp3", 288, "Nellie Kane")
        );
        var answer = new Answer(
            """
            {"titles":[],"sections":[{"file":3,"label":"Encore","line":5}],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Combined.Sets.Single(s => s.Label == "Encore").StartTrack.Should().Be(2);
    }

    [TestCase("03010", null, 2)]
    [TestCase("03010", "Lengthwise", 3)]
    [TestCase("03000", null, 3)]
    public async Task BurgettstownSetIncludesOnlyAnUnnamedIntroAtTheRecorderRestart(
        string previous,
        string? title,
        int expected
    )
    {
        var input = Tape(
            "SET 2: Sigma Oasis> The Final Hurrah",
            ($"MIXPRE-{previous}.mp3", 760, "Scents & Subtle Sounds"),
            ("MIXPRE-03101.mp3", 29, title),
            ("MIXPRE-03102.mp3", 989, "Sigma Oasis"),
            ("MIXPRE-03103.mp3", 520, "The Final Hurrah")
        );
        var answer = new Answer(
            """
            {"titles":[{"file":3,"line":1,"title":"Sigma Oasis"}],"sections":[{"file":3,"label":"Set 2","line":1}],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        foreach (var reading in new[] { result.Model, result.Combined })
        {
            reading.Sets.Single(s => s.Label == "Set 2").StartTrack.Should().Be(expected);
        }
    }

    [TestCase("(~80 min.)")]
    [TestCase("[approx. 1 hour 20 minutes]")]
    [TestCase("(≈ 1:20:00)")]
    public void KnoxvilleSetTimeDoesNotDisplaceTheFirstSongOnDiscTwo(string duration)
    {
        var input = Tape(
            $"Set 1\nDisc 1\nGuyute, Hello Ma Baby, Sample in a Jar\nSet 2 {duration}\nDisc 2\n2001 > Maze, Suzie Greenberg, Uncle Pen",
            ("d1t01.mp3", 500, "Guyute"),
            ("d1t02.mp3", 150, "Hello Ma Baby"),
            ("d1t03.mp3", 300, "Sample in a Jar"),
            ("d2t01.mp3", 380, "2001"),
            ("d2t02.mp3", 620, "Maze"),
            ("d2t03.mp3", 350, "Suzie Greenberg"),
            ("d2t04.mp3", 280, "Uncle Pen")
        );

        var result = RecordingExtractor.Parse(input);

        result.Sets.Single(s => s.Label == "Set 2").StartTrack.Should().Be(4);
        result.Setlist.Should().NotContain(s => s.Title == duration);
    }

    [TestCase("Set Two", 3)]
    [TestCase("Set Two (31:57)", 3)]
    [TestCase("Set II [Total Time 1:13:57]", 3)]
    [TestCase("Disc 2 (31:57) Set 2", 3)]
    [TestCase("End of Set 1. Later, Set 2 included Fire", 2)]
    public async Task OnlyAnInferredStartIncludesCrowdBeforeTheHeading(string heading, int expected)
    {
        var input = Tape(
            $"01 Rain\n02 Crowd\n{heading}\n03 Fire\n04 Ice",
            ("t01.mp3", 313, "Rain"),
            ("t02.mp3", 52, "Crowd"),
            ("t03.mp3", 524, "Fire"),
            ("t04.mp3", 1393, "Ice")
        );
        var answer = new Answer(
            """
            {"titles":[],"sections":[{"file":3,"label":"Set 2","line":3}],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Model.Sets.Single(s => s.Label == "Set 2").StartTrack.Should().Be(expected);
    }

    [TestCase("Encore Break 2")]
    [TestCase("Encore Break (two):")]
    public void NumberedEncoreBreaksIdentifyTwoDifferentJumps(string second)
    {
        var input = Tape(
            $"01. Possum\n02. Encore Break\n03. More\n04. {second}\n05. You Enjoy Myself",
            ("t01.mp3", 440, "Possum"),
            ("t02.mp3", 120, "Encore Break"),
            ("t03.mp3", 310, "More"),
            ("t04.mp3", 110, second),
            ("t05.mp3", 990, "You Enjoy Myself")
        );

        var sets = RecordingExtractor.Parse(input).Sets;

        sets.Skip(1)
            .Select(s => (s.Label, s.StartTrack))
            .Should()
            .Equal(("Encore", 2), ("Encore 2", 4));
        sets.Skip(1).Should().OnlyContain(s => s.HeadingMatch != null);
    }

    [Test]
    public void ATaggedEncoreGapRetainsTheMatchingPrintedCitation()
    {
        var input = Tape(
            "ENCORE: Shine a Light",
            ("t01.mp3", 320, "Suzy Greenberg"),
            ("t02.mp3", 58, "Encore Gap"),
            ("t03.mp3", 315, "Shine a Light")
        );
        var tag = new Support(
            Confidence.Exact,
            "Audio marker",
            new Evidence("t02.mp3", 0, "Encore Gap")
        );
        var notes = new Support(
            Confidence.Likely,
            "Printed encore",
            new Evidence("notes.txt", 1, "ENCORE: Shine a Light")
        );
        var tracks = RecordingExtractor.Parse(input).Tracks.ToArray();

        var sets = new SetPlacement(tracks, []).Resolve([
            new("Encore", 2, tag, StartBasis.Audio),
            new("Encore", 2, notes, StartBasis.Model, HeadingMatch: HeadingMatch.Model),
        ]);

        var encore = sets.Single(s => s.Label == "Encore");
        encore.StartTrack.Should().Be(2);
        encore.HeadingMatch.Should().Be(HeadingMatch.Model);
        encore.Support!.Evidence.Quote.Should().Be("ENCORE: Shine a Light");
    }

    [Test]
    public void ASummaryMatchedByTitleKeepsItsEvidenceWhenIncludingCrowd()
    {
        var input = Tape(
            "Set 1: Rain, Ice, E: Fire",
            ("t01.mp3", 323, "Rain"),
            ("t02.mp3", 311, "Ice"),
            ("t03.mp3", 78, "Crowd"),
            ("t04.mp3", 377, "Fire")
        );

        var encore = RecordingExtractor.Parse(input).Sets.Single(s => s.Label == "Encore");

        encore.StartTrack.Should().Be(3);
        encore.HeadingMatch.Should().Be(HeadingMatch.ExistingTitle);
    }

    [Test]
    public async Task ADiscSummaryPlacesItsFirstSetButCannotLocateItsEncore()
    {
        var input = Tape(
            """
            D1/ Set I (12:38)
            01 Rain
            02 Ice
            Disc 2 (Set II + Encore, 15:36:12)
            01 Light
            02 Fire
            """,
            ("d1t01.mp3", 401, null),
            ("d1t02.mp3", 357, null),
            ("d2t01.mp3", 421, null),
            ("d2t02.mp3", 515, null)
        );
        var answer = new Answer(
            """
            {"titles":[],"sections":[{"file":3,"label":"Set 2","line":4},
             {"file":4,"label":"Encore","line":4}],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.Parser.Setlist.Select(t => t.Title).Should().Equal("Rain", "Ice", "Light", "Fire");
        result.Model.Sets.Single(s => s.Label == "Set 2").StartTrack.Should().Be(3);
        result.Combined.Sets.Select(s => s.Label).Should().Equal("Set 1", "Set 2");
    }

    [Test]
    public void RepairNotesForEachSetDoNotEndTheListBeforeTheFirstTrack()
    {
        var result = RecordingExtractor.Parse(
            Tape(
                """
                - Set One "Crowd" First 2:19 is AUD source.
                - Set Two "Crowd" First 1:34 is AUD source.
                Set One
                01 Light
                02 Fire
                Set Two
                03 Rain
                04 Ice
                """,
                ("t01.mp3", 410, null),
                ("t02.mp3", 350, null),
                ("t03.mp3", 524, null),
                ("t04.mp3", 483, null)
            )
        );

        result.Tracks.Select(t => t.Title).Should().Equal("Light", "Fire", "Rain", "Ice");
        result.Sets.Single(s => s.Label == "Set 2").StartTrack.Should().Be(3);
    }

    [Test]
    public async Task AHeadingPointsAtItsPrintedOpenerWhenTheModelIncludedAnUnlistedFile()
    {
        var input = Tape(
            "Set 1\nLight\nRain\nEncore\nIce",
            ("t01.mp3", 310, null),
            ("t02.mp3", 475, null),
            ("t03.mp3", 97, null),
            ("t04.mp3", 630, null)
        );
        var answer = new Answer(
            """
            {"titles":[{"file":1,"title":"Light","line":2},{"file":2,"title":"Rain","line":3},
                       {"file":4,"title":"Ice","line":5}],
             "sections":[{"file":3,"label":"Encore","line":4}],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result.SectionProposals.Single().Position.Should().Be(3);
        result
            .Model.Sets.Single(s => s.Label == "Encore")
            .HeadingMatch.Should()
            .Be(HeadingMatch.Model);
        result.Combined.Tracks[2].Title.Should().BeNull();
        result.Combined.Sets.Single(s => s.Label == "Encore").StartTrack.Should().Be(4);
    }

    [Test]
    public async Task OriginalTrackNumbersCanReferToADifferentCutOfTheSameTape()
    {
        var tape = Tape(
            "01 Rain\n02 Fire\n03 Ice\n04 Encore Break\nEncore\n05 Convict Pool\n06 Corona",
            ("t01.mp3", 410, "Rain / Fire"),
            ("t02.mp3", 360, "Ice"),
            ("t03.mp3", 76, "Encore Break"),
            ("t04.mp3", 262, "Convict Pool"),
            ("t05.mp3", 374, "Corona"),
            ("t06.mp3", 33, "Crowd")
        );
        var originals = new[]
        {
            new OriginalAudio("t01.flac", "Rain", 210),
            new OriginalAudio("t02.flac", "Fire", 200),
            new OriginalAudio("t03.flac", "Ice", 360),
            new OriginalAudio("t04.flac", "Encore Break", 76),
            new OriginalAudio("t05.flac", "Convict Pool", 262),
            new OriginalAudio("t06.flac", "Corona", 374),
        };
        tape = tape with
        {
            Files = tape.Files.Select((t, i) => t with { Original = originals[i] }).ToArray(),
        };
        var answer = new Answer(
            """
            {"titles":[],"sections":[{"file":4,"label":"Encore","line":5}],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(tape, answer);

        foreach (var method in new[] { result.Parser, result.Model, result.Combined })
        {
            method.Sets.Single(s => s.Label == "Encore").StartTrack.Should().Be(4);
        }
    }

    [Test]
    public async Task TheEndOfATrackListCannotSupplyAnEarlierJumpOrRecordingFacts()
    {
        var input = Tape(
            "01 Fire\n02 Ice\n03 Rain\n04 Wind\nEncore\nTyped by Sam",
            ("t01.mp3", 313, "Fire"),
            ("t02.mp3", 450, "Ice"),
            ("t03.mp3", 524, "Rain"),
            ("t04.mp3", 217, "Wind")
        );
        var answer = new Answer(
            """
            {"titles":[],"sections":[{"file":2,"label":"Encore","line":5}],
            "facts":[{"field":"venue","value":"Ice","line":2},
                     {"field":"defect","value":"Rain","line":3},
                     {"field":"position","value":"Sam","line":6}]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        foreach (var method in new[] { result.Model, result.Combined })
        {
            method.Venue.Should().BeNull();
            method.Recording.Issues.Should().BeEmpty();
            method.Recording.Position.Should().BeNull();
            method.Sets.Should().NotContain(s => s.StartTrack > 1);
        }
    }

    [Test]
    public async Task EveryLineOfAModelProposalMustAgreeWithTheFileDuration()
    {
        var input = Tape(
            "01 Crowd [1:58]\n02 Brokedown Palace [5:29]",
            ("t01.mp3", 118, null),
            ("t02.mp3", 329, "Brokedown Palace"),
            ("extra.mp3", 436, "Track 3")
        );
        var answer = new Answer(
            """
            {"titles":[{"file":1,"title":"Crowd","line":1},{"file":1,"title":"Brokedown Palace","line":2},
                        {"file":3,"title":"Crowd","line":1}],"sections":[],"facts":[]}
            """
        );

        var result = await RecordingExtractor.CompareAsync(input, answer);

        result
            .Proposals.Select(p => p.WithheldReason)
            .Should()
            .OnlyContain(r => !string.IsNullOrEmpty(r));
        result.Model.Tracks[0].Title.Should().BeNull();
        result.Combined.Tracks[2].Title.Should().BeNull();
    }

    [Test]
    public void TheStreetAddressAndTheSoundCrewStaySeparateFromTheVenueAndTaper()
    {
        var input = Tape(
            """
            Artist
            Red Rocks Amphitheatre,
            17598 West Alameda Parkway,
            Morrison, CO
            Mixed & Recorded by Sam
            Transferred by Jess
            """,
            ("t01.mp3", 338, "Sugar Magnolia")
        );

        var result = RecordingExtractor.Parse(input);

        result.Venue.Should().Be("Red Rocks Amphitheatre");
        result.Location.Should().Be("Morrison, CO");
        result
            .Recording.Credits.Select(c => (c.Role, c.Name))
            .Should()
            .BeEquivalentTo(new[] { ("taper", "Sam"), ("transfer", "Jess") });
    }

    [Test]
    public void ASecondRecordingCanNameASplitMedleyButCannotNameEachFragmentInReverse()
    {
        var single = RecordingExtractor.Parse(
            Tape(
                "",
                ("01.mp3", 317, "Cassidy"),
                ("02.mp3", 452, "Eyes"),
                ("03.mp3", 954, null)
            ) with
            {
                Identifier = "merged",
            }
        );
        var split = RecordingExtractor.Parse(
            Tape(
                "",
                ("01.mp3", 317, "Cassidy"),
                ("02.mp3", 450, "Eyes"),
                ("03.mp3", 583, "Lonesome"),
                ("04.mp3", 371, "Ride the Mighty High")
            )
        );

        var merged = ShowEnricher.Enrich([new(1, 1, single), new(1, 1, split)])[0].Tracks[2];

        merged.Parts.Select(p => p.Title).Should().Equal("Lonesome", "Ride the Mighty High");
        merged.Support!.OtherTracks.Should().Equal(3, 4);

        var other = RecordingExtractor.Parse(
            Tape(
                "",
                ("01.mp3", 317, "Cassidy"),
                ("02.mp3", 450, "Eyes"),
                ("03.mp3", 583, null),
                ("04.mp3", 371, null)
            )
        );
        var named = RecordingExtractor.Parse(
            Tape(
                "",
                ("01.mp3", 317, "Cassidy"),
                ("02.mp3", 452, "Eyes"),
                ("03.mp3", 954, "Lonesome > Ride the Mighty High")
            ) with
            {
                Identifier = "merged",
            }
        );
        ShowEnricher
            .Enrich([new(1, 1, other), new(1, 1, named)])[0]
            .Tracks.Skip(2)
            .Should()
            .OnlyContain(t => t.Title == null);
    }

    [Test]
    public void TwoEquallySupportedEncoreHeadingsStayInReviewAndDoNotSpread()
    {
        var target = Tape(
            "",
            ("t01.mp3", 310, null),
            ("t02.mp3", 315, null),
            ("t03.mp3", 330, null)
        );
        var peer = RecordingExtractor.Parse(
            target with
            {
                Identifier = "peer",
                Documents =
                [
                    new("metadata.description", "01 Fire\nEncore\n02 Cassidy\n03 Alabama"),
                    new("show.txt", "01 Fire\nSet 2\n02 Cassidy\nEncore\n03 Alabama"),
                ],
            }
        );
        var result = ShowEnricher.Enrich([
            new(1, 1, RecordingExtractor.Parse(target)),
            new(1, 1, peer),
        ])[0];

        peer.Review.Where(c => c.Field == "section")
            .Select(c => c.Track)
            .Should()
            .BeEquivalentTo(new int?[] { 2, 3 });
        peer.Sets.Should().NotContain(s => s.Label == "Encore");
        result.Sets.Should().NotContain(s => s.Label == "Encore");
        result.Tracks[1].Title.Should().Be("Cassidy");

        var oneList = RecordingExtractor.Parse(
            target with
            {
                Documents = [new("show.txt", "01 Fire\n02 Cassidy\nEncore\n03 Alabama")],
            }
        );
        oneList.Sets.Should().Contain(s => s.Label == "Encore");
        var enriched = ShowEnricher.Enrich([new(1, 1, peer), new(1, 1, oneList)])[0];
        enriched.Sets.Should().NotContain(s => s.Label == "Encore");
    }

    [Test]
    public void TwoMissingLengthsCannotConfirmTheSongBetweenMatchingNeighbors()
    {
        var target = Tape(
            "",
            ("t01.mp3", 303, "Fire"),
            ("t02.mp3", 0, null),
            ("t03.mp3", 307, "Alabama")
        );
        var peer = Tape(
            "",
            ("t01.mp3", 303, "Fire"),
            ("t02.mp3", 0, "Cassidy"),
            ("t03.mp3", 307, "Alabama")
        ) with
        {
            Identifier = "peer",
        };

        var result = ShowEnricher.Enrich([
            new(1, 1, RecordingExtractor.Parse(target)),
            new(1, 1, RecordingExtractor.Parse(peer)),
        ])[0];

        result.Tracks[1].Title.Should().BeNull();
    }

    [Test]
    public void ADisputedTitleCannotFillAnotherRecordingsGapEvenWhenAllDurationsMatch()
    {
        var target = RecordingExtractor.Parse(
            Tape("", ("t01.mp3", 318, null), ("t02.mp3", 288, null), ("t03.mp3", 352, null))
        );
        var peer = RecordingExtractor.Parse(
            Tape(
                "01 Give\n02 Heroes\n03 Love Tractor",
                ("t01.mp3", 318, "Heroes"),
                ("t02.mp3", 288, "Heroes"),
                ("t03.mp3", 352, "Love Tractor")
            ) with
            {
                Identifier = "peer",
            }
        );

        var result = ShowEnricher.Enrich([new(1, 1, target), new(1, 1, peer)])[0];

        peer.Tracks[0].Title.Should().Be("Heroes");
        peer.Review.Should().Contain(c => c.Track == 1 && c.Proposed == "Give");
        result.Tracks.Select(t => t.Title).Should().Equal(null, "Heroes", "Love Tractor");
    }

    [Test]
    public void AnotherRecordingCanOnlyFillSupportedGapsAndNeverEditsItsInput()
    {
        var input = Tape(
            "",
            ("01.mp3", 471, "Jack Straw"),
            ("02.mp3", 215, null),
            ("03.mp3", 349, "Cassidy")
        );
        ArchiveTake Take(string id, string? middle, int show = 1) =>
            new(
                1,
                show,
                RecordingExtractor.Parse(
                    input with
                    {
                        Identifier = id,
                        Files =
                        [
                            input.Files[0],
                            input.Files[1] with
                            {
                                Title = middle ?? "02.mp3",
                            },
                            input.Files[2],
                        ],
                    }
                )
            );
        var target = Take("aud", null);
        var soundboard = Take("sbd", "Peggy-O");

        var result = ShowEnricher.Enrich([target, soundboard, Take("other", "Sugaree", 2)])[0];

        target.Item.Tracks[1].Title.Should().BeNull();
        result.Tracks[1].Title.Should().Be("Peggy-O");
        result.Tracks[1].Support!.OtherIdentifier.Should().Be("sbd");

        var otherDate = input with
        {
            Identifier = "other-date",
            Files = input
                .Files.Select(f =>
                    f with
                    {
                        FilenameDate = "1994-08-10",
                        Title = f.Position == 2 ? "Peggy-O" : f.Title,
                    }
                )
                .ToArray(),
        };
        var disputedDate = new ArchiveTake(1, 1, RecordingExtractor.Parse(otherDate));
        ShowEnricher.Enrich([target, disputedDate])[0].Tracks[1].Title.Should().BeNull();

        var local = target with
        {
            Item = target.Item with { Venue = "Greek Theatre", Location = "Berkeley, CA" },
        };
        var elsewhere = soundboard with
        {
            Item = soundboard.Item with { Venue = "Hollywood Bowl", Location = "Los Angeles, CA" },
        };
        ShowEnricher.Enrich([local, elsewhere])[0].Tracks[1].Title.Should().BeNull();

        var disputed = ShowEnricher.Enrich([target, soundboard, Take("mix", "Sugaree")])[0];
        disputed.Tracks[1].Title.Should().BeNull();
        disputed.Review.Select(r => r.OtherIdentifier).Should().BeEquivalentTo("sbd", "mix");
    }
}
