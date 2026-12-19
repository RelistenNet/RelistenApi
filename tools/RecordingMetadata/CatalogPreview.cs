using System.IO.Compression;
using System.Text.Json;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;
using Relisten.Normalization.Titles;

namespace Relisten.RecordingMetadata;

/// A private, portable review artifact. The result belongs to the target
/// source UUID. TrackUuids maps playback position n to UUID n-1, including
/// unchanged tracks. Only the optional second result depends on other tapes.
internal sealed record PreviewItem(
    Guid SourceUuid,
    string Identifier,
    string Baseline,
    string? Problem,
    bool Failed,
    string[] Warnings,
    Guid[] TrackUuids,
    string? InputHash = null,
    string? Model = null,
    string? RequestKey = null,
    RecordingResult? Item = null,
    RecordingResult? WithOtherRecordings = null
)
{
    internal bool HasCompleteResult => Item != null && Warnings.Length == 0;
}

internal sealed record PreviewShow(
    string Format,
    string Build,
    string Vocabulary,
    string ShowStamp,
    string ResultHash,
    PreviewItem[] Sources
);

internal sealed class CatalogPreview(ArchiveSnapshot archive, SnapshotModel? model)
{
    internal const string Format = "relisten-recording-preview/1";
    private static readonly string Build = string.Join(
        "/",
        typeof(CatalogPreview).Module.ModuleVersionId,
        typeof(Relisten.Import.Archive.ArchiveRecording).Module.ModuleVersionId,
        typeof(RecordingExtractor).Module.ModuleVersionId,
        TitleParser.Version
    );
    private int reused;
    private int requested;

    public async Task<bool> WriteAsync(
        string manifest,
        SongVocabulary[] artists,
        string output,
        CancellationToken cancellation
    )
    {
        if (!output.EndsWith(".jsonl.gz", StringComparison.Ordinal) || File.Exists(output))
        {
            throw new ArgumentException("Give --out a new .jsonl.gz file.");
        }

        // A crash can leave a temporary file, never a complete-looking
        // partial package. Retry using the same per-request cache.
        var temp = output + "." + Guid.NewGuid().ToString("N");
        try
        {
            bool complete;
            await using (
                var file = new FileStream(
                    temp,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None
                )
            )
            await using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
            await using (var writer = new StreamWriter(gzip))
            {
                complete = await WriteShows(
                    CatalogSnapshot.Read(manifest, artists),
                    writer,
                    cancellation
                );
            }
            File.Move(temp, output);
            return complete;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private async Task<bool> WriteShows(
        IEnumerable<CatalogShow> shows,
        StreamWriter writer,
        CancellationToken cancellation
    )
    {
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = 8,
            CancellationToken = cancellation,
        };
        var count = 0;
        var held = 0;
        var failed = 0;
        var partial = 0;

        foreach (var batch in shows.Chunk(64))
        {
            var rows = new PreviewShow[batch.Length];
            await Parallel.ForEachAsync(
                Enumerable.Range(0, batch.Length),
                options,
                async (i, token) =>
                {
                    rows[i] = await ReadShow(batch[i], token);
                }
            );

            foreach (var row in rows)
            {
                cancellation.ThrowIfCancellationRequested();
                await writer.WriteLineAsync(JsonSerializer.Serialize(row, Program.Json));
                count += row.Sources.Length;
                held += row.Sources.Count(s => s.Problem != null && !s.Failed);
                failed += row.Sources.Count(s => s.Failed);
                partial += row.Sources.Count(s => s.Warnings.Length > 0);
            }
            Console.Error.WriteLine(
                $"{count} sources, {held} held, {partial} with warnings, {failed} failed. Model responses reused {reused}, new {requested}."
            );
        }

        return failed == 0;
    }

    private async Task<PreviewShow> ReadShow(CatalogShow show, CancellationToken cancellation)
    {
        var items = new PreviewItem[show.Sources.Length];
        for (var i = 0; i < items.Length; i++)
        {
            items[i] = await ReadItem(show.Sources[i], show.Artist.Titles, cancellation);
        }

        // Never use a missing, stale or partially downloaded recording as
        // corroboration. Preserve its own result when one is available.
        var usable = Enumerable
            .Range(0, items.Length)
            .Where(i => items[i].HasCompleteResult)
            .ToArray();
        if (usable.Length > 1)
        {
            var takes = usable
                .Select(i => new ArchiveTake(
                    show.Sources[i].ArtistId,
                    show.Sources[i].ShowId!.Value,
                    items[i].Item!,
                    show.Artist.Titles
                ))
                .ToArray();
            var enriched = ShowEnricher.Enrich(takes);

            foreach (var (i, result) in usable.Zip(enriched))
            {
                if (!ReferenceEquals(result, items[i].Item))
                {
                    items[i] = items[i] with { WithOtherRecordings = result };
                }
            }
        }

        return new(
            Format,
            Build,
            show.Artist.Stamp,
            show.Stamp,
            CatalogSnapshot.Stamp(items),
            items
        );
    }

    private async Task<PreviewItem> ReadItem(
        CatalogSource row,
        RecordingTitles titles,
        CancellationToken cancellation
    )
    {
        var baseline = CatalogSnapshot.Stamp(row);
        PreviewItem Hold(string reason, bool failed = false) =>
            new(row.SourceUuid, row.Identifier, baseline, reason, failed, [], []);

        if (row.CurationHold is { } hold)
        {
            return Hold(hold);
        }

        try
        {
            var snapshot = await archive.ReadAsync(row.Identifier, cancellation);
            var input = snapshot.Input;
            if (row.Mismatch(input) is { } reason)
            {
                return Hold(reason);
            }

            var warnings = snapshot.Warnings.ToList();
            Trial? trial = null;
            // Losing a document changes the prompt. An oversized item
            // can also be a compilation spanning many shows. Do not send
            // a partial list that looks like it names these files in order.
            if (model != null && !snapshot.Incomplete)
            {
                try
                {
                    trial = await model.CompareAsync(snapshot, titles, cancellation);
                }
                catch (RecordingTooLargeException error)
                {
                    warnings.Add($"Parser only. {error.Message}");
                }
            }

            if (trial is { FromCache: true })
            {
                Interlocked.Increment(ref reused);
            }
            else if (trial != null)
            {
                Interlocked.Increment(ref requested);
            }

            return new(
                row.SourceUuid,
                row.Identifier,
                baseline,
                null,
                false,
                warnings.ToArray(),
                row.Tracks.Select(t => t.Uuid).ToArray(),
                CatalogSnapshot.Stamp(input),
                trial?.Model,
                trial?.RequestKey,
                trial?.Results.Combined ?? RecordingExtractor.Parse(input, titles)
            );
        }
        catch (Exception error) when (Program.IsItemFailure(error, cancellation))
        {
            var message = Program.Describe(error);
            Console.Error.WriteLine($"{row.Identifier} — {message}");
            return Hold("Extraction failed.", failed: true);
        }
    }
}
