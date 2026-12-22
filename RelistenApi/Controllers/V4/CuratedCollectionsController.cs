using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Relisten.Api.Models.Api.V4;
using Relisten.Catalog;
using Relisten.Identifiers;
using Relisten.Services.Popularity;

namespace Relisten.Controllers.V4;

[Route("api/v4/collections")]
[ApiExplorerSettings(GroupName = "v4")]
[Produces("application/json")]
[ProducesResponseType(typeof(ProblemDetails), 422)]
[ProducesResponseType(typeof(ProblemDetails), 404)]
[ProducesResponseType(typeof(ProblemDetails), 503)]
public sealed class CuratedCollectionsController(
    CuratedCollectionReader reader,
    PopularityRefreshRequest refresh,
    ILogger<CuratedCollectionsController> logger
) : CatalogControllerBase(logger, refresh)
{
    [HttpGet]
    [ProducesResponseType(typeof(CuratedCollectionSummary[]), 200)]
    public Task<IActionResult> List(CancellationToken token) =>
        Execute<CuratedCollectionSummary[]>(async () => await reader.List(token));

    [HttpGet("{id}")]
    [ProducesResponseType(typeof(CuratedCollectionSummary), 200)]
    public Task<IActionResult> Detail(string id, CancellationToken token) =>
        Read(id, CuratedCollectionId.Prefix, uuid => reader.ById(uuid, token));

    /// <summary>Opens a collection from its URL slug and returns the ID for subsequent requests.</summary>
    [HttpGet("by-slug/{slug}")]
    [ProducesResponseType(typeof(CuratedCollectionSummary), 200)]
    public Task<IActionResult> BySlug(string slug, CancellationToken token) =>
        Execute(() => reader.BySlug(slug, token));

    [HttpGet("{id}/artists")]
    [ProducesResponseType(typeof(CollectionArtist[]), 200)]
    public Task<IActionResult> Artists(string id, CancellationToken token) =>
        Read(id, CuratedCollectionId.Prefix, uuid => reader.Artists(uuid, token));

    [HttpGet("{id}/years")]
    [ProducesResponseType(typeof(CollectionYear[]), 200)]
    public Task<IActionResult> Years(string id, CancellationToken token) =>
        Read(id, CuratedCollectionId.Prefix, uuid => reader.Years(uuid, token));

    /// <summary>Lists all shows in the collection across years, earliest first.</summary>
    /// <param name="performer">Optional artist ID. Only that artist's shows in this collection are returned.</param>
    [HttpGet("{id}/shows")]
    [ProducesResponseType(typeof(ShowSummaryResource[]), 200)]
    public Task<IActionResult> AllShows(
        string id,
        CancellationToken token,
        [FromQuery] string? performer = null
    ) => ReadShows(id, performer, token);

    [HttpGet("{id}/years/{year}")]
    [ProducesResponseType(typeof(ShowSummaryResource[]), 200)]
    public Task<IActionResult> Shows(
        string id,
        int year,
        CancellationToken token,
        [FromQuery] string? performer = null,
        [FromQuery] string sort = "date"
    )
    {
        if (year is < 1 or > 9999 || sort is not ("date" or "popularity"))
        {
            return Task.FromResult<IActionResult>(
                Failure(422, "invalid_query", "Expected a year and date or popularity order.")
            );
        }

        return ReadShows(id, performer, token, year, sort == "popularity");
    }

    private Task<IActionResult> ReadShows(
        string id,
        string? performer,
        CancellationToken token,
        int? year = null,
        bool popular = false
    )
    {
        Guid? artist = null;
        if (performer != null)
        {
            if (!ArtistId.TryParse(performer, out var parsed))
            {
                return Task.FromResult<IActionResult>(InvalidId(ArtistId.Prefix));
            }
            artist = parsed.Value;
        }

        return Read(
            id,
            CuratedCollectionId.Prefix,
            async uuid =>
                (await reader.Shows(uuid, year, artist, popular, token))
                    ?.Select(V4CatalogProjection.ShowSummary)
                    .ToArray()
        );
    }
}
