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

/// <summary>Typed catalog reads. Imported files remain playback identities.</summary>
[Route("api/v4")]
[ApiExplorerSettings(GroupName = "v4")]
[Produces("application/json")]
public sealed class CatalogReadController(
    CatalogReader reader,
    CatalogSourceReviewReader reviews,
    PopularityRefreshRequest refresh,
    ILogger<CatalogReadController> logger
) : CatalogControllerBase(logger, refresh)
{
    [HttpGet("shows/{showId}")]
    [ProducesResponseType(typeof(ShowResource), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 422)]
    [ProducesResponseType(typeof(ProblemDetails), 404)]
    [ProducesResponseType(typeof(ProblemDetails), 503)]
    public Task<IActionResult> Show(string showId, CancellationToken cancellationToken) =>
        Read(
            showId,
            ShowId.Prefix,
            async uuid =>
            {
                var show = await reader.ReadShow(uuid, cancellationToken);
                return show is null ? null : V4CatalogProjection.Show(show);
            }
        );

    [HttpGet("sources/{sourceId}")]
    [ProducesResponseType(typeof(SourceResource), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 422)]
    [ProducesResponseType(typeof(ProblemDetails), 404)]
    [ProducesResponseType(typeof(ProblemDetails), 503)]
    public Task<IActionResult> Source(string sourceId, CancellationToken cancellationToken) =>
        Read(
            sourceId,
            SourceId.Prefix,
            async uuid =>
            {
                var source = await reader.ReadSource(uuid, cancellationToken);
                return source is null ? null : V4CatalogProjection.Source(source);
            }
        );

    [HttpGet("source-tracks/{sourceTrackId}")]
    [ProducesResponseType(typeof(TrackResource), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 422)]
    [ProducesResponseType(typeof(ProblemDetails), 404)]
    [ProducesResponseType(typeof(ProblemDetails), 503)]
    public Task<IActionResult> Track(string sourceTrackId, CancellationToken cancellationToken) =>
        Read(
            sourceTrackId,
            TrackId.Prefix,
            async uuid =>
            {
                var track = await reader.ReadTrack(uuid, cancellationToken);
                return track is null ? null : V4CatalogProjection.Track(track);
            }
        );

    /// <summary>Decoded archive.org text attachments, in provider order. An empty list means none are cached.</summary>
    [HttpGet("sources/{sourceId}/text-files")]
    [ProducesResponseType(typeof(CatalogTextFile[]), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 422)]
    [ProducesResponseType(typeof(ProblemDetails), 404)]
    [ProducesResponseType(typeof(ProblemDetails), 503)]
    public Task<IActionResult> TextFiles(string sourceId, CancellationToken cancellationToken) =>
        Read(sourceId, SourceId.Prefix, uuid => reader.ReadTextFiles(uuid, cancellationToken));

    [HttpGet("sources/{sourceId}/reviews")]
    [ProducesResponseType(typeof(SourceReviewResource[]), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 422)]
    [ProducesResponseType(typeof(ProblemDetails), 404)]
    [ProducesResponseType(typeof(ProblemDetails), 503)]
    public Task<IActionResult> Reviews(string sourceId, CancellationToken cancellationToken) =>
        Read(
            sourceId,
            SourceId.Prefix,
            async uuid =>
                (await reviews.ReadReviews(uuid, cancellationToken))
                    ?.Select(V4CatalogProjection.SourceReview)
                    .ToArray()
        );
}
