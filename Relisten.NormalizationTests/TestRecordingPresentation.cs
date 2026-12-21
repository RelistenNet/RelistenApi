using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using Relisten.Normalization;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;

namespace Relisten.NormalizationTests;

[TestFixture]
public class TestRecordingPresentation
{
    [Test]
    public void EditOnlyTheSongWordsWithinAMedley()
    {
        var birds = SongId.New();
        var axilla = SongId.New();
        var songs = new SongVocabulary(
            1,
            "Phish",
            "phish",
            [new(birds, "Birds of a Feather", null), new(axilla, "Axilla", null)],
            new Dictionary<string, SongId> { ["boaf"] = birds, ["axilla ii"] = axilla }
        ).Index();
        var display = new RecordingPresentation(songs, [], "");
        display
            .Display(1, "BOAF -> AXILLA II (w/ Trey) >")
            .Should()
            .Be("Birds of a Feather -> AXILLA II (w/ Trey) >");
    }

    [Test]
    public void InsertingSpacesMustNotChangeAKnownSongOnFirstImport()
    {
        var songs = new SongVocabulary(
            1,
            "Artist",
            "artist",
            [new(SongId.New(), "Thunderhead", null), new(SongId.New(), "Thunder Head", null)],
            new Dictionary<string, SongId>()
        ).Index();
        const string name = "Set1T01Thunderhead.mp3";
        var entry = new PrintedSong(
            "Thunder Head",
            1,
            null,
            new Evidence("sheet.txt", 1, "01. Thunder Head")
        );
        var display = new RecordingPresentation(songs, [entry], "");
        display
            .DisplayJoinedFilename(new RecordingFile(1, name, 250, name), entry.Title)
            .Should()
            .BeNull();
    }

    [TestCase("01. Bertha* -> [03:00]", "* with guests", "Bertha* ->")]
    [TestCase("01. Bertha* ->", "* Cover art by Bob", "Bertha ->")]
    [TestCase("Bertha[1] >", "[1] Bertha\n[2] Jack Straw", "Bertha >")]
    [TestCase("Bertha > Jack Straw", "", "Bertha")]
    [TestCase("Jack Straw >", "", "Bertha")]
    public void RestoreOnlyExplicitNotationTheListenerCanInterpret(
        string quote,
        string notes,
        string expected
    )
    {
        var entry = new PrintedSong("Bertha", 1, null, new Evidence("sheet.txt", 1, quote));
        var display = new RecordingPresentation(null, [entry], notes);
        display.Display(1, "Bertha").Should().Be(expected);
    }
}
