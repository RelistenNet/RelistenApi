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
    bool Waiting = false
);

internal sealed record RecordingCache(
    string? Fingerprint,
    string? Result,
    string? RequestKey,
    string? Reply,
    bool Waiting,
    bool Failed
);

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
                return Task.FromResult(new Material(input, null, true));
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
                var attachments = await ReadSheetsAsync(item, id, ct);
                var vocabulary = await db.WithWriteConnection(c =>
                    SongVocabulary.LoadAsync((NpgsqlConnection)c, null, artist.uuid)
                );
                return new Material(
                    item.Read(attachments),
                    vocabulary,
                    attachments.Count == item.Attachments.Count
                );
            },
            token
        );

    private sealed record Material(RecordingInput Input, SongVocabulary? Vocabulary, bool Complete);

    private async Task<Dictionary<string, string>> ReadSheetsAsync(
        ArchiveRecording item,
        string id,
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
        return attachments;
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
                               (m.failure IS NOT NULL AND (m.retry_at IS NULL OR m.retry_at>now())) AS Waiting, m.failure IS NOT NULL AS Failed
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

    private async Task<PreparedRecording> ExtractAsync(
        Artist artist,
        Material material,
        RecordingCache? cache,
        CancellationToken token
    )
    {
        var input = material.Input;
        var combined =
            config["RecordingMetadata:Mode"] == "Combined"
            && input.Documents.Any(d => !string.IsNullOrWhiteSpace(d.Text));
        var model = combined ? provider.ModelId : null;
        var stamp = material.Vocabulary == null ? null : Stamp(material.Vocabulary);
        var revision = Stamp(input);
        var fingerprint = Stamp(
            new
            {
                extractor = RecordingExtractor.Version,
                titles = TitleParser.Version,
                revision,
                stamp,
                model,
                material.Complete,
            }
        );
        var prepared = new PreparedRecording(
            fingerprint,
            null,
            material.Complete ? revision : null,
            artist.uuid,
            stamp
        );
        if (cache?.Fingerprint == fingerprint && cache.Result != null)
        {
            var saved = JsonSerializer.Deserialize<RecordingProposal>(cache.Result)!;
            if (cache.Waiting || !cache.Failed && saved is { Complete: true, RetryModel: false })
            {
                logger.LogDebug("Recording proposal cache hit for {Id}", input.Identifier);
                return prepared with { Proposal = saved, Waiting = cache.Waiting };
            }
        }
        var titles = material.Vocabulary?.Index() ?? RecordingTitles.TextOnly;
        string? failure = material.Complete ? null : "IncompleteSheets";
        if (model != null && material.Complete)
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
            Proposal = RecordingProposal.From(parser, null, material.Complete, input, titles) with
            {
                RetryModel = combined && material.Complete,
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
