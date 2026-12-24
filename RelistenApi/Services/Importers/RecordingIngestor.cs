using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Relisten.Api.Models;
using Relisten.Import.Archive;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;
using Relisten.Normalization.Titles;

namespace Relisten.Import;

internal sealed record PreparedRecording(
    string? Fingerprint,
    RecordingProposal? Proposal,
    string? Revision,
    Guid ArtistUuid,
    string? VocabularyStamp,
    string? Failure = null,
    string? RequestKey = null,
    string? Reply = null,
    bool Waiting = false,
    // Null means no verified read. An empty array is a completed read with no eligible text.
    CachedSheet[]? Sheets = null
);

internal sealed record RecordingCache(
    string? Fingerprint,
    string? Result,
    string? RequestKey,
    string? Reply,
    bool Waiting,
    bool Failed,
    string? TextFiles = null
)
{
    public CachedSheet[]? Sheets => CachedSheet.Read(TextFiles);

    public RecordingProposal? Lookup(string fingerprint)
    {
        if (Result == null || Fingerprint != fingerprint)
        {
            return null;
        }

        var saved = JsonSerializer.Deserialize<RecordingProposal>(Result);
        if (Waiting)
        {
            return saved;
        }

        return
            !Failed
            && saved is { Complete: true, RetryModel: false }
            && !RecordingEvidence.NeedsSetEvidence(saved.Recording, saved.Review)
            ? saved
            : null;
    }
}

/// Fetch, decode and interpret before taking the provider's write locks.
public sealed class RecordingIngestor(
    DbService db,
    IConfiguration config,
    IHttpClientFactory clients,
    ILogger<RecordingIngestor> logger,
    [FromKeyedServices(nameof(RecordingIngestor))] ICatalogueModel provider
)
{
    internal RecordingPolicy Policy => RecordingPolicy.Read(config);
    internal bool Enabled => Policy.Extract;

    internal Task<PreparedRecording?> PhishAsync(
        Artist artist,
        string id,
        string date,
        string? notes,
        CancellationToken token
    ) =>
        PrepareAsync(
            artist,
            id,
            ct =>
            {
                var input = RecordingInput.PhishIn(
                    id,
                    date,
                    RecordingTextFilter.Filter(notes ?? "") ?? ""
                );
                return Task.FromResult(new Material(input, null));
            },
            token
        );

    internal Task<PreparedRecording?> ArchiveAsync(
        Artist artist,
        string id,
        string json,
        CancellationToken token
    ) =>
        PrepareAsync(
            artist,
            id,
            async ct =>
            {
                var item = new ArchiveRecording(id, json);
                var vocabulary = await db.WithWriteConnection(c =>
                    SongVocabulary.LoadAsync((NpgsqlConnection)c, null, artist.uuid)
                );
                return new Material(item.Read(new Dictionary<string, string>()), vocabulary, item);
            },
            token
        );

    private sealed record Material(
        RecordingInput Input,
        SongVocabulary? Vocabulary,
        ArchiveRecording? Archive = null
    );

    private sealed record SheetRead(RecordingInput Input, CachedSheet[] Sheets, bool Complete);

    private static string[]? EligibleSheets(ArchiveRecording item, CachedSheet[] sheets) =>
        sheets.Length == item.Attachments.Count ? null : sheets.Select(s => s.Name).ToArray();

    private async Task<SheetRead> ReadSheetsAsync(
        ArchiveRecording item,
        string id,
        CachedSheet[]? cached,
        CancellationToken token
    )
    {
        var attachments = new Dictionary<string, string>();
        using var http = clients.CreateClient("RecordingSheets");
        foreach (var file in item.Attachments)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (cached?.FirstOrDefault(s => s.Matches(file)) is { } saved)
                {
                    attachments.Add(file.Name, saved.Text);
                    continue;
                }

                var uri = new Uri(
                    $"https://archive.org/download/{Uri.EscapeDataString(id)}/{ArchiveResource.EncodeName(file.Name)}"
                );
                var bytes = await ArchiveResource.DownloadAsync(
                    http,
                    uri,
                    ArchiveTextFile.MaxBytes,
                    token
                );
                attachments.Add(file.Name, file.Decode(bytes));
            }
            catch (Exception error)
                when (!token.IsCancellationRequested && error is not OutOfMemoryException)
            {
                logger.LogWarning(
                    "Incomplete recording sheet for {Id} ({Error})",
                    id,
                    error.GetType().Name
                );
            }
        }
        var input = item.Read(attachments, out var sheets);
        return new(input, sheets, attachments.Count == item.Attachments.Count);
    }

    private async Task<PreparedRecording?> PrepareAsync(
        Artist artist,
        string id,
        Func<CancellationToken, Task<Material>> read,
        CancellationToken token
    )
    {
        if (!Enabled)
        {
            return null;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(80));
        try
        {
            // Check storage before making a paid request, even on first import.
            var cache = await db.WithWriteConnection(c =>
                c.QuerySingleOrDefaultAsync<RecordingCache>(
                    new CommandDefinition(
                        """
                        SELECT m.fingerprint,m.result::text AS result,m.request_key AS RequestKey,m.reply,
                               (m.failure IS NOT NULL AND (m.retry_at IS NULL OR m.retry_at>now())) AS Waiting,
                               -- A failed download of the original text does not invalidate the verified proposal.
                               coalesce(m.failure <> 'MissingOriginals',false) AS Failed,m.text_files::text AS TextFiles
                        FROM source_recording_metadata m JOIN sources s ON s.uuid=m.source_uuid
                        WHERE s.artist_id=@artistId AND s.upstream_identifier=@id
                        """,
                        new { artistId = artist.id, id },
                        cancellationToken: timeout.Token
                    )
                )
            );
            var material = await read(timeout.Token);
            return await ExtractAsync(artist, material, cache, timeout.Token);
        }
        catch (Exception error)
            when (!token.IsCancellationRequested && error is not OutOfMemoryException)
        {
            logger.LogWarning(
                "Recording needs review for {ArtistId}/{Id} ({Error})",
                artist.id,
                id,
                error.GetType().Name
            );
            return new(null, null, null, artist.uuid, null, error.GetType().Name);
        }
    }

    internal static string Stamp<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    // The same artist can have a different database ID in a seeded catalog.
    // Keep the inputs to RecordingVocabulary.Index, including alias restrictions.
    internal static string VocabularyStamp(SongVocabulary vocabulary) =>
        Stamp(
            new
            {
                vocabulary.Slug,
                vocabulary.Songs,
                vocabulary.Aliases,
                vocabulary.ExactOnlyAliases,
            }
        );

    private static string Fingerprint(
        string revision,
        string? stamp,
        string? model,
        bool complete
    ) =>
        Stamp(
            new
            {
                extractor = RecordingExtractor.Version,
                titles = TitleParser.Version,
                revision,
                stamp,
                model,
                Complete = complete,
            }
        );

    private static string SheetFingerprint(
        RecordingInput input,
        ArchiveRecording item,
        string? vocabulary,
        string? model
    ) => Fingerprint(Stamp(new { input, item.Attachments }), vocabulary, model, true);

    private void LogHit(Artist artist, RecordingInput input, string basis)
    {
        logger.LogDebug(
            "Reused recording proposal for {ArtistUuid}/{Identifier} from {CacheBasis}",
            artist.uuid,
            input.Identifier,
            basis
        );
    }

    private async Task<PreparedRecording> ExtractAsync(
        Artist artist,
        Material material,
        RecordingCache? cache,
        CancellationToken token
    )
    {
        var input = material.Input;
        var stamp = material.Vocabulary == null ? null : VocabularyStamp(material.Vocabulary);
        var combined = config["RecordingMetadata:Mode"] == "Combined";
        var item = material.Archive;
        // A name and size cannot detect a same-length edit. Decode verifies the
        // digest on download. Bump the extractor version on decoder changes.
        var manifest =
            item is { Attachments.Count: > 0 }
            && item.Attachments.All(file => !string.IsNullOrWhiteSpace(file.Md5))
                ? SheetFingerprint(input, item, stamp, combined ? provider.ModelId : null)
                : null;
        if (manifest != null && cache?.Lookup(manifest) is { SheetRevision: not null } saved)
        {
            // An older worker can replace the proposal without replacing the
            // original files. Verify their digests independently on a cache hit.
            var originals = cache.Sheets;
            var sheets = CachedSheet.Verified(originals, item!.Attachments, saved.EligibleSheets);
            if (!cache.Waiting)
            {
                LogHit(artist, input, "manifest");
                // Older proposals lack the original text. Fetch it once
                // without regenerating a model request.
                if (sheets == null)
                {
                    var files = await ReadSheetsAsync(item, input.Identifier, originals, token);
                    if (files.Complete)
                    {
                        sheets = files.Sheets;
                        saved = saved with { EligibleSheets = EligibleSheets(item, sheets) };
                    }
                }
            }
            return new(
                manifest,
                saved,
                saved.SheetRevision,
                artist.uuid,
                stamp,
                Failure: sheets == null && !cache.Waiting ? "MissingOriginals" : null,
                Waiting: cache.Waiting,
                Sheets: sheets
            );
        }

        var documents = item is { Attachments.Count: > 0 }
            ? await ReadSheetsAsync(item, input.Identifier, cache?.Sheets, token)
            : null;
        var complete = documents?.Complete ?? true;
        input = documents?.Input ?? input;

        // Failures retain the content fingerprint so an upgrade or rollback
        // cannot reset retry limits. A verified success can skip the next download.
        var model =
            combined && input.Documents.Any(d => !string.IsNullOrWhiteSpace(d.Text))
                ? provider.ModelId
                : null;
        var revision = Stamp(input);
        var fingerprint = Fingerprint(revision, stamp, model, complete);
        var prepared = new PreparedRecording(
            fingerprint,
            null,
            complete ? revision : null,
            artist.uuid,
            stamp,
            // The missing sheet may be the one that identifies a different night's setlist.
            Sheets: complete ? documents?.Sheets : null
        );
        if (cache?.Lookup(fingerprint) is { } cached)
        {
            if (!cache.Waiting)
            {
                LogHit(artist, input, "content");
            }

            prepared = prepared with { Proposal = cached, Waiting = cache.Waiting };
        }
        else
        {
            prepared = await ReadProposalAsync(
                prepared,
                input,
                material.Vocabulary,
                model,
                complete,
                cache,
                token
            );
        }

        if (
            manifest != null
            && prepared is { Waiting: false, Failure: null, Proposal: { Complete: true } proposal }
        )
        {
            return prepared with
            {
                Fingerprint = manifest,
                Proposal = proposal with
                {
                    SheetRevision = revision,
                    EligibleSheets = EligibleSheets(item!, documents!.Sheets),
                },
            };
        }

        return prepared;
    }

    private async Task<PreparedRecording> ReadProposalAsync(
        PreparedRecording prepared,
        RecordingInput input,
        SongVocabulary? vocabulary,
        string? model,
        bool complete,
        RecordingCache? cache,
        CancellationToken token
    )
    {
        var titles = vocabulary?.Index() ?? RecordingTitles.TextOnly;
        string? failure = complete ? null : "IncompleteSheets";
        if (model != null && complete)
        {
            try
            {
                return await ReadCombinedAsync(prepared, input, titles, model, cache, token);
            }
            catch (Exception error)
                when (!token.IsCancellationRequested && error is not OutOfMemoryException)
            {
                failure = error.GetType().Name;
                logger.LogWarning(
                    "Using parser for {Id} after model failure ({Error})",
                    input.Identifier,
                    failure
                );
            }
        }
        token.ThrowIfCancellationRequested();
        var parser = RecordingExtractor.Parse(input, titles);
        return prepared with
        {
            Proposal = RecordingProposal.From(parser, null, complete, input, titles) with
            {
                RetryModel = model != null && complete,
            },
            Failure = failure,
        };
    }

    private async Task<PreparedRecording> ReadCombinedAsync(
        PreparedRecording prepared,
        RecordingInput input,
        RecordingTitles titles,
        string model,
        RecordingCache? cache,
        CancellationToken token
    )
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var request = new RecordingModelRequest(model, cache, provider);
        var comparison = await RecordingExtractor.CompareAsync(
            input,
            request,
            titles,
            timeout.Token
        );
        logger.LogInformation(
            "Recording {Id} reused paid response: {Cached}",
            input.Identifier,
            request.Reused
        );
        return prepared with
        {
            Proposal = RecordingProposal.From(comparison.Combined, model, true, input, titles),
            RequestKey = request.Key,
            Reply = request.Answer,
        };
    }
}

internal sealed class RecordingModelRequest(
    string model,
    RecordingCache? cache,
    ICatalogueModel live
) : ICatalogueModel
{
    public string ModelId => model;
    public string? Key { get; private set; }
    public string? Answer { get; private set; }
    public bool Reused { get; private set; }

    public async Task<ModelReply> CompleteAsync(
        string instructions,
        string data,
        string schemaName,
        string schemaJson,
        CancellationToken cancellationToken
    )
    {
        Key = RecordingRequest.Key(model, instructions, data, schemaName, schemaJson);
        if (cache?.RequestKey == Key && cache.Reply != null)
        {
            Reused = true;
            return new ModelReply(cache.Reply, 0, 0);
        }
        if (live.ModelId != model)
        {
            throw new InvalidOperationException("Recording model configuration changed.");
        }
        var result = await live.CompleteAsync(
            instructions,
            data,
            schemaName,
            schemaJson,
            cancellationToken
        );
        Answer = result.Json;
        return result;
    }
}
