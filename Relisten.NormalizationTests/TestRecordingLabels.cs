using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Relisten.Normalization;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;

namespace Relisten.NormalizationTests;

[TestFixture]
public class TestRecordingLabels
{
    private static readonly RecordingTitles Titles = new SongVocabulary(
        1,
        "Artist",
        "artist",
        new[]
        {
            "13 Days",
            "Days",
            "Jack Straw",
            "Straw",
            "Cold Rain And Snow",
            "Bertha",
            "46 Days",
        }
            .Select(name => new CatalogueSong(SongId.New(), name, null))
            .ToList(),
        new Dictionary<string, SongId> { ["rain"] = SongId.New() }
    ).Index();

    [Test]
    public void PreserveThePrintedMedleyAndTheNumericSongAfterASetRestart()
    {
        RecordingLabels
            .Clean(
                [
                    (10, "gd82-08-29 s2t01 Tuning"),
                    (11, "gd82-08-29 s2t02 Jack Straw > Rain (with Bob)"),
                    (12, "gd82-08-29 s2t03 46 Days"),
                    (13, "gd82-08-29 s2t04 Bertha > Unidentified"),
                ],
                Titles
            )
            .Should()
            .BeEquivalentTo(
                new[] { (10, "Tuning"), (11, "Jack Straw > Rain (with Bob)"), (12, "46 Days") }
            );
    }

    [Test]
    public void KeepTheWholeSongEvenWhenTheShorterTitleAlsoMatches()
    {
        RecordingLabels
            .Clean(
                [
                    (10, "10 Bertha"),
                    (11, "11 Jack Straw"),
                    (12, "12 Cold Rain And Snow"),
                    (13, "13 Days >"),
                    (14, "14 Bertha"),
                ],
                Titles
            )
            .Select(t => t.Position)
            .Should()
            .BeEquivalentTo(new[] { 10, 11, 12, 14 });
    }

    [Test]
    public void ExplicitCodesCanRestartOrRunOutOfOrderWithoutChangingTheTapersTitles()
    {
        RecordingLabels
            .Clean(
                [
                    (1, "2021-10-24_mk2h s01t02_A Wave of Hope"),
                    (2, "2021-10-24_mk2h s01t04_Bouncing Around the Room"),
                    (3, "2021-10-24_mk2h s01t03_Fee >"),
                    (4, "2021-10-24_mk2h_s02t01_Maze"),
                ],
                RecordingTitles.TextOnly
            )
            .Should()
            .Equal((1, "A Wave of Hope"), (2, "Bouncing Around the Room"), (3, "Fee >"));
    }

    [Test]
    public void KeepIsolatedNumbersAndNeverCutThroughWords()
    {
        RecordingLabels
            .Clean(
                [
                    (1, "01 Bertha"),
                    (2, "gd19790902.02.jack straw"),
                    (3, "03 Tuning"),
                    (4, "Jack Straw.mp3"),
                    (5, "Jack Strw.mp3"),
                ],
                Titles
            )
            .Should()
            .Equal((4, "Jack Straw"));
    }
}
