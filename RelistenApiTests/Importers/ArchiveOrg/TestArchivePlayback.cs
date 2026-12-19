using FluentAssertions;
using Relisten.Import;
using File = Relisten.Vendor.ArchiveOrg.Metadata.File;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
public class TestArchivePlayback
{
    [Test, SetCulture("fr-FR")]
    public void PlaybackOrdersDerivativesAndUsesTheOriginalOnlyForMissingTitles()
    {
        var original = new File
        {
            name = "show.flac",
            format = "Flac",
            title = "Cassidy",
        };
        var second = new File
        {
            name = "02.mp3",
            format = "VBR MP3",
            original = original.name,
            length = "1:02:03",
        };
        var first = new File
        {
            name = "01.mp3",
            format = "VBR MP3",
            original = original.name,
            title = "Intro",
            length = "62.75",
        };

        var tracks = ArchivePlayback.InOrder([second, original, first]).ToArray();

        tracks
            .Select(t => (t.Position, t.Title, t.Seconds))
            .Should()
            .Equal((1, "Intro", 63), (2, "Cassidy", 3723));
        tracks[1].Flac.Should().BeSameAs(original);
    }

    [TestCase("NaN")]
    [TestCase("-1:30")]
    [TestCase("2147483648")]
    public void InvalidDurationsNeverWrapIntoPlayback(string length) =>
        ArchivePlayback.Duration(length).Should().BeNull();
}
