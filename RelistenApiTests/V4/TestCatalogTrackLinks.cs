using FluentAssertions;
using Relisten.Catalog;

namespace RelistenApiTests.V4;

[TestFixture]
public sealed class TestCatalogTrackLinks
{
    [Test]
    public void Each_slug_field_counts_repeats_across_sets_and_starts_over_on_another_source()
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
        second.upstream_title = "Set 2 Opener";
        var other = Track(Guid.NewGuid(), 1, "track-01");
        CatalogTrackLinks.Assign([third, second, first, other]);

        // Keep legacy links intact, even if two files have the same old slug.
        first.slug.Should().Be("tweezer");
        second.slug.Should().Be("tweezer");
        first.NormalizedSlug.Should().Be("tweezer");
        second.NormalizedSlug.Should().Be("tweezer-2");
        first.UpstreamSlug.Should().Be(first.NormalizedSlug);
        second.UpstreamSlug.Should().Be("set-2-opener");
        third.NormalizedSlug.Should().Be("tweezer-3");
        third.UpstreamSlug.Should().Be("tweezer-2");
        other.NormalizedSlug.Should().Be("tweezer");
    }
}
