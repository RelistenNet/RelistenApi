using FluentAssertions;
using Relisten.Normalization;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;

namespace Relisten.NormalizationTests;

[TestFixture]
public class TestRecordingTitlePolicy
{
    private static RecordingTitlePolicy Policy(
        string name,
        string title,
        RecordingTitles? titles = null
    )
    {
        var input = RecordingInput.PhishIn("test", "1995-12-02", "") with
        {
            Files =
            [
                new RecordingFile(1, name, 200, title),
                new RecordingFile(2, "t02.mp3", 300, "Track 2"),
            ],
        };
        return new RecordingTitlePolicy(input, titles ?? RecordingTitles.TextOnly);
    }

    [TestCase("Mike_s Song", "Mikes Songg", "02 - Mikes Songg")]
    [TestCase("Tube", "Sand", "02 - Sand")]
    [TestCase("Mike_s Song", "Mike's Song", "03 - Mike's Song")]
    [TestCase("Mike_s Song", "Mike's Song", "02 - Shade")]
    [TestCase("Mike_s Song", "Mike's Song", "Mike's Song")]
    [TestCase("Mike_s Song > Shade", "Mike's Song", "02 - Mike's Song")]
    [TestCase("Mike_s Song (acoustic)", "Mike's Song", "02 - Mike's Song")]
    public void HoldUnconfirmedOrLossyChanges(string spelling, string proposed, string line)
    {
        var filename = $"02 {spelling}.mp3";
        var vocabulary = new SongVocabulary(
            1,
            "Artist",
            "artist",
            [
                new(SongId.New(), "Mike's Song", null),
                new(SongId.New(), "Tube", null),
                new(SongId.New(), "Sand", null),
            ],
            new Dictionary<string, SongId>()
        );
        var claim = new Conflict(
            "title",
            2,
            filename,
            proposed,
            "Conflict",
            new Evidence("sheet.txt", 2, line)
        );
        var file = new RecordingFile(2, filename, 591, filename);
        RecordingTitlePolicy.ConfirmSpelling(file, claim, vocabulary.Index()).Should().BeNull();
    }

    [Test]
    public void APlaceholderTagCannotHideTheSongInTheFilename()
    {
        var policy = Policy("01 Bertha.mp3", "Track 1");
        policy.Decide(1, "Jack Straw", null, []).Should().Be(TitleDecision.Review);
        policy.Decide(1, "Bertha", null, []).Should().Be(TitleDecision.SameSong);
    }

    [TestCase("Marker 1")]
    [TestCase("tmp")]
    [TestCase("unknown")]
    [TestCase("show.d1t01.mp3")]
    public void EmptyLabelsCanBeFilled(string title)
    {
        Policy("show.d1t01.mp3", title)
            .Decide(1, "Gravity", null, [])
            .Should()
            .Be(TitleDecision.Fill);
    }

    [TestCase("t01 - She Caught The Katy.mp3", "Blight")]
    [TestCase("disc 1/01 Bertha.mp3", "Jack Straw")]
    [TestCase("Gravity", "Kiss The Ring")]
    [TestCase("Eternity", "When I Paint My Masterpiece")]
    public void ANameOverridesNumberOrderEvenInsideAPath(string title, string proposed)
    {
        Policy(title.EndsWith(".mp3") ? title : "t01.mp3", title)
            .Decide(1, proposed, HeadingMatch.NumberedSequence, [])
            .Should()
            .Be(TitleDecision.Review);
    }

    [Test]
    public void LearningThePrintedSpellingCannotTurnASongBackIntoAFilename()
    {
        var song = new CatalogueSong(SongId.New(), "The Oh Kee Pa Ceremony", SongKind.Song);
        var titles = new SongVocabulary(
            1,
            "Phish",
            "phish",
            [song],
            new Dictionary<string, SongId> { ["oh kee pah"] = song.Id }
        ).Index();
        const string file = "ph1990.01.25.t10_OhKeePah.mp3";
        var printed = new PrintedSong(
            "Oh Kee Pah",
            1,
            null,
            new Evidence("notes", 2, "10. Oh Kee Pah >")
        );
        Policy(file, file, titles)
            .Decide(1, printed.Title, null, [printed])
            .Should()
            .Be(TitleDecision.SameSong);
    }

    [Test]
    public void RemovingSpacesCannotDiscardAKnownSong()
    {
        var song = new CatalogueSong(SongId.New(), "Thunderhead", SongKind.Song);
        var titles = new SongVocabulary(
            1,
            "Phish",
            "phish",
            [song],
            new Dictionary<string, SongId> { { "thunder tune", song.Id } }
        ).Index();
        var policy = Policy("04 Thunderhead.mp3", "04 Thunderhead.mp3", titles);
        policy.Decide(1, "Thunder Head", null, []).Should().Be(TitleDecision.Review);
        policy.Decide(1, "Thunder Tune", null, []).Should().Be(TitleDecision.SameSong);
        policy.Decide(1, "Reba > Thunderhead", null, []).Should().Be(TitleDecision.Medley);
    }

    [TestCase(HeadingMatch.Duration)]
    [TestCase(HeadingMatch.FileCode)]
    public void AShiftRequiresBothTheFileAndTheDisplacedSong(HeadingMatch match)
    {
        var policy = Policy("t01.mp3", "Gravity");
        var song = new PrintedSong("Gravity", 2, null, new Evidence("notes", 2, "02 Gravity"));
        policy.Decide(1, "Kiss The Ring", match, []).Should().Be(TitleDecision.Review);
        policy
            .Decide(1, "Kiss The Ring", match, [song with { Track = 1 }])
            .Should()
            .Be(TitleDecision.Review);
        policy
            .Decide(1, "Kiss The Ring", HeadingMatch.Model, [song])
            .Should()
            .Be(TitleDecision.Review);
        policy.Decide(1, "Kiss The Ring", match, [song]).Should().Be(TitleDecision.ShiftedTag);
    }
}
