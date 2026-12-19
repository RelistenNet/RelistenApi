using System.ClientModel;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Relisten.Normalization.Artists;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;

namespace Relisten.RecordingMetadata;

internal static class Program
{
    private const string Help = """
        RecordingMetadata extract ARCHIVE_ID [--method parser|luna|combined] [--include-input]
        RecordingMetadata compare MANIFEST.jsonl --out DIRECTORY --cache DIRECTORY [--pair] [--precompress]

        RecordingMetadata backfill IDENTIFIERS.txt|- --cache DIRECTORY --budget-usd AMOUNT [--workers COUNT]
        RecordingMetadata collect IDENTIFIERS.txt --cache DIRECTORY [--offline | --items-per-second 1..20] > collected.jsonl
        RecordingMetadata preview CATALOG.jsonl --artists SONGS.jsonl --cache DIRECTORY
            --out PREVIEW.jsonl.gz [--offline] [--method parser|combined]
        RecordingMetadata verify PREVIEW.jsonl.gz|DIRECTORY --artists SONGS.jsonl --against CATALOG.jsonl
        RecordingMetadata phishin SOURCES.jsonl [--method combined --cache DIRECTORY (--offline | --budget-usd AMOUNT)] > results.jsonl
        RecordingMetadata import-replies archive.org|phish.in CACHE MANIFEST.jsonl... (writes to DATABASE_URL)
        RecordingMetadata export-artists > SONGS.jsonl    (requires DATABASE_URL)

        Extract and compare accept --cache DIRECTORY, --offline and --artists SONGS.jsonl.
        Add --metadata-only to exclude attached files. Use --pair to compare both
        inputs in one review. Use an empty output directory for each comparison.
        --precompress requires a host that serves .json.gz at the original .json URLs.
        A preview directory contains the .jsonl.gz parts for a single catalog.
        Each input uses one model request, plus one for a
        hidden-title trial when requested (up to four per paired recording).
        Extraction defaults to the local parser. A live model run uses OPENAI_API_KEY
        and optionally OPENAI_MODEL. Offline replay never makes network requests.
        Live Luna commands with --cache accept --budget-usd AMOUNT. The cap is
        cumulative across commands using that directory. Backfill requires it.
        """;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions Pretty = new(Json) { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        if (args is ["--help"] or ["-h"] or [])
        {
            Console.WriteLine(Help);
            return args.Length == 0 ? 2 : 0;
        }

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };

        try
        {
            return await RunAsync(args, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(Describe(error));
            return 1;
        }
    }

    private static async Task<int> RunAsync(string[] args, CancellationToken cancellation)
    {
        if (args is ["import-replies", var provider, var directory, .. var manifests])
        {
            await ImportReplies.RunAsync(provider, directory, manifests, cancellation);
            return 0;
        }
        if (args is ["export-artists"])
        {
            await ArtistVocabulary.ExportAsync(cancellation);
            return 0;
        }

        if (
            args.Length < 2
            || args[0]
                is not (
                    "extract"
                    or "compare"
                    or "preview"
                    or "verify"
                    or "collect"
                    or "backfill"
                    or "phishin"
                )
            || args[1].StartsWith('-') && !(args[0] == "backfill" && args[1] == "-")
        )
        {
            throw new ArgumentException(Help);
        }

        var options = Options(args[2..]);
        options.Remove("--artists", out var artists);
        var vocabularies = artists == null ? [] : Load<SongVocabulary>(artists).ToArray();
        if (args[0] == "verify")
        {
            if (
                artists == null
                || !options.Remove("--against", out var catalog)
                || options.Count != 0
            )
            {
                throw new ArgumentException(Help);
            }

            return new PreviewCheck().Verify(args[1], catalog, vocabularies, cancellation) ? 0 : 1;
        }

        var offline = options.Remove("--offline");
        options.Remove("--cache", out var root);
        using var cache = root == null ? null : new DiskCache(root);
        if (offline && cache == null)
        {
            throw new ArgumentException("Offline replay requires --cache DIRECTORY.");
        }

        using var budget = OpenBudget(options, cache, offline || args[0] == "collect");
        if (args[0] == "phishin")
        {
            var notesMethod = options.Remove("--method", out var requestedMethod)
                ? requestedMethod
                : "parser";
            if (
                artists != null
                || options.Count != 0
                || notesMethod is not ("parser" or "combined")
                || (
                    notesMethod == "combined"
                        ? cache == null || (!offline && budget == null)
                        : cache != null
                )
            )
            {
                throw new ArgumentException(Help);
            }
            var notesModel =
                notesMethod == "combined"
                    ? SnapshotModel.Create(cache, offline, budget, cancellation)
                    : null;
            return await PhishinPreview.RunAsync(args[1], notesModel, budget, cancellation);
        }

        if (args[0] == "backfill")
        {
            var workers = options.Remove("--workers", out var workerCount) ? workerCount : "12";
            if (
                artists != null
                || cache == null
                || budget == null
                || !int.TryParse(workers, out var concurrency)
                || concurrency is < 1 or > 160
                || options.Count != 0
            )
            {
                throw new ArgumentException(Help);
            }

            var backfill = new RecordingBackfill(cache, concurrency, budget);
            return await backfill.RunAsync(args[1], cancellation) ? 0 : 1;
        }

        if (args[0] == "collect")
        {
            var rate =
                !offline && options.Remove("--items-per-second", out var requested)
                    ? requested
                    : "5";
            if (
                artists != null
                || cache == null
                || options.Count != 0
                || !int.TryParse(rate, out var itemsPerSecond)
                || itemsPerSecond is < 1 or > 20
            )
            {
                throw new ArgumentException(Help);
            }

            return await ArchiveCollection.CollectAsync(
                args[1],
                cache,
                offline,
                itemsPerSecond,
                cancellation
            )
                ? 0
                : 1;
        }

        using var http = offline ? null : ArchiveSnapshot.CreateClient();
        if (args[0] == "preview")
        {
            var method = options.Remove("--method", out var value) ? value : "parser";
            if (
                artists == null
                || cache == null
                || !options.Remove("--out", out var file)
                || method is not ("parser" or "combined")
                || options.Count != 0
            )
            {
                throw new ArgumentException(Help);
            }

            var model =
                method == "parser"
                    ? null
                    : SnapshotModel.Create(cache, offline, budget, cancellation);
            var preview = new CatalogPreview(new ArchiveSnapshot(cache, http), model);
            return await preview.WriteAsync(args[1], vocabularies, file, cancellation) ? 0 : 1;
        }

        var metadataOnly = options.Remove("--metadata-only");
        var source = new ArchiveSnapshot(cache, http, metadataOnly);
        if (args[0] == "extract")
        {
            var includeInput = options.Remove("--include-input");
            var method = options.Remove("--method", out var value) ? value : "parser";
            if (options.Count != 0 || method is not ("parser" or "luna" or "combined"))
            {
                throw new ArgumentException(Help);
            }

            var model =
                method == "parser"
                    ? null
                    : SnapshotModel.Create(cache, offline, budget, cancellation);
            var snapshot = await source.ReadAsync(args[1], cancellation);
            await ExtractAsync(snapshot, vocabularies, method, model, includeInput, cancellation);
            return 0;
        }

        var paired = options.Remove("--pair");
        var precompress = options.Remove("--precompress");
        if (
            !options.Remove("--out", out var output)
            || cache == null
            || options.Count != 0
            || paired && metadataOnly
        )
        {
            throw new ArgumentException(Help);
        }

        CheckDestination(cache.Root, output);
        var reader = SnapshotModel.Create(cache, offline, budget, cancellation);
        var cases = Load<ReviewCase>(args[1]).ToArray();
        var baseline = paired
            ? new ReviewBatch(
                new ArchiveSnapshot(cache, http, metadataOnly: true),
                reader,
                Path.Combine(output, "metadata"),
                precompress
            )
            : null;
        var review = new ReviewBatch(source, reader, output, precompress, baseline);

        // The catalog refers to data by identifier. Two builds in the same
        // directory would let a reader see files from different runs.
        using var reservation = ReserveOutput(output);
        return await review.RunAsync(cases, vocabularies, cancellation) ? 0 : 1;
    }

    private static LunaBudget? OpenBudget(
        Dictionary<string, string> options,
        DiskCache? cache,
        bool noModelRequests
    )
    {
        if (!options.Remove("--budget-usd", out var maximum))
        {
            return null;
        }

        if (
            cache == null
            || noModelRequests
            || !decimal.TryParse(
                maximum,
                System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture,
                out var ceiling
            )
            || ceiling <= 0
        )
        {
            throw new ArgumentException(
                "Use a positive --budget-usd with --cache on a live Luna command."
            );
        }

        Directory.CreateDirectory(cache.Root);
        return new LunaBudget(cache.Root, ceiling);
    }

    private static async Task ExtractAsync(
        Snapshot snapshot,
        SongVocabulary[] vocabularies,
        string method,
        SnapshotModel? model,
        bool includeInput,
        CancellationToken cancellation
    )
    {
        foreach (var warning in snapshot.Warnings)
        {
            Console.Error.WriteLine(warning);
        }

        var input = snapshot.Input;
        var artist = ArtistLabel.NormalizeDisplay(input.Artist ?? ArtistLabel.Missing);
        var matches = vocabularies
            .Where(v =>
                artist != ArtistLabel.Missing && ArtistLabel.NormalizeDisplay(v.Name) == artist
            )
            .ToArray();
        var titles = matches.Length == 1 ? matches[0].Index() : RecordingTitles.TextOnly;
        var result =
            model == null
                ? RecordingExtractor.Parse(input, titles)
                : Choose(
                    (await model.CompareAsync(snapshot, titles, cancellation)).Results,
                    method
                );

        object document = includeInput
            ? new
            {
                input.Identifier,
                archive = ReviewSource.Read(snapshot),
                input.Documents,
                snapshot.Warnings,
                result,
            }
            : result;
        Console.WriteLine(JsonSerializer.Serialize(document, Pretty));
    }

    private static void CheckDestination(string cache, string output)
    {
        static string DirectoryPrefix(string path)
        {
            var full = Path.GetFullPath(path);
            return Path.EndsInDirectorySeparator(full) ? full : full + Path.DirectorySeparatorChar;
        }

        if (
            DirectoryPrefix(cache)
                .StartsWith(DirectoryPrefix(output), StringComparison.OrdinalIgnoreCase)
        )
        {
            throw new ArgumentException(
                "Keep the private response cache outside the review directory."
            );
        }
    }

    private static FileStream ReserveOutput(string output)
    {
        Directory.CreateDirectory(output);
        var marker = Path.Combine(output, ".building");
        var reservation = new FileStream(
            marker,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            1,
            FileOptions.DeleteOnClose
        );
        if (Directory.EnumerateFileSystemEntries(output).Any(path => path != marker))
        {
            reservation.Dispose();
            throw new ArgumentException(
                "Use a new or empty --out directory. Keep the same --cache for replay."
            );
        }

        return reservation;
    }

    private static RecordingResult Choose(RecordingComparison comparison, string method) =>
        method == "luna" ? comparison.Model : comparison.Combined;

    private static Dictionary<string, string> Options(string[] tokens)
    {
        var options = new Dictionary<string, string>();
        for (var i = 0; i < tokens.Length; i++)
        {
            var key = tokens[i];
            var value = key switch
            {
                "--offline"
                or "--metadata-only"
                or "--pair"
                or "--include-input"
                or "--precompress" => "",
                "--cache"
                or "--budget-usd"
                or "--workers"
                or "--items-per-second"
                or "--against"
                or "--artists"
                or "--out"
                or "--method"
                    when i + 1 < tokens.Length
                        && !string.IsNullOrWhiteSpace(tokens[i + 1])
                        && !tokens[i + 1].StartsWith("--", StringComparison.Ordinal) => tokens[++i],
                _ => throw new ArgumentException(Help),
            };
            if (!options.TryAdd(key, value))
            {
                throw new ArgumentException($"Duplicate option {key}.");
            }
        }

        return options;
    }

    internal static IEnumerable<T> Load<T>(string path)
    {
        using var file = File.OpenRead(path);
        using var zip = path.EndsWith(".gz", StringComparison.Ordinal)
            ? new GZipStream(file, CompressionMode.Decompress)
            : null;
        using var reader = new StreamReader((Stream?)zip ?? file, Encoding.UTF8);
        var number = 0;
        while (reader.ReadLine() is { } line)
        {
            number++;
            T? item;
            try
            {
                item = JsonSerializer.Deserialize<T>(line, Json);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Invalid JSON in {path} at line {number}.", ex);
            }

            yield return item
                ?? throw new InvalidDataException($"Missing entry in {path} at line {number}.");
        }
    }

    // Skip individual recordings with missing or malformed inputs. A provider
    // rejection, exhausted budget or local write failure must stop the batch.
    internal static bool IsItemFailure(Exception error, CancellationToken cancellation) =>
        !cancellation.IsCancellationRequested
        && error
            is FileNotFoundException
                or ArgumentException
                or JsonException
                or Newtonsoft.Json.JsonException
                or InvalidDataException
                or OperationCanceledException
                or HttpRequestException;

    internal static string Describe(Exception error) =>
        error switch
        {
            ArgumentException
            or InvalidDataException
            or FileNotFoundException
            or BudgetReachedException => error.Message,
            ClientResultException { Status: > 0 } model => $"Model returned HTTP {model.Status}.",
            ClientResultException => "Model request failed.",
            HttpRequestException { StatusCode: { } code } => $"HTTP request failed ({(int)code}).",
            HttpRequestException => "HTTP request failed.",
            OperationCanceledException => "Request timed out.",
            JsonException or Newtonsoft.Json.JsonException =>
                "Invalid JSON in the recording or model response.",
            _ => $"Recording analysis failed ({error.GetType().Name}).",
        };
}
