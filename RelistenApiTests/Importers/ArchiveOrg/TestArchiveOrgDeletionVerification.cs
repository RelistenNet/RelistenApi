using System.Net;
using FluentAssertions;
using Relisten.Import;
using Relisten.Vendor.ArchiveOrg.Metadata;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
public class TestArchiveOrgDeletionVerification
{
    [Test]
    public async Task SearchOutageSkipsAllCleanupWithoutThousandsOfMetadataChecks()
    {
        using var handler = new MetadataHandler();
        using var http = new HttpClient(handler);
        var candidates = Enumerable.Range(0, 5000).Select(i => $"recording-{i}").ToArray();

        var result = await ArchiveOrgImporter.VerifyDeletionCandidatesAsync(
            candidates,
            new HashSet<string> { candidates[0] },
            http,
            _ => { }
        );

        result.Guarded.Should().BeTrue();
        result.Identifiers.Should().BeEmpty();
        handler.Requests.Should().BeEmpty();
    }

    [Test]
    public async Task OnlyDeletedDarkAndConfirmedNoMp3ItemsReachTheDeletionList()
    {
        using var handler = new MetadataHandler(
            "{\"metadata\":{\"identifier\":\"present\"}}",
            "{\"errcode\":104}",
            "{}",
            "{\"is_dark\":true}"
        );
        using var http = new HttpClient(handler);
        var log = new List<string>();

        var result = await ArchiveOrgImporter.VerifyDeletionCandidatesAsync(
            ["present", "deleted", "unknown", "no-mp3", "dark"],
            new HashSet<string> { "no-mp3" },
            http,
            log.Add
        );

        result.Guarded.Should().BeFalse();
        result.Identifiers.Should().BeEquivalentTo("deleted", "no-mp3", "dark");
        handler.Requests.Should().HaveCount(4);
        log.Should().HaveCount(5);
        log.Should().Contain(message => message.Contains("unknown: Unknown"));
    }

    [TestCase("{\"is_dark\":false}")]
    [TestCase("{\"is_dark\":\"true\"}")]
    [TestCase("{\"is_dark\":true,\"metadata\":{\"identifier\":\"recording\"}}")]
    [TestCase("{\"is_dark\":true,\"metadata\":{\"identifier\":\"other\"}}")]
    public async Task DarkCleanupRequiresAnExplicitFlagWithoutConflictingMetadata(string metadata)
    {
        using var handler = new MetadataHandler(metadata);
        using var http = new HttpClient(handler);

        var result = await ArchiveOrgImporter.VerifyDeletionCandidatesAsync(
            ["recording"],
            new HashSet<string>(),
            http,
            _ => { }
        );

        result.Identifiers.Should().BeEmpty();
    }

    [TestCase(10, false)]
    [TestCase(11, false)]
    [TestCase(12, true)]
    public async Task OnlyVerifiedRemovalsCountTowardTheRunLimit(int candidateCount, bool guarded)
    {
        var candidates = Enumerable
            .Range(0, candidateCount)
            .Select(i => $"recording-{i}")
            .ToArray();
        // Keep one ambiguous item; the allowance never establishes deletion evidence.
        using var handler = new MetadataHandler([
            "{}",
            .. Enumerable.Repeat("{\"errcode\":104}", candidateCount - 2),
        ]);
        using var http = new HttpClient(handler);
        var result = await ArchiveOrgImporter.VerifyDeletionCandidatesAsync(
            candidates,
            new HashSet<string> { candidates[^1] },
            http,
            _ => { },
            deletionLimit: 10
        );

        result.Guarded.Should().Be(guarded);
        result.Identifiers.Should().BeEquivalentTo(guarded ? [] : candidates.Skip(1));
        handler.Requests.Should().HaveCount(candidateCount - 1);
    }

    [Test]
    public async Task ZeroLimitDoesNotAlertForLiveOrUncertainItemsMissingFromSearch()
    {
        using var handler = new MetadataHandler(
            """{"metadata":{"identifier":"other-collection"}}""",
            "{}"
        );
        using var http = new HttpClient(handler);

        var result = await ArchiveOrgImporter.VerifyDeletionCandidatesAsync(
            ["other-collection", "unknown"],
            new HashSet<string>(),
            http,
            _ => { },
            deletionLimit: 0
        );

        result.Guarded.Should().BeFalse();
        result.Identifiers.Should().BeEmpty();
        handler.Requests.Should().HaveCount(2);
    }

    [Test]
    public void MissingFilesCannotBecomeConfirmedNoMp3()
    {
        var act = () => ArchiveOrgImporter.HasNoVbrMp3Files(new RootObject());

        act.Should().Throw<InvalidDataException>().WithMessage("*files array*");
        ArchiveOrgImporter.HasNoVbrMp3Files(new RootObject { files = [] }).Should().BeTrue();
        ArchiveOrgImporter
            .HasNoVbrMp3Files(
                new RootObject
                {
                    files = [new Relisten.Vendor.ArchiveOrg.Metadata.File { format = "VBR MP3" }],
                }
            )
            .Should()
            .BeFalse();
    }

    private sealed class MetadataHandler(params string[] responses) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(responses[Requests.Count - 1]),
                }
            );
        }
    }
}
