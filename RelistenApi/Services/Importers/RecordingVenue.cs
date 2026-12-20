using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Relisten.Api.Models;
using Relisten.Normalization.Venues;

namespace Relisten.Import;

internal sealed record VenueFill(int? Original, int Published);

internal sealed record RecordingVenue(int Id, string Name, string? Location, string? Canonical)
{
    private static bool Missing(string? value, string placeholder) =>
        string.IsNullOrWhiteSpace(value)
        || string.Equals(value.Trim(), placeholder, StringComparison.OrdinalIgnoreCase);

    private bool NeedsName => Missing(Name, "Unknown Venue");
    private bool NeedsLocation => Missing(Location, "Unknown Location");

    // The public venue is artist-specific. Only reuse an existing row, and require
    // a unique identity in the indicated town. A real name and location are immutable.
    public static int? Match(
        RecordingVenue? current,
        RecordingVenue? show,
        IEnumerable<RecordingVenue> candidates,
        string? venue,
        string? location
    )
    {
        var needsName = current?.NeedsName ?? true;
        var needsLocation = current?.NeedsLocation ?? true;
        if (!needsName && !needsLocation)
        {
            return null;
        }
        var name = needsName ? venue : current!.Name;
        var town = needsLocation ? location : current!.Location;
        if (
            VenueNormalizer.Key(name) is not { } key
            || VenueNormalizer.ParseLocation(town) is not { Trusted: true } locality
        )
        {
            return null;
        }

        var hits = candidates
            .Where(v =>
                !v.NeedsName
                && !v.NeedsLocation
                && (needsName || v.Name == name)
                && (needsLocation || v.Location == town)
                && VenueNormalizer.Key(v.Name) is { } other
                && VenueNormalizer.SameName(key, other)
                && VenueNormalizer.ParseLocation(v.Location)?.Key == locality.Key
            )
            .ToArray();
        if (
            hits.Length == 0
            || hits.Select(v => v.Canonical ?? "legacy:" + v.Id).Distinct().Count() != 1
        )
        {
            return null;
        }
        var chosen = hits.OrderByDescending(v => v.Id == show?.Id).ThenBy(v => v.Id).First();
        if (current?.Canonical != null && current.Canonical != chosen.Canonical)
        {
            return null;
        }
        // The rebuild falls back to MAX(source.venue_id). Don't displace a known show.
        if (
            show != null
            && !show.NeedsName
            && show.Id != chosen.Id
            && !(show.NeedsLocation && show.Name == chosen.Name)
        )
        {
            return null;
        }
        return chosen.Id;
    }

    // Replacing the largest source venue ID can promote a sibling tape's
    // venue, even when the replacement preserves the original name.
    internal static bool DisplacesShow(
        RecordingVenue? show,
        int selected,
        RecordingVenue? sibling
    ) =>
        show is { NeedsName: false }
        && sibling != null
        && sibling.Id > selected
        && (sibling.Name != show.Name || !show.NeedsLocation && sibling.Location != show.Location);

    public static async Task<(VenueFill? Fill, bool Changed)> ApplyAsync(
        IDbConnection connection,
        Source source,
        Source? previous,
        RecordingPolicy policy,
        VenueFill? prior,
        RecordingProposal? proposal
    )
    {
        var name = policy.Mode("Venue");
        var town = policy.Mode("Location");
        if (prior == null && name != PublicationMode.Publish && town != PublicationMode.Publish)
        {
            return (null, false);
        }
        var before = previous ?? source;
        if (before.venue_id != prior?.Published)
        {
            prior = null;
        }
        var original = prior == null ? before.venue_id : prior.Original;
        const string venues = """
            SELECT v.id::int AS id,v.name,v.location,e.venue_id AS canonical
            FROM venues v LEFT JOIN norm.venue_evidence e ON e.legacy_venue_uuid=v.uuid
            """;
        var showId = await connection.ExecuteScalarAsync<int?>(
            "SELECT venue_id FROM shows WHERE artist_id=@artist_id AND display_date=@display_date LIMIT 1",
            new { source.artist_id, source.display_date }
        );
        var known = (
            await connection.QueryAsync<RecordingVenue>(
                venues + " WHERE v.id=ANY(@ids)",
                new { ids = new[] { original, source.venue_id, showId }.OfType<int>().ToArray() }
            )
        ).ToDictionary(v => v.Id);
        var current = known.GetValueOrDefault(original ?? 0);
        var native = known.GetValueOrDefault(source.venue_id ?? 0);
        if (
            native != null
            && (previous != null || native.Id != prior?.Published)
            && !native.NeedsName
            && (current == null || current.NeedsName || !native.NeedsLocation)
        )
        {
            current = native;
            original = native.Id;
            prior = null;
        }

        var needsName = current?.NeedsName ?? true;
        var needsLocation = current?.NeedsLocation ?? true;
        if (
            needsName && name == PublicationMode.Withdraw
            || needsLocation && town == PublicationMode.Withdraw
        )
        {
            prior = null;
        }
        else if (
            (needsName || needsLocation)
            && (!needsName || name == PublicationMode.Publish)
            && (!needsLocation || town == PublicationMode.Publish)
            && proposal is { Complete: true, RetryModel: false }
        )
        {
            var candidates = await connection.QueryAsync<RecordingVenue>(
                venues + " WHERE v.artist_id=@artist_id",
                new { source.artist_id }
            );
            var show = known.GetValueOrDefault(showId ?? 0);
            var id = Match(current, show, candidates, proposal.Venue, proposal.Location);
            prior = id is int selected ? new(original, selected) : null;
            if (prior != null && show is { NeedsName: false } && prior.Published < show.Id)
            {
                var sibling = await connection.ExecuteScalarAsync<int?>(
                    """
                    SELECT max(venue_id) FROM sources
                    WHERE artist_id=@artist_id AND display_date=@display_date AND id<>@id
                    """,
                    new
                    {
                        source.artist_id,
                        source.display_date,
                        source.id,
                    }
                );
                if (
                    DisplacesShow(
                        show,
                        prior.Published,
                        candidates.FirstOrDefault(v => v.Id == sibling)
                    )
                )
                {
                    prior = null;
                }
            }
        }
        var target = prior?.Published ?? original;
        if (source.venue_id == target)
        {
            return (prior, false);
        }
        await connection.ExecuteAsync(
            "UPDATE sources SET venue_id=@target WHERE id=@id",
            new { source.id, target }
        );
        return (prior, true);
    }
}
