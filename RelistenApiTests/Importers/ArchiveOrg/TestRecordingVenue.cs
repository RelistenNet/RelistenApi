using FluentAssertions;
using NUnit.Framework;
using Relisten.Import;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
internal class TestRecordingVenue
{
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
