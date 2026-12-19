using System.Text.Json.Serialization;
using Relisten.Import.Archive;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Venues;

namespace Relisten.RecordingMetadata;

/// The imported recording, imported show and normalized show can disagree.
/// These values enter the review after extraction. Never send them to Luna
/// or let a show supply its own corroboration.
internal sealed record RecordingContext(
    CatalogPlace Recording,
    CatalogPlace Show,
    CatalogPlace? Normalized,
    string[]? Populated = null,
    bool? Soundboard = null,
    CatalogFields? Fields = null,
    DateTimeOffset? ExportedAt = null,
    bool Production = false,
    bool? PerSourceVenues = null,
    Dictionary<Guid, string?>? SetNames = null,
    CatalogSource? Playback = null
)
{
    // Early exports only recorded which fields were populated.
    public bool HasValue(string field) =>
        Fields == null
            ? Populated?.Contains(field) == true
            : !string.IsNullOrWhiteSpace(
                field switch
                {
                    "taper" => Fields.Taper,
                    "transfer" => Fields.Transfer,
                    "source" => Fields.Source,
                    "lineage" => Fields.Lineage,
                    _ => null,
                }
            );
}

internal sealed record CatalogFields(
    string? Taper,
    string? Transfer,
    string? Source,
    string? Lineage
);

// Compare the final decisions on this item with and without Luna. A
// different name or a shifted boundary is a revision, not a new gap filled.
internal sealed record LunaContribution(int[] Titles, int[] Starts, int[] Withheld)
{
    public static LunaContribution Compare(Methods results)
    {
        var parser = results.Parser;
        var combined = results.Combined;
        var titles = combined
            .Tracks.Where(t => t.Title != null && parser.Tracks[t.Position - 1].Title == null)
            .Select(t => t.Position);
        var starts = combined
            .Sets.Where(s =>
                s.StartTrack > 1
                && !parser.Sets.Any(p =>
                    p.StartTrack == s.StartTrack
                    || p.Label.Equals(s.Label, StringComparison.OrdinalIgnoreCase)
                )
            )
            .Select(s => s.StartTrack);
        var withheld = results
            .Proposals.Where(p => p.WithheldReason != null)
            .Select(p => p.Position)
            .Concat(
                results
                    .SectionProposals.Where(p => p.WithheldReason != null)
                    .Select(p => p.Position)
            );

        return new(titles.ToArray(), starts.ToArray(), withheld.Distinct().Order().ToArray());
    }
}

internal sealed record CatalogPlace(
    string? Venue,
    string? Location = null,
    string[]? Aliases = null,
    Locality? Locality = null
)
{
    // The importer uses coverage as the venue name when only a city is known.
    public string? Site => VenueNormalizer.Key(Venue) == null || Venue == Location ? null : Venue;

    public PlaceReading? ReadLocation(string? proposed)
    {
        // "Toronto, ON, CA" is ambiguous as free text. Prefer the structured
        // locality, which already distinguishes Canada from California.
        var existing = Locality ?? VenueNormalizer.ParseLocation(Location);
        if (existing == null)
        {
            // Preserve other text for inspection. A location that fails
            // to parse is not evidence that the catalog has a gap.
            return VenueNormalizer.Key(Location) == null
                ? null
                : new(ArchiveRecording.Clean(Location!), proposed == null ? null : false);
        }

        var parts = new[] { existing.City, existing.Region, existing.Country };
        var label = Location ?? string.Join(", ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        return new(
            ArchiveRecording.Clean(label),
            proposed == null ? null : VenueNormalizer.ParseLocation(proposed)?.Key == existing.Key
        );
    }

    public string? MatchingName(string proposed)
    {
        if (VenueNormalizer.Key(proposed) is not { } key)
        {
            return null;
        }
        bool Same(string name) =>
            VenueNormalizer.Key(name) is { } other && VenueNormalizer.SameName(key, other);

        return Site is { } site && Same(site) ? site : Aliases?.FirstOrDefault(Same);
    }
}

internal sealed record PlaceReading(string Value, bool? Matches, string? Alias = null);

internal sealed record PlaceComparison(
    PlaceReading? Recording,
    PlaceReading? Show,
    PlaceReading? Normalized
)
{
    [JsonIgnore]
    public bool Disagrees =>
        Recording?.Matches == false || Show?.Matches == false || Normalized?.Matches == false;

    [JsonIgnore]
    public bool Agrees => !Disagrees && (Show?.Matches == true || Normalized?.Matches == true);

    public static PlaceComparison Compare(RecordingContext catalog, string field, string? proposed)
    {
        PlaceReading? Read(CatalogPlace? place)
        {
            if (place == null)
            {
                return null;
            }

            if (field == "location")
            {
                return place.ReadLocation(proposed);
            }

            if (place.Site is not { } site)
            {
                return null;
            }

            var name = ArchiveRecording.Clean(site);
            if (proposed == null || VenueNormalizer.Key(proposed) is not { } proposedKey)
            {
                return new(name, null);
            }

            if (VenueNormalizer.SameName(VenueNormalizer.Key(site)!, proposedKey))
            {
                return new(name, true);
            }

            // The show and the taper may each use a different historical
            // name. Require both names in the same venue's catalog entry.
            var known = catalog.Normalized;
            if (known?.MatchingName(site) != null && known.MatchingName(proposed) is { } alias)
            {
                return new(name, true, ArchiveRecording.Clean(alias));
            }
            return new(name, false);
        }

        return new(Read(catalog.Recording), Read(catalog.Show), Read(catalog.Normalized));
    }
}

internal sealed record DetailReview(
    string[] Additions,
    string[] Confirmations,
    string[] Check,
    Dictionary<string, PlaceComparison> Places
)
{
    public static DetailReview Compare(RecordingResult tape, RecordingContext? catalog)
    {
        var places = new Dictionary<string, PlaceComparison>();
        if (catalog != null)
        {
            places["venue"] = PlaceComparison.Compare(catalog, "venue", tape.Venue);
            places["location"] = PlaceComparison.Compare(catalog, "location", tape.Location);
        }

        // A city split from the venue tag is useful for normalization but was
        // already present in the tag. Equipment can likewise restate source.
        var fields = tape
            .Recording.Evidence.Where(p => p.Key is "venue" or "location" or "lineage" or "source")
            .Where(p => p.Value.Source != "metadata.venue")
            .Select(p => p.Key);
        var credits = tape
            .Recording.Credits.Where(c => c.Evidence != null && c.Role is "taper" or "transfer")
            .Select(c => c.Role);

        var additions = new List<string>();
        var confirmations = new List<string>();
        var check = places.Where(p => p.Value.Disagrees).Select(p => p.Key).ToHashSet();
        var disputed = tape.Review.Select(c => c.Field).ToHashSet();

        foreach (var key in fields.Concat(credits).Distinct())
        {
            var place = places.GetValueOrDefault(key);
            if (place?.Recording != null || catalog?.HasValue(key) == true)
            {
                continue;
            }

            if (place != null && catalog?.PerSourceVenues == false)
            {
                // The importer does not populate recording venues for this artist.
                check.Add(key);
                continue;
            }

            // A shared room name does not settle a city disagreement.
            var uncertainCity = check.Contains("location") || disputed.Contains("location");
            if (check.Contains(key) || disputed.Contains(key) || key == "venue" && uncertainCity)
            {
                check.Add(key);
            }
            else if (place?.Agrees == true)
            {
                confirmations.Add(key);
            }
            else
            {
                additions.Add(key);
            }
        }

        return new(additions.ToArray(), confirmations.ToArray(), check.ToArray(), places);
    }
}
