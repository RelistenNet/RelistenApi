using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Relisten.Normalization;
using Relisten.Normalization.Songs;
using Relisten.Normalization.Titles;

namespace Relisten.NormalizationTests;

[TestFixture]
public class TestPhishArchiveTitles
{
    [TestCase("The Divided Sky", "Divided Sky", false)]
    [TestCase("LIZARDS!", "The Lizards", false)]
    [TestCase("Moma Dance", "The Moma Dance", false)]
    [TestCase("2001 >", "Also Sprach Zarathustra", true)]
    [TestCase("Squirming Coil", "The Squirming Coil", false)]
    public void ArchiveTitlesMatchTheExistingSong(string title, string name, bool segue)
    {
        var song = new CatalogueSong(SongId.New(), name, SongKind.Song);
        var archive = NewTrack(title, true);
        var phishin = NewTrack(title, false);

        var record = TrackMatcher
            .Match(State([song], archive, phishin))
            .Records.Should()
            .ContainSingle()
            .Subject;
        record.TrackUuid.Should().Be(archive.Uuid);
        record.SongId.Should().Be(song.Id);
        record.SegueAfter.Should().Be(segue);
    }

    [TestCase("Intro", 1)]
    [TestCase("Encore Break:", 1)]
    [TestCase("rowdy wooks", 1)]
    [TestCase("crowd/tuning", 2)]
    [TestCase("Big Ball Jam >", 1)]
    public void ArchiveStageNoiseResolvesWithoutASong(string title, int parts)
    {
        var records = TrackMatcher.Match(State([], NewTrack(title, true))).Records;

        records.Should().HaveCount(parts);
        records
            .Should()
            .OnlyContain(r => r.Resolved && r.SongId == null && r.Basis == TrackBasis.Noise);
    }

    [Test]
    public void TapeCutsCanSplitAnAliasOrSeparateTwoWords()
    {
        var song = SongId.New();
        var alternate = SongId.New();
        var lookup = new SongLookup(
            [],
            new Dictionary<string, SongId>
            {
                ["yem"] = song,
                ["divided sky"] = alternate,
                ["dividedsky"] = song,
            }
        );

        lookup.Resolve(TitleParser.Parse("YE//M").Parts.Single())!.Songs.Should().Equal(song);
        lookup
            .Resolve(TitleParser.Parse("Divided//Sky").Parts.Single())!
            .Songs.Should()
            .Equal(alternate);
        lookup.Resolve(TitleParser.Parse("YE//X").Parts.Single()).Should().BeNull();
    }

    [Test]
    public void TheArticleFallbackKeepsTheExactSongWhenBothNamesExist()
    {
        var first = new CatalogueSong(SongId.New(), "The Song", SongKind.Song);
        var second = new CatalogueSong(SongId.New(), "Song", SongKind.Song);
        var exact = NewTrack("The Song", true);
        var state = State([first, second], exact);

        TrackMatcher.Match(state).Records.Single().SongId.Should().Be(first.Id);
    }

    private static CatalogueTrack NewTrack(string title, bool archive) =>
        new(Guid.NewGuid(), 1, TitleParser.Parse(title, 1)) { IsPhishArchiveRecording = archive };

    private static CatalogueState State(
        IReadOnlyList<CatalogueSong> songs,
        params CatalogueTrack[] tracks
    ) =>
        new()
        {
            ArtistUuid = Guid.NewGuid(),
            ArtistName = "Phish",
            UnmappedSetlistSongs = [],
            Aliases = new Dictionary<string, SongId>(),
            Songs = songs,
            Tracks = tracks,
        };
}
