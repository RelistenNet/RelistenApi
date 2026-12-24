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

    // Both importers lock the existing source first. Return each connection
    // to the ambient transaction before a provider calls its normal services.
    public static async Task<(Source Source, ArchiveEdits Edits)> ImportAsync(
        DbService db,
        Source? previous,
        ProviderRecording input,
        PreparedRecording? prepared,
        RecordingPolicy policy,
        ILogger logger,
        Func<EffectiveRecording, Task<Source>> save
    )
    {
        await db.WithWriteConnection(c => c.ExecuteAsync("SAVEPOINT recording_metadata"));
        try
        {
            var plan = await db.WithWriteConnection(c =>
                PlanAsync((NpgsqlConnection)c, previous, input, prepared, policy)
            );
            var edits = plan.Effective.Edits with
            {
                Sheets = plan.Sheets?.Select(s => s.ForExtraction()).ToArray(),
            };
            var source = await save(plan.Effective);
            await db.WithWriteConnection(async c =>
            {
                await SaveDetailsAsync(c, source, previous, plan.Effective);
                await SaveReceiptAsync(
                    c,
                    source.uuid,
                    plan.Prepared,
                    plan.Sheets,
                    plan.Effective.Receipt(input, plan.Prepared?.Revision)
                );
                await c.ExecuteAsync("RELEASE SAVEPOINT recording_metadata");
            });
            return (source, edits);
        }
        catch (Exception e) when (e is not OutOfMemoryException and not OperationCanceledException)
        {
            await db.WithWriteConnection(c =>
                c.ExecuteAsync(
                    "ROLLBACK TO SAVEPOINT recording_metadata; RELEASE SAVEPOINT recording_metadata"
                )
            );
            logger.LogWarning(
                "Recording metadata unavailable for {Source} ({Error})",
                previous?.uuid,
                e.GetType().Name
            );
            // A missing migration must not break a provider refresh. Leave
            // existing playback alone when we cannot establish ownership.
            var fallback = RecordingEnrichment.Resolve(input, null, policy, previous);
            return (await save(fallback), ArchiveEdits.None with { PreserveExisting = true });
        }
    }

    private sealed record ImportPlan(
        EffectiveRecording Effective,
        PreparedRecording? Prepared,
        CachedSheet[]? Sheets
    );

    private static async Task<ImportPlan> PlanAsync(
        NpgsqlConnection c,
        Source? previous,
        ProviderRecording input,
        PreparedRecording? prepared,
        RecordingPolicy policy
    )
    {
        var cached =
            previous == null
                ? default
                : await c.QuerySingleOrDefaultAsync<(
                    string? Applied,
                    string? Fingerprint,
                    string? TextFiles
                )>(
                    """
                    SELECT applied::text, fingerprint, CASE WHEN @verify THEN text_files::text END
                    FROM source_recording_metadata WHERE source_uuid=@uuid
                    """,
                    new
                    {
                        previous.uuid,
                        verify = prepared?.Sheets == null && input.Attachments is { Length: > 0 },
                    }
                );
        var stored = cached.Applied;
        var prior = stored == null ? null : JsonSerializer.Deserialize<RecordingReceipt>(stored);

        // Preparation can fail before stamping the vocabulary. A reused
        // archive.org proposal still needs today's song lookup and link checks.
        var vocabulary =
            prepared == null || input.Playback == null
                ? null
                : await SongVocabulary.LoadAsync(c, null, prepared.ArtistUuid);
        if (
            vocabulary != null
            && prepared?.VocabularyStamp is { } stamp
            && RecordingIngestor.VocabularyStamp(vocabulary) != stamp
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

        prepared = await ReuseOnFailureAsync(c, previous, input, prior, prepared);
        var next = RecordingEnrichment.Resolve(
            input,
            prepared?.Proposal,
            policy,
            previous,
            prior,
            vocabulary
        );
        if (previous != null && input.Playback != null)
        {
            var unchanged =
                prior?.InputKey != null
                    ? prior.InputKey == input.InputKey
                    : cached.Fingerprint != null && cached.Fingerprint == prepared?.Fingerprint;
            var tracks = await PublishedSongs.ReadAsync(c, previous.id, input.PlaybackUrls);
            var edits = next.Edits;
            if (
                unchanged
                && prior?.Placement is { } placement
                && prepared?.Proposal is { } proposal
                && prior.Revision == prepared.Revision
                && vocabulary != null
                && edits.Titles.Length > 0
            )
            {
                // Replay before checking local edits. Losing a reference tape
                // must not put the original misplaced names back on refresh.
                edits =
                    RecordingPlacement.Place(proposal, edits, vocabulary.Index(), placement)
                    ?? edits;
            }

            edits = PublishedSongs.KeepLocalTitles(edits, tracks, input.Playback, unchanged);
            if (vocabulary != null && prepared != null && edits.Titles.Length > 0)
            {
                var publication = new RecordingPlacement(
                    c,
                    prepared,
                    vocabulary,
                    input.Playback,
                    tracks
                );
                edits = await publication.ProtectAsync(previous.id, edits, unchanged);
            }

            next = next with { Edits = edits };
        }

        var sheets = prepared?.Sheets ?? CachedSheet.Verified(cached.TextFiles, input.Attachments);
        return new(next, prepared, sheets);
    }

    private static async Task<PreparedRecording?> ReuseOnFailureAsync(
        IDbConnection c,
        Source? previous,
        ProviderRecording input,
        RecordingReceipt? prior,
        PreparedRecording? prepared
    )
    {
        if (
            prior?.InputKey != null
            && prior.InputKey == input.InputKey
            && prepared != null
            && (prepared.Revision == null || prepared.Revision == prior.Revision)
            && prepared.Proposal is not { Complete: true, RetryModel: false }
        )
        {
            // A transient failure isn't an instruction to undo a successful
            // extraction. Only reuse it for the same provider input.
            var cached = await c.QuerySingleOrDefaultAsync<(string Fingerprint, string Result)>(
                "SELECT fingerprint,result::text FROM source_recording_metadata WHERE source_uuid=@uuid",
                new { previous!.uuid }
            );
            if (cached.Result != null)
            {
                return prepared with
                {
                    // Failure before reading the input has no new fingerprint.
                    // The result and its fingerprint must stay paired in storage.
                    Fingerprint = prepared.Fingerprint ?? cached.Fingerprint,
                    Proposal = JsonSerializer.Deserialize<RecordingProposal>(cached.Result),
                    Revision = prior.Revision,
                };
            }
        }

        return prepared;
    }

    // These two new columns are optional until the migrations have run.
    private static async Task SaveDetailsAsync(
        IDbConnection c,
        Source source,
        Source? previous,
        EffectiveRecording effective
    )
    {
        var json = effective.Details == null ? null : JsonSerializer.Serialize(effective.Details);
        if (
            (previous?.recording_type ?? "unknown") == effective.Type
            && (
                StoredSourceDetails.Read(previous?.recording_details) is { } details
                    ? JsonSerializer.Serialize(details)
                    : null
            ) == json
        )
        {
            return;
        }
        await c.ExecuteAsync(
            """
            UPDATE sources SET recording_type=@type, recording_details=@json::jsonb WHERE id=@id
            """,
            new
            {
                source.id,
                effective.Type,
                json,
            }
        );
        source.recording_type = effective.Type;
        source.recording_details = json;
    }

    private static async Task SaveReceiptAsync(
        IDbConnection c,
        Guid uuid,
        PreparedRecording? prepared,
        CachedSheet[]? sheets,
        RecordingReceipt? receipt
    )
    {
        var files = sheets == null ? null : JsonSerializer.Serialize(sheets);
        var applied = receipt == null ? null : JsonSerializer.Serialize(receipt);
        if (
            prepared == null
            || prepared.Waiting
            || prepared.Failure == null
                && prepared.Proposal is { RetryModel: true } or { Complete: false }
        )
        {
            // Raw text can change while the filtered model request stays
            // in backoff. Refresh the public files without touching retries.
            await c.ExecuteAsync(
                """
                UPDATE source_recording_metadata SET applied=@applied::jsonb, text_files=@files::jsonb
                WHERE source_uuid=@uuid AND (applied,text_files) IS DISTINCT FROM (@applied::jsonb,@files::jsonb)
                """,
                new
                {
                    uuid,
                    applied,
                    files,
                }
            );
            return;
        }
        // Both importers lock the source before reading the receipt. Count failures under that lock. The third failure remains visible
        // for review, but discovery stops scheduling it.
        await c.ExecuteAsync(
            """
            INSERT INTO source_recording_metadata AS m
              (source_uuid,fingerprint,result,applied,request_key,reply,failure,attempts,retry_at,text_files)
            VALUES (@uuid,@fingerprint,@result::jsonb,@applied::jsonb,@key,@reply,@failure,
              CASE WHEN @failure IS NULL THEN 0 ELSE 1 END,
              CASE WHEN @failure IS NOT NULL THEN now()+interval '15 minutes' END,@files::jsonb)
            ON CONFLICT(source_uuid) DO UPDATE SET
              fingerprint=excluded.fingerprint,
              result=excluded.result,text_files=excluded.text_files,
              applied=excluded.applied,
              request_key=coalesce(excluded.request_key,m.request_key),reply=coalesce(excluded.reply,m.reply),
              failure=excluded.failure,
              attempts=CASE WHEN excluded.failure IS NULL THEN 0
                WHEN m.fingerprint IS DISTINCT FROM excluded.fingerprint THEN 1 ELSE least(3,m.attempts+1) END,
              retry_at=CASE WHEN excluded.failure IS NULL THEN NULL
                WHEN m.fingerprint IS DISTINCT FROM excluded.fingerprint OR m.attempts=0 THEN excluded.retry_at
                WHEN m.attempts=1 THEN now()+interval '2 hours' END
            WHERE (m.fingerprint,m.result,m.applied,m.failure,m.text_files) IS DISTINCT FROM
                  (excluded.fingerprint,excluded.result,excluded.applied,excluded.failure,excluded.text_files)
               OR m.retry_at<=now() OR (excluded.request_key IS NOT NULL AND m.request_key IS DISTINCT FROM excluded.request_key)
            """,
            new
            {
                uuid,
                files,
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
