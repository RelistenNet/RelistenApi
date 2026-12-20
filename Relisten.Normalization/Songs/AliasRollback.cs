using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Npgsql;

namespace Relisten.Normalization.Songs;

public sealed record AliasRollback(Guid Run, int Reverted, SongCountRefreshResult Counts)
{
    // The algorithm author alone is not sufficient. Older runs did not retain
    // before-images of open medley parts and cannot be safely undone this way.
    internal static string Receipt(Guid artist) => $"reviewed aliases for {artist:D}";

    public static async Task<AliasRollback> RevertAsync(
        NpgsqlConnection connection,
        Guid import,
        Guid moderator,
        CancellationToken cancellation = default
    )
    {
        if (moderator == Guid.Empty)
        {
            throw new InvalidDataException("A moderator UUID is required.");
        }
        await using var tx = await connection.BeginTransactionAsync(cancellation);
        var artist =
            await connection.QuerySingleOrDefaultAsync<Guid?>(
                """
                SELECT a.uuid FROM norm.runs r JOIN artists a ON r.note = 'reviewed aliases for ' || a.uuid::text
                WHERE r.uuid=@import AND r.author_type='algorithm' AND r.author_ref=@author
                    AND r.finished_at IS NOT NULL
                """,
                new { import, author = SongVocabulary.ReviewedAliasAuthor },
                tx
            )
            ?? throw new InvalidDataException(
                "Expected a completed alias import with a rollback receipt."
            );

        await connection.ExecuteAsync(
            "SELECT pg_advisory_xact_lock(hashtext('norm-catalogue'), hashtext(@artist))",
            new { artist = artist.ToString() },
            tx
        );
        var note = $"Revert reviewed aliases from {import}";
        if (
            await connection.ExecuteScalarAsync<bool>(
                "SELECT EXISTS (SELECT FROM norm.runs WHERE note=@note AND author_type='moderator' AND finished_at IS NOT NULL)",
                new { note },
                tx
            )
        )
        {
            throw new InvalidDataException("This import was already reverted.");
        }

        // A newly placed medley belongs to the batch as a unit. Removing only
        // its original part 1 can strand a later part with no opening row.
        var extended = await connection.ExecuteScalarAsync<bool>(
            """
            SELECT EXISTS (
                SELECT FROM norm.changes ch
                JOIN norm.track_songs p ON p.track_uuid=(ch.row_key->>'track_uuid')::uuid
                WHERE ch.run_uuid=@import AND ch.table_name='track_songs'
                  AND ch.op='insert' AND p.run_uuid<>@import
            )
            """,
            new { import },
            tx
        );
        if (extended)
        {
            throw new InvalidDataException(
                "A later edit changed a track in this batch. Review it before reverting."
            );
        }

        var store = await NormStore.BeginAsync(
            connection,
            tx,
            AuthorTypes.Moderator,
            moderator.ToString(),
            note
        );
        var (reverted, skipped) = await store.RevertRunAsync(import);
        if (skipped != 0)
        {
            throw new InvalidDataException(
                $"Cannot restore {skipped} changed rows. The entire rollback was canceled."
            );
        }

        var counts = await SongCounts.RefreshArtistAsync(connection, tx, artist, cancellation);
        await store.FinishAsync();
        await tx.CommitAsync(cancellation);
        return new(store.Run, reverted, counts);
    }
}
