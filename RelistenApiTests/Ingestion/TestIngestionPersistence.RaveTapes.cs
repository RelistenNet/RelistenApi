using Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Relisten.Catalog;
using Relisten.Import.RaveTapes;
using ArchiveFile = Relisten.Vendor.ArchiveOrg.Metadata.File;

namespace RelistenApiTests.Ingestion;

public partial class TestIngestionPersistence
{
    [Test]
    public async Task RaveVolumeSplitsSameNightBySeriesAndKeepsPlayableLinksOnRetry()
    {
        var shows = RaveCatalog
            .Group(
                new() { identifier = "rave-tapes-1994", title = "Rave Tapes (1994)" },
                new[] { "Quest", "Amazon" }.Select(series =>
                    RaveTape.Parse(
                        new ArchiveFile
                        {
                            name =
                                $"Rave Tapes (1994)/1994-12-31 - {series} [Club, London] - DJ Rap [Part 2].mp3",
                            title = "Part 2",
                            length = "45:00",
                            md5 = series,
                        }
                    )
                )
            )
            .ToArray();
        using var scope = host.Services.CreateScope();
        var importer = ActivatorUtilities.CreateInstance<RaveTapeImport>(scope.ServiceProvider);
        var collections = new CuratedCollectionReader(
            db,
            new(new(), new(NullLogger<CatalogVenueMetadataReader>.Instance), new(), new(), new())
        );

        async Task<Guid[]> PublishedTracks() =>
            (
                await db.WithWriteConnection(c =>
                    c.QueryAsync<Guid>(
                        """
                        SELECT t.uuid FROM source_tracks t
                        JOIN sources s ON s.id=t.source_id
                        JOIN show_source_information info ON info.show_id=s.show_id
                        JOIN links l ON l.source_id=s.id
                        JOIN features f ON f.artist_id=s.artist_id AND f.source_information AND f.taper_notes
                        WHERE 'uk-rave-tapes'=ANY(s.upstream_collections) AND NOT t.is_orphaned
                          AND l.url='https://archive.org/details/rave-tapes-1994'
                          AND t.mp3_url LIKE 'https://archive.org/download/rave-tapes-1994/%'
                          AND t.title='DJ Rap [Part 2]'
                          AND s.source='Rave Tapes (1994), 1 MP3'
                          AND s.is_soundboard AND s.recording_type='SBD' AND info.has_soundboard_source
                          AND s.taper_notes LIKE '%Compiled by Baguette4334'
                          AND s.taper IS NULL AND s.transferrer IS NULL
                        ORDER BY t.uuid
                        """
                    )
                )
            ).ToArray();

        await importer.ImportAsync(shows, default);
        var first = await PublishedTracks();
        first.Should().HaveCount(2);

        // Series created by the first version only advertised descriptions.
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                """
                UPDATE sources SET upstream_collections=ARRAY['uk-rave-tapes']
                WHERE 'uk-rave-tapes'=ANY(upstream_collections);
                UPDATE features SET source_information=false, taper_notes=false
                WHERE artist_id IN (SELECT id FROM artists WHERE slug='uk-rave-quest')
                """
            )
        );
        await importer.ImportAsync(shows, default);

        (await PublishedTracks()).Should().Equal(first);
        var collection = await collections.BySlug("uk-rave-tapes", default);
        collection!.ShowCount.Should().Be(2);
        collection.ArtistCount.Should().Be(2);
        (await collections.BySlug("rave-tapes", default))!.ShowCount.Should().Be(2);

        await VerifyRaveExpansion(importer, shows, first, collections);
    }

    private async Task VerifyRaveExpansion(
        RaveTapeImport importer,
        RaveShow[] volumes,
        Guid[] originalTracks,
        CuratedCollectionReader collections
    )
    {
        var shows = ReviewedRaveShows.Combine(
            volumes,
            [
                new(
                    "Quest",
                    "1994-12-31",
                    true,
                    [new("Colin Faver", "faver", "live.mp3", "extra", 2690)]
                ),
                new(
                    "Fuse",
                    "1998-11-07",
                    false,
                    [new("Cari Lekebusch", "fuse", "live #1.mp3", "belgium", 3400)]
                ),
            ]
        );
        await importer.ImportAsync(shows, default);

        // Only the item changed. A filename-only comparison would leave the wrong URL.
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                "UPDATE source_tracks SET mp3_url='https://archive.org/download/other/live.mp3' WHERE mp3_md5='extra'"
            )
        );
        await importer.ImportAsync(shows, default);

        var tracks = (
            await db.WithWriteConnection(c =>
                c.QueryAsync<(Guid Id, int Source, string Url, bool Soundboard, string Notes)>(
                    """
                    SELECT t.uuid, s.id, t.mp3_url, s.is_soundboard, s.taper_notes
                    FROM source_tracks t JOIN sources s ON t.source_id=s.id
                    WHERE 'rave-tapes'=ANY(s.upstream_collections) AND NOT t.is_orphaned
                    """
                )
            )
        ).ToArray();
        tracks.Should().HaveCount(4);
        var originals = tracks.Where(t => originalTracks.Contains(t.Id)).ToArray();
        originals.Should().HaveCount(2);
        var extra = tracks.Single(t => t.Url == "https://archive.org/download/faver/live.mp3");
        originals.Should().Contain(t => t.Source == extra.Source);
        extra.Soundboard.Should().BeTrue();

        var fuse = tracks.Single(t => t.Url == "https://archive.org/download/fuse/live%20%231.mp3");
        fuse.Soundboard.Should().BeFalse();
        fuse.Notes.Should().NotContain("Baguette4334");

        (await collections.BySlug("rave-tapes", default))!.ShowCount.Should().Be(3);
        (await collections.BySlug("uk-rave-tapes", default))!.ShowCount.Should().Be(2);
    }
}
