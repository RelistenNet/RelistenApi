using System.Net;
using System.Text;
using Relisten.Import.Archive;
using Relisten.Normalization.Recordings;

namespace Relisten.RecordingMetadata;

internal sealed record Snapshot(
    RecordingInput Input,
    string MetadataJson,
    string[]? Collections,
    IReadOnlyList<string> Warnings,
    bool Incomplete = false,
    int ListedAttachments = 0,
    int ReadAttachments = 0,
    bool UsedNetwork = false
);

/// The cache is a snapshot, not a freshness policy. A caller can replay the same
/// bytes offline or start a new directory for a later archive.org revision.
internal sealed class ArchiveSnapshot(
    DiskCache? cache,
    HttpClient? http,
    bool metadataOnly = false,
    ArchiveRequestPacer? pacer = null
)
{
    public bool MetadataOnly => metadataOnly;
    private readonly ArchiveRequestPacer requests = pacer ?? new ArchiveRequestPacer();

    private const int MetadataLimit = 8 * 1024 * 1024;

    public static HttpClient CreateClient(int connections = 5)
    {
        var client = new HttpClient(
            new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = false,
                MaxConnectionsPerServer = connections,
                UseCookies = false,
            }
        );
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Relisten/1.0 (recording metadata)");
        if (Environment.GetEnvironmentVariable("RELISTEN_COLLECTOR_AGENT") is { Length: > 0 } agent)
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(agent);
        }
        return client;
    }

    public async Task<Snapshot> ReadAsync(string identifier, CancellationToken cancellation)
    {
        if (
            identifier.Length is 0 or > 255
            || identifier is "." or ".."
            || identifier.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))
        )
        {
            throw new ArgumentException("Expected a single archive.org identifier.");
        }

        var item = new ArchiveRequestPacer.Item(requests);
        var (recording, json) = await ReadResourceAsync(
            item,
            "metadata/" + identifier,
            MetadataLimit,
            bytes =>
            {
                var raw = Encoding.UTF8.GetString(bytes);
                return (new ArchiveRecording(identifier, raw), raw);
            },
            cancellation
        );
        var warnings = new List<string>();
        var texts = new Dictionary<string, string>();
        if (metadataOnly)
        {
            return new(
                recording.Read(texts),
                json,
                recording.Collections,
                warnings,
                UsedNetwork: item.UsedNetwork
            );
        }

        const int maxAttachments = 16;
        var directory =
            http == null || recording.Attachments.Count == 0
                ? null
                : ArchiveTextLocation.DirectoryFor(identifier, json);
        for (var index = 0; index < Math.Min(recording.Attachments.Count, maxAttachments); index++)
        {
            var attachment = recording.Attachments[index];
            try
            {
                var name = ArchiveResource.EncodeName(attachment.Name);
                var text = await ReadResourceAsync(
                    item,
                    "download/" + identifier + "/" + name,
                    ArchiveTextFile.MaxBytes,
                    attachment.Decode,
                    cancellation,
                    fileServer: ArchiveTextLocation.FileAt(directory, attachment, name)
                );
                texts.Add(attachment.Name, text);
            }
            catch (Exception ex)
                when (!cancellation.IsCancellationRequested
                    && ex
                        is HttpRequestException
                            or IOException
                            or InvalidDataException
                            or OperationCanceledException
                )
            {
                var reason = ex switch
                {
                    FileNotFoundException => "missing from the offline snapshot",
                    OperationCanceledException => "download timed out",
                    HttpRequestException httpError when httpError.StatusCode.HasValue =>
                        $"archive.org returned HTTP {(int)httpError.StatusCode}",
                    InvalidDataException => "unreadable file or failed integrity check",
                    _ => "download or local read failed",
                };
                warnings.Add($"Text attachment {index + 1} skipped ({reason}).");
            }
        }

        if (recording.Attachments.Count > maxAttachments)
        {
            warnings.Add(
                $"This recording has {recording.Attachments.Count} text attachments. The limit is {maxAttachments}."
            );
        }

        var incomplete = warnings.Count != 0;
        var input = recording.Read(texts);
        foreach (var document in input.Documents.Where(d => d.ExcludedReason != null))
        {
            warnings.Add($"Excluded {document.Name}. {document.ExcludedReason}");
        }

        return new(
            input,
            json,
            recording.Collections,
            warnings,
            incomplete,
            recording.Attachments.Count,
            texts.Count,
            item.UsedNetwork
        );
    }

    private async Task<T> ReadResourceAsync<T>(
        ArchiveRequestPacer.Item item,
        string resource,
        int limit,
        Func<byte[], T> decode,
        CancellationToken cancellation,
        Uri? fileServer = null
    )
    {
        var key = DiskCache.Key(resource);
        if (cache != null)
        {
            try
            {
                if (await cache.TryReadAsync("archive", key, limit, cancellation) is { } bytes)
                {
                    return decode(bytes);
                }
            }
            catch (Exception error)
                when (http != null && error is InvalidDataException or Newtonsoft.Json.JsonException
                )
            {
                // Re-fetch corrupt data once. A failed refresh leaves the rest
                // of the snapshot available, including the good attachments.
            }
        }

        if (http == null)
        {
            throw new FileNotFoundException($"No saved response for {resource}.");
        }

        var canonical = new Uri("https://archive.org/" + resource);
        byte[] data;
        T result;
        try
        {
            data = await ArchiveResource.DownloadAsync(
                http!,
                fileServer ?? canonical,
                limit,
                cancellation,
                item.BeforeDownloadAsync,
                requests.Observe
            );
            result = decode(data);
        }
        catch (Exception ex)
            when (fileServer != null && !cancellation.IsCancellationRequested && StaleServer(ex))
        {
            data = await ArchiveResource.DownloadAsync(
                http!,
                canonical,
                limit,
                cancellation,
                item.BeforeDownloadAsync,
                requests.Observe
            );
            result = decode(data);
        }

        if (cache != null)
        {
            await DiskCache.SaveAsync(cache.Entry("archive", key), data, cancellation);
        }

        return result;
    }

    // A cached server can go stale. A refusal or throttle is authoritative.
    private static bool StaleServer(Exception error) =>
        error
            is IOException
                or InvalidDataException
                or OperationCanceledException
                or HttpRequestException
                {
                    StatusCode: null
                        or HttpStatusCode.NotFound
                        or HttpStatusCode.Gone
                        or HttpStatusCode.BadGateway
                        or HttpStatusCode.GatewayTimeout
                };
}
