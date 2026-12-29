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
    }
}
