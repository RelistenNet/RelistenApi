using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using FluentAssertions;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;

namespace Relisten.RecordingMetadata.Tests;

[TestFixture]
public class TestArchiveSnapshot
{
    private sealed class UnexpectedModel : ICatalogueModel
    {
        public string ModelId => "test";
        public int Calls { get; private set; }

        public Task<ModelReply> CompleteAsync(
            string instructions,
            string data,
            string schemaName,
            string schemaJson,
            CancellationToken cancellationToken
        )
        {
            Calls++;
            throw new AssertionException("Incomplete attachments should block paid requests.");
        }
    }

    private const string Direct = "https://dn123456.ca.archive.org/0/items/example/Set%201%23.txt";
    private const string Canonical = "https://archive.org/download/example/Set%201%23.txt";
    private const string Notes = "01 Sugaree\n02 Althea";

    [TestCase(false)]
    [TestCase(true)]
    public async Task DirectDownloadAndStaleServerFallbackShareOneVerifiedSnapshot(bool stale)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var cache = new DiskCache(folder.FullName);
            var handler = new Server(Metadata(), () => Text(stale ? "Old notes" : Notes));
            using var client = new HttpClient(handler);
            var live = await new ArchiveSnapshot(cache, client).ReadAsync("example", default);
            live.Incomplete.Should().BeFalse();
            handler.Downloads.Should().Equal(stale ? [Direct, Canonical] : [Direct]);

            var saved = await new ArchiveSnapshot(cache, null).ReadAsync("example", default);
            saved.Input.Documents.Single().Text.Should().Be(Notes);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [TestCase("dn123456.ca.archive.org.other.org", "example", "")]
    [TestCase("dn123456.ca.archive.org", "other", "")]
    [TestCase("dn123456.ca.archive.org", "example", ",\"access-restricted-item\":\"true\"")]
    public async Task OnlyPublicAttachmentsAtTheCorrectDirectoryCanSkipTheLookup(
        string server,
        string item,
        string flags
    )
    {
        var handler = new Server(Metadata(server, item, flags), () => Text(Notes));
        using var client = new HttpClient(handler);
        var recording = await new ArchiveSnapshot(null, client).ReadAsync("example", default);
        recording.Incomplete.Should().BeFalse();
        handler.Downloads.Should().Equal(Canonical);
    }

    [TestCase(HttpStatusCode.PartialContent, Notes)]
    [TestCase(HttpStatusCode.OK, "01 Sugaree")]
    [TestCase(HttpStatusCode.NoContent, "")]
    public async Task AResponseWithoutAChecksumStillNeedsTheWholeSheet(
        HttpStatusCode status,
        string body
    )
    {
        var metadata = $$$"""
            {"metadata":{"identifier":"example"},"files":[
                {"name":"01.mp3","format":"VBR MP3","length":"240"},
                {"name":"notes.txt","source":"original","size":"{{{Encoding.UTF8.GetByteCount(
                Notes
            )}}}"}
            ]}
            """;
        var handler = new Server(
            metadata,
            () => new HttpResponseMessage(status) { Content = new StringContent(body) }
        );
        using var client = new HttpClient(handler);
        var snapshot = await new ArchiveSnapshot(null, client).ReadAsync("example", default);

        snapshot.Incomplete.Should().BeTrue();
        snapshot.ReadAttachments.Should().Be(0);
    }

    [Test]
    public async Task AnUnavailableSheetCannotTriggerAPaidComparison()
    {
        var handler = new Server(
            Metadata(),
            () => new HttpResponseMessage(HttpStatusCode.Forbidden)
        );
        using var client = new HttpClient(handler);
        var snapshot = await new ArchiveSnapshot(null, client).ReadAsync("example", default);
        var live = new UnexpectedModel();
        var model = new SnapshotModel(null, live.ModelId, live);

        var compare = () => model.CompareAsync(snapshot, RecordingTitles.TextOnly, default);

        await compare
            .Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("*Incomplete snapshot*");
        live.Calls.Should().Be(0);
    }

    [TestCase(HttpStatusCode.Forbidden)]
    [TestCase(HttpStatusCode.TooManyRequests)]
    [TestCase(HttpStatusCode.ServiceUnavailable)]
    public async Task ARefusalNeverRetriesThroughAnotherServer(HttpStatusCode status)
    {
        var handler = new Server(Metadata(), () => new HttpResponseMessage(status));
        using var client = new HttpClient(handler);
        var reader = new ArchiveSnapshot(null, client);
        var result = await reader.ReadAsync("example", default);
        result.Incomplete.Should().BeTrue();
        handler.Downloads.Should().Equal(Direct);
        if (status == HttpStatusCode.Forbidden)
        {
            return;
        }

        using var cancel = new CancellationTokenSource();
        var next = reader.ReadAsync("another", cancel.Token);
        next.IsCompleted.Should().BeFalse();
        cancel.Cancel();
        Assert.CatchAsync<OperationCanceledException>(async () => await next);
    }

    [Test]
    public async Task ATextRetryConsumesOneStartEvenWhenTheMetadataIsCached()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var clock = new Clock();
            var pacer = new ArchiveRequestPacer(1, clock);
            using var cache = new DiskCache(folder.FullName);
            var server = new Server(Metadata(), () => Text(Notes));
            using var client = new HttpClient(server);
            var header = new ArchiveSnapshot(cache, client, metadataOnly: true, pacer: pacer);
            var complete = new ArchiveSnapshot(cache, client, pacer: pacer);
            await header.ReadAsync("example", default);

            var retry = complete.ReadAsync("example", default);
            await clock.ReleaseNextDelay(retry);
            (await retry).Input.Documents.Single().Text.Should().Be(Notes);
            clock.Now.Should().Be(DateTimeOffset.UnixEpoch.AddSeconds(1));

            var replay = await complete
                .ReadAsync("example", default)
                .WaitAsync(TimeSpan.FromSeconds(5));
            replay.UsedNetwork.Should().BeFalse();
            server.Downloads.Should().Equal(Direct);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Test]
    public async Task DelayedAttachmentsDoNotAllRestartWhenTheCooldownEnds()
    {
        var clock = new Clock();
        var pacer = new ArchiveRequestPacer(4, clock);
        using var limit = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        pacer.Observe(limit);
        var first = pacer.WaitForProviderAsync(default);
        var second = pacer.WaitForProviderAsync(default);

        await clock.ReleaseNextDelay(first);
        await first;
        var resumed = clock.Now;
        await clock.ReleaseNextDelay(second);
        await second;
        clock.Now.Should().BeAfter(resumed);
    }

    [Test]
    public async Task AServerErrorBurstPausesAllHostsUntilTheLongestRetryAfterExpires()
    {
        var clock = new Clock();
        var pacer = new ArchiveRequestPacer(20, clock);
        using var error = new HttpResponseMessage(HttpStatusCode.BadGateway);
        pacer.Observe(error);
        pacer.WaitForProviderAsync(default).IsCompletedSuccessfully.Should().BeTrue();

        for (var i = 0; i < 4; i++)
        {
            pacer.Observe(error);
        }
        await ExpectPause();

        using var overload = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        overload.Headers.RetryAfter = new(TimeSpan.FromSeconds(60));
        pacer.Observe(overload);
        clock.Now = clock.Now.AddSeconds(15);
        await ExpectPause();
        clock.Now = clock.Now.AddSeconds(45);
        pacer.WaitForProviderAsync(default).IsCompletedSuccessfully.Should().BeTrue();

        async Task ExpectPause()
        {
            using var cancel = new CancellationTokenSource();
            var waiting = pacer.WaitForProviderAsync(cancel.Token);
            waiting.IsCompleted.Should().BeFalse();
            cancel.Cancel();
            Func<Task> resume = () => waiting;
            await resume.Should().ThrowAsync<OperationCanceledException>();
        }
    }

    private sealed class Clock : TimeProvider
    {
        private readonly Channel<Action> timers = Channel.CreateUnbounded<Action>();
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var timer = base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
            var due = Now + dueTime;
            timers.Writer.TryWrite(() =>
            {
                Now = due;
                timer.Change(TimeSpan.Zero, period);
            });
            return timer;
        }

        public async Task ReleaseNextDelay(Task request)
        {
            var next = timers.Reader.ReadAsync().AsTask();
            var ready = await Task.WhenAny(request, next).WaitAsync(TimeSpan.FromSeconds(5));
            ready.Should().BeSameAs(next, "the download must wait for a slot");
            (await next)();
        }
    }

    private static string Metadata(
        string server = "dn123456.ca.archive.org",
        string item = "example",
        string flags = ""
    )
    {
        var md5 = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(Notes)));
        return $$$"""
            {
              "metadata":{"identifier":"example"{{{flags}}}},
              "alternate_locations":{"workable":[{"server":"{{{server}}}","dir":"/0/items/{{{item}}}"}]},
              "files":[{"name":"01.mp3","format":"VBR MP3","length":"240"},
                       {"name":"Set 1#.txt","source":"original","md5":"{{{md5}}}"}]
            }
            """;
    }

    private static HttpResponseMessage Text(string value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(value) };

    private sealed class Server(string metadata, Func<HttpResponseMessage> direct)
        : HttpMessageHandler
    {
        public List<string> Downloads { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellation
        )
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.StartsWith("/metadata/"))
            {
                return Task.FromResult(Text(metadata));
            }

            Downloads.Add(uri.AbsoluteUri);
            return Task.FromResult(uri.AbsoluteUri == Canonical ? Text(Notes) : direct());
        }
    }
}
