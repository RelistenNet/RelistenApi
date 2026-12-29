using Microsoft.EntityFrameworkCore;
using RelistenUserService.Library;
using RelistenUserService.Persistence;
using RelistenUserService.Search;

namespace RelistenUserService.Playlists;

/// <summary>Operator moderation of any existing playlist, shared by the CLI and Admin.</summary>
internal sealed class PlaylistModerationService(
    AccountsDbContext database,
    LibraryStateStore stateStore,
    TimeProvider clock,
    PlaylistSearchNotifier? search = null
)
{
    internal async Task<bool> CloseReportAsync(
        PlaylistReportId id,
        CancellationToken cancellationToken
    )
    {
        var now = clock.GetUtcNow();
        var changed = await database
            .PlaylistReports.Where(row => row.Id == id && row.ClosedAt == null)
            .ExecuteUpdateAsync(
                set => set.SetProperty(row => row.ClosedAt, now),
                cancellationToken
            );
        return changed == 1;
    }

    internal async Task<bool> SetTakedownAsync(
        PlaylistId id,
        bool takenDown,
        CancellationToken cancellationToken,
        string? expectedVersion = null
    )
    {
        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        var ownerId = await database
            .Playlists.Where(row => row.Id == id)
            .Select(row => (UserId?)row.OwnerId)
            .SingleOrDefaultAsync(cancellationToken);
        if (ownerId is not { } owner)
        {
            throw PlaylistVisibility.NotFound();
        }

        // Serialize with owner edits and share commands. The operator can moderate
        // any existing playlist, including one owned by a disabled account.
        if (
            !await PlaylistAccountLock.AcquireAsync(
                database,
                owner,
                requireActive: false,
                cancellationToken
            )
        )
        {
            throw PlaylistVisibility.NotFound();
        }

        var now = clock.GetUtcNow();
        var state = await stateStore.GetOrCreateForUpdateAsync(owner, now, cancellationToken);
        var playlist = await PlaylistWriteService.LockOwnedPlaylistAsync(
            database,
            owner,
            id,
            cancellationToken
        );
        if (playlist.TakenDown == takenDown)
        {
            return false;
        }

        // Edits, publication, archive and moderation all append a summary.
        // The content revision misses the last three, and a row version would
        // invalidate reviews on every follow. Check only this list's summary
        // under the owner lock. CLI callers act on the current state directly.
        if (expectedVersion is not null)
        {
            var current = await LatestSummaryVersionAsync(owner, id, cancellationToken);
            if (current != expectedVersion)
            {
                throw new PlaylistException(
                    409,
                    "playlist_changed",
                    "Reload the playlist before moderating it."
                );
            }
        }

        // The owner's devices still learn the new state through a summary, but an operator
        // action leaves updated_at alone so it does not reorder the owner's playlist list.
        playlist.TakenDown = takenDown;
        stateStore.Append(state, PlaylistWriteService.SummaryChange(playlist, now));
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (search is not null)
        {
            await search.Changed(id);
        }
        return true;
    }

    private async Task<string> LatestSummaryVersionAsync(
        UserId owner,
        PlaylistId id,
        CancellationToken cancellationToken
    )
    {
        return await database
            .Database.SqlQuery<string>(
                $"""
                SELECT coalesce(max(revision),0)::text AS "Value"
                  FROM user_data.library_changes
                 WHERE user_id = {owner.Value} AND change_type = 'playlist_summary'
                   AND playlist_json->>'playlist_id' = {id.Value}
                """
            )
            .SingleAsync(cancellationToken);
    }
}
