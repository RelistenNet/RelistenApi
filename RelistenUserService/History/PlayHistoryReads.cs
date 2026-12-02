using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Relisten.Accounts.Contracts.History;
using RelistenUserService.Persistence;

namespace RelistenUserService.History;

public sealed class PlayHistoryReads(AccountsDbContext database, PlayHistoryCursorProtector cursors)
{
    internal const int MaximumPageSize = 1_000;

    // Returns null when the caller must restart the feed without a cursor.
    public async Task<PlayHistoryPage?> ReadAsync(
        UserId userId,
        string? after,
        int limit,
        CancellationToken cancellationToken
    )
    {
        var cursor = after is null ? null : cursors.Read(after, userId);
        if (after is not null && cursor is null)
        {
            return null;
        }

        // Read the generation and the page from the same database snapshot.
        await using var transaction = await database.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        var generation = await database
            .HistoryGenerations.Where(row => row.Id == 1)
            .Select(row => row.Value)
            .SingleAsync(cancellationToken);
        if (cursor is not null && cursor.Generation != generation)
        {
            return null;
        }

        var rows = await ReadPageAsync(userId, cursor?.Position, limit + 1, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var hasMore = rows.Length > limit;
        var page = hasMore ? rows[..limit] : rows;
        var position =
            page.Length == 0
                ? cursor?.Position
                : new PlayHistoryPosition(page[^1].Revision, page[^1].PlayId, page[^1].QualifiedAt);
        return new(
            PlayHistoryUploads.ContractVersion,
            page.Select(row => row.ToContract()).ToArray(),
            cursors.Protect(userId, generation, position),
            hasMore
        );
    }

    private Task<StoredPlay[]> ReadPageAsync(
        UserId userId,
        PlayHistoryPosition? after,
        int limit,
        CancellationToken cancellationToken
    )
    {
        var plays = database.Database.SqlQuery<StoredPlay>(
            $"""
            SELECT history_revision AS "Revision", play_id AS "PlayId", track_id AS "TrackId",
                   qualified_at AS "QualifiedAt", started_at AS "StartedAt", app_type AS "AppType",
                   offline AS "Offline", origin AS "Origin", playlist_id AS "PlaylistId",
                   playlist_entry_id AS "PlaylistEntryId", catalog_duration_ms AS "CatalogDurationMs"
            FROM user_data.plays WHERE user_id = {userId.Value}
            """
        );
        if (after is not null)
        {
            plays = plays.Where(row =>
                EF.Functions.GreaterThan(
                    ValueTuple.Create(row.Revision, row.PlayId, row.QualifiedAt),
                    ValueTuple.Create(after.Revision, after.PlayId, after.QualifiedAt)
                )
            );
        }

        return plays
            .OrderBy(row => row.Revision)
            .ThenBy(row => row.PlayId)
            .ThenBy(row => row.QualifiedAt)
            .Take(limit)
            .ToArrayAsync(cancellationToken);
    }

    private sealed record StoredPlay(
        long Revision,
        string PlayId,
        string TrackId,
        DateTimeOffset QualifiedAt,
        DateTimeOffset StartedAt,
        short AppType,
        bool Offline,
        short Origin,
        string? PlaylistId,
        string? PlaylistEntryId,
        int? CatalogDurationMs
    )
    {
        internal PlayHistoryItem ToContract() =>
            new(
                PlayId,
                TrackId,
                FormatTimestamp(QualifiedAt),
                FormatTimestamp(StartedAt),
                AppType,
                Offline,
                (PlayOrigin)Origin switch
                {
                    PlayOrigin.Live => "live",
                    PlayOrigin.AnonymousImport => "anonymous_import",
                    _ => throw new InvalidOperationException("Unknown stored play origin."),
                },
                PlaylistId,
                PlaylistEntryId,
                CatalogDurationMs
            );

        private static string FormatTimestamp(DateTimeOffset value) =>
            value
                .ToUniversalTime()
                .ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
    }
}
