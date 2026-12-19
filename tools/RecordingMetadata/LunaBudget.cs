using System.Text;
using System.Text.Json;
using Relisten.Normalization.Songs;

namespace Relisten.RecordingMetadata;

/// The ceiling is cumulative across restarts using this cache. Record a
/// reservation durably before sending a request. A crash or timeout leaves
/// that reservation charged, even if the server later completed the request.
internal sealed class LunaBudget : IDisposable
{
    private sealed record Entry(
        long Attempt,
        string? Input = null,
        int? InputTokens = null,
        int? OutputTokens = null,
        string? Response = null
    );

    private const decimal Reservation = 0.04m;
    private readonly decimal ceiling;
    private readonly FileStream journal;
    private readonly HashSet<long> pending = [];
    private readonly object gate = new();
    private decimal settled;
    private long attempts;

    public LunaBudget(string directory, decimal ceiling)
    {
        if (ceiling <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ceiling));
        }

        this.ceiling = ceiling;
        var path = JournalPath(directory);
        journal = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            using var reader = new StreamReader(journal, leaveOpen: true);
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    Apply(
                        JsonSerializer.Deserialize<Entry>(line, Program.Json)
                            ?? throw new InvalidDataException("Missing Luna usage receipt.")
                    );
                }
                catch (JsonException ex)
                {
                    throw new InvalidDataException(
                        "Invalid Luna usage receipt. Check the journal before resuming.",
                        ex
                    );
                }
            }

            if (journal.Length > 0)
            {
                journal.Position = journal.Length - 1;
                if (journal.ReadByte() != '\n')
                {
                    throw new InvalidDataException(
                        "Interrupted Luna usage receipt. Check the last reservation before resuming."
                    );
                }
            }
        }
        catch
        {
            journal.Dispose();
            throw;
        }
    }

    public decimal Committed
    {
        get
        {
            lock (gate)
            {
                return settled + pending.Count * Reservation;
            }
        }
    }

    // Cached results can still be read when no new calls are affordable.
    public int BatchSize(int requested) =>
        (int)Math.Clamp(decimal.Floor((ceiling - Committed) / Reservation), 1, requested);

    private static string JournalPath(string directory) =>
        Path.Combine(directory, "luna-usage.jsonl");

    public static bool HasJournal(string directory) => File.Exists(JournalPath(directory));

    public long Reserve(string input, CancellationToken stopNewRequests = default)
    {
        lock (gate)
        {
            // This is the last point before a request is committed to
            // the ledger. An admitted call drains even after intake stops.
            stopNewRequests.ThrowIfCancellationRequested();
            if (Committed + Reservation > ceiling)
            {
                throw new BudgetReachedException();
            }

            var sequence = attempts + 1;
            Record(new Entry(sequence, Input: input));
            return sequence;
        }
    }

    public void Settle(long attempt, ModelReply reply)
    {
        // Missing usage is not evidence that the call was free.
        if (reply.InputTokens <= 0 || reply.OutputTokens <= 0)
        {
            return;
        }

        lock (gate)
        {
            Record(
                new Entry(
                    attempt,
                    InputTokens: reply.InputTokens,
                    OutputTokens: reply.OutputTokens,
                    Response: reply.RequestId
                )
            );
        }
    }

    public void Reject(long attempt)
    {
        lock (gate)
        {
            Record(new Entry(attempt, InputTokens: 0, OutputTokens: 0, Response: "rejected"));
        }
    }

    private void Record(Entry entry)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entry, Program.Json);
        journal.Write(bytes);
        journal.WriteByte((byte)'\n');
        journal.Flush(flushToDisk: true);
        Apply(entry);
    }

    private void Apply(Entry entry)
    {
        if (entry.Input != null)
        {
            if (
                entry.Attempt != attempts + 1
                || entry.InputTokens != null
                || entry.OutputTokens != null
                || entry.Response != null
            )
            {
                throw new InvalidDataException("Invalid Luna reservation.");
            }

            pending.Add(++attempts);
            return;
        }

        if (!pending.Remove(entry.Attempt))
        {
            throw new InvalidDataException("Unmatched Luna usage receipt.");
        }

        if (entry is { Response: "rejected", InputTokens: 0, OutputTokens: 0 })
        {
            return;
        }

        if (
            entry.InputTokens is not > 0
            || entry.OutputTokens is not > 0
            || entry.Response == "rejected"
        )
        {
            throw new InvalidDataException("Invalid token counts in Luna usage receipt.");
        }

        // Bound every input token at the standard cache-write price, including
        // cache hits. No batch or prefix discount is needed to stay in budget.
        settled +=
            (entry.InputTokens.Value * 0.125m + entry.OutputTokens.Value * 0.50m) / 1_000_000;
    }

    public void Dispose() => journal.Dispose();
}

internal sealed class BudgetReachedException() : Exception("Luna budget reached.");

internal sealed class MeteredLuna(
    ICatalogueModel model,
    LunaBudget budget,
    CancellationToken stopNewRequests
) : ICatalogueModel
{
    public const int OutputLimit = 32_768;
    public string ModelId => model.ModelId;

    public async Task<ModelReply> CompleteAsync(
        string instructions,
        string data,
        string schemaName,
        string schemaJson,
        CancellationToken cancellationToken
    )
    {
        // Input byte limit plus protocol overhead keeps the request well below
        // the long-context tier. At 128k input and 32,768 output, a single
        // standard attempt costs at most $0.032384 before any discounts.
        if (
            ModelId != "gpt-6-luna"
            || Encoding.UTF8.GetByteCount(instructions + data + schemaName + schemaJson) > 112_000
        )
        {
            throw new InvalidDataException(
                "A capped run requires a standard GPT-6 Luna request within the input limit."
            );
        }

        cancellationToken.ThrowIfCancellationRequested();
        var attempt = budget.Reserve(
            SnapshotModel.RequestKey(ModelId, instructions, data, schemaName, schemaJson),
            stopNewRequests
        );
        ModelReply reply;
        try
        {
            reply = await model.CompleteAsync(
                instructions,
                data,
                schemaName,
                schemaJson,
                cancellationToken
            );
        }
        catch (System.ClientModel.ClientResultException error)
            when (error.Status is 400 or 401 or 403 or 404 or 429)
        {
            budget.Reject(attempt);
            throw;
        }

        budget.Settle(attempt, reply);
        return reply;
    }
}
