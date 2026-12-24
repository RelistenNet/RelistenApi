using System;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Npgsql;
using Relisten.Api.Models.Api.V4;
using Relisten.Catalog;
using Relisten.Identifiers;
using Relisten.Normalization;
using Relisten.Search;
using Relisten.Services.Popularity;

namespace Relisten.Controllers.V4;

[Route("api/v4/artists/{artistId}")]
[ApiExplorerSettings(GroupName = "v4")]
[Produces("application/json")]
public sealed class CatalogPerformanceController(
    CatalogReviewSearch reviews,
    CatalogPerformances performances,
    PopularityRefreshRequest refresh,
    ILogger<CatalogPerformanceController> logger
) : CatalogControllerBase(logger, refresh)
{
    [HttpGet("reviews/search")]
    [ServiceFilter(typeof(ReviewSearchRateLimit))]
    [ProducesResponseType(typeof(CatalogReviewHit[]), 200)]
    public async Task<IActionResult> SearchReviews(
        string artistId,
        string? q,
        [FromQuery(Name = "song_id")] string? songId,
        [FromQuery(Name = "show_id")] string? showId,
        string? years,
        [Range(1, 25)] int limit = 10,
        CancellationToken cancellationToken = default
    )
    {
        if (
            !TryYears(years, out var parsedYears)
            || (showId is not null && !UuidTypeId.TryParse(showId, ShowId.Prefix, out _))
            || (songId is not null && !IsSong(songId))
            || (q is not null && songId is not null)
            || q is { Length: > 200 }
        )
        {
            return Failure(
                422,
                "invalid_review_search",
                "Use one literal query or song ID, and valid show and year filters."
            );
        }

        var query = new CatalogReviewQuery(
            q,
            songId,
            showId is null ? null : ShowId.Parse(showId).Value,
            parsedYears,
            limit
        );
        try
        {
            return await Read(
                artistId,
                ArtistId.Prefix,
                async uuid =>
                {
                    try
                    {
                        return await reviews.Read(uuid, query, cancellationToken);
                    }
                    catch (PostgresException exception)
                        when (exception.SqlState == PostgresErrorCodes.QueryCanceled
                            && !cancellationToken.IsCancellationRequested
                        )
                    {
                        throw new ReviewQueryRejected(
                            "review_search_timeout",
                            "Narrow the review search with a show, year, or more specific expression."
                        );
                    }
                },
                cacheable: false
            );
        }
        catch (ReviewQueryRejected rejection)
        {
            return Failure(422, rejection.Code, rejection.Message);
        }
    }

    private sealed class ReviewQueryRejected(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    private static readonly JsonSerializerOptions FinderJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    /// <summary>Find concerts by median song lengths, appearances and set context. Returns at most one recommended recording per show.</summary>
    [HttpPost("shows/search")]
    [Consumes("application/json")]
    [RequestSizeLimit(32768)]
    [CatalogBodyLimit("Show Finder requests may contain at most 32 KiB.")]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 404)]
    [ProducesResponseType(typeof(ProblemDetails), 413)]
    [ProducesResponseType(typeof(ProblemDetails), 422)]
    [ProducesResponseType(typeof(ProblemDetails), 503)]
    [ProducesResponseType(typeof(ShowSearchPageResource), 200)]
    public async Task<IActionResult> SearchShows(
        string artistId,
        [FromServices] CatalogShowFinder finder,
        CancellationToken cancellationToken
    )
    {
        // Separate malformed JSON (400) from valid JSON with invalid filters (422).
        // Reading the body here avoids MVC rounding fractional bounds before validation.
        JsonElement body;
        try
        {
            body = await JsonSerializer.DeserializeAsync<JsonElement>(
                Request.Body,
                cancellationToken: cancellationToken
            );
        }
        catch (JsonException)
        {
            return Failure(400, "invalid_json", "Send a JSON search object.");
        }

        if (body.ValueKind != JsonValueKind.Object)
        {
            return Failure(400, "invalid_json", "Send a JSON search object.");
        }

        ShowSearchQuery query;
        try
        {
            query = body.Deserialize<ShowSearchQuery>(FinderJson)!;
        }
        catch (JsonException)
        {
            return Failure(422, "invalid_query", "Check the filter names and values.");
        }

        if (query.VenueId != null && !IsVenue(query.VenueId))
        {
            return InvalidId("venue");
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            return await Read(
                artistId,
                ArtistId.Prefix,
                uuid => finder.Read(uuid, query, budget.Token),
                cacheable: false,
                budget: budget.Token
            );
        }
        catch (FinderInputException error)
        {
            return Failure(422, error.Code, error.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure(503, "finder_timeout", "Search timed out. Try a narrower query.");
        }
    }

    [HttpGet("performances")]
    [ProducesResponseType(typeof(CatalogPerformancePage), 200)]
    public async Task<IActionResult> List(
        string artistId,
        [FromQuery(Name = "song_id")] string? songId,
        string? years,
        [FromQuery(Name = "tour_id")] string? tourId,
        [FromQuery(Name = "venue_id")] string? venueId,
        [FromQuery(Name = "min_minutes")] double? minMinutes,
        [FromQuery(Name = "max_minutes")] double? maxMinutes,
        [FromQuery(Name = "soundboard_only")] bool soundboardOnly,
        [FromQuery(Name = "segued_from")] string? seguedFrom,
        [FromQuery(Name = "segued_into")] string? seguedInto,
        string order = "date",
        string? seed = null,
        string? exclude = null,
        [Range(1, 50)] int limit = 20,
        string? cursor = null,
        CancellationToken cancellationToken = default
    )
    {
        var excluded = exclude?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (
            !TryYears(years, out var parsedYears)
            || new[] { songId, seguedFrom, seguedInto }.Any(value =>
                value is not null && !IsSong(value)
            )
            || (tourId is not null && !UuidTypeId.TryParse(tourId, TourId.Prefix, out _))
            || (venueId is not null && !IsVenue(venueId))
            || !ValidMinutes(minMinutes)
            || !ValidMinutes(maxMinutes)
            || minMinutes > maxMinutes
            || order is not ("date" or "random" or "duration" or "rating" or "review_count")
            || seed is { Length: > 100 }
            || (order == "random" && string.IsNullOrWhiteSpace(seed))
            || excluded.Length > 100
            || excluded.Any(id =>
                !UuidTypeId.TryParse(id, ShowId.Prefix, out _)
                && !UuidTypeId.TryParse(id, TrackId.Prefix, out _)
            )
            || !CatalogPerformanceCursor.TryRead(cursor, out var after)
        )
        {
            return Failure(
                422,
                "invalid_performance_query",
                "Check the performance filters, sort order, exclusions and cursor. Random order requires a seed."
            );
        }

        var query = new CatalogPerformanceQuery(
            songId,
            parsedYears,
            tourId is null ? null : TourId.Parse(tourId).Value,
            venueId,
            minMinutes * 60,
            maxMinutes * 60,
            soundboardOnly,
            seguedFrom,
            seguedInto,
            order,
            seed,
            excluded
                .Where(id => id.StartsWith(ShowId.Prefix, StringComparison.Ordinal))
                .Select(id => ShowId.Parse(id).Value)
                .ToArray(),
            excluded
                .Where(id => id.StartsWith(TrackId.Prefix, StringComparison.Ordinal))
                .Select(id => TrackId.Parse(id).Value)
                .ToArray(),
            limit,
            after
        );
        try
        {
            return await Read(
                artistId,
                ArtistId.Prefix,
                uuid => performances.Read(uuid, query, cancellationToken),
                cacheable: false
            );
        }
        catch (CatalogPerformanceTimeoutException)
        {
            return Failure(
                422,
                "performance_query_timeout",
                "Narrow the performance search with a song, year, or tour."
            );
        }
    }

    private static bool ValidMinutes(double? minutes) =>
        minutes is null || (double.IsFinite(minutes.Value) && minutes >= 0);

    private static bool IsSong(string id)
    {
        try
        {
            SongId.Parse(id);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool IsVenue(string id)
    {
        if (UuidTypeId.TryParse(id, ImportedVenueId.Prefix, out _))
        {
            return true;
        }
        try
        {
            if (id.StartsWith(ArtistVenueId.Prefix, StringComparison.Ordinal))
            {
                ArtistVenueId.Parse(id);
            }
            else
            {
                VenueId.Parse(id);
            }
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryYears(string? years, out int[]? values)
    {
        values = null;
        if (years is null)
        {
            return true;
        }
        var parts = years.Split(',');
        var parsed = new int[parts.Length];
        if (parts.Length > 100)
        {
            return false;
        }
        for (var index = 0; index < parts.Length; index++)
        {
            if (
                !int.TryParse(
                    parts[index],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out parsed[index]
                ) || parsed[index] is < 1 or > 9999
            )
            {
                return false;
            }
        }
        values = parsed;
        return true;
    }
}
