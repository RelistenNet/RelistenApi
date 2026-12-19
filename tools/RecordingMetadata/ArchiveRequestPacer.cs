using System.Net;

namespace Relisten.RecordingMetadata;

/// Pace the first download per item independently of transfer latency. All requests,
/// including redirects and attachments, share one archive.org cooldown.
internal sealed class ArchiveRequestPacer(int? maximum = null, TimeProvider? provider = null)
{
    private readonly TimeProvider clock = provider ?? TimeProvider.System;
    private readonly SemaphoreSlim admission = new(1);
    private readonly Lock sync = new();
    private DateTimeOffset resumeAt;
    private DateTimeOffset nextItem;
    private DateTimeOffset increaseAt = (provider ?? TimeProvider.System)
        .GetUtcNow()
        .AddSeconds(30);
    private int rate = Math.Min(maximum ?? 0, 6);
    private int pauses;
    private readonly Queue<DateTimeOffset> serverErrors = new();

    // One snapshot reads its resources in sequence. A retry can already
    // have the metadata and need only the last attachment.
    internal sealed class Item(ArchiveRequestPacer pacer)
    {
        public bool UsedNetwork { get; private set; }

        public async Task BeforeDownloadAsync(CancellationToken cancellation)
        {
            await pacer.WaitForProviderAsync(cancellation, firstDownload: !UsedNetwork);
            UsedNetwork = true;
        }
    }

    public string Status
    {
        get
        {
            lock (sync)
            {
                return $"Target {rate}/s, {pauses} pauses.";
            }
        }
    }

    public void Observe(HttpResponseMessage response)
    {
        var status = response.StatusCode;
        if (status != HttpStatusCode.TooManyRequests && (int)status < 500)
        {
            return;
        }

        lock (sync)
        {
            var now = clock.GetUtcNow();
            var retry = response.Headers.RetryAfter;
            // A single server can have a bad copy. A burst across items can
            // signal overload even when the provider sends no Retry-After.
            var throttle =
                retry != null
                || status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;
            if (!throttle)
            {
                if (maximum == null || now < resumeAt || !ErrorBurst(now))
                {
                    return;
                }
            }

            if (now >= resumeAt)
            {
                // Treat several in-flight responses as a single backoff.
                rate = Math.Max(1, rate / 2);
                pauses++;
                resumeAt = now.AddSeconds(1);
                serverErrors.Clear();
            }

            var until = retry?.Date ?? now + (retry?.Delta ?? TimeSpan.FromSeconds(10));
            if (until > resumeAt)
            {
                resumeAt = until;
            }
            increaseAt = resumeAt.AddMinutes(1);
        }
    }

    private bool ErrorBurst(DateTimeOffset now)
    {
        while (serverErrors.TryPeek(out var first) && now - first > TimeSpan.FromSeconds(10))
        {
            serverErrors.Dequeue();
        }

        serverErrors.Enqueue(now);
        return serverErrors.Count >= 5;
    }

    public async Task WaitForProviderAsync(
        CancellationToken cancellation,
        bool firstDownload = false
    )
    {
        // Normally follow-up requests can proceed immediately. During a
        // cooldown they join the same queue as new items. This staggers
        // retries instead of waking every blocked transfer at once.
        lock (sync)
        {
            if ((!firstDownload || maximum == null) && clock.GetUtcNow() >= resumeAt)
            {
                return;
            }
        }

        await admission.WaitAsync(cancellation);
        try
        {
            // One waiter owns the timer. Never bank unused starts while idle.
            while (true)
            {
                TimeSpan delay;
                lock (sync)
                {
                    var now = clock.GetUtcNow();
                    delay = (resumeAt > nextItem ? resumeAt : nextItem) - now;
                    if (delay <= TimeSpan.Zero)
                    {
                        if (maximum.HasValue && now >= increaseAt)
                        {
                            rate = Math.Min(maximum.Value, rate + 3);
                            increaseAt = now.AddSeconds(30);
                        }

                        nextItem = now.AddSeconds(1.0 / Math.Max(rate, 1));
                        return;
                    }
                }

                await Task.Delay(delay, clock, cancellation);
            }
        }
        finally
        {
            admission.Release();
        }
    }
}
