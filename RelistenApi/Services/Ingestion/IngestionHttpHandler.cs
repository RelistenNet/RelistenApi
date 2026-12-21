using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Temporalio.Exceptions;

namespace Relisten.Ingestion;

// GETs may repeat on activity retry. Queue limits control concurrent item operations.
internal sealed class IngestionHttpHandler(
    CancellationToken activityCancellation,
    ILogger<IngestionHttpHandler>? log = null
) : DelegatingHandler
{
    // A batch of independent checks can handle an unavailable item locally.
    // Retrying the entire Temporal activity would repeat all the successful requests.
    internal static readonly HttpRequestOptionsKey<bool> HandleErrorsLocally = new(
        "HandleErrorsLocally"
    );

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        // Exclude query parameters: some provider URLs carry API credentials.
        var url = request.RequestUri!.GetLeftPart(UriPartial.Path);
        log?.LogInformation("Requesting {UpstreamUrl}", url);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            activityCancellation
        );
        var response = await base.SendAsync(request, linked.Token);
        log?.LogInformation(
            "Upstream returned HTTP {StatusCode} for {UpstreamUrl}",
            (int)response.StatusCode,
            url
        );
        request.Options.TryGetValue(HandleErrorsLocally, out var handledByCaller);
        var retryable =
            response.StatusCode == HttpStatusCode.TooManyRequests
            || (int)response.StatusCode >= 500;
        if (retryable && !handledByCaller)
        {
            var retry = response.Headers.RetryAfter;
            var delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow);
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new ApplicationFailureException(
                $"Upstream returned HTTP {status}.",
                nextRetryDelay: delay > TimeSpan.Zero ? delay : null
            );
        }
        // Buffer while the activity cancellation token is still in scope.
        try
        {
            await response.Content.LoadIntoBufferAsync(64 * 1024 * 1024, linked.Token);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}
