using System.ClientModel;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Relisten.Import.Archive;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;

namespace Relisten.RecordingMetadata.Tests;

[TestFixture]
public class TestRecordingPreview
{
    private DirectoryInfo folder = null!;

    [SetUp]
    public void SetUp()
    {
        folder = Directory.CreateTempSubdirectory();
    }

    [TearDown]
    public void CleanUp()
    {
        folder.Delete(recursive: true);
    }

    [Test]
    public void AShowCanConfirmTheRecordingsOwnEvidenceWithoutSupplyingIt()
    {
        var item = new ArchiveRecording(
            "example",
            """
            {
              "metadata":{"identifier":"example","description":"Venue: New Hall<br>City: Toronto, Ontario<br>Recorded by Jamie"},
              "files":[{"name":"t01.mp3","format":"VBR MP3","length":"240"}]
            }
            """
        );
        var input = item.Read(new Dictionary<string, string>());
        var result = RecordingExtractor.Parse(input);
        var catalog = new RecordingContext(
            new("Unknown Venue", "Unknown Location"),
            new("Old Hall", "Toronto, ON"),
            new(
                "Main Hall",
                Aliases: ["Old Hall", "New Hall"],
                Locality: new("Toronto", "ON", "CA")
            ),
            []
        );

        var review = DetailReview.Compare(result, catalog);
        review.Additions.Should().Equal("taper");
        review.Confirmations.Should().BeEquivalentTo("venue", "location");
        review.Places["venue"].Show!.Alias.Should().Be("New Hall");

        var blank = RecordingExtractor.Parse(input with { Documents = [] });
        var noNotes = DetailReview.Compare(blank, catalog);
        noNotes.Confirmations.Should().BeEmpty();
        noNotes.Additions.Should().BeEmpty();

        var differentCity = catalog with { Show = new("Old Hall", "Ottawa, ON") };
        var conflict = DetailReview.Compare(result, differentCity);
        conflict.Check.Should().BeEquivalentTo("venue", "location");
        conflict.Confirmations.Should().BeEmpty();

        var existing = catalog with { Recording = new("Other Hall"), Populated = ["taper"] };
        var alreadyTagged = DetailReview.Compare(result, existing);
        alreadyTagged.Check.Should().Equal("venue");
        alreadyTagged.Additions.Should().BeEmpty();
    }

    [Test]
    public async Task RecheckRequiresTheSameSourceAndCompleteCoverage()
    {
        var tape = await CacheTape();
        var catalog = Export(tape);
        var package = Path.Combine(folder.FullName, "preview.jsonl.gz");
        bool Current() => new PreviewCheck().Verify(package, catalog, [], default);

        using var cache = new DiskCache(folder.FullName);
        var preview = new CatalogPreview(new ArchiveSnapshot(cache, null), null);
        await preview.WriteAsync(catalog, [], package, default);

        Current().Should().BeTrue();
        var row = Relisten
            .RecordingMetadata.Program.Load<PreviewShow>(package)
            .Single()
            .Sources.Single();
        row.TrackUuids.Should().Equal(tape.Tracks.Select(t => t.Uuid));
        row.Item!.Tracks[0].Title.Should().Be("Sugaree");

        // A curator changed a title without changing the audio.
        Export(
            tape with
            {
                Tracks = [tape.Tracks[0] with { Title = "Tuning > Sugaree" }, tape.Tracks[1]],
            }
        );
        Current().Should().BeFalse();

        // Every row in the package matches, but another show is absent.
        Export(tape, tape with { SourceUuid = Guid.NewGuid(), ShowId = 2 });
        Current().Should().BeFalse();
    }

    [TestCase(typeof(BudgetReachedException))]
    [TestCase(typeof(ClientResultException))]
    public async Task ARunWideFailureStopsThePreviewWithoutPublishingAPartialFile(Type failure)
    {
        var catalog = Export(await CacheTape());
        var package = Path.Combine(folder.FullName, "preview.jsonl.gz");
        using var cache = new DiskCache(folder.FullName);
        Exception reason =
            failure == typeof(BudgetReachedException)
                ? new BudgetReachedException()
                : new ClientResultException("Account disabled");
        var blocked = new TestModel(_ => throw reason);
        var preview = new CatalogPreview(
            new ArchiveSnapshot(cache, null),
            new SnapshotModel(cache, blocked.ModelId, blocked)
        );

        var run = () => preview.WriteAsync(catalog, [], package, default);
        var stopped = await run.Should().ThrowAsync<Exception>();
        stopped.Which.Should().BeOfType(failure);
        File.Exists(package).Should().BeFalse();
    }

    [Test]
    public async Task ARunningRequestCanBeReplayedAfterAnotherWorkerStopsIntake()
    {
        var tape = await CacheTape();
        using var cache = new DiskCache(folder.FullName);
        using var intake = new CancellationTokenSource();
        using var budget = new LunaBudget(folder.FullName, 0.04m);
        var input = await new ArchiveSnapshot(cache, null).ReadAsync(tape.Identifier, default);
        var provider = new TestModel(token =>
        {
            // A sibling exhausts the budget while this request is in flight.
            Action reserve = () => budget.Reserve("another request");
            reserve.Should().Throw<BudgetReachedException>();
            intake.Cancel();
            token.ThrowIfCancellationRequested();
            return new ModelReply("""{"titles":[],"sections":[],"facts":[]}""", 2000, 1000);
        });
        var model = new SnapshotModel(
            cache,
            provider.ModelId,
            new MeteredLuna(provider, budget, intake.Token)
        );

        await model.CompareAsync(input, RecordingTitles.TextOnly, intake.Token);
        var replay = await model.CompareAsync(input, RecordingTitles.TextOnly, default);

        replay.FromCache.Should().BeTrue();
        budget.Committed.Should().Be(0.00075m);
    }

    private sealed class TestModel(Func<CancellationToken, ModelReply> respond) : ICatalogueModel
    {
        public string ModelId => "gpt-6-luna";

        public Task<ModelReply> CompleteAsync(
            string instructions,
            string data,
            string schemaName,
            string schemaJson,
            CancellationToken cancellationToken
        ) => Task.FromResult(respond(cancellationToken));
    }

    private static SnapshotModel Model(DiskCache cache, string name = "gpt-6-luna") =>
        new(
            cache,
            name,
            new TestModel(_ => new ModelReply("""{"titles":[],"sections":[],"facts":[]}""", 10, 10))
        );

    [Test]
    public async Task AnOversizedItemKeepsTheParserResultAndNamesTheMissingModelPass()
    {
        var longNotes = string.Join('\n', Enumerable.Repeat(new string('a', 200), 540));
        var tape = await CacheTape(longNotes);
        var catalog = Export(tape, await CacheTape(identifier: "short"));
        var package = Path.Combine(folder.FullName, "preview.jsonl.gz");
        using var cache = new DiskCache(folder.FullName);
        var preview = new CatalogPreview(new ArchiveSnapshot(cache, null), Model(cache));

        var completed = await preview.WriteAsync(catalog, [], package, default);

        completed.Should().BeTrue();
        var rows = Relisten.RecordingMetadata.Program.Load<PreviewShow>(package).Single().Sources;
        var row = rows[0];
        row.Item!.Tracks.Select(track => track.Title).Should().Equal("Sugaree", "Bertha");
        row.Warnings.Should().ContainSingle().Which.Should().Contain("request limit");
        row.RequestKey.Should().BeNull();
        rows[1].RequestKey.Should().NotBeNull();

        // A partial parser fallback in a combined run is a valid, incomplete package.
        new PreviewCheck()
            .Verify(package, catalog, [], default)
            .Should()
            .BeFalse();
    }

    [Test]
    public async Task SplitShowRequiresPeerComparisonEvenWhenBothItemsAreCurrent()
    {
        var first = await CacheTape();
        var second = await CacheTape(identifier: "second");
        using var cache = new DiskCache(folder.FullName);
        var preview = new CatalogPreview(new ArchiveSnapshot(cache, null), null);
        var parts = folder.CreateSubdirectory("parts").FullName;
        foreach (var tape in new[] { first, second })
        {
            var part = Path.Combine(parts, tape.Identifier + ".jsonl.gz");
            await preview.WriteAsync(Export(tape), [], part, default);
        }

        using var report = new StringWriter();
        var complete = new PreviewCheck(report).Verify(parts, Export(first, second), [], default);

        complete.Should().BeFalse();
        var rows = report
            .ToString()
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        rows.Should().HaveCount(2);
        foreach (var row in rows)
        {
            var item = JsonSerializer.Deserialize<JsonElement>(row);
            item.GetProperty("status").GetString().Should().Be("current");
            item.GetProperty("otherRecordings").GetString().Should().Be("recheck");
        }
    }

    [TestCase(null)]
    [TestCase("another-model")]
    public async Task PartsFromDifferentMethodsOrModelsCannotFormOnePreview(string? otherModel)
    {
        var first = await CacheTape();
        var second = first with { SourceUuid = Guid.NewGuid(), ShowId = 2 };
        using var cache = new DiskCache(folder.FullName);
        var archive = new ArchiveSnapshot(cache, null);
        var parts = folder.CreateSubdirectory("parts").FullName;
        var combined = new CatalogPreview(archive, Model(cache));
        var other = new CatalogPreview(
            archive,
            otherModel == null ? null : Model(cache, otherModel)
        );
        await combined.WriteAsync(
            Export(first),
            [],
            Path.Combine(parts, "first.jsonl.gz"),
            default
        );
        await other.WriteAsync(Export(second), [], Path.Combine(parts, "second.jsonl.gz"), default);

        var catalog = Export(first, second);
        Action verify = () => new PreviewCheck().Verify(parts, catalog, [], default);
        verify.Should().Throw<InvalidDataException>();
    }

    [Test]
    public async Task SharedAndCatalogSpecificPartsHaveToCoverTheTargetExactlyOnce()
    {
        var tape = await CacheTape();
        var other = tape with { SourceUuid = Guid.NewGuid(), ShowId = 2 };
        using var cache = new DiskCache(folder.FullName);
        var preview = new CatalogPreview(new ArchiveSnapshot(cache, null), null);
        var parts = folder.CreateSubdirectory("parts").FullName;
        var common = Path.Combine(parts, "common.jsonl.gz");
        await preview.WriteAsync(Export(tape), [], common, default);
        await preview.WriteAsync(
            Export(other),
            [],
            Path.Combine(parts, "only-local.jsonl.gz"),
            default
        );
        var catalog = Export(tape, other);

        new PreviewCheck().Verify(parts, catalog, [], default).Should().BeTrue();

        File.Copy(common, Path.Combine(parts, "duplicate.jsonl.gz"));
        Action verify = () => new PreviewCheck().Verify(parts, catalog, [], default);
        verify.Should().Throw<InvalidDataException>();
    }

    [Test]
    public async Task ReviewKeepsStoredFilenamesAndSetStartsSeparateFromTheProposals()
    {
        var source = await CacheTape();
        var encore = Guid.NewGuid();
        source.Tracks[1] = source.Tracks[1] with { SetUuid = encore, Position = 1 };
        var context = new RecordingContext(
            new(null),
            new(null),
            null,
            SetNames: new() { [source.Tracks[0].SetUuid] = "Set", [encore] = "Encore" },
            Playback: source
        );
        var item = new ReviewCase(source.Identifier, 1, 1, Catalog: context);
        using var cache = new DiskCache(folder.FullName);
        var output = Path.Combine(folder.FullName, "review");
        var review = new ReviewBatch(new ArchiveSnapshot(cache, null), Model(cache), output, false);

        await review.RunAsync([item], [], default);

        var path = Directory.GetFiles(Path.Combine(output, "data"), "*.json").Single();
        var json = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var playback = json["catalog"]!["playback"]!;
        ((string?)playback["titles"]![1]).Should().Be("t02.mp3");
        ((int?)playback["sets"]![1]!["startTrack"]).Should().Be(2);
        ((string?)playback["sets"]![1]!["label"]).Should().Be("Encore");
        ((string?)json["results"]!["combined"]!["tracks"]![1]!["title"]).Should().Be("Bertha");
        playback.ToJsonString().Should().NotContain(source.SourceUuid.ToString());
    }

    [Test]
    public async Task OnlyUsableRecordingsCanShareTitlesInBothTrials(
        [Values] bool paired,
        [Values] bool excludedSheet
    )
    {
        var target = await ReviewTape("aud", null, null);
        var good = await ReviewTape("matrix", "Jack Straw", null);
        var blocked = await ReviewTape("sbd", null, "Peggy-O", excludedSheet);
        if (!excludedSheet)
        {
            // The catalog no longer has the files in this Archive transfer.
            var missing = new CatalogSource(
                Guid.NewGuid(),
                blocked.Identifier,
                1,
                1,
                "current",
                []
            );
            blocked = blocked with
            {
                Catalog = new RecordingContext(new(null), new(null), null, Playback: missing),
            };
        }

        using var cache = new DiskCache(folder.FullName);
        var model = Model(cache);
        var output = Path.Combine(folder.FullName, "review");
        var metadata = Path.Combine(output, "metadata");
        var baseline = paired
            ? new ReviewBatch(
                new ArchiveSnapshot(cache, null, metadataOnly: true),
                model,
                metadata,
                false
            )
            : null;
        var review = new ReviewBatch(
            new ArchiveSnapshot(cache, null),
            model,
            output,
            false,
            baseline
        );

        var complete = await review.RunAsync([blocked, target, good], [], default);

        complete.Should().BeTrue();
        foreach (var root in paired ? new[] { output, metadata } : new[] { output })
        {
            var index = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "catalog.json")))!;
            var recordings = index["recordings"]!.AsArray();
            JsonNode Read(ReviewCase tape)
            {
                var row = recordings.Single(r => (string?)r!["identifier"] == tape.Identifier);
                return JsonNode.Parse(File.ReadAllText(Path.Combine(root, (string)row!["file"]!)))!;
            }

            var isolated = Read(blocked);
            var recipient = Read(target);
            if (!excludedSheet)
            {
                isolated["catalog"]!["playback"]!["hold"].Should().NotBeNull();
            }
            else
            {
                isolated["warnings"]!.AsArray().Count.Should().Be(root == metadata ? 0 : 1);
            }

            foreach (var trial in new[] { "results", "masked" })
            {
                isolated[trial]!["enriched"].Should().BeNull();
                var tracks = recipient[trial]!["enriched"]!["tracks"]!;
                ((string?)tracks[0]!["title"]).Should().Be("Jack Straw");
                tracks[1]!["title"].Should().BeNull();
            }
        }
    }

    private async Task<ReviewCase> ReviewTape(
        string mix,
        string? first,
        string? second,
        bool excludedSheet = false
    )
    {
        static object Track(string name, string length, string? title) =>
            new
            {
                name,
                format = "VBR MP3",
                length,
                title,
            };

        var id = "show2020-01-01." + mix;
        var files = new List<object>
        {
            Track("01.mp3", "471", first),
            Track("02.mp3", "215", second),
            Track("03.mp3", "349", "Cassidy"),
        };
        var dir = folder.CreateSubdirectory("archive");
        string PathFor(string resource) => Path.Combine(dir.FullName, DiskCache.Key(resource));
        if (excludedSheet)
        {
            // Only the full run sees the wrong night's sheet. Both runs must exclude this tape.
            foreach (var name in new[] { "show2020-01-01.txt", "show2020-01-02.txt" })
            {
                files.Add(new { name, source = "original" });
                await File.WriteAllTextAsync(PathFor($"download/{id}/{name}"), "Recorded by Jamie");
            }
        }

        var recording = new { metadata = new { identifier = id, date = "2020-01-01" }, files };
        await File.WriteAllTextAsync(
            PathFor("metadata/" + id),
            JsonSerializer.Serialize(recording)
        );
        return new ReviewCase(id, 1, 1, Reference: new Reference("test", HideTitles: true));
    }

    [Test]
    public async Task PackedInputsReplayOfflineAndANewResponseWins()
    {
        var tape = await CacheTape();
        var key = DiskCache.Key("metadata/" + tape.Identifier);
        var raw = Path.Combine(folder.FullName, "archive", key);
        var packs = folder.CreateSubdirectory("packs");
        using (
            var archive = ZipFile.Open(
                Path.Combine(packs.FullName, "part.zip"),
                ZipArchiveMode.Create
            )
        )
        {
            archive.CreateEntryFromFile(raw, "archive/" + key);
        }
        var original = await File.ReadAllTextAsync(raw);
        File.Delete(raw);

        using var cache = new DiskCache(folder.FullName);
        var reader = new ArchiveSnapshot(cache, null);
        var first = await reader.ReadAsync(tape.Identifier, default);
        first.Input.Documents.Single().Text.Should().Contain("Sugaree");

        var updated = System.Text.Encoding.UTF8.GetBytes(original.Replace("Sugaree", "Althea"));
        await DiskCache.SaveAsync(cache.Entry("archive", key), updated, default);

        var next = await reader.ReadAsync(tape.Identifier, default);
        next.Input.Documents.Single().Text.Should().Contain("Althea");
    }

    [Test]
    public async Task AReplacementWithTheSameNameAndDurationCannotReuseTheOldRecording()
    {
        var tape = await CacheTape();
        using var cache = new DiskCache(folder.FullName);
        var snapshot = await new ArchiveSnapshot(cache, null).ReadAsync(tape.Identifier, default);
        tape.Mismatch(snapshot.Input).Should().BeNull();

        tape.Tracks[0] = tape.Tracks[0] with { Md5 = new string('a', 32) };

        tape.Mismatch(snapshot.Input).Should().NotBeNull();
    }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    private string Export(params CatalogSource[] rows)
    {
        var catalog = Path.Combine(folder.FullName, "catalog.jsonl");
        File.WriteAllLines(catalog, rows.Select(row => JsonSerializer.Serialize(row, Options)));
        return catalog;
    }

    private async Task<CatalogSource> CacheTape(string? notes = null, string identifier = "live")
    {
        var metadata = $$$"""
            {"metadata":{"identifier":"{{{identifier}}}","description":"01 Sugaree\n02 Bertha","notes":{{{JsonSerializer.Serialize(
                notes
            )}}}},
             "files":[{"name":"t01.mp3","format":"VBR MP3","length":"320","md5":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"},
                      {"name":"t02.mp3","format":"VBR MP3","length":"300","md5":"cccccccccccccccccccccccccccccccc"}]}
            """;
        var dir = folder.CreateSubdirectory("archive");
        await File.WriteAllTextAsync(
            Path.Combine(dir.FullName, DiskCache.Key("metadata/" + identifier)),
            metadata
        );
        var set = Guid.NewGuid();
        CatalogTrack Track(int number, int duration, char digest)
        {
            var name = $"t{number:00}.mp3";
            return new(
                Guid.NewGuid(),
                name,
                duration,
                $"https://archive.org/download/{identifier}/{name}",
                new string(digest, 32),
                set,
                number,
                null
            );
        }

        return new(
            Guid.NewGuid(),
            identifier,
            1,
            1,
            "current",
            [Track(1, 320, 'b'), Track(2, 300, 'c')]
        );
    }
}
