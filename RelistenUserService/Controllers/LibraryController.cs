using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Relisten.Accounts.Contracts.Errors;
using Relisten.Accounts.Contracts.Library;
using RelistenUserService.Authentication;
using RelistenUserService.Authentication.Authorization;
using RelistenUserService.Library;

namespace RelistenUserService.Controllers;

[ApiController]
[Route("v1/library")]
[Authorize(Policy = AuthenticationConstants.LibraryAccessPolicy)]
[ServiceFilter(typeof(RelistenUserService.Playlists.PlaylistHttpFilter))]
public sealed class LibraryController(
    CurrentAccountContext currentAccount,
    FavoriteMutationService mutationService,
    LibraryReadService readService
) : ControllerBase
{
    [HttpGet("snapshot")]
    public async Task<ActionResult<FavoriteLibrarySnapshot>> Snapshot(
        CancellationToken cancellationToken
    ) => Ok(await readService.GetSnapshotAsync(currentAccount.User.Id, cancellationToken));

    [HttpGet("changes")]
    public async Task<ActionResult<FavoriteLibraryChanges>> Changes(
        [FromQuery] string? after,
        CancellationToken cancellationToken
    )
    {
        var execution = await readService.GetChangesAsync(
            currentAccount.User.Id,
            after,
            cancellationToken
        );
        return execution.CursorExpired
            ? LibraryProblem(
                StatusCodes.Status410Gone,
                LibraryErrorCodes.SyncCursorExpired,
                "The library cursor is invalid or no longer retained. Fetch a new snapshot.",
                new() { ["snapshot_url"] = Request.PathBase + "/v1/library/snapshot" }
            )
            : Ok(execution.Response!);
    }

    [HttpPost("favorite-mutations:batch")]
    [RequestSizeLimit(256 * 1024)]
    public async Task<ActionResult<FavoriteMutationBatchResponse>> MutateFavorites(
        [FromBody] FavoriteMutationBatchRequest? request,
        CancellationToken cancellationToken
    )
    {
        if (
            !FavoriteMutationRequestValidator.TryValidate(
                request,
                out var mutations,
                out var validationFailure
            )
        )
        {
            return LibraryProblem(
                StatusCodes.Status422UnprocessableEntity,
                validationFailure!.Code,
                validationFailure.Detail
            );
        }

        var execution = await mutationService.ExecuteAsync(
            currentAccount.User.Id,
            mutations,
            cancellationToken
        );
        if (execution.Response is not null)
        {
            return Ok(execution.Response);
        }

        var failure = execution.Failure!;
        return failure.Kind switch
        {
            FavoriteMutationFailureKind.IdempotencyConflict => LibraryProblem(
                StatusCodes.Status409Conflict,
                AccountErrorCodes.IdempotencyConflict,
                failure.Detail,
                new() { ["conflicting_mutation_ids"] = failure.ConflictingIds }
            ),
            FavoriteMutationFailureKind.FavoriteIdConflict => LibraryProblem(
                StatusCodes.Status409Conflict,
                LibraryErrorCodes.FavoriteIdConflict,
                failure.Detail,
                new() { ["conflicting_favorite_ids"] = failure.ConflictingIds }
            ),
            FavoriteMutationFailureKind.QuotaExceeded => LibraryProblem(
                StatusCodes.Status422UnprocessableEntity,
                LibraryErrorCodes.QuotaExceeded,
                failure.Detail
            ),
            _ => throw new InvalidOperationException("Unknown favorite mutation failure."),
        };
    }

    private ObjectResult LibraryProblem(
        int status,
        string code,
        string detail,
        Dictionary<string, object?>? extensions = null
    )
    {
        extensions ??= [];
        extensions["code"] = code;
        return Problem(statusCode: status, title: code, detail: detail, extensions: extensions);
    }
}
