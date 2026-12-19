using System.Collections.Concurrent;
using System.Text.Json;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;

namespace Relisten.RecordingMetadata;

internal sealed record ReviewCase(
    string Identifier,
    int ArtistId,
    int ShowId,
    string? Collection = null,
    Reference? Reference = null,
    RecordingContext? Catalog = null
);

internal sealed class ReviewBatch(
    ArchiveSnapshot source,
    SnapshotModel model,
    string output,
    bool precompress,
    ReviewBatch? baseline = null
)
{
    private sealed record Completed(
        ReviewCase Case,
        Snapshot Snapshot,
        ReviewPlayback? Playback,
        Trial Trial,
        Trial? Masked
    )
    {
        public bool CanShareEvidence => Playback?.Hold == null && Snapshot.Warnings.Count == 0;
        public bool VerifiedPlayback => Playback != null && CanShareEvidence;
    }

    // Materialize just the index columns. Holding the full recording here
    // would keep every input and model response alive until the batch ends.
    private sealed class Row(Completed entry, Methods results, string path, DetailReview details)
    {
        public string Identifier { get; } = results.Combined.Identifier;
        public string? Artist { get; } = results.Combined.Artist;
        public string? Date { get; } = results.Combined.Date;
        public string? Collection { get; } = entry.Case.Collection;
        public int ShowId { get; } = entry.Case.ShowId;
        public string File { get; } = path;

        public int Tracks { get; } = results.Combined.Tracks.Count;
        public int Titles { get; } =
            results.Combined.Tracks.Count(t => t.Action == TitleAction.FillGap);
        public int Filenames { get; } =
            results.Combined.Tracks.Count(t => t.Action == TitleAction.ReadFilename);
        public int Medleys { get; } =
            results.Combined.Tracks.Count(t => t.Action == TitleAction.ExpandMedley);
        public int Starts { get; } = results.Combined.Sets.Count(s => s.StartTrack > 1);
        public int Conflicts { get; } = results.Combined.Review.Count;
        public int Unplaced { get; } = results.Combined.Setlist.Count(s => s.Track == null);
        public int OtherTitles { get; } =
            (results.Enriched ?? results.Combined).Tracks.Count(t =>
                t.Support?.OtherIdentifier != null
            );
        public int OtherStarts { get; } =
            (results.Enriched ?? results.Combined).Sets.Count(s =>
                s.Support?.OtherIdentifier != null
            );

        public int Warnings { get; } = entry.Snapshot.Warnings.Count;
        public int Attachments { get; } =
            entry.Snapshot.Input.Documents.Count(d =>
                !d.Name.StartsWith("metadata.", StringComparison.Ordinal)
            );
        public string? Sample { get; } = entry.Case.Reference?.Sample;
        public bool Masked { get; } = entry.Masked != null;
        public bool CompleteSets { get; } = entry.Case.Reference?.CompleteSets ?? false;

        public bool HasCatalog { get; } = entry.Case.Catalog != null;
        public bool VerifiedPlayback { get; } = entry.VerifiedPlayback;
        public string[] FilledFields { get; } = entry.CanShareEvidence ? details.Additions : [];
        public string[] ConfirmedFields { get; } =
            entry.CanShareEvidence ? details.Confirmations : [];
        public string[] CheckFields { get; } = entry.CanShareEvidence ? details.Check : [];

        public string? Kind { get; } = results.Combined.Recording.Kind;
        public bool? Soundboard { get; } =
            entry.VerifiedPlayback ? entry.Case.Catalog?.Soundboard : null;
        public LunaContribution Luna { get; } = LunaContribution.Compare(results);
        public int InputTokens { get; } = entry.Trial.InputTokens;
        public int OutputTokens { get; } = entry.Trial.OutputTokens;
    }

    private readonly ConcurrentBag<Row> rows = [];
    private readonly ConcurrentBag<string> failures = [];
    private readonly ConcurrentDictionary<string, Dictionary<string, Check[]>> scores = new();

    public async Task<bool> RunAsync(
        ReviewCase[] cases,
        SongVocabulary[] vocabularies,
        CancellationToken cancellation
    )
    {
        if (
            cases.Length == 0
            || cases.Any(c =>
                c.ShowId <= 0 || c.ArtistId <= 0 || string.IsNullOrWhiteSpace(c.Identifier)
            )
            || cases.DistinctBy(c => c.Identifier).Count() != cases.Length
        )
        {
            throw new InvalidDataException(
                "Give each archive.org identifier once, with positive artistId and showId."
            );
        }

        var ids = cases.Select(c => c.ArtistId).ToHashSet();
        var artists = vocabularies
            .Where(v => ids.Contains(v.ArtistId))
            .ToDictionary(v => v.ArtistId);
        var titlesById = artists.ToDictionary(kv => kv.Key, kv => kv.Value.Index());
        var groups = cases.GroupBy(c => (c.ArtistId, c.ShowId));
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = 16,
            CancellationToken = cancellation,
        };
        await Parallel.ForEachAsync(
            groups,
            options,
            async (group, token) =>
            {
                var titles = titlesById.GetValueOrDefault(
                    group.Key.ArtistId,
                    RecordingTitles.TextOnly
                );
                await CompareShow(group, titles, token);
            }
        );

        if (baseline != null)
        {
            await baseline.WriteIndex(artists.Values, cancellation);
        }

        await WriteIndex(artists.Values, cancellation);
        return failures.IsEmpty && (baseline == null || baseline.failures.IsEmpty);
    }

    private async Task CompareShow(
        IEnumerable<ReviewCase> group,
        RecordingTitles titles,
        CancellationToken cancellation
    )
    {
        var completed = await ReadGroup(group, titles, cancellation);
        var peers = EligibleRecordings(completed).ToHashSet(StringComparer.Ordinal);
        if (baseline != null)
        {
            // Use the same peers on both sides. A missing or unusable tape
            // on one side could otherwise look like an effect of adding text.
            var metadata = await baseline.ReadGroup(group, titles, cancellation);
            peers.IntersectWith(EligibleRecordings(metadata));
            await baseline.WriteReviews(metadata, peers, titles, cancellation);
        }

        await WriteReviews(completed, peers, titles, cancellation);
    }

    private static IEnumerable<string> EligibleRecordings(IEnumerable<Completed> entries) =>
        entries.Where(entry => entry.CanShareEvidence).Select(entry => entry.Case.Identifier);

    private async Task WriteReviews(
        List<Completed> entries,
        HashSet<string> peers,
        RecordingTitles titles,
        CancellationToken cancellation
    )
    {
        var matched = new List<Completed>();
        foreach (var entry in entries)
        {
            if (peers.Contains(entry.Case.Identifier))
            {
                matched.Add(entry);
            }
            else
            {
                // Keep the item's own evidence visible in both the regular
                // and hidden-title trials without sharing it with peers.
                await WriteGroup([entry], titles, cancellation);
            }
        }

        await WriteGroup(matched, titles, cancellation);
    }

    private async Task<List<Completed>> ReadGroup(
        IEnumerable<ReviewCase> group,
        RecordingTitles titles,
        CancellationToken cancellation
    )
    {
        var completed = new List<Completed>();
        foreach (var item in group)
        {
            try
            {
                var snapshot = await source.ReadAsync(item.Identifier, cancellation);
                ValidateReference(item.Reference, snapshot.Input.Files.Count);
                var playback = ReviewPlayback.Compare(item, snapshot);
                var trial = await model.CompareAsync(snapshot, titles, cancellation);
                Trial? masked = null;
                if (item.Reference?.HideTitles == true)
                {
                    try
                    {
                        masked = await model.CompareAsync(
                            snapshot with
                            {
                                Input = TestInputs.WithHiddenNames(snapshot.Input),
                            },
                            titles,
                            cancellation
                        );
                    }
                    catch (Exception error) when (Program.IsItemFailure(error, cancellation))
                    {
                        RecordFailure(item, "Hidden titles", error);
                        snapshot = snapshot with
                        {
                            Warnings = [.. snapshot.Warnings, "Hidden-title check unavailable."],
                        };
                    }
                }

                completed.Add(new(item, snapshot, playback, trial, masked));
            }
            catch (Exception error) when (Program.IsItemFailure(error, cancellation))
            {
                RecordFailure(item, "Extraction", error);
            }
        }

        return completed;
    }

    // Only the local operator should see details about paths or upstream failures.
    private void RecordFailure(ReviewCase item, string phase, Exception error)
    {
        failures.Add($"{item.Identifier} — {phase} failed");
        Console.Error.WriteLine($"{item.Identifier} — {phase} failed. {Program.Describe(error)}");
    }

    private static void ValidateReference(Reference? reference, int count)
    {
        if (reference == null)
        {
            return;
        }

        if (
            string.IsNullOrWhiteSpace(reference.Sample)
            || reference.CompleteSets && reference.Starts == null
            || reference.Titles?.Any(p =>
                p.Key <= 0 || p.Key > count || string.IsNullOrWhiteSpace(p.Value)
            ) == true
            || reference.FilenameTitles?.Any(i => reference.Titles?.ContainsKey(i) != true) == true
            || reference.KeepUnnamed?.Any(i =>
                i <= 0 || i > count || reference.Titles?.ContainsKey(i) == true
            ) == true
            || reference.Starts?.Any(i => i <= 1 || i > count) == true
            || reference.Native?.Any(section =>
                section == null
                || string.IsNullOrEmpty(section.Label)
                || section.Tracks == null
                || section.Tracks.Any(string.IsNullOrWhiteSpace)
            ) == true
        )
        {
            throw new InvalidDataException(
                "The reference does not fit this version of the recording."
            );
        }
    }

    private async Task WriteGroup(
        List<Completed> completed,
        RecordingTitles titles,
        CancellationToken cancellation
    )
    {
        var items = completed
            .Select(c => new ArchiveTake(
                c.Case.ArtistId,
                c.Case.ShowId,
                c.Trial.Results.Combined,
                titles
            ))
            .ToArray();
        var enriched = ShowEnricher.Enrich(items);
        for (var i = 0; i < completed.Count; i++)
        {
            // If a completed recording cannot be written, other cases might
            // link to it. Stop before publishing a broken index.
            await WriteCase(completed[i], items, i, enriched[i], titles, cancellation);
        }
    }

    private async Task WriteCase(
        Completed entry,
        ArchiveTake[] items,
        int index,
        RecordingResult enriched,
        RecordingTitles titles,
        CancellationToken cancellation
    )
    {
        var results = Compare(entry.Trial.Results, enriched);
        Methods? masked = null;
        if (entry.Masked is { } trial)
        {
            // Replace the target before aligning. Its real tags cannot
            // enter as another tape, even through a neighbour's result.
            var hidden = items.ToArray();
            hidden[index] = hidden[index] with { Item = trial.Results.Combined };
            masked = Compare(trial.Results, ShowEnricher.Enrich(hidden)[index]);
        }

        if (entry.Case.Reference is { } test)
        {
            scores[entry.Case.Identifier] = Benchmark.Score(
                test,
                entry.Snapshot.Input,
                results,
                masked,
                titles
            );
        }

        await WriteRecording(entry, results, masked, cancellation);
    }

    private static Methods Compare(RecordingComparison trial, RecordingResult extended) =>
        new(
            trial.Parser,
            trial.Model,
            trial.Combined,
            ReferenceEquals(trial.Combined, extended) ? null : extended,
            trial.Proposals,
            trial.SectionProposals
        );

    private async Task WriteRecording(
        Completed entry,
        Methods results,
        Methods? masked,
        CancellationToken cancellation
    )
    {
        var tape = results.Combined;
        var test = entry.Case.Reference;
        var file = "data/" + DiskCache.Key(tape.Identifier) + ".json";
        var details = results
            .All()
            .ToDictionary(r => r.Name, r => DetailReview.Compare(r.Result, entry.Case.Catalog));
        var item = new
        {
            tape.Identifier,
            archive = ReviewSource.Read(entry.Snapshot),
            entry.Snapshot.Input.Documents,
            entry.Snapshot.Warnings,
            entry.Trial.Model,
            hasCatalog = entry.Case.Catalog != null,
            catalog = ReviewSource.Catalog(entry.Case, entry.Playback),
            withheld = ReviewSource.Withheld(results),
            maskedWithheld = masked == null ? null : ReviewSource.Withheld(masked),
            maskedLuna = masked == null ? null : LunaContribution.Compare(masked),
            entry.Trial.Results.Readings,
            maskedReadings = entry.Masked?.Results.Readings,
            details,
            maskedDetails = masked
                ?.All()
                .ToDictionary(r => r.Name, r => DetailReview.Compare(r.Result, entry.Case.Catalog)),
            results,
            masked,
            checks = scores.GetValueOrDefault(tape.Identifier),
            test?.Note,
        };
        await Save(file, item, cancellation);
        rows.Add(new Row(entry, results, file, details["combined"]));
    }

    private async Task WriteIndex(
        IEnumerable<SongVocabulary> artists,
        CancellationToken cancellation
    )
    {
        var ordered = rows.OrderBy(r => r.Identifier, StringComparer.Ordinal).ToArray();
        await Save(
            "checks.json",
            ordered
                .Where(r => r.Sample != null)
                .ToDictionary(r => r.Identifier, r => scores[r.Identifier]),
            cancellation
        );
        foreach (
            var name in new[]
            {
                "index.html",
                "review.css",
                "review.js",
                "scores.js",
                "changes.js",
                "fields.js",
                "evidence.js",
            }
        )
        {
            var data = await File.ReadAllBytesAsync(
                Path.Combine(AppContext.BaseDirectory, "Review", name),
                cancellation
            );
            await DiskCache.SaveAsync(Path.Combine(output, name), data, cancellation);
        }

        var songNames = artists.SelectMany(a => a.Songs).ToDictionary(s => s.Id.Value, s => s.Name);
        await Save(
            "catalog.json",
            new
            {
                recordings = ordered,
                hasCatalog = ordered.Length > 0 && ordered.All(r => r.HasCatalog),
                songNames,
                failures = failures.Order().ToArray(),
                paired = baseline != null,
                metadataOnly = source.MetadataOnly,
                // Let the viewer expose an incomplete pair even on items
                // without reference checks. Avoid a second catalog download
                // at startup for the usual case of a fully successful run.
                metadataFailures = baseline?.failures.Order().ToArray(),
            },
            cancellation
        );
        Console.Error.WriteLine($"{rows.Count} recordings in {output}, {failures.Count} failures.");
    }

    private Task Save(string name, object value, CancellationToken cancellation) =>
        DiskCache.SaveAsync(
            Path.Combine(output, precompress ? name + ".gz" : name),
            JsonSerializer.SerializeToUtf8Bytes(value, Program.Json),
            cancellation
        );
}
