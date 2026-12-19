using System;
using System.Threading.Tasks;
using FluentAssertions;
using NUnit.Framework;

namespace Relisten.RecordingMetadata.Tests;

[TestFixture]
public class TestPhishinPreview
{
    private static PhishinSource Source(string? notes) =>
        new(Guid.NewGuid(), "123", "1995-12-02", notes, false, false, null, null, null, null);

    [Test]
    public async Task SplitAnUnlabelledSignalPathWithoutPromotingTheTransferEngineerToTaper()
    {
        var source = Source(
            """
            Neumann KM184>DAT(48)>Montego II(44.1)
            transferred by Jamie Lee (jamie_at_example.com)
            Set 2
            1) Simple > Maze
            """
        );
        var preview = await PhishinPreview.ReadAsync(source, null, default);
        var details = preview.Recording!;
        details.Source.Should().Be("Neumann KM184");
        details.Lineage.Should().Be("DAT(48)>Montego II(44.1)");
        var credit = details.Credits.Should().ContainSingle().Which;
        credit.Role.Should().Be("transfer");
        credit.Name.Should().Be("Jamie Lee");
        credit.Evidence!.Quote.Should().NotContain("example.com");
        details.Evidence["lineage"].Line.Should().Be(1);
    }

    [Test]
    public async Task AbsentNotesAndMissingModelReplyRemainDistinguishable()
    {
        var offline = SnapshotModel.Create(null, true);
        var source = Source(null);
        var empty = await PhishinPreview.ReadAsync(source, offline, default);
        empty.Status.Should().Be("noNotes");
        empty.Recording.Should().BeNull();

        var updated = source with { Notes = "Taped by Jamie Lee, please contact me for a copy." };
        var partial = await PhishinPreview.ReadAsync(updated, offline, default);
        partial.Revision.Should().NotBe(empty.Revision);
        partial.Status.Should().Be("parserOnly");
        partial.Recording!.Credits.Should().ContainSingle().Which.Name.Should().Be("Jamie Lee");
    }
}
