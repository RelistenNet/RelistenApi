using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;

namespace Relisten.RecordingMetadata;

internal sealed record Trial(
    RecordingComparison Results,
    string Model,
    int InputTokens,
    int OutputTokens,
    string RequestKey,
    bool FromCache
);

/// A comparison makes one structured request. Persist it only after the extractor
/// accepts the entire answer. Parser revisions can then reuse an identical prompt.
internal sealed class SnapshotModel(
    DiskCache? cache,
    string modelId,
    ICatalogueModel? live,
    CancellationToken commandCancellation = default
)
{
    public static SnapshotModel Create(
        DiskCache? cache,
        bool offline,
        LunaBudget? budget = null,
        CancellationToken commandCancellation = default,
        CancellationToken stopNewRequests = default
    )
    {
        var model = Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-6-luna";
        if (offline)
        {
            return new SnapshotModel(cache, model, null);
        }

        if (cache != null && budget == null && LunaBudget.HasJournal(cache.Root))
        {
            throw new ArgumentException(
                "This cache tracks Luna spending. Supply --budget-usd with the cumulative cap or use --offline."
            );
        }

        var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Set OPENAI_API_KEY for a live model request.");
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["OpenAI:Model"] = model,
                    ["OpenAI:ApiKey"] = key,
                }
            )
            .Build();
        ICatalogueModel live =
            budget == null
                ? new OpenAiCatalogueModel(configuration)
                : new MeteredLuna(
                    OpenAiCatalogueModel.SingleAttempt(configuration, MeteredLuna.OutputLimit),
                    budget,
                    stopNewRequests
                );
        return new SnapshotModel(cache, model, live, commandCancellation);
    }

    internal static string RequestKey(
        string model,
        string instructions,
        string data,
        string schemaName,
        string schemaJson
    ) =>
        DiskCache.Key(
            JsonSerializer.Serialize(new[] { model, instructions, data, schemaName, schemaJson })
        );

    public async Task<Trial> CompareAsync(
        Snapshot snapshot,
        RecordingTitles titles,
        CancellationToken cancellation
    )
    {
        // An unavailable attachment changes the prompt and cache key.
        // Wait for a complete snapshot so a retry can't bill for both.
        if (snapshot.Incomplete)
        {
            throw new InvalidDataException(
                $"Incomplete snapshot. {snapshot.Warnings.FirstOrDefault()} Only parser extraction is available."
            );
        }

        return await CompareAsync(snapshot.Input, titles, cancellation);
    }

    public async Task<Trial> CompareAsync(
        RecordingInput input,
        RecordingTitles titles,
        CancellationToken cancellation
    )
    {
        using var request = new Request(cache, modelId, live, commandCancellation);
        RecordingComparison result;
        try
        {
            result = await RecordingExtractor.CompareAsync(input, request, titles, cancellation);
        }
        catch (Exception error)
            when (request.FromCache
                && live != null
                && error is JsonException or InvalidDataException
            )
        {
            // A truncated file or invalid old response can be repaired online.
            // Never retry a bad live answer as a second billable call.
            request.IgnoreInvalidEntry();
            result = await RecordingExtractor.CompareAsync(input, request, titles, cancellation);
        }

        // Once a paid reply has passed validation, finish caching it even
        // if the caller just stopped the run. A crash can still leave a
        // billed attempt without a reply. Its receipt survives in the ledger.
        await request.SaveAsync(CancellationToken.None);
        return new(
            result,
            modelId,
            request.Reply.InputTokens,
            request.Reply.OutputTokens,
            request.Key,
            request.FromCache
        );
    }

    private sealed class Request(
        DiskCache? cache,
        string modelId,
        ICatalogueModel? live,
        CancellationToken commandCancellation
    ) : ICatalogueModel, IDisposable
    {
        // Multiple artists can share a tape. Serialize matching live requests
        // through validation and the atomic save, then check the cache again.
        // The fixed set of locks keeps memory independent of catalog size.
        private static readonly SemaphoreSlim[] Locks = Enumerable
            .Range(0, 4096)
            .Select(_ => new SemaphoreSlim(1, 1))
            .ToArray();
        private SemaphoreSlim? held;
        private bool refresh;

        public void IgnoreInvalidEntry() => refresh = true;

        public void Dispose() => held?.Release();

        public string ModelId => modelId;
        public string Key { get; private set; } = null!;
        public bool FromCache { get; private set; }
        public ModelReply Reply { get; private set; } = null!;

        public async Task<ModelReply> CompleteAsync(
            string instructions,
            string data,
            string schemaName,
            string schemaJson,
            CancellationToken cancellationToken
        )
        {
            Key = RequestKey(ModelId, instructions, data, schemaName, schemaJson);
            if (live != null && cache != null && held == null)
            {
                var gate = Locks[Convert.ToInt32(Key[..3], 16)];
                await gate.WaitAsync(cancellationToken);
                held = gate;
            }

            FromCache = !refresh && cache != null;
            var bytes = FromCache
                ? await cache!.TryReadAsync(
                    "replies",
                    Key + ".json",
                    4 * 1024 * 1024,
                    cancellationToken
                )
                : null;
            FromCache = bytes != null;
            if (bytes != null)
            {
                var saved = JsonSerializer.Deserialize<ModelReply>(bytes);
                Reply =
                    saved?.Json != null
                        ? saved
                        : throw new InvalidDataException("Empty saved model response.");
            }
            else if (live != null)
            {
                // A sibling can stop a parallel batch when it hits the cap.
                // Respect that signal before sending. Once admitted, give the
                // paid reply time to arrive unless the operator cancels.
                cancellationToken.ThrowIfCancellationRequested();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                    commandCancellation
                );
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                Reply = await live.CompleteAsync(
                    instructions,
                    data,
                    schemaName,
                    schemaJson,
                    timeout.Token
                );
            }
            else
            {
                throw new FileNotFoundException($"No saved {ModelId} response for {Key}.");
            }

            return Reply;
        }

        public Task SaveAsync(CancellationToken cancellation) =>
            !FromCache && cache != null
                ? DiskCache.SaveAsync(
                    cache.Entry("replies", Key + ".json"),
                    JsonSerializer.SerializeToUtf8Bytes(Reply),
                    cancellation
                )
                : Task.CompletedTask;
    }
}
