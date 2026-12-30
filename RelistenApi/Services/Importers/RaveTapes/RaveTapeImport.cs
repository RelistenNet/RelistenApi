using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Relisten.Api.Models;
using Relisten.Data;

namespace Relisten.Import.RaveTapes;

/// <summary>Publishes the reviewed catalog without starting schedules.</summary>
internal sealed class RaveTapeImport(
    CatalogImportTransaction transaction,
    ArtistService artists,
    VenueService venues,
    SourceService sources,
    ArchivePlaybackWriter playback,
    LinkService links,
    CatalogRebuildService rebuild
)
{
    internal async Task<string> ImportAsync(RaveShow[] shows, CancellationToken token)
    {
        var series = GroupByArtist(shows);

        foreach (var group in series)
        {
            var artist = await transaction.RunCollectionPageAsync(
                DateTimeOffset.UtcNow.AddMinutes(5),
                token,
                () => SaveSeries(group)
            );

            // Rebuilds own their transactions. Always replay them on retry, even
            // when a previous run committed every recording before failing.
            await rebuild.RebuildShows(artist);
            await rebuild.RebuildYears(artist);
            await rebuild.InvalidateArtistCache(artist, token);
        }

        var count = shows.Sum(s => s.Tracks.Length);
        return $"Imported {count} rave tapes across {shows.Length} shows and {series.Length} series.";
    }

    private static IGrouping<string, RaveShow>[] GroupByArtist(RaveShow[] shows)
    {
        var series = shows.GroupBy(s => s.Slug).ToArray();

        // A slug owns the artist and all its source keys. Never let a spelling
        // collision publish another series over that artist's recordings.
        foreach (var group in series)
        {
            var name = group.First().Series;
            if (group.Any(show => show.Series != name))
            {
                throw new InvalidOperationException($"Multiple rave series use {group.Key}.");
            }
        }

        return series;
    }

    private async Task<Artist> SaveSeries(IGrouping<string, RaveShow> series)
    {
        var artist = await ResolveArtist(series.First());

        foreach (var show in series)
        {
            await SaveShow(artist, show);
        }

        return artist;
    }

    private async Task<Artist> ResolveArtist(RaveShow show)
    {
        var slug = show.Slug;
        var artist = await artists.FindArtistForImport(slug);
        if (artist == null)
        {
            await artists.Save(
                new SlimArtistWithFeatures
                {
                    name = show.Series,
                    slug = slug,
                    featured = (int)ArtistFeaturedFlags.AutoCreated,
                    features = new Features
                    {
                        descriptions = true,
                        source_information = true,
                        taper_notes = true,
                        sets = true,
                        years = true,
                        track_names = true,
                        track_md5s = true,
                        per_show_venues = true,
                        per_source_venues = true,
                    },
                }
            );
            artist = await artists.FindArtistForImport(slug);
        }

        if (artist == null || artist.name != show.Series || artist.upstream_sources.Any())
        {
            throw new InvalidOperationException($"Cannot assign rave tapes to {slug}.");
        }

        // Earlier imports only populated the description. Upgrade those series
        // after verifying ownership, without changing their listing settings.
        if (!artist.features.source_information || !artist.features.taper_notes)
        {
            await artists.EnableSourceNotes(artist.id);
        }

        return artist;
    }

    private async Task SaveShow(Artist artist, RaveShow show)
    {
        var existing = await sources.ForUpstreamIdentifierFromPrimary(artist, show.SourceKey);
        var description = string.Join("\n", show.Packs.Select(p => p.Label));
        var updated =
            existing != null
            && existing.is_soundboard == show.FromVolume
            && (!show.FromVolume || existing.recording_type == "SBD")
            && existing.source == show.Source
            && existing.taper_notes == show.Notes
            && existing.description == description
                ? existing.updated_at
                : DateTime.UtcNow;

        var recording = new Source
        {
            artist_id = artist.id,
            show_id = existing?.show_id,
            upstream_identifier = show.SourceKey,
            upstream_collections = show.UK
                ? [RaveCatalog.Tag, RaveCatalog.UkTag]
                : [RaveCatalog.Tag],
            display_date = show.Date,
            updated_at = updated,
            venue_id = await SaveVenue(artist, show.Venue, updated),
            description = description,
            source = show.Source,
            taper_notes = show.Notes,
        };

        // The original five volumes retain their editorial SBD designation.
        // An independent upload alone does not establish the recording method.
        var source = show.FromVolume
            ? await sources.SaveSoundboard(recording)
            : await sources.Save(recording);

        await links.AddLinksForSource(
            source,
            [
                new Link
                {
                    source_id = source.id,
                    upstream_source_id = 1,
                    for_source = true,
                    url = $"https://archive.org/details/{show.PrimaryItem}",
                    label = "View on archive.org",
                },
            ]
        );

        await playback.SaveAsync(
            source,
            show.PrimaryItem,
            show.Tracks,
            new ArchiveEdits([], show.Packs)
        );
    }

    private async Task<int?> SaveVenue(Artist artist, string? place, DateTime updated)
    {
        if (place == null)
        {
            return null;
        }
        var parts = place.Split(',', 2, StringSplitOptions.TrimEntries);
        var venue = await venues.Save(
            new Venue
            {
                artist_id = artist.id,
                name = parts[0],
                location = parts.ElementAtOrDefault(1) ?? "",
                slug = SlugUtils.Slugify(parts[0]),
                upstream_identifier = SlugUtils.Slugify(place),
                updated_at = updated,
            }
        );
        return venue.id;
    }
}
