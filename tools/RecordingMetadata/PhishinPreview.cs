using System.Text.Json;
using System.Text.Json.Serialization;
using Relisten.Normalization.Recordings;

namespace Relisten.RecordingMetadata;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PhishinSource(
    Guid SourceUuid,
    string Identifier,
    string Date,
    [property: JsonRequired] string? Notes,
    bool Soundboard,
    bool Remastered,
    string? Taper,
    string? Transfer,
    string? Source,
    string? Lineage
);

// Only recording details can leave this adapter. Phish.in owns the show, titles,
// playback order and set divisions, even when a circulating sheet disagrees.
internal sealed record PhishinPreview(
    Guid SourceUuid,
    string Identifier,
    string Date,
    string Revision,
    string Status
)
{
    public RecordingDetails? Recording { get; init; }
    public RecordingDetails? Parser { get; init; }
    public IReadOnlyList<Conflict> Review { get; init; } = [];
    public string? Model { get; init; }
    public string? RequestKey { get; init; }

    public static async Task<int> RunAsync(
        string path,
        SnapshotModel? model,
        LunaBudget? budget,
        CancellationToken cancellation
    )
    {
        var sources = LoadSources(path);
        var failed = 0;
        const int maxInFlight = 64;
        var offset = 0;
        while (offset < sources.Length)
        {
            cancellation.ThrowIfCancellationRequested();
            var batchSize = budget?.BatchSize(maxInFlight) ?? maxInFlight;
            var batch = sources.Skip(offset).Take(batchSize);
            var results = await Task.WhenAll(
                batch.Select(source => ReadAsync(source, model, cancellation))
            );
            foreach (var result in results)
            {
                if (result.Status is "parserOnly" or "filtered" or "longLine")
                {
                    failed++;
                }
                Console.WriteLine(JsonSerializer.Serialize(result, Program.Json));
            }
            offset += results.Length;
        }
        Console.Error.WriteLine(
            $"{sources.Length} Phish.in recordings, {failed} incomplete results."
        );
        return failed == 0 ? 0 : 1;
    }

    private static PhishinSource[] LoadSources(string path)
    {
        var seen = new HashSet<Guid>();
        var sources = Program.Load<PhishinSource>(path).ToArray();
        foreach (var source in sources)
        {
            if (
                source.SourceUuid == Guid.Empty
                || !seen.Add(source.SourceUuid)
                || string.IsNullOrWhiteSpace(source.Identifier)
                || string.IsNullOrWhiteSpace(source.Date)
            )
            {
                throw new InvalidDataException(
                    "Missing Phish.in identity or repeated source UUID."
                );
            }
        }
        return sources;
    }

    internal static async Task<PhishinPreview> ReadAsync(
        PhishinSource source,
        SnapshotModel? model,
        CancellationToken cancellation
    )
    {
        var revision = DiskCache.Key(JsonSerializer.Serialize(source, Program.Json));
        var text = RecordingTextFilter.Filter(source.Notes ?? "");
        var row = new PhishinPreview(
            source.SourceUuid,
            source.Identifier,
            source.Date,
            revision,
            text == null ? "filtered" : "noNotes"
        );
        if (string.IsNullOrWhiteSpace(text))
        {
            return row;
        }

        if (text.Split('\n').Any(line => line.Trim().Length > RecordingText.MaxLineLength))
        {
            return row with { Status = "longLine" };
        }

        // Keep the native catalog out of the evidence. A matching credit must
        // come from the notes themselves. No audio files need alignment.
        var input = RecordingInput.PhishIn(source.Identifier, source.Date, text);

        Trial? trial = null;
        if (model != null)
        {
            try
            {
                trial = await model.CompareAsync(input, RecordingTitles.TextOnly, cancellation);
            }
            catch (Exception error) when (Program.IsItemFailure(error, cancellation))
            {
                Console.Error.WriteLine($"{source.SourceUuid}: {Program.Describe(error)}");
            }
        }

        var result = trial?.Results.Combined ?? RecordingExtractor.Parse(input);
        return row with
        {
            Status =
                trial != null ? "combined"
                : model == null ? "parser"
                : "parserOnly",
            Recording = AudioOnly(result.Recording),
            Parser = trial == null ? null : AudioOnly(trial.Results.Parser.Recording),
            Review = result
                .Review.Where(x =>
                    x.Track == null && x.Field is not ("venue" or "location" or "date" or "set")
                )
                .ToArray(),
            Model = trial?.Model,
            RequestKey = trial?.RequestKey,
        };
    }

    private static RecordingDetails AudioOnly(RecordingDetails details) =>
        details with
        {
            Evidence = details
                .Evidence.Where(e => e.Key is not ("venue" or "location"))
                .ToDictionary(),
        };
}
