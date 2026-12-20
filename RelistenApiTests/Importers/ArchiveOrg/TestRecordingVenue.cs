using FluentAssertions;
using NUnit.Framework;
using Relisten.Import;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
internal class TestRecordingVenue
{
    [Test]
    public void FillingALocationMustNotPromoteAnotherTapesVenue()
    {
        var show = new RecordingVenue(30, "The Hall", "Unknown Location", null);
        var other = new RecordingVenue(20, "The Theater", "Albany, NY", null);
        RecordingVenue.DisplacesShow(show, 10, other).Should().BeTrue();
        RecordingVenue.DisplacesShow(show, 40, other).Should().BeFalse();
    }

    [Test]
    public void OnlyResolveAnUnambiguousExistingPlaceWithoutDisplacingAKnownVenue()
    {
        var hall = new RecordingVenue(1, "The Hall", "Albany, NY", null);
        var unknown = new RecordingVenue(2, "Unknown Venue", "Unknown Location", null);
        int? Match(RecordingVenue current, RecordingVenue? show, params RecordingVenue[] venues) =>
            RecordingVenue.Match(current, show, venues, "The Hall", "Albany, New York");
        Match(unknown, null, hall).Should().Be(1);
        Match(unknown, null, hall, hall with { Id = 3 }).Should().BeNull();
        Match(hall, null, hall).Should().BeNull();
        Match(unknown, hall with { Id = 4, Name = "Other" }, hall).Should().BeNull();
        Match(hall with { Id = 5, Location = "Unknown Location" }, null, hall).Should().Be(1);
    }
}
