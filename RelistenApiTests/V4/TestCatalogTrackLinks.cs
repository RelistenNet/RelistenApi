using FluentAssertions;
using Relisten.Catalog;

namespace RelistenApiTests.V4;

[TestFixture]
public sealed class TestCatalogTrackLinks
{
    [Test]
    public void Repeated_titles_skip_reserved_names_across_sets_and_start_over_on_another_source()
    {
        static CatalogTrack Track(Guid source, int position, string slug) =>
            new()
            {
                uuid = Guid.NewGuid(),
                source_uuid = source,
                source_set_uuid = Guid.NewGuid(),
                track_position = position,
                title = "Tweezer",
                slug = slug,
            };

        var tape = Guid.NewGuid();
        var first = Track(tape, 1, "tweezer");
        var second = Track(tape, 2, "tweezer");
        var third = Track(tape, 3, "tweezer-2");
        var other = Track(Guid.NewGuid(), 1, "track-01");
        CatalogTrackLinks.Assign([third, second, first, other]);

        // Old ambiguous names survive intact. Neither new alias inherits the ambiguity.
        first.slug.Should().Be("tweezer");
        second.slug.Should().Be("tweezer");
        first.NormalizedSlug.Should().Be("tweezer-3");
        second.NormalizedSlug.Should().Be("tweezer-4");
        first.UpstreamSlug.Should().Be(first.NormalizedSlug);
        second.UpstreamSlug.Should().Be(second.NormalizedSlug);
        third.NormalizedSlug.Should().Be("tweezer-2");
        other.NormalizedSlug.Should().Be("tweezer");
    }
}
