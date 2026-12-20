using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Extensions.Logging;
using Npgsql;
using Relisten.Api.Models;
using Relisten.Normalization;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;

namespace Relisten.Import;

/// Provider transactions own both the projection and its publication receipt.
/// SAVEPOINT keeps a missing migration or failed optional write from poisoning
/// the ambient PostgreSQL transaction.
internal static class RecordingStore
{
    public static async Task<HashSet<int>> RetriesAsync(DbService db, int artistId, ILogger logger)
    {
        try
        {
            return await db.WithWriteConnection(async c =>
                (
                    await c.QueryAsync<int>(
                        """
                        SELECT s.id FROM sources s JOIN source_recording_metadata m ON m.source_uuid=s.uuid
                        WHERE s.artist_id=@artistId AND m.retry_at<=now()
                        """,
                        new { artistId }
                    )
                ).ToHashSet()
            );
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            logger.LogWarning("Recording retry selection unavailable ({Error})", e.GetType().Name);
            return [];
        }
    }

    public static Task<ArchiveEdits> SaveAsync(
        DbService db,
        Source source,
        PreparedRecording? prepared,
        RecordingPolicy policy,
        ILogger logger,
        ArchivePlayback[]? playback = null,
        Source? previous = null,
        RecordingFields? tags = null
    ) =>
        db.WithWriteConnection(async c =>
        {
            await c.ExecuteAsync("SAVEPOINT recording_metadata");
            var fallback = ArchiveEdits.None;
            PublishedRecording? prior = null;
            try
            {
                var stored = await c.QuerySingleOrDefaultAsync<string>(
                    "SELECT applied::text FROM source_recording_metadata WHERE source_uuid=@uuid",
                    new { source.uuid }
                );
                prior =
                    stored == null ? null : JsonSerializer.Deserialize<PublishedRecording>(stored);
                var input = new PublicationInput(source, previous, playback, prior, tags);
                fallback = input.Retained;
                var vocabulary =
                    prepared?.VocabularyStamp == null
                        ? null
                        : await SongVocabulary.LoadAsync(
                            (NpgsqlConnection)c,
                            null,
                            prepared.ArtistUuid
                        );
                if (
                    vocabulary != null
                    && RecordingIngestor.Stamp(vocabulary) != prepared!.VocabularyStamp
                )
                {
                    prepared = prepared with
                    {
                        Failure = "VocabularyChanged",
                        Proposal = null,
                        Fingerprint = null,
                        Revision = null,
                    };
                }
                var curated = playback != null && await CuratedAsync(c, source.id);
                var next = input.Resolve(policy, prepared, curated);
                if (policy.Titles && !curated && vocabulary != null && next.Edits.Titles.Length > 0)
                {
                    next = await PublishedSongs.ProtectAsync(
                        (NpgsqlConnection)c,
                        source.id,
                        prepared!.ArtistUuid,
                        vocabulary,
                        next,
                        input.Retained
                    );
                }
                var (receipt, sourceChanged) = await PublishSourceAsync(
                    c,
                    source,
                    previous,
                    policy,
                    prior,
                    prepared,
                    next.Receipt
                );
                await SaveReceiptAsync(c, source.uuid, prepared, stored, receipt);
                var changed = await WriteCreditsAsync(c, source, next.Fields);
                await c.ExecuteAsync("RELEASE SAVEPOINT recording_metadata");
                return next.Edits with
                {
                    FieldsChanged = changed || sourceChanged,
                    Previous = prior,
                    PreserveExisting = curated && policy.Mode("Titles") != PublicationMode.Withdraw,
                    WithdrawSets =
                        policy.Mode("Sets") == PublicationMode.Withdraw
                        && input.Retained.Sets.Length > 0,
                };
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                await c.ExecuteAsync(
                    "ROLLBACK TO SAVEPOINT recording_metadata; RELEASE SAVEPOINT recording_metadata"
                );
                logger.LogWarning(
                    "Recording metadata unavailable for {Source} ({Error})",
                    source.uuid,
                    e.GetType().Name
                );
                if (previous != null)
                {
                    await RestoreOwnedAsync(c, source, previous, prior);
                }
                return fallback with { PreserveExisting = true };
            }
        });

    private static async Task<(PublishedRecording? Receipt, bool Changed)> PublishSourceAsync(
        IDbConnection c,
        Source source,
        Source? previous,
        RecordingPolicy policy,
        PublishedRecording? prior,
        PreparedRecording? prepared,
        PublishedRecording? receipt
    )
    {
        var venue = await RecordingVenue.ApplyAsync(
            c,
            source,
            previous,
            policy,
            prior?.Place,
            prepared?.Proposal
        );
        var audio = await RecordingAudio.ApplyAsync(
            c,
            source,
            policy,
            prior?.Audio,
            previous != null,
            prepared?.Proposal
        );
        var details = await PublishedDetails.ApplyAsync(
            c,
            source,
            policy,
            prior?.Details,
            prepared?.Proposal
        );

        if (venue.Fill != null || audio.Fill != null || details.Owned != null)
        {
            receipt ??= new PublishedRecording(
                prepared?.Revision ?? prior!.Revision,
                null,
                new(),
                [],
                []
            );
            receipt = receipt with
            {
                Place = venue.Fill,
                Audio = audio.Fill,
                Details = details.Owned,
            };
        }

        return (receipt, venue.Changed || audio.Changed || details.Changed);
    }

    // The provider's upsert precedes the optional savepoint. Restore only fills
    // that still belonged to us on the locked row before the failed refresh.
    private static async Task RestoreOwnedAsync(
        IDbConnection c,
        Source source,
        Source previous,
        PublishedRecording? prior
    )
    {
        await WriteCreditsAsync(
            c,
            source,
            RecordingFields.For(source).Fill(RecordingFields.For(previous))
        );
        var venue =
            prior?.Place is { } place
            && previous.venue_id == place.Published
            && source.venue_id == place.Original
                ? previous.venue_id
                : source.venue_id;
        var board =
            prior?.Audio?.Soundboard?.Published == previous.is_soundboard
                ? previous.is_soundboard
                : source.is_soundboard;
        if (venue != source.venue_id || board != source.is_soundboard)
        {
            await c.ExecuteAsync(
                "UPDATE sources SET venue_id=@venue,is_soundboard=@board WHERE id=@id",
                new
                {
                    source.id,
                    venue,
                    board,
                }
            );
        }
    }

    private static Task<bool> CuratedAsync(IDbConnection c, int id) =>
        c.ExecuteScalarAsync<bool>(
            """
            SELECT EXISTS (SELECT FROM source_tracks t JOIN norm.track_songs ts ON ts.track_uuid=t.uuid
            WHERE t.source_id=@id AND ts.author_type IN (@userType,@moderator))
            """,
            new
            {
                id,
                userType = AuthorTypes.User,
                moderator = AuthorTypes.Moderator,
            }
        );

    private static async Task<bool> WriteCreditsAsync(
        IDbConnection c,
        Source source,
        RecordingFields next
    )
    {
        if (RecordingFields.For(source) == next)
        {
            return false;
        }
        return await c.ExecuteAsync(
                """
                UPDATE sources SET taper=@Taper,transferrer=@Transfer,source=@Source,lineage=@Lineage
                WHERE id=@id AND (taper,transferrer,source,lineage) IS DISTINCT FROM (@Taper,@Transfer,@Source,@Lineage)
                """,
                new
                {
                    source.id,
                    Taper = next.Taper,
                    Transfer = next.Transfer,
                    Source = next.Source,
                    Lineage = next.Lineage,
                }
            ) != 0;
    }

    private static async Task SaveReceiptAsync(
        IDbConnection c,
        Guid uuid,
        PreparedRecording? prepared,
        string? stored,
        PublishedRecording? receipt
    )
    {
        var applied = receipt == null ? null : JsonSerializer.Serialize(receipt);
        if (
            prepared == null
            || prepared.Failure == null
                && prepared.Proposal is { RetryModel: true } or { Complete: false }
        )
        {
            if (stored != null)
            {
                await c.ExecuteAsync(
                    "UPDATE source_recording_metadata SET applied=@applied::jsonb WHERE source_uuid=@uuid AND applied IS DISTINCT FROM @applied::jsonb",
                    new { uuid, applied }
                );
            }
            return;
        }
        // Both importers lock the source before reading the receipt. Count failures under that lock. The third failure remains visible
        // for review, but discovery stops scheduling it.
        await c.ExecuteAsync(
            """
            INSERT INTO source_recording_metadata AS m
              (source_uuid,fingerprint,result,applied,request_key,reply,failure,attempts,retry_at)
            VALUES (@uuid,@fingerprint,@result::jsonb,@applied::jsonb,@key,@reply,@failure,
              CASE WHEN @failure IS NULL THEN 0 ELSE 1 END,
              CASE WHEN @failure IS NOT NULL THEN now()+interval '15 minutes' END)
            ON CONFLICT(source_uuid) DO UPDATE SET
              fingerprint=excluded.fingerprint,result=excluded.result,applied=excluded.applied,
              request_key=coalesce(excluded.request_key,m.request_key),reply=coalesce(excluded.reply,m.reply),
              failure=excluded.failure,
              attempts=CASE WHEN excluded.failure IS NULL THEN 0
                WHEN m.fingerprint IS DISTINCT FROM excluded.fingerprint THEN 1 ELSE least(3,m.attempts+1) END,
              retry_at=CASE WHEN excluded.failure IS NULL THEN NULL
                WHEN m.fingerprint IS DISTINCT FROM excluded.fingerprint OR m.attempts=0 THEN excluded.retry_at
                WHEN m.attempts=1 THEN now()+interval '2 hours' END
            WHERE (m.fingerprint,m.result,m.applied,m.failure) IS DISTINCT FROM
                  (excluded.fingerprint,excluded.result,excluded.applied,excluded.failure)
               OR m.retry_at<=now() OR (excluded.request_key IS NOT NULL AND m.request_key IS DISTINCT FROM excluded.request_key)
            """,
            new
            {
                uuid,
                fingerprint = prepared.Fingerprint,
                result = prepared.Proposal == null
                    ? null
                    : JsonSerializer.Serialize(prepared.Proposal),
                applied,
                key = prepared.Reply == null ? null : prepared.RequestKey,
                reply = prepared.Reply,
                failure = prepared.Failure,
            }
        );
    }
}
