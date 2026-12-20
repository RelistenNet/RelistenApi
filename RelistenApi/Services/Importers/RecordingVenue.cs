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
        IReadOnlyCollection<RecordingVenue> candidates,
        string? venue,
        string? location,
        IReadOnlyList<RecordingVenueAlias>? aliases = null,
        bool allowLocationVariants = false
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
        if (hits.Length == 0)
        {
            // Only use an alias to confirm the venue the show already displays.
            if (
                !needsName
                || show is not { Canonical: not null, NeedsName: false, NeedsLocation: false }
                || current?.Canonical != null && current.Canonical != show.Canonical
                || !needsLocation && show.Location != town
                || !candidates.Any(v => v.Id == show.Id)
                || VenueNormalizer.ParseLocation(show.Location)?.Key != locality.Key
            )
            {
                return null;
            }

            return RecordingVenueAlias.Confirms(aliases, key, locality, show.Canonical)
                ? show.Id
                : null;
        }

        var chosen = ChooseVenue(hits, show, !needsName && allowLocationVariants ? town : null);
        if (chosen == null)
        {
            return null;
        }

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

    private static RecordingVenue? ChooseVenue(
        RecordingVenue[] hits,
        RecordingVenue? show,
        string? citedLocation
    )
    {
        if (hits.Length == 1)
        {
            return hits[0];
        }

        // With a name already on the source, every hit has that exact name.
        // Accept differences in formatting the same town (e.g. PA and Pa.)
        // only when none of the rows has a competing catalogue identity.
        var sameIdentity =
            hits[0].Canonical != null && hits.All(v => v.Canonical == hits[0].Canonical);
        if (
            !sameIdentity
            && (
                citedLocation == null
                || hits.Any(v => v.Canonical != null)
                || hits.All(v => v.Location == hits[0].Location)
            )
        )
        {
            return null;
        }

        return hits.OrderByDescending(v => v.Id == show?.Id)
            .ThenByDescending(v => !sameIdentity && v.Location == citedLocation)
            .ThenBy(v => v.Id)
            .First();
    }

    // Replacing the largest source venue ID can promote a sibling tape's
    // venue, even when the replacement preserves the original name.
    internal static bool DisplacesShow(
        RecordingVenue? show,
        RecordingVenue selected,
        RecordingVenue? sibling
    )
    {
        if (show == null || show.NeedsName || sibling == null || sibling.Id <= selected.Id)
        {
            return false;
        }

        if (sibling.Name != show.Name)
        {
            return true;
        }

        return show.NeedsLocation
            ? VenueNormalizer.ParseLocation(sibling.Location)?.Key
                != VenueNormalizer.ParseLocation(selected.Location)?.Key
            : sibling.Location != show.Location;
    }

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
        var (showId, canonical) = await connection.QueryFirstOrDefaultAsync<(int?, string?)>(
            """
            SELECT h.venue_id::int, sv.venue_id
            FROM shows h LEFT JOIN norm.show_venues sv ON sv.show_uuid=h.uuid
            WHERE h.artist_id=@artist_id AND h.display_date=@display_date
            """,
            new { source.artist_id, source.display_date }
        );
        var known = (
            await connection.QueryAsync<RecordingVenue>(
                VenueQuery + " WHERE v.id=ANY(@ids)",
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
            var show = known.GetValueOrDefault(showId ?? 0);
            var selected = await FindPublicationAsync(
                connection,
                source,
                current,
                show,
                canonical,
                proposal
            );
            prior = selected is int id ? new(original, id) : null;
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

    private const string VenueQuery = """
        SELECT v.id::int AS id,v.name,v.location,e.venue_id AS canonical
        FROM venues v LEFT JOIN norm.venue_evidence e ON e.legacy_venue_uuid=v.uuid
        """;

    private static async Task<int?> FindPublicationAsync(
        IDbConnection connection,
        Source source,
        RecordingVenue? current,
        RecordingVenue? show,
        string? canonical,
        RecordingProposal proposal
    )
    {
        var candidates = (
            await connection.QueryAsync<RecordingVenue>(
                VenueQuery + " WHERE v.artist_id=@artist_id",
                new { source.artist_id }
            )
        ).AsList();

        bool HasQuote(string field) =>
            proposal.Recording.Evidence.TryGetValue(field, out var citation)
            && !string.IsNullOrWhiteSpace(citation.Quote);

        // An alias needs agreement from the show's normalized venue and its
        // public row. A town alone has no such tie-breaker.
        var needsName = current?.NeedsName ?? true;
        var verifyAlias =
            needsName
            && canonical != null
            && canonical == show?.Canonical
            && HasQuote("venue")
            && (current?.NeedsLocation == false || HasQuote("location"));
        var aliases = verifyAlias
            ? await RecordingVenueAlias.ReadAsync(connection, proposal.Venue)
            : null;
        var allowLocationVariants =
            !needsName
            && canonical == null
            && HasQuote("location")
            && !proposal.Review.Any(c => c.Field == "location");
        var selected = Match(
            current,
            show,
            candidates,
            proposal.Venue,
            proposal.Location,
            aliases,
            allowLocationVariants
        );
        if (selected == null || show == null || show.NeedsName || selected >= show.Id)
        {
            return selected;
        }

        // Other tapes pointing at the same row can all move in one backfill.
        // Check the next distinct venue that could win the show rebuild.
        var sibling = await connection.ExecuteScalarAsync<int?>(
            """
            SELECT max(venue_id) FROM sources
            WHERE artist_id=@artist_id AND display_date=@display_date AND id<>@id AND venue_id<>@showId
            """,
            new
            {
                source.artist_id,
                source.display_date,
                source.id,
                showId = show.Id,
            }
        );
        var displaces = DisplacesShow(
            show,
            candidates.First(v => v.Id == selected),
            candidates.FirstOrDefault(v => v.Id == sibling)
        );
        return displaces ? null : selected;
    }
}
