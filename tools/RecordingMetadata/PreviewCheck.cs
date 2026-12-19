using System.Text.Json;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;

namespace Relisten.RecordingMetadata;

/// Compare the whole package with a fresh export of the same scope. "Current"
/// means the proposal still addresses the same data. No result here authorizes
/// a write or certifies a song.
internal sealed class PreviewCheck(TextWriter? output = null)
{
    private sealed record Current(
        string Identifier,
        string Baseline,
        string Vocabulary,
        string ShowStamp,
        string TrackIds
    );

    private readonly Dictionary<Guid, Current> remaining = [];
    private readonly Dictionary<string, int> totals = [];
    private int otherRecordingsToCheck;

    public bool Verify(
        string path,
        string catalog,
        SongVocabulary[] artists,
        CancellationToken cancellation
    )
    {
        IndexTarget(catalog, artists, cancellation);
        CheckPackage(path, cancellation);

        foreach (var (uuid, source) in remaining)
        {
            Report(uuid, source.Identifier, "absentFromPackage");
        }

        Console.Error.WriteLine(
            JsonSerializer.Serialize(new { totals, otherRecordingsToCheck }, Program.Json)
        );
        return otherRecordingsToCheck == 0 && totals.Keys.All(k => k == "current");
    }

    // Retain fingerprints, not a second copy of the whole catalog in memory.
    private void IndexTarget(
        string catalog,
        SongVocabulary[] artists,
        CancellationToken cancellation
    )
    {
        foreach (var show in CatalogSnapshot.Read(catalog, artists))
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var source in show.Sources)
            {
                remaining.Add(
                    source.SourceUuid,
                    new(
                        source.Identifier,
                        CatalogSnapshot.Stamp(source),
                        show.Artist.Stamp,
                        show.Stamp,
                        CatalogSnapshot.Stamp(source.Tracks.Select(t => t.Uuid))
                    )
                );
            }
        }
    }

    private void CheckPackage(string path, CancellationToken cancellation)
    {
        var seen = new HashSet<Guid>();
        var models = new HashSet<string?>(StringComparer.Ordinal);
        string? build = null;
        // Read every part as one package. This also catches a duplicated
        // show, a missing part or a mixed build across file boundaries.
        string[] parts = Directory.Exists(path)
            ? Directory.GetFiles(path, "*.jsonl.gz").Order(StringComparer.Ordinal).ToArray()
            : [path];
        foreach (var show in parts.SelectMany(Program.Load<PreviewShow>))
        {
            cancellation.ThrowIfCancellationRequested();
            build ??= show.Build;
            if (
                show.Format != CatalogPreview.Format
                || string.IsNullOrEmpty(build)
                || show.Build != build
                || show.Sources is not { Length: > 0 }
                || show.ResultHash != CatalogSnapshot.Stamp(show.Sources)
            )
            {
                throw new InvalidDataException("Damaged or incompatible preview package.");
            }

            foreach (var proposal in show.Sources)
            {
                if (!seen.Add(proposal.SourceUuid))
                {
                    throw new InvalidDataException("Repeated source in the preview.");
                }

                // A null model identifies a parser run only on a complete item.
                // Combined runs can retain partial parser results with warnings.
                if (proposal.Model != null || proposal.HasCompleteResult)
                {
                    models.Add(proposal.Model);
                }
                if (models.Count > 1)
                {
                    throw new InvalidDataException(
                        "The preview mixes extraction methods or models."
                    );
                }

                remaining.Remove(proposal.SourceUuid, out var target);
                CheckSource(show, proposal, target);
            }
        }

        if (seen.Count == 0)
        {
            throw new InvalidDataException("The preview is empty.");
        }
    }

    private void CheckSource(PreviewShow show, PreviewItem proposal, Current? target)
    {
        var status = Status(show, proposal, target);
        string? other = null;

        // A show split across parts can have no peer results at all.
        // Keep the independent item usable while requiring a new comparison.
        if (status == "current" && target?.ShowStamp != show.ShowStamp)
        {
            other = "recheck";
        }
        else if (proposal.WithOtherRecordings != null)
        {
            other = status == "current" ? "current" : "recheck";
        }

        Report(proposal.SourceUuid, proposal.Identifier, status, proposal.Problem, other);
    }

    private void Report(
        Guid sourceUuid,
        string identifier,
        string status,
        string? problem = null,
        string? otherRecordings = null
    )
    {
        totals[status] = totals.GetValueOrDefault(status) + 1;
        if (otherRecordings == "recheck")
        {
            otherRecordingsToCheck++;
        }
        (output ?? Console.Out).WriteLine(
            JsonSerializer.Serialize(
                new
                {
                    sourceUuid,
                    identifier,
                    status,
                    problem,
                    otherRecordings,
                },
                Program.Json
            )
        );
    }

    private static string Status(PreviewShow show, PreviewItem proposal, Current? target)
    {
        if (proposal.Problem != null)
        {
            return proposal.Failed ? "failed" : "held";
        }

        var item = proposal.Item;
        if (
            item == null
            || item.Identifier != proposal.Identifier
            || item.Tracks.Count != proposal.TrackUuids.Length
            || item.Tracks.Where((t, i) => t.Position != i + 1).Any()
            || proposal.WithOtherRecordings is { } enriched && !SameAudio(item, enriched)
        )
        {
            throw new InvalidDataException(
                "The package has inconsistent identifiers or positions."
            );
        }

        if (target == null)
        {
            return "missing";
        }

        if (
            target.Identifier != proposal.Identifier
            || target.Baseline != proposal.Baseline
            || target.TrackIds != CatalogSnapshot.Stamp(proposal.TrackUuids)
        )
        {
            return "changed";
        }

        if (show.Vocabulary != target.Vocabulary)
        {
            return "rematch";
        }

        return proposal.HasCompleteResult ? "current" : "partial";
    }

    private static bool SameAudio(RecordingResult item, RecordingResult enriched) =>
        item.Identifier == enriched.Identifier
        && item.Tracks.Count == enriched.Tracks.Count
        && item.Tracks.Zip(enriched.Tracks)
            .All(p =>
                p.First.Position == p.Second.Position
                && p.First.File == p.Second.File
                && p.First.Seconds == p.Second.Seconds
                && p.First.OriginalTitle == p.Second.OriginalTitle
            );
}
