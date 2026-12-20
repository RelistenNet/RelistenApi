using FluentAssertions;
using NUnit.Framework;
using Relisten.Import;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
internal class TestRecordingVenue
{
    [Test]
    public void AnAliasMustUniquelyConfirmAnExistingShowVenueForThisArtist()
    {
        var arena = new RecordingVenue(10, "Knickerbocker Arena", "Albany, NY", "arena");
        var unknown = new RecordingVenue(1, "Unknown Venue", "Unknown Location", null);
        var name = new RecordingVenueAlias("mvp arena", "arena", "Albany", "NY", "US");
        int? Read(RecordingVenue[] venues, params RecordingVenueAlias[] names) =>
            RecordingVenue.Match(unknown, arena, venues, "The MVP Arena", "Albany, NY", names);
        Read([arena], name).Should().Be(10);
        Read([arena], name, name with { Canonical = "other" }).Should().BeNull();
        Read([arena], name with { City = "Buffalo" }).Should().BeNull();
        Read([], name).Should().BeNull();
        RecordingVenue
            .Match(unknown, arena, [arena], "The MVP Arena", "Albany, NY")
            .Should()
            .BeNull();
    }

    [Test]
    public void EquivalentLocationsFillAnExistingNameButCannotOverrideCanonicalDisagreement()
    {
        var club = new RecordingVenue(3, "Chameleon Club", "Unknown Location", null);
        var first = club with { Id = 4, Location = "Lancaster, Pa" };
        var second = club with { Id = 5, Location = "Lancaster, PA" };
        int? Match(RecordingVenue a, RecordingVenue b) =>
            RecordingVenue.Match(
                club,
                club,
                [a, b],
                null,
                "Lancaster, PA",
                allowLocationVariants: true
            );
        Match(first, second).Should().Be(5);
        Match(first with { Canonical = "one" }, second with { Canonical = "two" })
            .Should()
            .BeNull();
    }

    [Test]
    public void FillingALocationMustNotPromoteAnotherTapesVenue()
    {
        var show = new RecordingVenue(30, "The Hall", "Unknown Location", null);
        var other = new RecordingVenue(20, "The Theater", "Albany, NY", null);
        var selected = show with { Id = 10, Location = "Albany, NY" };
        RecordingVenue.DisplacesShow(show, selected, other).Should().BeTrue();
        RecordingVenue
            .DisplacesShow(
                show,
                selected,
                other with
                {
                    Name = show.Name,
                    Location = "Buffalo, NY",
                }
            )
            .Should()
            .BeTrue();
        RecordingVenue
            .DisplacesShow(
                show,
                selected,
                other with
                {
                    Name = show.Name,
                    Location = "Albany, New York",
                }
            )
            .Should()
            .BeFalse();
        RecordingVenue.DisplacesShow(show, selected with { Id = 40 }, other).Should().BeFalse();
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
