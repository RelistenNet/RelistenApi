using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Relisten.Import.Archive;

/// Only use with automatic redirects disabled. Check each hop before sending a request.
public static class ArchiveResource
{
    public static string EncodeName(string name)
    {
        var parts = name.Split('/');
        if (parts.Any(s => s is "" or "." or ".." || s.Contains('\\') || s.Any(char.IsControl)))
        {
            throw new InvalidDataException("Invalid attachment path.");
        }

        return string.Join('/', parts.Select(Uri.EscapeDataString));
    }

    public static async Task<byte[]> DownloadAsync(
        HttpClient http,
        Uri url,
        int limit,
        CancellationToken cancellation,
        Func<CancellationToken, Task>? before = null,
        Action<HttpResponseMessage>? observe = null
    )
    {
        for (var i = 0; i < 5; i++)
        {
            if (
                url.Scheme != Uri.UriSchemeHttps
                || !url.IsDefaultPort
                || url.UserInfo != ""
                || !(
                    url.IdnHost == "archive.org"
                    || url.IdnHost.EndsWith(".archive.org", StringComparison.Ordinal)
                )
            )
            {
                throw new InvalidDataException("Refused redirect outside archive.org.");
            }

            if (before != null)
            {
                await before(cancellation);
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            using var response = await http.GetAsync(
                url,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token
            );
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location != null)
            {
                url = new Uri(url, response.Headers.Location);
                continue;
            }

            observe?.Invoke(response);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new InvalidDataException("Expected a complete archive.org resource.");
            }

            if (response.Content.Headers.ContentType?.MediaType == "text/html")
            {
                throw new InvalidDataException("Received HTML instead of a recording resource.");
            }

            await response.Content.LoadIntoBufferAsync(limit, timeout.Token);
            return await response.Content.ReadAsByteArrayAsync(timeout.Token);
        }

        throw new InvalidDataException("Too many redirects from archive.org.");
    }
}
