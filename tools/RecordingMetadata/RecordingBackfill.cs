using System.ClientModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Relisten.Normalization.Recordings;

namespace Relisten.RecordingMetadata;

/// Consume already collected inputs. Missing attachments defer a paid call.
/// Catalog-specific matching and peer comparisons run later in offline preview.
internal sealed class RecordingBackfill(DiskCache cache, int workers, LunaBudget budget)
{
    private sealed record Outcome(
        string Identifier,
        string? Problem,
        string? Key = null,
        bool Reused = false,
        int InputTokens = 0,
        int OutputTokens = 0
    );

    private readonly ArchiveSnapshot archive = new(cache, null);

    public async Task<bool> RunAsync(string path, CancellationToken cancellation)
    {
        using var pause = new CancellationTokenSource();
        var model = SnapshotModel.Create(
            cache,
            offline: false,
            budget,
            commandCancellation: cancellation,
            stopNewRequests: pause.Token
        );
        var parallel = new ParallelOptions
        {
            MaxDegreeOfParallelism = workers,
            CancellationToken = cancellation,
        };
        var count = 0;
        var reused = 0;
        var skipped = 0;
        var outputLock = new object();
        var disk = new DriveInfo(cache.Root);

        void Progress()
        {
            Console.Error.WriteLine(
                FormattableString.Invariant(
                    $"{DateTimeOffset.UtcNow:u} {count} items, {reused} reused, {skipped} skipped. Luna reserved or spent <= {budget.Committed:F6} USD."
                )
            );
        }

        var ids = Identifiers(path, pause.Token, cancellation);
        await Parallel.ForEachAsync(
            ids,
            parallel,
            async (id, token) =>
            {
                var item = await ProcessAsync(id, model, pause, token);
                lock (outputLock)
                {
                    Console.WriteLine(JsonSerializer.Serialize(item, Program.Json));
                    count++;
                    if (item.Reused)
                    {
                        reused++;
                    }

                    if (item.Problem != null)
                    {
                        skipped++;
                    }

                    if (count == 1 || count % 250 == 0)
                    {
                        Progress();
                        if (disk.AvailableFreeSpace < 2L * 1024 * 1024 * 1024)
                        {
                            pause.Cancel();
                            Console.Error.WriteLine("Less than 2 GiB available for replies.");
                        }
                    }
                }
            }
        );

        Progress();
        return !pause.IsCancellationRequested && count > 0 && skipped == 0;
    }

    // A collector can supply one ready identifier per line as downloads
    // finish. Avoid blocking the worker pool while a pipe has no data.
    private async IAsyncEnumerable<string> Identifiers(
        string path,
        CancellationToken pause,
        [EnumeratorCancellation] CancellationToken cancellation
    )
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var file = path == "-" ? null : File.OpenText(path);
        using var intake = CancellationTokenSource.CreateLinkedTokenSource(pause, cancellation);
        while (!intake.IsCancellationRequested)
        {
            string? id;
            try
            {
                // Console.In uses a synchronous reader. A paused run must
                // finish even while the pipe is still open and idle.
                id =
                    file != null
                        ? await file.ReadLineAsync(intake.Token)
                        : await Task.Run(Console.ReadLine, intake.Token).WaitAsync(intake.Token);
            }
            catch (OperationCanceledException) when (pause.IsCancellationRequested)
            {
                yield break;
            }

            if (id == null || intake.IsCancellationRequested)
            {
                yield break;
            }

            if (id.Length != 0 && seen.Add(id))
            {
                yield return id;
            }
        }
    }

    private async Task<Outcome> ProcessAsync(
        string id,
        SnapshotModel model,
        CancellationTokenSource pause,
        CancellationToken cancellation
    )
    {
        try
        {
            var snapshot = await archive.ReadAsync(id, cancellation);
            if (snapshot.Incomplete)
            {
                return new(id, "Incomplete snapshot.");
            }

            var trial = await model.CompareAsync(snapshot, RecordingTitles.TextOnly, cancellation);
            return new(
                id,
                null,
                trial.RequestKey,
                trial.FromCache,
                trial.InputTokens,
                trial.OutputTokens
            );
        }
        catch (BudgetReachedException)
        {
            pause.Cancel();
            return new(id, "Budget reached.");
        }
        catch (OperationCanceledException error)
            when (error.CancellationToken == pause.Token && pause.IsCancellationRequested)
        {
            return new(id, "Backfill paused before the request.");
        }
        catch (ClientResultException error)
        {
            // Quota or account errors must not repeat across the catalog.
            pause.Cancel();
            return new(id, Program.Describe(error));
        }
        catch (Exception error) when (Program.IsItemFailure(error, cancellation))
        {
            return new(id, Program.Describe(error));
        }
    }
}
