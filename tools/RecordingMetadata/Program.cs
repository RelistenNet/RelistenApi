using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;

namespace Relisten.RecordingMetadata;

internal static class Program
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<int> Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        if (args is ["import-cache", var path])
        {
            await ImportCache.RunAsync(path, stop.Token);
            return 0;
        }
        if (args is ["import-replies", var provider, var directory, .. var manifests])
        {
            await ImportReplies.RunAsync(provider, directory, manifests, stop.Token);
            return 0;
        }
        if (args is not ["extract", var identifier, .. var flags])
        {
            Console.Error.WriteLine(
                "Expected import-cache FILE.gz, import-replies PROVIDER CACHE MANIFEST... or extract IDENTIFIER [--method parser|combined] [--include-input]"
            );
            return 2;
        }

        var options = flags.Where(f => f != "--include-input").ToArray();
        var combined = options switch
        {
            [] or ["--method", "parser"] => false,
            ["--method", "combined"] => true,
            _ => throw new ArgumentException("Expected --method parser or combined."),
        };
        using var client = ArchiveSnapshot.CreateClient();
        var snapshot = await new ArchiveSnapshot(null, client).ReadAsync(identifier, stop.Token);
        foreach (var warning in snapshot.Warnings)
        {
            Console.Error.WriteLine(warning);
        }
        var result = combined
            ? (await CompareAsync(snapshot, Model(), stop.Token)).Combined
            : RecordingExtractor.Parse(snapshot.Input);
        object output = flags.Contains("--include-input")
            ? new
            {
                identifier,
                metadata = JsonSerializer.Deserialize<JsonElement>(snapshot.MetadataJson),
                snapshot.Input.Documents,
                result,
            }
            : result;
        Console.WriteLine(
            JsonSerializer.Serialize(
                output,
                new JsonSerializerOptions(Json) { WriteIndented = true }
            )
        );
        return 0;
    }

    internal static Task<RecordingComparison> CompareAsync(
        Snapshot snapshot,
        ICatalogueModel model,
        CancellationToken token
    )
    {
        if (snapshot.Incomplete)
        {
            throw new InvalidDataException("Incomplete snapshot. No model request was sent.");
        }
        return RecordingExtractor.CompareAsync(snapshot.Input, model, cancellation: token);
    }

    private static ICatalogueModel Model()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["OpenAI:ApiKey"] = Environment.GetEnvironmentVariable("OPENAI_API_KEY"),
                    ["OpenAI:Model"] = Environment.GetEnvironmentVariable("OPENAI_MODEL"),
                }
            )
            .Build();
        return OpenAiCatalogueModel.SingleAttempt(config, 32768, defaultModel: "gpt-6-luna");
    }
}
