using FluentAssertions;
using Relisten.Import.RaveTapes;
using File = Relisten.Vendor.ArchiveOrg.Metadata.File;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
public class TestRaveTapes
{
    [Test]
    public void PackNumbersOverrideRestartedTrackTagsAndDuplicateAudioPlaysOnce()
    {
        const string night =
            "1994-12-31 - Dreamscape - 'Dreamscape XV vs XVI' [The Sanctuary, Milton Keynes] - ";
        var show = RaveCatalog
            .Group(
                new() { identifier = "rave-tapes-1994", title = "Rave Tapes (1994)" },
                [
                    Tape(night + "2.01 - Brisk", "a", "1"),
                    Tape(night + "1.02 - Grooverider", "b", "2"),
                    Tape(night + "1.01 - Slipmatt", "c", "1"),
                    Tape(
                        night.Replace("XV vs XVI", "XV versus XVI") + "1.02 - Grooverider",
                        "b",
                        "2"
                    ),
                ]
            )
            .Single();

        show.Tracks.Select(t => t.Title).Should().Equal("Slipmatt", "Grooverider", "Brisk");
        show.Packs.Select(p => p.StartTrack).Should().Equal(1, 3);
        show.Packs.Last().Label.Should().Be("Dreamscape XV vs XVI, Pack 2");
        show.Source.Should().Be("Rave Tapes (1994), 3 MP3s");
        show.Notes.Should().Be("Dreamscape XV vs XVI\nCompiled by Baguette4334");
    }

    [Test]
    public void UnnumberedSidesFollowTrackTagsEvenWhenTheSeriesSpellingChanges()
    {
        var show = RaveCatalog
            .Group(
                new() { identifier = "rave-tapes-1988-1991", title = "Rave Tapes (1988-1991)" },
                [
                    Tape(
                        "1991-12-27 - Bangin Tunes' - 'The Second Coming' [The Eclipse, Coventry] - Grooverider [Part 2]",
                        "b",
                        "2"
                    ),
                    Tape(
                        "1991-12-27 - Bangin' Tunes - 'The Second Coming' [The Eclipse, Coventry] - Grooverider [Part 1]",
                        "a",
                        "1"
                    ),
                ]
            )
            .Single();

        show.Packs.Should().ContainSingle();
        show.Tracks.Select(t => t.Title)
            .Should()
            .Equal("Grooverider [Part 1]", "Grooverider [Part 2]");
    }

    [TestCase("1992-05-22-29", "1992-05-XX", "22–29 May 1992")]
    [TestCase("1994-10-xx & 1994-11-xx", "1994-XX-XX", "October–November 1994")]
    public void RangeStaysOnTheBillWithoutInventingADay(string dates, string display, string range)
    {
        var tape = Tape($"{dates} - Amazon [First Base, Wolverhampton] - 01 - DJ Hype", "a", "1");
        tape.DisplayDate.Should().Be(display);
        tape.Event.Should().Contain(range);
    }

    [Test]
    public void ReviewedShowsRequireAnExplicitUkClassification()
    {
        const string json = """
            [{"Series": "Ark", "Date": "1995-07-01", "Tracks": [
                {"Title": "Carl Cox", "Item": "ark", "File": "live.mp3", "Md5": "abc", "Seconds": 3600}
            ]}]
            """;
        using var data = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));

        var read = () => ReviewedRaveShows.Deserialize(data);

        read.Should().Throw<InvalidDataException>().WithMessage("*ReviewedShows.json*UK*");
    }

    [Test]
    public void ReviewedTapesKeepPartialDatesAndPairSidesAcrossUploads()
    {
        var shows = ReviewedRaveShows.Combine([], ReviewedRaveShows.Read());
        var loveOfLife = shows.Where(s => s.Series == "Love of Life").ToArray();
        var show = loveOfLife.Single(s => s.Date == "1997-XX-XX");

        loveOfLife.Should().Contain(s => s.Date == "1995-09-XX");
        show.Venue.Should().BeNull();
        show.UK.Should().BeFalse();
        show.Tracks.Select(t => t.Item).Should().OnlyHaveUniqueItems();
        show.Packs.Select(p => (p.Label, p.StartTrack))
            .Should()
            .Equal(
                ("Billy Nasty, Love of Life ’97", 1),
                ("Billy Nasty, Spotted Globes", 2),
                ("Carl Cox, Untitled", 4)
            );
        show.Tracks.Skip(1)
            .Select(t => t.Title)
            .Should()
            .Equal(
                "Billy Nasty [Side A]",
                "Billy Nasty [Side B]",
                "Carl Cox [Side A]",
                "Carl Cox [Side B]"
            );
    }

    [Test]
    public void ASecondUploadOfVolumeAudioFailsBeforePublicationEvenUnderAnotherDate()
    {
        var volumes = RaveCatalog.Group(
            new() { identifier = "rave-tapes-1994", title = "Rave Tapes (1994)" },
            [Tape("1994-07-30 - World Dance [Airport] - Dr S Gachet", "same", "1")]
        );

        var import = () =>
            ReviewedRaveShows.Combine(
                volumes,
                [
                    new(
                        "World Dance",
                        "1994-04-02",
                        true,
                        [new("Gachet", "april", "renamed.mp3", "same", 2250)]
                    ),
                ]
            );

        import.Should().Throw<InvalidDataException>().WithMessage("*renamed.mp3*");
    }

    private static RaveTape Tape(string name, string checksum, string track) =>
        RaveTape.Parse(
            new File
            {
                name = name + ".mp3",
                md5 = checksum,
                track = track,
                length = "2250.1",
            }
        );
}
