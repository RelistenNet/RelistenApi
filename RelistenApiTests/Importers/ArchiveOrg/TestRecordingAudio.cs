using FluentAssertions;
using NUnit.Framework;
using Relisten.Import;
using static Relisten.Import.PublicationMode;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
internal class TestRecordingAudio
{
    [TestCase("AUD", false)]
    [TestCase("SBD", true)]
    [TestCase("Matrix", true)]
    [TestCase("FM", false)]
    public void RollBackTheSoundboardFilterIndependently(string kind, bool board)
    {
        var result = RecordingAudio.Resolve("unknown", !board, null, Publish, Publish, kind);
        result.Soundboard.Should().Be(board);
        RecordingAudio.Resolve(kind, !board, result.Fill, Hold, Hold, null).Should().Be(result);
        var back = RecordingAudio.Resolve(kind, board, result.Fill, Hold, Withdraw, null);
        back.Soundboard.Should().Be(!board);
        back.Type.Should().Be(kind);
        RecordingAudio
            .Resolve(kind, board, result.Fill, Hold, Withdraw, null, providerRefreshed: true)
            .Soundboard.Should()
            .Be(board);
    }

    [Test]
    public void LeaveAnUnclassifiedBoardAlone()
    {
        RecordingAudio
            .Resolve("unknown", true, null, Publish, Publish, null)
            .Soundboard.Should()
            .BeTrue();
    }
}
