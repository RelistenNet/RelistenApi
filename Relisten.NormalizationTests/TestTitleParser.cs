using FluentAssertions;
using Relisten.Normalization;
using Relisten.Normalization.Songs;
using Relisten.Normalization.Titles;

namespace Relisten.NormalizationTests;

/// Titles sampled from production source_tracks (2026-10-19).
public class TestTitleParser
{
    private static string Describe(ParsedTitle parsed) =>
        string.Join(
            " | ",
            parsed.Parts.Select(p =>
                p.Key
                + (
                    p.Qualifiers.Count > 0
                        ? $" [{string.Join(",", p.Qualifiers.Select(NormalizationEnums.Format))}]"
                        : ""
                )
                + (p.Hint == PartHint.Noise ? " (noise)" : "")
                + (p.SegueAfter ? " >" : "")
            )
        );

    [TestCase("Scarlet Begonias >", null, "scarlet begonias >")]
    [TestCase("Stella Blue ->", null, "stella blue >")]
    [TestCase("Stranglehold (Ted Nugent) ->Barfly", null, "stranglehold ted nugent > | barfly")]
    [TestCase(
        "Drive* > I've Seen All Good People > Drive*",
        null,
        "drive > | ive seen all good people > | drive"
    )]
    [TestCase("RV > *", null, "rv >")]
    [TestCase("Ringo--> &", null, "ringo >")]
    [TestCase(@"Willie The Pimp -> \#&@", null, "willie the pimp >")]
    [TestCase("Throwing Stones > //&", null, "throwing stones >")]
    [TestCase("Stand! -> ^+#~-", null, "stand >")]
    [TestCase("Home of the Red Fox->And->", null, "home of the red fox > | and >")]
    [TestCase("Ringo > & > A & A", null, "ringo > | a and a")]
    [TestCase("Sludge & Death > 22", null, "sludge and death > | 22")]
    [TestCase("NH > NH Reprise", null, "nh > | nh reprise")]
    [TestCase("Walkinâ€™ >", null, "walkin >")]
    [TestCase("Papaâ€™s Home", null, "papas home")]
    [TestCase("Magic Carpet Ride*#", null, "magic carpet ride")]
    [TestCase("bearsong **", null, "bearsong")]
    [TestCase("E: Six Of One", null, "six of one")]
    [TestCase("Ripple > (Encore)", null, "ripple >")]
    [TestCase("Blue sky blues (12:50)", null, "blue sky blues")]
    [TestCase("Axilla (Part II)", null, "axilla part ii")]
    [TestCase("Paris (Ooh La La)", null, "paris ooh la la")]
    [TestCase("AC/DC Bag", null, "ac dc bag")]
    [TestCase(
        "18 Medley(Dixie Chicken>West LA Fadeaway).mp3",
        null,
        "dixie chicken > | west la fadeaway"
    )]
    [TestCase("Drums/Space", null, "drums | space")]
    [TestCase("NO2", null, "no2")]
    [TestCase("(Check) Harpua", null, "harpua [soundcheck]")]
    [TestCase("(Check) Jam > Leaves", null, "jam [soundcheck] > | leaves [soundcheck]")]
    [TestCase("(Check) Banter", null, "banter [soundcheck] (noise)")]
    [TestCase("Introduction", null, "introduction (noise)")]
    [TestCase("(encore)", null, "encore (noise)")]
    [TestCase("Encore", null, "encore (noise)")]
    [TestCase("audience", null, "audience (noise)")]
    [TestCase("Guitar", null, "guitar")]
    [TestCase("Set 2- Crazy Fingers", null, "crazy fingers")]
    [TestCase("Cassidy 080925_201809_TrMic", null, "cassidy")]
    [TestCase("1x1 >", null, "1x1 >")]
    [TestCase("LL3", null, "ll3")]
    [TestCase("crowd/tuning", null, "crowd (noise) | tuning (noise)")]
    [TestCase("./-tuning-", null, "tuning (noise)")]
    [TestCase("21-banter-tuning", 22, "banter tuning (noise)")]
    [TestCase("06. set 2 intro", 6, "set 2 intro")]
    [TestCase("[I didn't fuck up today]", null, "i didnt fuck up today")]
    [TestCase("Mama Tried (cont)", null, "mama tried [continued]")]
    [TestCase(
        "ph2022-06-05_mk41_t02_While My Guitar Gently Weeps",
        null,
        "while my guitar gently weeps"
    )]
    [TestCase("Band2012-4-28DCCDT02 Open The Gates", null, "open the gates")]
    [TestCase("band2022-06-05d1t02-New Orleans", null, "new orleans")]
    [TestCase("band2022-06-05d1t02_new_vbr", null, "")]
    [TestCase("Happy w/ Mountain Jam", null, "happy with mountain jam")]
    [TestCase("Encore Une Fois", null, "encore une fois")]
    [TestCase("Jam (w/ Branford Marsalis)", null, "jam [with_guest]")]
    [TestCase("Morning Dew (partial)", null, "morning dew [partial]")]
    public void SplitsSeguesQualifiersAndMarkers(string raw, int? position, string expected) =>
        Describe(TitleParser.Parse(raw, position)).Should().Be(expected);

    [TestCase("It >(nh)", "nh")]
    [TestCase("It > ( nh)", "nh")]
    [TestCase("It > NH >", "NH")]
    public void TerminalSegueNotationStaysWithTheSong(string raw, string note)
    {
        var parsed = TitleParser.Parse(raw);
        parsed.Raw.Should().Be(raw);
        Describe(parsed).Should().Be("it >");
        parsed.Parts.Single().Notes.Should().Equal(note);
    }

    [TestCase("One -> <Three Dog Night> (1:33)", "one >", "Three Dog Night")]
    [TestCase("Black Water <Doobie Bros> (8:28)", "black water", "Doobie Bros")]
    public void TimedCreditsDoNotAddSongsOrTransitions(string raw, string expected, string artist)
    {
        var parsed = TitleParser.Parse(raw);
        Describe(parsed).Should().Be(expected);
        parsed.Parts.Single().Notes.Should().Equal(artist);
    }

    [Test]
    public void ASlashInsideAKnownNameOnlyJoinsCompatibleParts()
    {
        var song = SongId.New();
        var bass = SongId.New();
        var lookup = new SongLookup(
            [
                new CatalogueSong(song, "The Other One", SongKind.Song),
                new CatalogueSong(SongId.New(), "Drums", SongKind.Song),
                new CatalogueSong(bass, "Bass", SongKind.Song),
            ],
            new Dictionary<string, SongId>
            {
                ["one"] = song,
                ["drums bass"] = bass,
                ["drums jam bass"] = bass,
            }
        );

        var joined = lookup.ParseTrack("The Other/One* >", 3);
        joined.Raw.Should().Be("The Other/One* >");
        Describe(joined).Should().Be("the other one >");
        Describe(lookup.ParseTrack("Drums/Bass >", 3)).Should().Be("drums | bass >");
        Describe(lookup.ParseTrack("Drums Jam/Bass", 3)).Should().Be("drums jam | bass");
        Describe(lookup.ParseTrack("The Other > One", 3)).Should().Be("the other > | one");
    }

    [TestCase("Set 2 Track 07", 7, "")]
    [TestCase("2019-02-16 Moe set206.mp3", 14, "")]
    [TestCase("2018-02-03-moe set206", 14, "")]
    [TestCase("moe. - 2001-09-20_D1T03", 3, "")]
    [TestCase("um2014-05-23.mk41v.sxm2.r05.16bit-t03.mp3", 3, "")]
    [TestCase("2022-10-02 - Billy Strings - Set 2 - 16.mp3", 22, "")]
    [TestCase("2022-10-02 - Band - Set 2 - 203 22.mp3", 22, "22")]
    [TestCase("03", 3, "")]
    [TestCase("07.mp3", 14, "")]
    [TestCase("22.mp3", 22, "22")]
    [TestCase("T03", 3, "t03")]
    [TestCase("2 x", 2, "2 x")]
    [TestCase("2 x 2", 2, "2 x 2")]
    [TestCase("2 x 2* > Ringo", 2, "2 x 2 > | ringo")]
    [TestCase("16/16", 16, "16 16")]
    [TestCase("wsp2007-04-14set2t05-Mercy", 13, "mercy")]
    [TestCase(
        "1979-04-23 - University Of Illinois - Champaign (pre-FM) - 101 Intro.mp3",
        1,
        "intro"
    )]
    [TestCase(
        "1975-06-23 - Soon The Light - Long Beach - 203 Long Distance Runaround.mp3",
        8,
        "long distance runaround"
    )]
    [TestCase("09. Mama Tried.mp3", 9, "mama tried")]
    [TestCase("16 I Need A Miracle.flac", 16, "i need a miracle")]
    [TestCase("02 Fat Man in the Bathtub", 2, "fat man in the bathtub")]
    [TestCase("ph2022-06-05d1t02-22", 2, "22")]
    [TestCase("75 and Sunny", 11, "75 and sunny")]
    [TestCase("7-11", 4, "7 11")]
    [TestCase("d301-13 Days", 4, "13 days")]
    [TestCase("32-20 Blues", 4, "32 20 blues")]
    [TestCase("01-02-Johnny-2-Bad", 2, "johnny 2 bad")]
    [TestCase("08 Sugaree.mp3", 99, "sugaree")]
    [TestCase("gd83-03-27 s2t08 Space", 8, "space")]
    [TestCase("Disc02,Track01 Help On The Way", 11, "help on the way")]
    public void StripsFileNamesIdentifiersAndTrackNumbers(
        string raw,
        int position,
        string expected
    ) => Describe(TitleParser.Parse(raw, position)).Should().Be(expected);

    private static string DescribeNotes(ParsedTitle parsed) =>
        string.Join(
            " | ",
            parsed.Parts.Select(p =>
                p.Key
                + (
                    p.Qualifiers.Count > 0
                        ? $" [{string.Join(",", p.Qualifiers.Select(NormalizationEnums.Format))}]"
                        : ""
                )
                + (p.Notes.Count > 0 ? $" {{{string.Join(";", p.Notes)}}}" : "")
                + (
                    p.Bare != null
                        ? $" ~{p.Bare}+{NormalizationEnums.Format(p.BareQualifier!.Value)}"
                        : ""
                )
                + (p.SegueAfter ? " >" : "")
            )
        );

    /// Titles from production (2026-10-20): only the song name is the key; the rest is
    /// position, file name, marks or notes about the recording.
    [TestCase("05 - Scarlet Begonias **(aud -> sbd)", 5, "scarlet begonias {aud -> sbd}")]
    [TestCase("gd74-09-11d1t05 Scarlet Begonias.flac", 5, "scarlet begonias")]
    [TestCase("S1t01. Papa Legba>Jam>", 1, "papa legba > | jam >")]
    [TestCase("Bertha *", 1, "bertha")]
    [TestCase("Playing in the Band >", 4, "playing in the band >")]
    [TestCase(
        "I'm Still Here (John Hartford cover) (>)",
        3,
        "im still here {John Hartford cover} >"
    )]
    [TestCase(
        "16 Randall Collins - (Norman Blake cover) (>) Haul de Woodpile Down - (Sam Patterson Trio cover)",
        16,
        "randall collins {Norman Blake cover} > | haul de woodpile down {Sam Patterson Trio cover}"
    )]
    [TestCase("Time Ed > (Second Cousins? >)", 2, "time ed > | second cousins >")]
    [TestCase(
        "15 Ol’ Rickard (2) > Rueben’s Train (2)",
        15,
        "ol rickard {2} > | ruebens train {2}"
    )]
    [TestCase("Grind (a capella)", 1, "grind {a capella}")]
    [TestCase("Not Fade Away SBB", 9, "not fade away {SBB}")]
    [TestCase(
        "Hard To Handle * SBB -> Hey Bulldog Jam SBB -> Hard To Handle Reprise SBB *",
        7,
        "hard to handle {SBB} > | hey bulldog jam {SBB} ~hey bulldog+jam > | hard to handle reprise {SBB} ~hard to handle+reprise"
    )]
    [TestCase("Plane Crash reprise", 3, "plane crash reprise ~plane crash+reprise")]
    [TestCase(
        "Feel Like A Stranger Reprise +",
        3,
        "feel like a stranger reprise ~feel like a stranger+reprise"
    )]
    [TestCase("Nebraska (reprise)", 3, "nebraska [reprise]")]
    [TestCase("Amazing Grace Jam", 3, "amazing grace jam ~amazing grace+jam")]
    [TestCase("Dark Star (jam)", 3, "dark star [jam]")]
    [TestCase("Jam + @@ ->", 3, "jam >")]
    [TestCase("08 NO2.mp3", 8, "no2")]
    [TestCase("5:15", 3, "5 15")]
    [TestCase("Space > (2)", 3, "space >")]
    [TestCase("Part 1 >", 3, "part 1 >")]
    [TestCase("05:12 - Nebraska", 3, "nebraska")]
    [TestCase("4:43) Nebraska", 3, "nebraska")]
    [TestCase("01:26 ] intro", 3, "intro")]
    [TestCase("Dark Star (w/ St. Stephen tease)", 3, "dark star {w/ St. Stephen tease}")]
    public void CutsATitleDownToSongNames(string raw, int position, string expected) =>
        DescribeNotes(TitleParser.Parse(raw, position)).Should().Be(expected);

    [TestCase("dw2023-08-18dpa4022-01")]
    [TestCase("wsp2007-07-13d2t02")]
    [TestCase("kglw2017-04-10t06.flac")]
    [TestCase("gd87-05-10d1t01_vbr.mp3")]
    [TestCase("gsbg20110324d01t07.mp3")]
    [TestCase("moe2019-07-26.s1t09.suraci.mc950.mp3")]
    [TestCase("NM2008-10-31.flac16/NM2008-10-31S3D4T06.mp3")]
    [TestCase("Abear_2023-09-28_S202.mp3")]
    [TestCase("10. 2026-03-17dw.mp3")]
    [TestCase("tuckab11.mp3")]
    [TestCase("Track 3")]
    [TestCase("Marker 8")]
    [TestCase("(Fade In)")]
    public void BareFileNamesCarryNoSongText(string raw) =>
        TitleParser.Parse(raw, 1).HasText.Should().BeFalse(raw);
}

public class TestTitleGrouper
{
    private static KeyUsage Key(string key, int shows) => new(key, shows, shows, []);

    [Test]
    public void SpellingsOfOneSongGroupTogether()
    {
        var groups = TitleGrouper.Group([
            Key("porch song", 800),
            Key("prch song", 2),
            Key("porchsong", 3),
            Key("chilly water", 790),
            Key("chily water", 1),
            Key("axilla", 40),
            Key("axilla part ii", 30),
        ]);

        groups
            .Select(g => string.Join(",", g.Keys.Select(k => k.Key)))
            .Should()
            .Equal(
                "porch song,porchsong,prch song",
                "chilly water,chily water",
                "axilla",
                "axilla part ii"
            );
    }

    [Test]
    public void SpellingsDoNotChainIntoOneGroup()
    {
        // "rebula" is one edit from "rebubla" but two from the main spelling "rebubula".
        TitleGrouper
            .Group([Key("rebubula", 900), Key("rebubla", 5), Key("rebula", 2)])
            .Select(g => string.Join(",", g.Keys.Select(k => k.Key)))
            .Should()
            .Equal("rebubula,rebubla", "rebula");
    }

    [Test]
    public void AChunkStopsAtItsKeyBudget()
    {
        var groups = TitleGrouper.Group(
            Enumerable
                .Range(0, 10)
                .Select(i => Key($"song number {i:D3}x{new string((char)('a' + i), 6)}", 10 - i))
        );
        TitleGrouper.NextChunk(groups, 50, 3).Should().HaveCount(3);
        TitleGrouper.NextChunk(groups, 2, 150).Should().HaveCount(2);
    }

    [Test]
    public void ShortKeysNeedAnExactMatch()
    {
        TitleGrouper.Group([Key("fire", 10), Key("dire", 3)]).Should().HaveCount(2);
    }

    [TestCase("kitten", "sitting", 3, 3)]
    [TestCase("kitten", "sitting", 1, 2)]
    [TestCase("abc", "abc", 0, 0)]
    public void BoundedLevenshteinStopsPastTheLimit(string a, string b, int limit, int expected) =>
        TitleGrouper.BoundedLevenshtein(a, b, limit).Should().Be(expected);
}

public class TestTrackNumberFold
{
    private static readonly HashSet<string> Known =
    [
        "waiting for the punchline",
        "rebubula",
        "theme",
        "days",
        "46 days",
        "16",
        "x",
        "x 2",
    ];

    [TestCase("10 waiting for the punchline", "waiting for the punchline")]
    [TestCase("56 rebubula", "rebubula")]
    [TestCase("204 rebubula", "rebubula")]
    [TestCase("007 theme", "007 theme")]
    [TestCase("46 days", "46 days")]
    [TestCase("2 x", "2 x")]
    [TestCase("2 x 2", "2 x 2")]
    [TestCase("16 16", "16 16")]
    [TestCase("18 wheels of love", "18 wheels of love")]
    [TestCase("1999", "1999")]
    public void ANumberFoldsOnlyIntoAKnownSpelling(string key, string expected) =>
        TrackNumberFold.Fold(key, Known.Contains).Should().Be(expected);
}

public class TestTrackMatcher
{
    [TestCase("1-01 Bertha")]
    [TestCase("d1-01 Bertha")]
    [TestCase("2-10 Bertha")]
    [TestCase("012 Bertha")]
    [TestCase("gd77-05-08d1t01_vbr Bertha")]
    public void RematchKeepsKnownSongsWhenPrintedNumbersDifferFromPlayback(string title)
    {
        var id = SongId.New();
        var track = new CatalogueTrack(Guid.NewGuid(), null, TitleParser.Parse(title, 4))
        {
            Existing = [new("Bertha", id, true, 0.95f, TrackBasis.SongName)],
        };
        var state = new CatalogueState
        {
            ArtistUuid = Guid.NewGuid(),
            ArtistName = "Grateful Dead",
            Tracks = [track],
            Songs = [new(id, "Bertha", null)],
            Aliases = new Dictionary<string, SongId>(),
            UnmappedSetlistSongs = [],
        };

        var match = TrackMatcher.Match(state);
        match.Cleared.Should().BeEmpty();
        match.Records.Select(r => r.SongId).Should().Equal(id);
    }

    [Test]
    public void ARulingWrittenUnderAnEarlierParseStillMatches()
    {
        var (jam, track) = (SongId.New(), Guid.NewGuid());
        var state = new Relisten.Normalization.Songs.CatalogueState
        {
            ArtistUuid = Guid.NewGuid(),
            ArtistName = "Phish",
            Songs = [],
            Aliases = new Dictionary<string, SongId>(),
            UnmappedSetlistSongs = [],
            Tracks =
            [
                new Relisten.Normalization.Songs.CatalogueTrack(
                    track,
                    1,
                    TitleParser.Parse("(Check) Meat Jam", 1)
                )
                {
                    Existing = [new("(Check) Meat Jam", jam, true, 0.95f)],
                },
            ],
        };

        TrackMatcher
            .Match(state)
            .Records.Select(r =>
                $"{r.SongId == jam}:{r.Basis}:{string.Join(",", r.Qualifiers!.Select(NormalizationEnums.Format))}"
            )
            .Should()
            .Equal("True:ruling:soundcheck");
    }

    [Test]
    public void ASoundcheckCoversEverySongItsTitleNames()
    {
        var (wrangler, walkin, track) = (SongId.New(), SongId.New(), Guid.NewGuid());
        var state = new Relisten.Normalization.Songs.CatalogueState
        {
            ArtistUuid = Guid.NewGuid(),
            ArtistName = "Widespread Panic",
            Songs = [],
            Aliases = new Dictionary<string, SongId>(),
            UnmappedSetlistSongs = [],
            Tracks =
            [
                new Relisten.Normalization.Songs.CatalogueTrack(
                    track,
                    1,
                    TitleParser.Parse("(Check) Space Wrangler Walkin", 1)
                )
                {
                    Existing =
                    [
                        new(
                            "(Check) Space Wrangler Walkin",
                            wrangler,
                            true,
                            0.95f,
                            SegueAfter: true
                        ),
                        new("(Check) Space Wrangler Walkin", walkin, true, 0.95f),
                    ],
                },
            ],
        };

        TrackMatcher
            .Match(state)
            .Records.Select(r => string.Join(",", r.Qualifiers!.Select(NormalizationEnums.Format)))
            .Should()
            .Equal("soundcheck", "soundcheck");
    }

    [TestCase("05:12 - Nebraska", "12 - Nebraska")]
    [TestCase(
        "07 BillS2018-09-06 07 Pike Co brkdwn_Little Maggie set1",
        "BillS2018-09-06 07 Pike Co brkdwn_Little Maggie set1"
    )]
    public void ARulingWhoseTextMovedIsKeptAtItsPosition(string title, string written)
    {
        var (song, track) = (SongId.New(), Guid.NewGuid());
        var state = new Relisten.Normalization.Songs.CatalogueState
        {
            ArtistUuid = Guid.NewGuid(),
            ArtistName = "moe.",
            Songs = [],
            Aliases = new Dictionary<string, SongId>(),
            UnmappedSetlistSongs = [],
            Tracks =
            [
                new Relisten.Normalization.Songs.CatalogueTrack(
                    track,
                    1,
                    TitleParser.Parse(title, 7)
                )
                {
                    Existing = [new(written, song, true, 0.95f)],
                },
            ],
        };

        TrackMatcher.Match(state).Records.Select(r => r.SongId == song).Should().Equal(true);
    }

    private static Relisten.Normalization.Songs.CatalogueState OneTrack(
        string title,
        params Relisten.Normalization.Songs.ExistingPart[] existing
    ) =>
        new()
        {
            ArtistUuid = Guid.NewGuid(),
            ArtistName = "moe.",
            Songs = [],
            Aliases = new Dictionary<string, SongId>(),
            UnmappedSetlistSongs = [],
            Tracks =
            [
                new Relisten.Normalization.Songs.CatalogueTrack(
                    Guid.NewGuid(),
                    1,
                    TitleParser.Parse(title, 1)
                )
                {
                    Existing = existing,
                },
            ],
        };

    [TestCase("Amazing Grace Jam", "Amazing Grace [jam]")]
    [TestCase("Chalk Dust Torture Reprise >", "Chalk Dust Torture Reprise")]
    [TestCase("Chalk Dust Torture Reprise", "Chalk Dust Torture Reprise")]
    [TestCase("Chalkdust Torture reprise", "Chalk Dust Torture [reprise]")]
    [TestCase("Sweet Emotion Jam", "Sweet Emotion [jam]")]
    public void ATrailingQualifierIsLiftedUnlessTheWholeNameIsASong(string title, string expected)
    {
        var songs = new[]
        {
            "Amazing Grace",
            "Chalk Dust Torture",
            "Chalk Dust Torture Reprise",
            "Sweet Emotion",
        }
            .Select(n => new CatalogueSong(SongId.New(), n, SongKind.Song))
            .ToList();
        var state = new CatalogueState
        {
            ArtistUuid = Guid.NewGuid(),
            ArtistName = "Phish",
            Songs = songs,
            // A person answered "sweet emotion jam" with its song: still a jam on Sweet Emotion.
            Aliases = new Dictionary<string, SongId>
            {
                ["chalkdust torture"] = songs[1].Id,
                ["sweet emotion jam"] = songs[3].Id,
            },
            UnmappedSetlistSongs = [],
            Tracks = [new CatalogueTrack(Guid.NewGuid(), 1, TitleParser.Parse(title, 1))],
        };

        TrackMatcher
            .Match(state)
            .Records.Select(r =>
                songs.Single(s => s.Id == r.SongId).Name
                + (
                    r.Qualifiers is { Count: > 0 } q
                        ? $" [{string.Join(",", q.Select(NormalizationEnums.Format))}]"
                        : ""
                )
            )
            .Should()
            .Equal(expected);
    }

    [TestCase("7-11 (unf) ->", "11 (unf)")]
    [TestCase("E.M.D. (Eat My Dust)", "M.D. (Eat My Dust)")]
    public void RestoringATitlePrefixDoesNotEraseAnEarlierRuling(string raw, string written)
    {
        var state = OneTrack(raw, new ExistingPart(written, SongId.New(), true, 0.95f));
        var match = TrackMatcher.Match(state);

        match.Cleared.Should().BeEmpty();
        match.Records.Should().BeEmpty();
    }

    [Test]
    public void RestoredFilenamePrefixDoesNotKeepARetractedAliasAlive()
    {
        var id = SongId.New();
        var state = OneTrack(
            "gd77-05-08d1t01_Long Song.mp3",
            new ExistingPart("Song", id, true, 0.95f, TrackBasis.Alias)
        );
        var aliases = (Dictionary<string, SongId>)state.Aliases;
        aliases.Add("song", id);
        TrackMatcher.Match(state).Cleared.Should().BeEmpty();

        aliases.Remove("song");
        TrackMatcher.Match(state).Cleared.Should().Equal(state.Tracks.Single().Uuid);
    }

    [Test]
    public void ARetitledTrackDropsTheRulingItsOldTitleHad()
    {
        var state = OneTrack("Bar", new ExistingPart("Foo", SongId.New(), true, 0.95f));

        var match = Relisten.Normalization.Songs.TrackMatcher.Match(state);

        match.Records.Should().BeEmpty();
        match.Cleared.Should().Equal(state.Tracks[0].Uuid);
    }

    [Test]
    public void ATrackRetitledToAFileNameIsCleared()
    {
        var state = OneTrack(
            "wsp2007-07-13d2t02",
            new ExistingPart("Foo", SongId.New(), true, 0.95f)
        );

        TrackMatcher.Match(state).Cleared.Should().Equal(state.Tracks[0].Uuid);
    }

    [TestCase("Ringo--> &", "Ringo", "&")]
    [TestCase("Buster >NH", "Buster", "NH")]
    public void RematchKeepsTheSongAndDropsTheOpenNotation(string raw, string name, string marker)
    {
        var song = SongId.New();
        var state = OneTrack(
            raw,
            new ExistingPart(name, song, true, 0.95f, SegueAfter: true),
            new ExistingPart(marker, null, false, 0.9f, "open")
        );

        CatalogueLlm.UnresolvedKeys(state).Should().BeEmpty();
        var row = TrackMatcher.Match(state).Records.Should().ContainSingle().Which;
        row.SongId.Should().Be(song);
        row.SegueAfter.Should().BeTrue();
    }

    [Test]
    public void AnOpenMedleysOtherOccurrenceIsStillAsked()
    {
        var state = OneTrack(
            "Foo > Unknown Thing > Foo",
            new ExistingPart("Foo", SongId.New(), true, 0.95f, SegueAfter: true),
            new ExistingPart("Unknown Thing", null, false, 0.9f, "open")
        );

        CatalogueLlm.UnresolvedKeys(state).Keys.Should().BeEquivalentTo("foo", "unknown thing");
    }

    [Test]
    public void AReaskOfANumberedSpellingAsksTheKeyItFoldsInto()
    {
        var keys = CatalogueLlm.UnresolvedKeys(OneTrack("Let Me Lie"));

        CatalogueLlm.AskedKeys(["03 Let Me Lie"], keys).Should().Contain("let me lie");
    }

    [Test]
    public void ATitleAPersonIsHoldingIsNotAsked()
    {
        var one = OneTrack("Midnight Madness");
        var state = new CatalogueState
        {
            ArtistUuid = one.ArtistUuid,
            ArtistName = one.ArtistName,
            Songs = one.Songs,
            Aliases = one.Aliases,
            UnmappedSetlistSongs = one.UnmappedSetlistSongs,
            Tracks = one.Tracks,
            HeldKeys = new HashSet<string> { "midnight madness" },
        };

        CatalogueLlm.UnresolvedKeys(state).Should().BeEmpty();
    }

    [Test]
    public void AnOpenMedleysPlacedPartIsNotAskedAgain()
    {
        var state = OneTrack(
            "Uncle Song > Unknown Thing",
            new ExistingPart("Uncle Song", SongId.New(), true, 0.95f, SegueAfter: true),
            new ExistingPart("Unknown Thing", null, false, 0.9f, "open")
        );

        CatalogueLlm.UnresolvedKeys(state).Keys.Should().Equal("unknown thing");
    }

    [Test]
    public void AdjacentRepeatsKeepOneRulingEach()
    {
        var song = SongId.New();
        var state = OneTrack(
            "Rebula > Rebula",
            new ExistingPart("Rebula", song, true, 0.95f, SegueAfter: true),
            new ExistingPart("Rebula", song, true, 0.95f)
        );

        TrackMatcher.Match(state).Records.Select(r => r.SongId == song).Should().Equal(true, true);
    }

    [Test]
    public void AdjacentRepeatsOfAPartNamingTwoSongsKeepOneRulingEach()
    {
        var (a, b) = (SongId.New(), SongId.New());
        var state = OneTrack(
            "Foo > Foo",
            new ExistingPart("Foo", a, true, 0.95f, SegueAfter: true),
            new ExistingPart("Foo", b, true, 0.95f, SegueAfter: true),
            new ExistingPart("Foo", a, true, 0.95f, SegueAfter: true),
            new ExistingPart("Foo", b, true, 0.95f)
        );

        TrackMatcher
            .Match(state)
            .Records.Select(r =>
                r.SongId == a ? "A"
                : r.SongId == b ? "B"
                : "open"
            )
            .Should()
            .Equal("A", "B", "A", "B");
    }

    [Test]
    public void APartNamingTwoSongsRetitledToARepeatIsOneRulingNotTwo()
    {
        // "Foo" was ruled to songs A and B; the source now says "Foo > Foo". Splitting the two
        // rows would place both Foos, one song each, which no one decided.
        var (a, b) = (SongId.New(), SongId.New());
        var state = OneTrack(
            "Foo > Foo",
            new ExistingPart("Foo", a, true, 0.95f, SegueAfter: true),
            new ExistingPart("Foo", b, true, 0.95f)
        );

        TrackMatcher
            .Match(state)
            .Records.Select(r =>
                r.SongId == a ? "A"
                : r.SongId == b ? "B"
                : r.Basis
            )
            .Should()
            .Equal("A", "B", "open");
    }

    [Test]
    public void AnOpenRepeatAfterAPartNamingTwoSongsStaysOpen()
    {
        var (a, b) = (SongId.New(), SongId.New());
        var state = OneTrack(
            "Foo > Foo",
            new ExistingPart("Foo", a, true, 0.95f, SegueAfter: true),
            new ExistingPart("Foo", b, true, 0.95f, SegueAfter: true),
            new ExistingPart("Foo", null, false, 0.9f, "open")
        );

        TrackMatcher
            .Match(state)
            .Records.Select(r =>
                r.SongId == a ? "A"
                : r.SongId == b ? "B"
                : r.Basis
            )
            .Should()
            .Equal("A", "B", "open");
    }

    [Test]
    public void ATrackRetitledToPartOfItsOldTitleDropsTheRuling()
    {
        // Kept by position is for a newer parser reading the same title, not a shorter title.
        var state = OneTrack("Bar", new ExistingPart("Foo Bar", SongId.New(), true, 0.95f));

        var match = TrackMatcher.Match(state);

        match.Records.Should().BeEmpty();
        match.Cleared.Should().Equal(state.Tracks[0].Uuid);
    }

    [Test]
    public void APartNamingTwoSongsIsOnePlacement()
    {
        // "Foo" was ruled to two songs; the title names Foo again after X, unplaced.
        var state = OneTrack(
            "Foo > X > Foo",
            new ExistingPart("Foo", SongId.New(), true, 0.95f, SegueAfter: true),
            new ExistingPart("Foo", SongId.New(), true, 0.95f, SegueAfter: true),
            new ExistingPart("X", null, false, 0.9f, "open", SegueAfter: true),
            new ExistingPart("Foo", null, false, 0.9f, "open")
        );

        CatalogueLlm.UnresolvedKeys(state).Keys.Should().BeEquivalentTo("foo", "x");
    }

    [Test]
    public void ASandwichKeepsOneRulingPerOccurrence()
    {
        var (rebubula, dragon, track) = (SongId.New(), SongId.New(), Guid.NewGuid());
        var state = new Relisten.Normalization.Songs.CatalogueState
        {
            ArtistUuid = Guid.NewGuid(),
            ArtistName = "moe.",
            Songs =
            [
                new Relisten.Normalization.Songs.CatalogueSong(rebubula, "Rebubula", SongKind.Song),
                new Relisten.Normalization.Songs.CatalogueSong(
                    dragon,
                    "Paper Dragon",
                    SongKind.Song
                ),
            ],
            Aliases = new Dictionary<string, SongId>(),
            UnmappedSetlistSongs = [],
            Tracks =
            [
                new Relisten.Normalization.Songs.CatalogueTrack(
                    track,
                    1,
                    TitleParser.Parse("Rebula > Paper Dragon > Rebula", 1)
                )
                {
                    // "Rebula" is a one-off spelling the LLM ruled on, at both ends.
                    Existing =
                    [
                        // A duplicate left by title-matcher@2.0.0 before this fix.
                        new("Rebula", rebubula, true, 0.95f, SegueAfter: true),
                        new("Rebula", rebubula, true, 0.95f, SegueAfter: true),
                        new("Paper Dragon", dragon, true, 0.95f, "song_name", SegueAfter: true),
                        new("Rebula", rebubula, true, 0.95f),
                    ],
                },
            ],
        };

        var records = Relisten.Normalization.Songs.TrackMatcher.Match(state).Records;

        records
            .Select(r =>
                $"{r.Part}:{(r.SongId == rebubula ? "Rebubula" : "Paper Dragon")}:{r.Basis}"
            )
            .Should()
            .Equal("1:Rebubula:ruling", "2:Paper Dragon:song_name", "3:Rebubula:ruling");
    }
}
