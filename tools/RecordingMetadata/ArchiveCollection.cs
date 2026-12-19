using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Relisten.RecordingMetadata;

internal sealed record CollectedItem(
    string Identifier,
    bool Ready,
    int Documents,
    IReadOnlyList<string> Problems,
    int? ListedAttachments = null,
    int? ReadAttachments = null,
    int? UsableAttachments = null,
    [property: JsonIgnore] bool Downloaded = false
);

/// Download once per archive.org identifier. Each completed line on stdout can be
/// consumed immediately. An interrupted run reuses all completed resources.
internal static class ArchiveCollection
{
    public static async Task<bool> CollectAsync(
        string path,
        DiskCache cache,
        bool offline,
        int itemsPerSecond,
        CancellationToken cancellation
    )
    {
        if (!offline)
        {
            Directory.CreateDirectory(cache.Root);
        }

        var disk = offline ? null : new DriveInfo(cache.Root);
        // Budget five seconds for the metadata host and three more for
        // attachments on other hosts. These are concurrency limits. Only
        // the pacer controls how quickly we start new lookups.
        const int metadataSeconds = 5;
        const int textSeconds = 3;
        var pacer = new ArchiveRequestPacer(itemsPerSecond);
        using var client = offline
            ? null
            : ArchiveSnapshot.CreateClient(connections: itemsPerSecond * metadataSeconds);
        var archive = new ArchiveSnapshot(cache, client, pacer: pacer);
        var parallel = new ParallelOptions
        {
            MaxDegreeOfParallelism = offline
                ? 36
                : itemsPerSecond * (metadataSeconds + textSeconds),
            CancellationToken = cancellation,
        };
        var ids = File.ReadLines(path).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal);
        var count = 0;
        var incomplete = 0;
        var outputLock = new object();
        var window = Stopwatch.StartNew();
        var downloaded = 0;
        var previousReady = 0;
        var previousDownloaded = 0;

        await Parallel.ForEachAsync(
            ids,
            parallel,
            async (id, token) =>
            {
                var item = await CollectItemAsync(archive, id, token);
                lock (outputLock)
                {
                    Console.WriteLine(JsonSerializer.Serialize(item, Program.Json));
                    count++;
                    if (!item.Ready)
                    {
                        incomplete++;
                    }
                    else if (item.Downloaded)
                    {
                        downloaded++;
                    }

                    if (count == 1 || count % 250 == 0)
                    {
                        var seconds = window.Elapsed.TotalSeconds;
                        var ready = count - incomplete;
                        var status = offline
                            ? ""
                            : $" {(downloaded - previousDownloaded) / seconds:F1} downloaded/s. {pacer.Status}";
                        Console.Error.WriteLine(
                            $"{DateTimeOffset.UtcNow:u} {count} items, {incomplete} incomplete, {(ready - previousReady) / seconds:F1} ready/s.{status}"
                        );
                        previousReady = ready;
                        previousDownloaded = downloaded;
                        window.Restart();
                        if (disk?.AvailableFreeSpace < 2L * 1024 * 1024 * 1024)
                        {
                            throw new IOException("Less than 2 GiB available for snapshots.");
                        }
                    }
                }
            }
        );

        Console.Error.WriteLine($"Collected {count} items, {incomplete} incomplete.");
        return count > 0 && incomplete == 0;
    }

    private static async Task<CollectedItem> CollectItemAsync(
        ArchiveSnapshot archive,
        string id,
        CancellationToken cancellation
    )
    {
        try
        {
            var snapshot = await archive.ReadAsync(id, cancellation);
            var usable = snapshot.Input.Documents.Count(d =>
                d.ExcludedReason == null
                && d.Name is not ("metadata.description" or "metadata.notes")
            );
            return new(
                id,
                !snapshot.Incomplete,
                snapshot.Input.Documents.Count,
                snapshot.Warnings,
                snapshot.ListedAttachments,
                snapshot.ReadAttachments,
                usable,
                snapshot.UsedNetwork
            );
        }
        catch (Exception error)
            when (!cancellation.IsCancellationRequested && error is not OutOfMemoryException)
        {
            return new(id, false, 0, [Program.Describe(error)]);
        }
    }
}
