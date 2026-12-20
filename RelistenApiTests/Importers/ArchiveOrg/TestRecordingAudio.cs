using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using Relisten.Normalization.Recordings;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
internal class TestRecordingAudio
{
    [Test]
    public void FmBroadcastCountsAsSoundboardAndRetainsItsType()
    {
        var recording = new RecordingDetails(
            null,
            null,
            "FM",
            null,
            null,
            null,
            [],
            [],
            new Dictionary<string, Evidence> { ["kind"] = new("notes", 1, "FM broadcast") }
        );
        RecordingEvidence.Audio(recording).Should().Be(("FM", true));
    }

    [TestCase("SBD + AUD matrix", true)]
    [TestCase("4 mic AUD matrix at the SBD", false)]
    [TestCase("Matrix", null)]
    [TestCase("Matrix with Schoeps MK4", null)]
    [TestCase("1st set AUD. 2nd set matrix", null)]
    [TestCase("Matrix: Schoeps MK4 + Neumann KM184", false)]
    [TestCase("Matrix with an SBD patch", null)]
    public void OnlyTheInputsDetermineWhetherAMatrixHasABoard(string quote, bool? board)
    {
        var recording = new RecordingDetails(
            null,
            null,
            "Matrix",
            quote,
            null,
            null,
            [],
            [],
            new Dictionary<string, Evidence> { { "kind", new("notes", 1, quote) } }
        );
        RecordingEvidence.Audio(recording).Should().Be(("Matrix", board));
    }
}
