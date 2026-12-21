using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Relisten;
using Relisten.Api.Models;
using Relisten.Data;
using Relisten.Import;
using Relisten.Ingestion;
using Relisten.Ingestion.Providers.Archive;
using Relisten.Ingestion.Providers.Jerry;
using Relisten.Ingestion.Providers.Local;
using Relisten.Ingestion.Providers.PhantasyTour;
using Relisten.Ingestion.Providers.PhishIn;
using Relisten.Ingestion.Providers.PhishNet;
using Relisten.Ingestion.Providers.SetlistFm;
using Relisten.Ingestion.Workflows;
using Relisten.Services.Notifications;
using Temporalio.Client;
using Temporalio.Testing;

namespace RelistenApiTests.Ingestion;

/// <summary>Opt-in tests use a disposable catalog database and a Temporal server owned by this fixture.</summary>
[TestFixture, NonParallelizable, Category("LocalIngestion")]
public partial class TestIngestionPersistence
{
    private readonly IngestionLogCapture logs = new();
    private readonly RecordingNotifier notifications = new();
    private IHost host = null!;
    private WorkflowEnvironment? temporal;
    private FixtureHttpServer upstream = null!;
    private DbService db = null!;
    private Guid artistUuid;
    private int artistId;
    private string originalWrite = null!;
    private string originalRead = null!;

    [OneTimeSetUp]
    public async Task Start()
    {
        if (Environment.GetEnvironmentVariable("RELISTEN_LOCAL_INGESTION_TESTS") != "1")
            Assert.Ignore("Run ./test-local.sh to include local integration tests.");
        await using var catalog = await MigratedTestDatabase.OpenAsync();
        originalWrite = DbService.ConnStr;
        originalRead = DbService.ReadOnlyConnStr;
        upstream = new FixtureHttpServer();
        temporal = await WorkflowEnvironment.StartLocalAsync();
        // The server belongs to this fixture; the namespace also keeps its Redis
        // payload keys separate from other tests and manual development imports.
        var testNamespace = "ingestion-tests-" + Guid.NewGuid().ToString("N");
        await temporal.Client.WorkflowService.RegisterNamespaceAsync(
            new Temporalio.Api.WorkflowService.V1.RegisterNamespaceRequest
            {
                Namespace = testNamespace,
                WorkflowExecutionRetentionPeriod =
                    Google.Protobuf.WellKnownTypes.Duration.FromTimeSpan(TimeSpan.FromDays(1)),
            }
        );
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Temporal:Address"] = temporal.Client.Connection.Options.TargetHost,
                ["Temporal:Namespace"] = testNamespace,
                ["PHISHNET_API_KEY"] = "test-key",
            }
        );
        builder.Services.AddSingleton(sp => new DbService(
            LocalTestDatabase.DatabaseUrl,
            null,
            null,
            builder.Environment,
            sp.GetRequiredService<ILogger<DbService>>()
        ));
        builder.Services.AddSingleton(_ => new RedisService(
            RedisService.BuildConfiguration("redis://127.0.0.1:16379")
        ));
        builder
            .Services.AddRelistenCatalogServices()
            .AddTemporalIngestionWorkers(builder.Configuration);
        builder
            .Services.AddHttpClient(nameof(IngestionHttpClientFactory))
            .ConfigurePrimaryHttpMessageHandler(() => new FixtureRedirectHandler(upstream.Address));
        builder
            .Services.AddHttpClient("RecordingSheets")
            .ConfigurePrimaryHttpMessageHandler(() => new FixtureRedirectHandler(upstream.Address));
        builder.Services.AddKeyedSingleton<Relisten.Normalization.Songs.ICatalogueModel>(
            nameof(RecordingIngestor),
            recordingModel
        );
        SqlMapper.AddTypeHandler(new PersistentIdentifierHandler());
        SqlMapper.AddTypeHandler(new DateTimeHandler());
        builder.Services.AddSingleton<IDiscordWebhookNotifier>(notifications);
        host = builder.Build();
        db = host.Services.GetRequiredService<DbService>();
        await host.StartAsync();
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                """
                INSERT INTO upstream_sources(id,name,url) VALUES(1,'archive.org','https://archive.org') ON CONFLICT DO NOTHING;
                """
            )
        );
    }

    [SetUp]
    public async Task SeedArtist()
    {
        upstream.Redirects.Clear();
        upstream.BeforeResponse = null;
        logs.Entries.Clear();
        notifications.Messages.Clear();
        artistUuid = Guid.NewGuid();
        artistId = await db.WithWriteConnection(c =>
            c.QuerySingleAsync<int>(
                """
                INSERT INTO artists(name,slug,uuid,updated_at) VALUES('Fixture',@slug,@artistUuid,now()) RETURNING id
                """,
                new { slug = "fixture-" + artistUuid, artistUuid }
            )
        );
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                """
                INSERT INTO features(artist_id) VALUES(@artistId);
                INSERT INTO artists_upstream_sources(artist_id,upstream_source_id,upstream_identifier) VALUES(@artistId,1,'Fixture');
                """,
                new { artistId }
            )
        );
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? Metadata("First title") : Listing;
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        if (host != null)
        {
            await host.StopAsync();
            host.Services.GetRequiredService<RedisService>().connection.Dispose();
            host.Dispose();
        }

        if (temporal != null)
        {
            await temporal.DisposeAsync();
        }

        upstream?.Dispose();
        if (originalWrite != null)
        {
            DbService.ConnStr = originalWrite;
            DbService.ReadOnlyConnStr = originalRead;
        }
    }

    [Test]
    public async Task ArchiveDuplicateReviewsKeepTheLastBodyAndPreserveIdentityOnReimport()
    {
        var metadata = JObject.Parse(Metadata("Fixture track"));
        JObject Review(string author, string body) =>
            new()
            {
                ["stars"] = 5,
                ["reviewtitle"] = "A review",
                ["reviewer"] = author,
                ["reviewbody"] = body,
                ["reviewdate"] = "2026-10-01T12:00:00Z",
            };

        // These first two rows have the same persisted identity. Their bodies
        // differ, as they can in an upstream response containing an edited review.
        metadata["reviews"] = new JArray(
            Review("Listener", "Earlier body"),
            Review("Listener", "Latest body"),
            Review("Removed listener", "No longer listed on the next import")
        );
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? metadata.ToString() : Listing;

        var firstResult = await Import(item: "fixture-2000-01-01");
        firstResult.Status.Should().Be(ImportStatus.Completed);
        firstResult.FailedItems.Should().Be(0);
        var reviews = host.Services.GetRequiredService<SourceReviewService>();
        var source = (
            await host
                .Services.GetRequiredService<SourceService>()
                .AllForArtistFromPrimary(new Artist { id = artistId })
        ).Single();
        var first = (await reviews.AllForSources([source.id])).ToArray();
        first.Should().HaveCount(2);
        var original = first.Single(review => review.author == "Listener");
        original.review.Should().Be("Latest body");

        metadata["reviews"] = new JArray(
            Review("Listener", "Intermediate revision"),
            Review("Listener", "Final revision"),
            Review("Another listener", "A distinct review")
        );
        var repeatedResult = await Import(item: "fixture-2000-01-01");
        repeatedResult.Status.Should().Be(ImportStatus.Completed);
        repeatedResult.FailedItems.Should().Be(0);

        var repeated = (await reviews.AllForSources([source.id])).ToArray();
        repeated.Should().HaveCount(2);
        repeated
            .Select(review => review.author)
            .Should()
            .BeEquivalentTo("Listener", "Another listener");
        var revised = repeated.Single(review => review.author == "Listener");
        revised.id.Should().Be(original.id);
        revised.uuid.Should().Be(original.uuid);
        revised.review.Should().Be("Final revision");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ArchiveMissingReviewTimestampsDoNotBlockOtherRecordings(bool temporal)
    {
        await Import();
        await db.WithWriteConnection(connection =>
            connection.ExecuteAsync(
                """
                INSERT INTO source_review_counts(source_id, source_review_max_updated_at, source_review_count)
                SELECT id, now(), 1 FROM sources WHERE artist_id = @artistId
                ON CONFLICT(source_id) DO UPDATE SET source_review_count = 1,
                    source_review_max_updated_at = now()
                """,
                new { artistId }
            )
        );

        var listing = JObject.Parse(Listing);
        var documents = (JArray)listing["response"]!["docs"]!;
        var nextRecording = (JObject)documents[0].DeepClone();
        nextRecording["identifier"] = "fixture-2000-01-02";
        nextRecording["date"] = "2000-01-02T00:00:00Z";
        documents.Add(nextRecording);
        listing["response"]!["numFound"] = 2;

        // This source is already in the catalog, but Archive supplies no usable
        // review freshness evidence. The second recording remains a new import.
        documents[0]["addeddate"] = null;
        documents[0]["publicdate"] = null;
        documents[0]["reviewdate"] = null;
        logs.Entries.Clear();
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/")
                ? uri.Segments.Last() == "fixture-2000-01-02"
                    ? Metadata("New recording").Replace("2000-01-01", "2000-01-02")
                    : Metadata("Refreshed recording")
                : listing.ToString();

        var result = await RunArchive(temporal);

        (await Catalog())
            .Select(row => row.title)
            .Should()
            .BeEquivalentTo("Refreshed recording", "New recording");
        if (temporal)
        {
            result!.CompletedItems.Should().Be(2);
            result.FailedItems.Should().Be(0);
        }

        logs.Entries.Should()
            .Contain(entry =>
                entry.Event == ImportEvents.ArchiveItemSelected
                && Equals(entry.Fields["ItemIdentifier"], "fixture-2000-01-01")
                && Equals(entry.Fields["Reason"], "review_timestamp_missing")
            );
    }

    [TestCase("uuid")]
    [TestCase("slug")]
    [TestCase("numeric")]
    public async Task ImportUsesPrimaryArtistAndMappingsWhenReplicaHasNotCaughtUp(
        string identifierKind
    )
    {
        // A shadow read schema simulates replication lag without changing the
        // primary artist or its mapping. Every connection remains local to this fixture.
        var replicaSchema = "ingestion_replica_" + Guid.NewGuid().ToString("N");
        var readConnection = DbService.ReadOnlyConnStr;
        await db.WithWriteConnection(connection =>
            connection.ExecuteAsync(
                $"""
                CREATE SCHEMA {replicaSchema};
                CREATE VIEW {replicaSchema}.artists AS SELECT * FROM public.artists WHERE id <> {artistId};
                CREATE VIEW {replicaSchema}.artists_upstream_sources AS
                    SELECT * FROM public.artists_upstream_sources WHERE artist_id <> {artistId};
                """
            )
        );

        try
        {
            DbService.ReadOnlyConnStr = new Npgsql.NpgsqlConnectionStringBuilder(readConnection)
            {
                SearchPath = replicaSchema + ",public",
            }.ConnectionString;
            var identifier = identifierKind switch
            {
                "slug" => "fixture-" + artistUuid,
                "numeric" => artistId.ToString(),
                _ => artistUuid.ToString(),
            };
            using var scope = host.Services.CreateScope();
            var artists = scope.ServiceProvider.GetRequiredService<ArtistService>();

            (await artists.FindArtistWithIdOrSlug(identifier)).Should().BeNull();
            var importArtist = await artists.FindArtistForImport(identifier);
            importArtist.Should().NotBeNull();
            importArtist!.uuid.Should().Be(artistUuid);
            importArtist
                .upstream_sources.Should()
                .ContainSingle()
                .Which.upstream_source.Provider.Should()
                .Be(UpstreamProvider.ArchiveOrg);

            // Exercise the HTTP resolver, admission, artist preparation, and
            // provider activity context while the listener lookup still sees no artist.
            var controller =
                ActivatorUtilities.CreateInstance<Relisten.Controllers.ImportController>(
                    scope.ServiceProvider
                );
            controller.ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext(),
            };
            var response = (Microsoft.AspNetCore.Mvc.ObjectResult)await controller.Post(identifier);
            response.StatusCode.Should().Be(201);
            var result = await host
                .Services.GetRequiredService<ITemporalClient>()
                .GetWorkflowHandle<ArtistRefreshWorkflow, ArtistImportResult>(
                    "ingest/artist/" + artistUuid
                )
                .GetResultAsync();

            result.CompletedItems.Should().Be(1);
            result.FailedItems.Should().Be(0);
            (await Catalog()).Should().ContainSingle();
        }
        finally
        {
            DbService.ReadOnlyConnStr = readConnection;
            await db.WithWriteConnection(connection =>
                connection.ExecuteAsync($"DROP SCHEMA {replicaSchema} CASCADE")
            );
        }
    }

    [TestCase(false, "missing_date")]
    [TestCase(true, "missing_date")]
    [TestCase(false, "dark")]
    [TestCase(true, "dark")]
    public async Task ArchiveMetadataSkipsHaveTheSameBehaviorAndDiagnostics(
        bool temporal,
        string reason
    )
    {
        var metadata = JObject.Parse(Metadata("Skipped"));
        if (reason == "dark")
            metadata["is_dark"] = true;
        else
            metadata["metadata"]!["date"] = null;
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? metadata.ToString() : Listing;

        var result = await RunArchive(temporal);

        (await Catalog()).Should().BeEmpty();
        if (temporal)
        {
            result!.CompletedItems.Should().Be(0);
            result.SkippedItems.Should().Be(1);
            result.Status.Should().Be(ImportStatus.Completed);
        }
        var skipped = logs.Entries.Single(entry => entry.Event == ImportEvents.ArchiveItemSkipped);
        skipped.Fields["Reason"].Should().Be(reason);
        skipped.Fields["ItemIdentifier"].Should().Be("fixture-2000-01-01");
        if (temporal)
        {
            skipped
                .Fields["ExecutionId"]
                .Should()
                .BeOfType<string>()
                .Which.Should()
                .NotBeNullOrEmpty();
            skipped.Fields["Provider"].Should().Be("archive.org");
            skipped
                .Fields["WorkflowId"]
                .Should()
                .BeOfType<string>()
                .Which.Should()
                .StartWith("ingest/artist/" + artistUuid);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ArchiveDateRepairAndSelectionReasonRemainVisible(bool temporal)
    {
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/")
                ? Metadata("Remapped")
                    .Replace("2000-01-01", "2000-13-01")
                    .Replace("fixture-2000-13-01", "fixture-2000-01-01")
                : Listing;
        await RunArchive(temporal);

        var selected = logs.Entries.Single(entry =>
            entry.Event == ImportEvents.ArchiveItemSelected
        );
        selected.Fields["Reason"].Should().Be("new_source");
        var remapped = logs.Entries.Single(entry =>
            entry.Event == ImportEvents.ArchiveDateRemapped
        );
        remapped.Fields["DisplayDate"].Should().Be("2000-01-13");
        var source = await host
            .Services.GetRequiredService<SourceService>()
            .ForArtistFromPrimary(
                (await host.Services.GetRequiredService<ArtistService>().FindArtistById(artistId))!,
                await db.WithWriteConnection(c =>
                    c.QuerySingleAsync<long>(
                        "SELECT id FROM sources WHERE artist_id=@artistId",
                        new { artistId }
                    )
                )
            );
        source.display_date.Should().Be("2000-01-13");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ArchiveGuardPreservesSourcesAndAlertsOperators(bool temporal)
    {
        var listing = JObject.Parse(Listing);
        var template = listing["response"]!["docs"]![0]!;
        listing["response"]!["docs"] = new JArray(
            Enumerable
                .Range(0, 6)
                .Select(index =>
                {
                    var item = template.DeepClone();
                    item["identifier"] = "fixture-" + index;
                    return item;
                })
        );
        listing["response"]!["numFound"] = 6;
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/")
                ? Metadata("Guarded").Replace("fixture-2000-01-01", uri.Segments.Last())
                : listing.ToString();
        await RunArchive(temporal);
        logs.Entries.Clear();
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? """{"errcode":104}""" : EmptyListing;

        await RunArchive(temporal);

        (await Catalog()).Should().HaveCount(6);
        var guard = logs.Entries.Single(entry => entry.Event == ImportEvents.ArchiveDeletionGuard);
        guard.Fields["SourceDeletionCount"].Should().Be(6);
        notifications.Messages.Should().ContainSingle();

        // The same empty search is now missing five live tapes and one deleted tape.
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/")
                ? uri.Segments.Last() == "fixture-0"
                    ? """{"errcode":104}"""
                    : Metadata("Present").Replace("fixture-2000-01-01", uri.Segments.Last())
                : EmptyListing;
        await RunArchive(temporal);

        (await Catalog()).Should().HaveCount(5);
        notifications.Messages.Should().ContainSingle();
    }

    [TestCase(0, null)]
    [TestCase(1, null)]
    [TestCase(6, null)]
    [TestCase(10, 10)]
    [TestCase(11, 10)]
    [TestCase(1, 0)]
    public async Task ArchiveDeletionGuardCountsStoredRecordingsNotNewUnplayableItems(
        int existingCount,
        int? deletionLimit
    )
    {
        var existing = Enumerable.Range(0, existingCount).Select(i => $"fixture-existing-{i}");
        var newItems = Enumerable.Range(0, 6).Select(i => $"fixture-new-{i}");

        string ListingFor(IEnumerable<string> identifiers)
        {
            var listing = JObject.Parse(Listing);
            var template = listing["response"]!["docs"]![0]!;
            var documents = new JArray(
                identifiers.Select(identifier =>
                {
                    var document = template.DeepClone();
                    document["identifier"] = identifier;
                    document["addeddate"] = DateTime.UtcNow.ToString("O");
                    return document;
                })
            );
            listing["response"]!["docs"] = documents;
            listing["response"]!["numFound"] = documents.Count;
            return listing.ToString();
        }

        if (existingCount > 0)
        {
            var initialListing = ListingFor(existing);
            upstream.Respond = uri =>
                uri.AbsolutePath.StartsWith("/metadata/")
                    ? Metadata("Playable").Replace("fixture-2000-01-01", uri.Segments.Last())
                    : initialListing;
            await Import();
            (await Catalog()).Should().HaveCount(existingCount);
        }

        // Every item loses its MP3, but the six new items have never had catalog
        // rows. They must neither alert nor consume the bounded deletion evidence.
        var unplayableListing = ListingFor(newItems.Concat(existing));
        upstream.Respond = uri =>
        {
            if (!uri.AbsolutePath.StartsWith("/metadata/"))
            {
                return unplayableListing;
            }

            var metadata = JObject.Parse(
                Metadata("Unplayable").Replace("fixture-2000-01-01", uri.Segments.Last())
            );
            metadata["files"] = new JArray();
            return metadata.ToString();
        };
        logs.Entries.Clear();
        notifications.Messages.Clear();

        var result = await Import(deletionLimit: deletionLimit);

        result.Status.Should().Be(ImportStatus.Completed);
        result.SkippedItems.Should().Be(6 + existingCount);
        var guards = logs.Entries.Where(entry => entry.Event == ImportEvents.ArchiveDeletionGuard);
        var effectiveLimit = deletionLimit ?? 5;
        if (existingCount > effectiveLimit)
        {
            (await Catalog()).Should().HaveCount(existingCount);
            guards
                .Should()
                .ContainSingle()
                .Which.Fields["SourceDeletionCount"]
                .Should()
                .Be(effectiveLimit + 1);
            guards.Single().Fields["DeletionThreshold"].Should().Be(effectiveLimit);
            notifications.Messages.Single().Should().Contain($"threshold is {effectiveLimit}.");
            notifications.Messages.Should().ContainSingle();
        }
        else
        {
            (await Catalog()).Should().BeEmpty();
            guards.Should().BeEmpty();
            notifications.Messages.Should().BeEmpty();
        }
    }

    [Test]
    public async Task TargetedHangfireImportLeavesUnrelatedSourcesAlone()
    {
        await RunArchive(false);
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? """{"errcode":104}""" : EmptyListing;

        await RunArchive(false, "other-recording");

        (await Catalog()).Should().ContainSingle();
    }

    private async Task<ArtistImportResult?> RunArchive(bool temporal, string? identifier = null)
    {
        if (temporal)
        {
            var result = await Import(identifier);
            result.FailedItems.Should().Be(0);
            return result;
        }

        using var scope = host.Services.CreateScope();
        var artist = (
            await scope.ServiceProvider.GetRequiredService<ArtistService>().FindArtistById(artistId)
        )!;
        var source = artist.upstream_sources.Single();
        var importer = source.upstream_source.importer!;
        importer.UseIngestionHttpClient(
            new HttpClient(new FixtureRedirectHandler(upstream.Address))
        );
        await importer.ImportSpecificShowDataForArtist(artist, source, identifier, null);
        return null;
    }

    private sealed class RecordingNotifier : IDiscordWebhookNotifier
    {
        internal List<string> Messages { get; } = new();

        public Task SendAsync(string message, CancellationToken cancellationToken = default)
        {
            Messages.Add(message);
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task ItemRetryRefetchesMetadataInsteadOfReusingTheFailedResponse()
    {
        var attempts = 0;
        upstream.Respond = uri =>
        {
            if (!uri.AbsolutePath.StartsWith("/metadata/"))
            {
                return Listing;
            }

            return Interlocked.Increment(ref attempts) == 1 ? "{}" : Metadata("Recovered title");
        };

        var result = await Import();
        result.FailedItems.Should().Be(0);
        attempts.Should().Be(2);
        (await Catalog()).Should().ContainSingle().Which.title.Should().Be("Recovered title");
    }

    [TestCase("40001")]
    [TestCase("40P01")]
    public async Task DatabaseConflictRetriesTheWholeItemWithFreshImporterState(string sqlState)
    {
        // Sequences survive rollback. Fail the first track write, after the source
        // and set have been written, then let the next activity attempt commit.
        var objectName = "ingestion_retry_" + artistId;
        await db.WithWriteConnection(connection =>
            connection.ExecuteAsync(
                $"""
                CREATE SEQUENCE {objectName};
                CREATE FUNCTION {objectName}() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.artist_id = {artistId} AND nextval('{objectName}') = 1 THEN
                        RAISE EXCEPTION 'Injected catalog conflict' USING ERRCODE = '{sqlState}';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER {objectName} BEFORE INSERT ON source_tracks
                    FOR EACH ROW EXECUTE FUNCTION {objectName}();
                """
            )
        );

        var metadataRequests = 0;
        upstream.Respond = uri =>
        {
            if (!uri.AbsolutePath.StartsWith("/metadata/"))
            {
                return Listing;
            }

            Interlocked.Increment(ref metadataRequests);
            return Metadata("Recovered title");
        };

        try
        {
            var result = await Import();

            result.FailedItems.Should().Be(0);
            metadataRequests.Should().Be(2, "the whole item activity must retry after rollback");
            (await Catalog()).Should().ContainSingle().Which.title.Should().Be("Recovered title");
            var counts = await db.WithWriteConnection(connection =>
                connection.QuerySingleAsync<(int Sources, int Sets, int Tracks)>(
                    """
                    SELECT
                        (SELECT count(*)::int FROM sources WHERE artist_id=@artistId),
                        (SELECT count(*)::int FROM source_sets ss JOIN sources s ON s.id=ss.source_id WHERE s.artist_id=@artistId),
                        (SELECT count(*)::int FROM source_tracks WHERE artist_id=@artistId)
                    """,
                    new { artistId }
                )
            );
            counts.Should().Be((1, 1, 1));
        }
        finally
        {
            await db.WithWriteConnection(connection =>
                connection.ExecuteAsync(
                    $"""
                    DROP TRIGGER {objectName} ON source_tracks;
                    DROP FUNCTION {objectName}();
                    DROP SEQUENCE {objectName};
                    """
                )
            );
        }
    }

    [Test]
    public async Task SetlistFmCorrectsTourBoundsAfterAChangedShowAndAnUnchangedRefresh()
    {
        await ConfigureProvider("setlist.fm", 6);
        var listing = JObject.Parse(
            ProviderFixtures.Response("setlist.fm", new Uri("https://fixture/setlists"))
        );
        var setlists = listing["setlist"]!.Children<JObject>().ToArray();
        var firstShow = setlists.Single(setlist => (string?)setlist["id"] == "setlist-1");
        var lastShow = setlists.Single(setlist => (string?)setlist["id"] == "setlist-2");
        lastShow["eventDate"] = "10-01-2000";
        upstream.Respond = _ => listing.ToString();

        (await Import()).CompletedItems.Should().Be(2);
        var originalShows = await db.WithWriteConnection(connection =>
            connection.QueryAsync<(long Id, Guid Uuid)>(
                "SELECT id, uuid FROM setlist_shows WHERE artist_id=@artistId ORDER BY id",
                new { artistId }
            )
        );
        var artist = (
            await host.Services.GetRequiredService<ArtistService>().FindArtistById(artistId)
        )!;
        var tours = host.Services.GetRequiredService<TourService>();
        var initialTour = (await tours.AllForArtist(artist)).Should().ContainSingle().Subject;
        initialTour.start_date.Should().Be(new DateTime(2000, 1, 1));
        initialTour.end_date.Should().Be(new DateTime(2000, 1, 10));

        // The boundary moves inward. Incremental LEAST/GREATEST updates cannot
        // repair it, so the completed provider refresh must recompute the range.
        firstShow["eventDate"] = "05-01-2000";
        firstShow["lastUpdated"] = "2026-01-02T00:00:00Z";
        (await Import()).Status.Should().Be(ImportStatus.Completed);
        var correctedTour = (await tours.AllForArtist(artist)).Single();
        correctedTour.start_date.Should().Be(new DateTime(2000, 1, 5));
        correctedTour.end_date.Should().Be(new DateTime(2000, 1, 10));

        (await Import()).Status.Should().Be(ImportStatus.Completed);
        var repeatedTour = (await tours.AllForArtist(artist)).Single();
        repeatedTour.start_date.Should().Be(correctedTour.start_date);
        repeatedTour.end_date.Should().Be(correctedTour.end_date);
        var repeatedShows = await db.WithWriteConnection(connection =>
            connection.QueryAsync<(long Id, Guid Uuid)>(
                "SELECT id, uuid FROM setlist_shows WHERE artist_id=@artistId ORDER BY id",
                new { artistId }
            )
        );
        repeatedShows.Should().Equal(originalShows);
    }

    [Test]
    public async Task ConcurrentSetlistsShareVenueTourAndSongsAndPreserveTourRange()
    {
        await ConfigureProvider("setlist.fm", 6);
        upstream.Respond = uri => ProviderFixtures.Response("setlist.fm", uri);
        var activities = host.Services.GetRequiredService<SetlistFmActivities>();
        var environment = new Temporalio.Testing.ActivityEnvironment();
        var context = new ProviderWorkflowContext(
            new ArtistId(artistUuid),
            new IngestionExecution(Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.AddDays(7))
        );
        var page = await environment.RunAsync(() => activities.ReadSetlistPageAsync(context, null));

        await Task.WhenAll(
            page.Items.Select(item =>
                new Temporalio.Testing.ActivityEnvironment().RunAsync(() =>
                    activities.ImportSetlistAsync(context, item)
                )
            )
        );

        var snapshot = await Snapshot();
        snapshot["setlists"].Should().HaveCount(2);
        snapshot["songs"].Should().ContainSingle();
        snapshot["plays"].Should().HaveCount(2);
        var artist = await host
            .Services.GetRequiredService<ArtistService>()
            .FindArtistForImport(artistUuid.ToString());
        var tours = host.Services.GetRequiredService<TourService>();
        var venues = host.Services.GetRequiredService<VenueService>();
        var tour = (await tours.AllForArtist(artist!)).Should().ContainSingle().Subject;
        var venue = (await venues.AllIncludingUnusedForArtist(artist!))
            .Should()
            .ContainSingle()
            .Subject;
        tour.start_date.Should().Be(new DateTime(2000, 1, 1));
        tour.end_date.Should().Be(new DateTime(2000, 1, 2));

        // These callers made their create decisions before seeing the committed
        // rows. Both saves must reuse the winner without clearing its tour dates.
        var repeatedTour = await tours.Save(
            new Tour
            {
                artist_id = artistId,
                upstream_identifier = tour.upstream_identifier,
                name = tour.name,
                slug = tour.slug,
                updated_at = tour.updated_at,
            }
        );
        var repeatedVenue = await venues.Save(
            new Venue
            {
                artist_id = artistId,
                upstream_identifier = venue.upstream_identifier,
                name = venue.name,
                slug = venue.slug,
                location = venue.location,
                updated_at = venue.updated_at,
            }
        );
        repeatedTour.id.Should().Be(tour.id);
        repeatedVenue.id.Should().Be(venue.id);
        repeatedTour.start_date.Should().Be(tour.start_date);
        repeatedTour.end_date.Should().Be(tour.end_date);

        // Each item can hold a different stale range. The database must extend
        // both ends without replacing the other item's committed extension.
        await Task.WhenAll(
            tours.UpdateDateBounds(
                artist!,
                new Dictionary<string, DateTime> { [tour.upstream_identifier] = new(1999, 12, 31) },
                new Dictionary<string, DateTime> { [tour.upstream_identifier] = new(2000, 1, 2) }
            ),
            tours.UpdateDateBounds(
                artist!,
                new Dictionary<string, DateTime> { [tour.upstream_identifier] = new(2000, 1, 1) },
                new Dictionary<string, DateTime> { [tour.upstream_identifier] = new(2000, 1, 3) }
            )
        );
        tour = (await tours.AllForArtist(artist!)).Single();
        tour.start_date.Should().Be(new DateTime(1999, 12, 31));
        tour.end_date.Should().Be(new DateTime(2000, 1, 3));
    }

    [TestCase(false, TestName = "PhishNetLeavesArchiveSourcesUntouched_Legacy")]
    [TestCase(true, TestName = "PhishNetLeavesArchiveSourcesUntouched_Temporal")]
    public async Task PhishNetLeavesArchiveSourcesUntouched(bool temporal)
    {
        await ImportRecordingForPhishNet();
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                """
                WITH archive AS (
                    INSERT INTO sources (artist_id, show_id, display_date, upstream_identifier, uuid,
                        updated_at, description, avg_rating, num_reviews, is_soundboard, is_remaster, has_jamcharts)
                    SELECT artist_id, show_id, display_date, 'archive-tape',
                           md5(artist_id || '::source::archive-tape')::uuid, now(),
                           'Archive description', 4.2, 3, false, false, false
                    FROM sources WHERE artist_id = @artistId
                    RETURNING id, artist_id
                ), tracks AS (
                    INSERT INTO source_tracks (source_id, artist_id, uuid, track_position, title, slug,
                        duration, mp3_url, updated_at)
                    SELECT id, artist_id, gen_random_uuid(), 1, 'Archive track', 'archive-track',
                        120, 'https://example.test/audio/archive.mp3', now()
                    FROM archive
                ), links_added AS (
                    INSERT INTO links (source_id, upstream_source_id, for_reviews, for_ratings, for_source,
                        url, label, updated_at)
                    SELECT id, 1, true, true, true, 'https://archive.org/details/archive-tape', 'Archive', now()
                    FROM archive
                )
                INSERT INTO source_reviews (source_id, uuid, rating, review, updated_at)
                SELECT id, gen_random_uuid(), 4, 'Archive review ' || n, now()
                FROM archive CROSS JOIN generate_series(1, 3) n
                """,
                new { artistId }
            )
        );

        await ConfigureProvider("phish.net", 3);
        upstream.Respond = uri => ProviderFixtures.Response("phish.net", uri);
        upstream.Redirects["/setlists/"] = "/setlists/fixture-canonical.html";

        using var scope = host.Services.CreateScope();
        var artist = (
            await scope
                .ServiceProvider.GetRequiredService<ArtistService>()
                .FindArtistForImport(artistUuid.ToString())
        )!;
        var mapping = artist.upstream_sources.Single();
        var importer = mapping.upstream_source.importer!;
        await importer.RebuildShows(artist);
        var before = await ArchiveTapeSnapshot();

        if (temporal)
        {
            var result = await Import();
            result.FailedItems.Should().Be(0);
        }
        else
        {
            using var client = new HttpClient(new FixtureRedirectHandler(upstream.Address));
            importer.UseIngestionHttpClient(client);
            await importer.ImportDataForArtist(artist, mapping, null);
        }

        var enriched = await db.WithWriteConnection(c =>
            c.QuerySingleAsync<(double Rating, string Description, string Review)>(
                """
                SELECT s.avg_rating, s.description, r.review
                FROM sources s JOIN source_reviews r ON r.source_id = s.id
                WHERE s.artist_id = @artistId AND s.upstream_identifier = 'fixture-2000-01-01'
                """,
                new { artistId }
            )
        );
        enriched.Rating.Should().BeApproximately(8.4, 0.001);
        enriched.Description.Should().Be("Fixture notes");
        enriched.Review.Should().Be("Fixture review");
        JToken.DeepEquals(await ArchiveTapeSnapshot(), before).Should().BeTrue();
    }

    // The rebuild may recompute the weighted rating from both tapes on the shared show.
    private Task<JToken> ArchiveTapeSnapshot() =>
        db.WithWriteConnection(async c =>
            JToken.Parse(
                await c.QuerySingleAsync<string>(
                    """
                    SELECT jsonb_build_object(
                        'source', to_jsonb(s) - 'avg_rating_weighted',
                        'reviews', (SELECT jsonb_agg(to_jsonb(r) ORDER BY r.id) FROM source_reviews r WHERE r.source_id = s.id),
                        'links', (SELECT jsonb_agg(to_jsonb(l) ORDER BY l.id) FROM links l WHERE l.source_id = s.id)
                    )::text
                    FROM sources s WHERE s.artist_id = @artistId AND s.upstream_identifier = 'archive-tape'
                    """,
                    new { artistId }
                )
            )
        );

    private async Task ImportRecordingForPhishNet()
    {
        await Import();
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                """
                INSERT INTO upstream_sources(id, name) VALUES (2, 'phish.in') ON CONFLICT DO NOTHING;
                UPDATE links l SET upstream_source_id = u.id, url = 'https://phish.in/2000-01-01'
                FROM sources s CROSS JOIN upstream_sources u
                WHERE l.source_id = s.id AND s.artist_id = @artistId
                  AND l.upstream_source_id = 1 AND u.name = 'phish.in';

                -- Give the retagged recordings the numeric track identity Phish.in uses.
                UPDATE source_tracks
                SET slug = slug || '-' || track_position, upstream_identifier = track_position::text
                WHERE artist_id = @artistId
                """,
                new { artistId }
            )
        );
    }

    [Test]
    public async Task ConcurrentPhishNetEnrichmentKeepsOneCompleteReviewSet()
    {
        await ImportRecordingForPhishNet();
        await ConfigureProvider("phish.net", 3);
        upstream.Respond = uri => ProviderFixtures.Response("phish.net", uri);
        var activities = host.Services.GetRequiredService<PhishNetActivities>();
        var environment = new Temporalio.Testing.ActivityEnvironment();
        var context = new ProviderWorkflowContext(
            new ArtistId(artistUuid),
            new IngestionExecution(Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.AddDays(7))
        );
        var items = await environment.RunAsync(() =>
            activities.SelectSourcesAsync(
                new ProviderRequest<RefreshPhishNetArtist>(new(context.Artist), context.Execution)
            )
        );
        var item = items.Single();

        // Temporal can retry an activity whose completion was lost. Both attempts
        // must preserve the recording and apply reviews as one compound change.
        var results = await Task.WhenAll(
            new Temporalio.Testing.ActivityEnvironment().RunAsync(() =>
                activities.EnrichSourceAsync(context, item)
            ),
            new Temporalio.Testing.ActivityEnvironment().RunAsync(() =>
                activities.EnrichSourceAsync(context, item)
            )
        );

        results.Select(result => result.Source).Should().OnlyContain(source => source == item.Id);
        var snapshot = await Snapshot();
        snapshot["sources"].Should().ContainSingle();
        snapshot["reviews"].Should().ContainSingle().Which.Should().Contain("Fixture review");
        var reviewCount = await db.WithWriteConnection(connection =>
            connection.QuerySingleAsync<int>(
                "SELECT num_reviews FROM sources WHERE artist_id=@artistId AND id=@sourceId",
                new { artistId, sourceId = item.Id.Value }
            )
        );
        reviewCount.Should().Be(1);
    }

    [Test]
    public async Task LostItemAcknowledgementRefetchesAndConvergesOnTheExistingCatalogIdentity()
    {
        var metadataRequests = 0;
        var title = "First title";
        upstream.Respond = uri =>
        {
            if (!uri.AbsolutePath.StartsWith("/metadata/"))
                return Listing;
            Interlocked.Increment(ref metadataRequests);
            return Metadata(title);
        };
        var activities = host.Services.GetRequiredService<ArchiveActivities>();
        var environment = new Temporalio.Testing.ActivityEnvironment();
        var context = new ProviderWorkflowContext(
            new ArtistId(artistUuid),
            new IngestionExecution(Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.AddDays(7))
        );
        var item = new RequestedArchiveItem(new ArchiveItemId("fixture-2000-01-01"));

        // The first commit succeeds but its acknowledgement is treated as lost.
        // Retrying the same input must resolve catalog state and fetch metadata again.
        var first = await environment.RunAsync(() => activities.ImportItem(context, item));
        var before = await SourceBeforeRebuild();
        title = "Current upstream title";
        var repeated = await environment.RunAsync(() => activities.ImportItem(context, item));
        var after = await SourceBeforeRebuild();

        metadataRequests.Should().Be(2);
        first.Disposition.Should().Be(ItemDisposition.Applied);
        repeated.Source.Should().Be(first.Source);
        after.SourceId.Should().Be(before.SourceId);
        after.SourceUuid.Should().Be(before.SourceUuid);
        after.TrackUuid.Should().Be(before.TrackUuid);
        after.Title.Should().Be(title);
        var rebuild = await host
            .Services.GetRequiredService<TemporalIngestionClient>()
            .RebuildArtistCatalogAsync(new RebuildArtistCatalog(new ArtistId(artistUuid)));
        (await rebuild.GetResultAsync()).Status.Should().Be(ImportStatus.Completed);
        (await Catalog()).Should().ContainSingle().Which.title.Should().Be(title);
    }

    private Task<SourceIdentity> SourceBeforeRebuild() =>
        db.WithWriteConnection(connection =>
            connection.QuerySingleAsync<SourceIdentity>(
                """
                SELECT s.id "SourceId", s.uuid "SourceUuid", t.uuid "TrackUuid", t.title "Title"
                FROM sources s JOIN source_tracks t ON t.source_id=s.id
                WHERE s.artist_id=@artistId AND NOT t.is_orphaned
                """,
                new { artistId }
            )
        );

    private sealed record SourceIdentity(
        long SourceId,
        Guid SourceUuid,
        Guid TrackUuid,
        string Title
    );

    [Test]
    public async Task DarkArchiveCleanupPreservesPlaybackDataAndReattachesRestoredTracks()
    {
        await Import();
        var original = (await Catalog()).Should().ContainSingle().Which;
        var play = await new SourceTrackPlaysService(db).RecordPlayedTrack(
            new SourceTrackPlay
            {
                source_track_uuid = original.track_uuid,
                user_uuid = Guid.NewGuid(),
                app_type = SourceTrackPlayAppType.iOS,
            }
        );
        try
        {
            Task<string[]> Tracks() =>
                db.WithWriteConnection(async connection =>
                    (
                        await connection.QueryAsync<string>(
                            """
                            SELECT jsonb_build_array(id,uuid,title,mp3_url,artist_id)::text
                            FROM source_tracks WHERE artist_id=@artistId ORDER BY id
                            """,
                            new { artistId }
                        )
                    ).ToArray()
                );
            Task<SourceTrackPlay> RecordedPlay() =>
                db.WithWriteConnection(connection =>
                    connection.QuerySingleAsync<SourceTrackPlay>(
                        "SELECT * FROM source_track_plays WHERE id=@id AND source_track_uuid=@source_track_uuid",
                        play
                    )
                );
            var originalTracks = await Tracks();
            upstream.Respond = uri =>
                uri.AbsolutePath.StartsWith("/metadata/") ? "{\"is_dark\":true}" : EmptyListing;

            var result = await Import(deletionLimit: 1);

            result.Status.Should().Be(ImportStatus.Completed);
            (await Catalog()).Should().BeEmpty();
            (await Tracks()).Should().Equal(originalTracks);
            (await RecordedPlay()).Should().BeEquivalentTo(play);
            var detached = await db.WithWriteConnection(connection =>
                connection.QuerySingleAsync<bool>(
                    "SELECT source_id IS NULL AND source_set_id IS NULL FROM source_tracks WHERE uuid=@track_uuid",
                    original
                )
            );
            detached.Should().BeTrue();

            upstream.Respond = uri =>
                uri.AbsolutePath.StartsWith("/metadata/") ? Metadata("First title") : Listing;
            (await Import()).Status.Should().Be(ImportStatus.Completed);
            (await Catalog()).Should().ContainSingle().Which.Should().BeEquivalentTo(original);
            (await Tracks()).Should().Equal(originalTracks);
            (await RecordedPlay()).Should().BeEquivalentTo(play);
        }
        finally
        {
            // Live history and summary read every recorded play. Leave none behind.
            await db.WithWriteConnection(connection =>
                connection.ExecuteAsync("DELETE FROM source_track_plays WHERE id=@id", play)
            );
        }
    }

    [Test]
    public async Task RepeatingVerifiedArchiveDeletionsNeverExpandsTheApprovedItemSet()
    {
        await Import();
        var activities = host.Services.GetRequiredService<ArchiveActivities>();
        var environment = new Temporalio.Testing.ActivityEnvironment();
        var context = new ProviderWorkflowContext(
            new ArtistId(artistUuid),
            new IngestionExecution(Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.AddDays(7))
        );
        upstream.Respond = _ => "{\"errcode\":104}";
        var plan = await environment.RunAsync(() =>
            activities.VerifyDeletionCandidates(context, new ArchiveSelection([], []), [])
        );
        plan.Disposition.Should().Be(ArchiveDeletionDisposition.Allowed);
        plan.Decisions.Should()
            .ContainSingle()
            .Which.Action.Should()
            .Be(ArchiveDeletionAction.Delete);

        const string laterItem = "fixture-added-after-verification";
        upstream.Respond = uri =>
            (
                uri.AbsolutePath.StartsWith("/metadata/") ? Metadata("Later recording") : Listing
            ).Replace("fixture-2000-01-01", laterItem);
        await environment.RunAsync(() =>
            activities.ImportItem(context, new RequestedArchiveItem(new ArchiveItemId(laterItem)))
        );
        var first = await environment.RunAsync(() =>
            activities.ApplyVerifiedDeletions(context, plan)
        );
        var repeated = await environment.RunAsync(() =>
            activities.ApplyVerifiedDeletions(context, plan)
        );

        first.AbsentIdentifiers.Should().Equal(new ArchiveItemId("fixture-2000-01-01"));
        repeated.Should().BeEquivalentTo(first);
        var retained = await db.WithWriteConnection(connection =>
            connection.QueryAsync<string>(
                "SELECT upstream_identifier FROM sources WHERE artist_id=@artistId",
                new { artistId }
            )
        );
        retained.Should().Equal(laterItem);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ArchiveItemUpdatePreservesValidShowAssociationUntilRebuild(bool changeDate)
    {
        var first = await Import();
        first.FailedItems.Should().Be(0);
        first.CompletedItems.Should().Be(1);
        var before = await Catalog();
        before.Should().ContainSingle();
        before[0].title.Should().Be("First title");
        var artist = (
            await host
                .Services.GetRequiredService<ArtistService>()
                .FindArtistForImport(artistUuid.ToString())
        )!;
        var sources = host.Services.GetRequiredService<SourceService>();
        var existing = (
            await sources.ForUpstreamIdentifierFromPrimary(artist, "fixture-2000-01-01")
        )!;
        var oldShow = new Show { id = existing.show_id!.Value };
        var metadata = JObject.Parse(Metadata("Updated title"));
        var updatedDate = changeDate ? "2000-01-02" : existing.display_date;
        metadata["metadata"]!["date"] = updatedDate;
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? metadata.ToString() : Listing;

        // Run the item without its coordinator's final rebuild. Listener reads must
        // retain an unchanged-date recording, but must not attach a moved one to the old show.
        var activities = host.Services.GetRequiredService<ArchiveActivities>();
        var environment = new ActivityEnvironment();
        var context = new ProviderWorkflowContext(
            new ArtistId(artistUuid),
            new IngestionExecution(Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.AddHours(1))
        );
        await environment.RunAsync(() =>
            activities.ImportItem(
                context,
                new RequestedArchiveItem(new ArchiveItemId(existing.upstream_identifier))
            )
        );
        var visibleSources = await sources.FullSourcesForShow(artist, oldShow);
        if (changeDate)
        {
            visibleSources.Should().BeEmpty();
        }
        else
        {
            var visible = visibleSources.Should().ContainSingle().Subject;
            visible.uuid.Should().Be(existing.uuid);
            visible
                .sets.SelectMany(set => set.tracks)
                .Should()
                .ContainSingle()
                .Which.title.Should()
                .Be("Updated title");
        }

        var client = host.Services.GetRequiredService<TemporalIngestionClient>();
        var rebuild = await client.RebuildArtistCatalogAsync(
            new RebuildArtistCatalog(context.Artist)
        );
        (await rebuild.GetResultAsync()).Status.Should().Be(ImportStatus.Completed);
        var after = await Catalog();
        after.Should().ContainSingle();
        after[0].source_uuid.Should().Be(before[0].source_uuid);
        after[0].track_uuid.Should().Be(before[0].track_uuid);
        if (changeDate)
        {
            after[0].show_uuid.Should().NotBe(before[0].show_uuid);
        }
        else
        {
            after[0].show_uuid.Should().Be(before[0].show_uuid);
        }
        var current = (
            await sources.ForUpstreamIdentifierFromPrimary(artist, existing.upstream_identifier)
        )!;
        current.display_date.Should().Be(updatedDate);
        current.show_id.Should().NotBeNull();
        after[0].title.Should().Be("Updated title");
    }

    [Test]
    public async Task MissingArchiveListingKeepsPresentOrUnknownItemsAndDeletesOnlyConfirmedDeletedItems()
    {
        await Import();
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? Metadata("Present") : EmptyListing;
        (await Import()).FailedItems.Should().Be(0);
        (await Catalog()).Should().ContainSingle();
        upstream.Respond = uri => uri.AbsolutePath.StartsWith("/metadata/") ? "{}" : EmptyListing;
        (await Import()).FailedItems.Should().Be(0);
        (await Catalog()).Should().ContainSingle();
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? "{\"errcode\":104}" : EmptyListing;
        (await Import()).FailedItems.Should().Be(0);
        (await Catalog()).Should().BeEmpty();
    }

    [TestCase("archive.org", 1)]
    [TestCase("phish.in", 2)]
    [TestCase("phish.net", 3)]
    [TestCase("setlist.fm", 6)]
    [TestCase("phantasytour.com", 7)]
    [TestCase("jerrygarcia.com", 8)]
    [TestCase("local", 9)]
    public async Task ProviderWorkflowMatchesLegacyCatalogOutput(string provider, int providerId)
    {
        if (provider == "phish.net")
        {
            await ImportRecordingForPhishNet();
        }
        await ConfigureProvider(provider, providerId);
        if (provider == "phish.net")
            upstream.Redirects["/setlists/"] = "/setlists/fixture-canonical.html";
        if (provider != "archive.org")
            upstream.Respond = uri => ProviderFixtures.Response(provider, uri);
        Dictionary<string, string[]> expected;
        using (var scope = host.Services.CreateScope())
        {
            var artist = (
                await scope
                    .ServiceProvider.GetRequiredService<ArtistService>()
                    .FindArtistWithIdOrSlug(artistUuid.ToString())
            )!;
            var source = artist.upstream_sources.Single();
            var importer = source.upstream_source.importer!;
            importer.UseIngestionHttpClient(
                new HttpClient(new FixtureRedirectHandler(upstream.Address))
            );
            await importer.ImportDataForArtist(artist, source, null);
            expected = await Snapshot();
        }
        expected["sources"]
            .Concat(expected["setlists"])
            .Should()
            .NotBeEmpty("the fixture must exercise catalog writes");
        // Rebuild SQL commits its own transactions, so an ambient test rollback cannot
        // provide a clean baseline. Clear catalog rows while preserving the artist identity.
        await ClearArtistCatalog();
        (await Snapshot()).Values.Should().OnlyContain(rows => rows.Length == 0);

        if (provider == "phish.net")
        {
            await ConfigureProvider("archive.org", 1);
            upstream.Respond = uri =>
                uri.AbsolutePath.StartsWith("/metadata/") ? Metadata("First title") : Listing;
            await ImportRecordingForPhishNet();
            await ConfigureProvider(provider, providerId);
            upstream.Respond = uri => ProviderFixtures.Response(provider, uri);
        }

        var result = await Import();
        result.FailedItems.Should().Be(0);
        (await Snapshot()).Should().BeEquivalentTo(expected);
    }

    [Test]
    public async Task PhishInAudioReplacementKeepsTheBackfilledTrackIdentity()
    {
        const int showId = 1;
        const int trackId = 101;
        const string replacementUrl = "https://audio.invalid/replacement-1.mp3";

        await ConfigureProvider("phish.in", 2);
        upstream.Respond = uri => ProviderFixtures.Response("phish.in", uri);
        var environment = new ActivityEnvironment();
        var context = new ProviderWorkflowContext(
            new ArtistId(artistUuid),
            new IngestionExecution(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.AddDays(7))
        );
        var activities = host.Services.GetRequiredService<PhishInActivities>();
        var catalogs = await environment.RunAsync(() => activities.PrepareCatalogsAsync(context));
        var page = await environment.RunAsync(() =>
            activities.ReadShowPageAsync(new(new(context.Artist), context.Execution), null)
        );
        var show = page.Items.Single(item => item.Id.Value == showId);
        await environment.RunAsync(() => activities.ImportShowAsync(context, catalogs, show));
        var seeded = (await PhishInTracksForShow(showId)).Should().ContainSingle().Which;

        // Recreate the rows the legacy URL-keyed importer would have left behind.
        await db.WithWriteConnection(connection =>
            connection.ExecuteAsync(
                """
                UPDATE source_tracks
                SET upstream_identifier = NULL, slug = @legacySlug, uuid = @legacyUuid
                WHERE id = @trackRowId;

                INSERT INTO source_tracks (source_id, source_set_id, track_position, duration, title, slug,
                                           mp3_url, updated_at, artist_id, uuid, is_orphaned)
                SELECT source_id, source_set_id, track_position, duration, title, slug,
                       'https://audio.invalid/old-1.mp3', updated_at, artist_id, gen_random_uuid(), true
                FROM source_tracks WHERE id = @trackRowId;
                """,
                new
                {
                    trackRowId = seeded.Id,
                    legacySlug = $"fixture-song-{trackId}",
                    legacyUuid = Guid.NewGuid(),
                }
            )
        );
        var before = await PhishInTracksForShow(showId);
        var track = before.Single(row => !row.IsOrphaned);
        var orphan = before.Single(row => row.IsOrphaned);

        var replacement = show with
        {
            Input = show.Input with { UpdatedAt = show.Input.UpdatedAt.AddDays(1) },
        };
        replacement.Input.Tracks.Single(upstreamTrack => upstreamTrack.id == trackId).mp3 =
            replacementUrl;
        Task<PhishInItemResult> ApplyReplacement() =>
            environment.RunAsync(() => activities.ImportShowAsync(context, catalogs, replacement));

        Assert.ThrowsAsync<InvalidOperationException>(() => ApplyReplacement());
        (await PhishInTracksForShow(showId)).Should().Equal(before);

        var assembly = typeof(Migrations.SourceTrackUpstreamIdentifier).Assembly;
        using var sql = assembly.GetManifestResourceStream(
            $"{assembly.GetName().Name}.Migrations.Sql.029_backfill_phishin_track_upstream_identifiers.sql"
        )!;
        using var reader = new StreamReader(sql);
        var backfill = await reader.ReadToEndAsync();
        Task RunBackfill() =>
            db.WithWriteConnection(connection => connection.ExecuteAsync(backfill));

        var backfilled = track with { UpstreamIdentifier = $"{trackId}" };
        await RunBackfill();
        (await PhishInTracksForShow(showId)).Should().Equal(backfilled, orphan);

        // The operator can apply the same backfill ahead of the migration.
        await RunBackfill();
        (await PhishInTracksForShow(showId)).Should().Equal(backfilled, orphan);

        (await ApplyReplacement()).Disposition.Should().Be(ItemDisposition.Applied);
        (await PhishInTracksForShow(showId))
            .Should()
            .Equal(backfilled with { Mp3Url = replacementUrl }, orphan);
    }

    private Task<PhishInTrackRow[]> PhishInTracksForShow(int showId) =>
        db.WithWriteConnection(async connection =>
            (
                await connection.QueryAsync<PhishInTrackRow>(
                    """
                    SELECT track.id, track.uuid, track.short_id AS ShortId, track.upstream_identifier AS UpstreamIdentifier,
                           track.mp3_url AS Mp3Url, track.is_orphaned AS IsOrphaned
                    FROM source_tracks track JOIN sources source ON source.id = track.source_id
                    WHERE source.artist_id = @artistId AND source.upstream_identifier = @showId::text
                    ORDER BY track.id
                    """,
                    new { artistId, showId }
                )
            ).ToArray()
        );

    private sealed record PhishInTrackRow(
        long Id,
        Guid Uuid,
        int ShortId,
        string? UpstreamIdentifier,
        string Mp3Url,
        bool IsOrphaned
    );

    [TestCase("phish.in", 2)]
    [TestCase("phish.net", 3)]
    [TestCase("setlist.fm", 6)]
    [TestCase("phantasytour.com", 7)]
    [TestCase("jerrygarcia.com", 8)]
    [TestCase("local", 9)]
    public async Task LostItemAcknowledgementPreservesProviderCatalogIdentities(
        string provider,
        int providerId
    )
    {
        if (provider == "phish.net")
        {
            await ImportRecordingForPhishNet();
        }
        await ConfigureProvider(provider, providerId);
        upstream.Respond = uri => ProviderFixtures.Response(provider, uri);
        var environment = new Temporalio.Testing.ActivityEnvironment();
        var context = new ProviderWorkflowContext(
            new ArtistId(artistUuid),
            new IngestionExecution(Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.AddDays(7))
        );
        switch (provider)
        {
            case "phish.in":
            {
                var activities = host.Services.GetRequiredService<PhishInActivities>();
                var catalogs = await environment.RunAsync(() =>
                    activities.PrepareCatalogsAsync(context)
                );
                var page = await environment.RunAsync(() =>
                    activities.ReadShowPageAsync(
                        new ProviderRequest<RefreshPhishInArtist>(
                            new(context.Artist),
                            context.Execution
                        ),
                        null
                    )
                );
                await AssertRepeatedItem(
                    () =>
                        environment.RunAsync(() =>
                            activities.ImportShowAsync(context, catalogs, page.Items[0])
                        ),
                    result => (result.Source, result.Setlist)
                );
                break;
            }
            case "phish.net":
            {
                var activities = host.Services.GetRequiredService<PhishNetActivities>();
                var items = await environment.RunAsync(() =>
                    activities.SelectSourcesAsync(
                        new ProviderRequest<RefreshPhishNetArtist>(
                            new(context.Artist),
                            context.Execution
                        )
                    )
                );
                await AssertRepeatedItem(
                    () =>
                        environment.RunAsync(() =>
                            activities.EnrichSourceAsync(context, items.Single())
                        ),
                    result => result.Source
                );
                break;
            }
            case "setlist.fm":
            {
                var activities = host.Services.GetRequiredService<SetlistFmActivities>();
                var page = await environment.RunAsync(() =>
                    activities.ReadSetlistPageAsync(context, null)
                );
                await AssertRepeatedItem(
                    () =>
                        environment.RunAsync(() =>
                            activities.ImportSetlistAsync(context, page.Items[0])
                        ),
                    result => result.Setlist
                );
                break;
            }
            case "phantasytour.com":
            {
                var activities = host.Services.GetRequiredService<PhantasyTourActivities>();
                var page = await environment.RunAsync(() =>
                    activities.ReadShowPageAsync(context, null)
                );
                await AssertRepeatedItem(
                    () =>
                        environment.RunAsync(() =>
                            activities.ImportShowAsync(context, page.Items[0])
                        ),
                    result => result.Setlist
                );
                break;
            }
            case "jerrygarcia.com":
            {
                var activities = host.Services.GetRequiredService<JerryActivities>();
                var selection = await environment.RunAsync(() =>
                    activities.SelectMissingPagesAsync(context)
                );
                await AssertRepeatedItem(
                    () =>
                        environment.RunAsync(() =>
                            activities.ImportPageAsync(context, selection.Items[0])
                        ),
                    result => result.Setlist
                );
                break;
            }
            case "local":
            {
                var activities = host.Services.GetRequiredService<LocalActivities>();
                var root = await environment.RunAsync(() =>
                    activities.FetchRootAndPrepareVenues(context)
                );
                var selection = await environment.RunAsync(() =>
                    activities.SelectChangedDates(context, root)
                );
                await AssertRepeatedItem(
                    () =>
                        environment.RunAsync(() =>
                            activities.ImportDate(context, selection.Items.Single())
                        ),
                    result => result.Source
                );
                break;
            }
        }
    }

    private async Task AssertRepeatedItem<TResult, TIdentity>(
        Func<Task<TResult>> apply,
        Func<TResult, TIdentity> identity
    )
    {
        // Run the same selected item again after a successful commit whose result
        // could have been lost. Do not repeat discovery, which may now omit it.
        var first = await apply();
        var before = await Snapshot();
        var identities = await CatalogIdentities();
        identities.Should().NotBeEmpty();
        var repeated = await apply();

        identity(repeated).Should().Be(identity(first));
        (await CatalogIdentities()).Should().Equal(identities);
        (await Snapshot()).Should().BeEquivalentTo(before);
    }

    private Task<string[]> CatalogIdentities() =>
        db.WithWriteConnection(async connection =>
            (
                await connection.QueryAsync<string>(
                    """
                    SELECT 'source:' || id || ':' || uuid FROM sources WHERE artist_id=@artistId
                    UNION ALL SELECT 'track:' || id || ':' || uuid FROM source_tracks WHERE artist_id=@artistId
                    UNION ALL SELECT 'setlist:' || id FROM setlist_shows WHERE artist_id=@artistId
                    UNION ALL SELECT 'play:' || played_setlist_show_id || ':' || played_setlist_song_id FROM setlist_songs_plays WHERE played_setlist_show_id IN
                        (SELECT id FROM setlist_shows WHERE artist_id=@artistId)
                    ORDER BY 1
                    """,
                    new { artistId }
                )
            ).ToArray()
        );

    [TestCase(false)]
    [TestCase(true)]
    public async Task PhishNetRetriesWhenConcurrentCatalogChangesInvalidateFetchedInputs(
        bool changeDate
    )
    {
        await ImportRecordingForPhishNet();
        await ConfigureProvider("phish.net", 3);
        upstream.Respond = uri => ProviderFixtures.Response("phish.net", uri);
        var activities = host.Services.GetRequiredService<PhishNetActivities>();
        var environment = new Temporalio.Testing.ActivityEnvironment();
        var context = new ProviderWorkflowContext(
            new ArtistId(artistUuid),
            new IngestionExecution(Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.AddDays(7))
        );
        var items = await environment.RunAsync(() =>
            activities.SelectSourcesAsync(
                new ProviderRequest<RefreshPhishNetArtist>(new(context.Artist), context.Execution)
            )
        );
        await db.WithWriteConnection(connection =>
            connection.ExecuteAsync(
                "UPDATE sources SET num_reviews=@reviews WHERE artist_id=@artistId",
                new { artistId, reviews = changeDate ? 0 : 1 }
            )
        );
        var ratingsStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseRatings = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        upstream.BeforeResponse = async uri =>
        {
            if (!uri.AbsolutePath.StartsWith("/setlists/"))
                return;
            ratingsStarted.TrySetResult();
            await releaseRatings.Task;
        };
        var attempt = environment.RunAsync(() =>
            activities.EnrichSourceAsync(context, items.Single())
        );
        try
        {
            await ratingsStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await db.WithWriteConnection(connection =>
                connection.ExecuteAsync(
                    """
                    UPDATE sources SET taper_notes='Concurrent recording edit',
                        display_date=@date, num_reviews=@reviews WHERE artist_id=@artistId
                    """,
                    new
                    {
                        artistId,
                        date = changeDate ? "2000-01-02" : "2000-01-01",
                        reviews = changeDate ? 0 : 2,
                    }
                )
            );
        }
        finally
        {
            releaseRatings.TrySetResult();
        }
        Func<Task> failedAttempt = async () => await attempt;
        var failure = await failedAttempt
            .Should()
            .ThrowAsync<Temporalio.Exceptions.ApplicationFailureException>();
        failure.Which.ErrorType.Should().Be("EnrichmentInputsChanged");
        failure.Which.NonRetryable.Should().BeFalse();
        var beforeRetry = await Snapshot();
        beforeRetry["reviews"].Should().BeEmpty("the stale enrichment must roll back");
        upstream.BeforeResponse = null;

        var result = await environment.RunAsync(() =>
            activities.EnrichSourceAsync(context, items.Single())
        );
        result.Source.Should().Be(items.Single().Id);
        var source = await db.WithWriteConnection(connection =>
            connection.QuerySingleAsync<(string Notes, string Date, int Reviews)>(
                "SELECT taper_notes, display_date, num_reviews FROM sources WHERE artist_id=@artistId",
                new { artistId }
            )
        );
        source.Notes.Should().Be("Concurrent recording edit");
        source.Date.Should().Be(changeDate ? "2000-01-02" : "2000-01-01");
        source.Reviews.Should().Be(1);
        (await Snapshot())["reviews"].Should().ContainSingle();
    }

    private Task ClearArtistCatalog() =>
        db.WithWriteConnection(connection =>
            connection.ExecuteAsync(
                """
                DELETE FROM setlist_songs_plays WHERE played_setlist_show_id IN
                    (SELECT id FROM setlist_shows WHERE artist_id=@artistId);
                DELETE FROM source_tracks WHERE artist_id=@artistId;
                DELETE FROM sources WHERE artist_id=@artistId;
                DELETE FROM shows WHERE artist_id=@artistId;
                DELETE FROM setlist_shows WHERE artist_id=@artistId;
                DELETE FROM setlist_songs WHERE artist_id=@artistId;
                DELETE FROM tours WHERE artist_id=@artistId;
                DELETE FROM venues WHERE artist_id=@artistId;
                DELETE FROM eras WHERE artist_id=@artistId;
                DELETE FROM years WHERE artist_id=@artistId;
                """,
                new { artistId }
            )
        );

    [Test]
    public async Task PhantasyTourRepairsExistingLocalDatesAndTourBoundsWithoutFetchingShowDetails()
    {
        await ConfigureProvider("phantasytour.com", 7);
        upstream.Respond = uri => ProviderFixtures.Response("phantasytour.com", uri);
        await Import();
        var expected = await Snapshot();
        await CorruptPhantasyDates();
        var detailRequests = 0;
        upstream.Respond = uri =>
        {
            if (uri.AbsolutePath.Contains("/shows/"))
            {
                Interlocked.Increment(ref detailRequests);
            }

            return ProviderFixtures.Response("phantasytour.com", uri);
        };

        var result = await Import();
        result.CompletedItems.Should().Be(0);
        result.Status.Should().Be(ImportStatus.Completed);
        detailRequests.Should().Be(0);
        (await Snapshot()).Should().BeEquivalentTo(expected);
    }

    [Test]
    public async Task PhantasyTourUsesLastListedDateWhenAPageRepeatsAShow()
    {
        await ConfigureProvider("phantasytour.com", 7);
        upstream.Respond = uri => ProviderFixtures.Response("phantasytour.com", uri);
        await Import();
        upstream.Respond = _ =>
            JsonConvert.SerializeObject(
                new[]
                {
                    new { id = 1, dateTime = "2000-01-01T20:00:00-05:00" },
                    new { id = 1, dateTime = "2000-01-02T20:00:00-05:00" },
                }
            );

        var result = await Import();

        result.Status.Should().Be(ImportStatus.Completed);
        var date = await db.WithWriteConnection(connection =>
            connection.QuerySingleAsync<DateTime>(
                "SELECT date FROM setlist_shows WHERE artist_id=@artistId AND upstream_identifier='pt:1'",
                new { artistId }
            )
        );
        date.Should().Be(new DateTime(2000, 1, 2));
    }

    [Test]
    public async Task PhantasyTourDoesNotRepairDatesUntilEveryListingPageSucceeds()
    {
        await ConfigureProvider("phantasytour.com", 7);
        upstream.Respond = uri => ProviderFixtures.Response("phantasytour.com", uri);
        await Import();
        await CorruptPhantasyDates();
        var before = await Snapshot();
        upstream.Respond = uri =>
            uri.Query.Contains("page=2")
                ? "{}"
                : JsonConvert.SerializeObject(
                    Enumerable
                        .Range(0, 100)
                        .Select(_ => new { id = 1, dateTime = "2000-01-01T20:00:00-05:00" })
                );

        Func<Task> import = async () => await Import();
        await import.Should().ThrowAsync<Temporalio.Exceptions.WorkflowFailedException>();
        (await Snapshot()).Should().BeEquivalentTo(before);
    }

    private Task CorruptPhantasyDates() =>
        db.WithWriteConnection(connection =>
            connection.ExecuteAsync(
                """
                UPDATE setlist_shows SET date=date + 1 WHERE artist_id=@artistId;
                UPDATE tours SET start_date='1990-01-01', end_date='1990-01-02' WHERE artist_id=@artistId;
                """,
                new { artistId }
            )
        );

    private Task ConfigureProvider(string provider, int providerId) =>
        db.WithWriteConnection(c =>
            c.ExecuteAsync(
                """
                INSERT INTO upstream_sources(id,name) VALUES(@providerId,@provider) ON CONFLICT DO NOTHING;
                DELETE FROM artists_upstream_sources WHERE artist_id=@artistId;
                INSERT INTO artists_upstream_sources(artist_id,upstream_source_id,upstream_identifier)
                    VALUES(@artistId,@providerId,@upstreamIdentifier);
                UPDATE artists SET musicbrainz_id='fixture' WHERE id=@artistId;
                UPDATE features SET tours=true,per_show_venues=true,eras=@eras WHERE artist_id=@artistId;
                """,
                new
                {
                    artistId,
                    providerId,
                    provider,
                    upstreamIdentifier = provider == "phantasytour.com" ? "1" : "Fixture",
                    eras = provider == "phish.in",
                }
            )
        );

    [Test]
    public async Task JerryVenueBackfillChangesExistingSetlistsAndRemovesTheOrphanVenue()
    {
        await ConfigureProvider("jerrygarcia.com", 8);
        upstream.Respond = uri => ProviderFixtures.Response("jerrygarcia.com", uri);
        await Import();
        var before = await db.WithWriteConnection(c =>
            c.QueryAsync<long>(
                "SELECT id FROM setlist_shows WHERE artist_id=@artistId ORDER BY id",
                new { artistId }
            )
        );
        upstream.Respond = uri =>
            ProviderFixtures
                .Response("jerrygarcia.com", uri)
                .Replace("Fixture Venue", "Corrected Venue");
        var result = await Import(backfill: true);
        result.FailedItems.Should().Be(0);
        result.CompletedItems.Should().Be(2);
        var after = await db.WithWriteConnection(c =>
            c.QueryAsync<long>(
                "SELECT id FROM setlist_shows WHERE artist_id=@artistId ORDER BY id",
                new { artistId }
            )
        );
        after.Should().Equal(before);
        var venues = await db.WithWriteConnection(c =>
            c.QueryAsync<string>(
                "SELECT name FROM venues WHERE artist_id=@artistId",
                new { artistId }
            )
        );
        venues.Should().Equal("Corrected Venue");
    }

    [Test]
    public async Task DiscoveryCreatesOneArtistMappingAndRepeatingItDoesNotDuplicateTheArtist()
    {
        var identifier = "FixtureCollection-" + artistUuid;
        upstream.Respond = uri =>
            Uri.UnescapeDataString(uri.Query)
                .Contains("fields=identifier,creator", StringComparison.Ordinal)
                ? """{"total":0,"items":[]}"""
                : JsonConvert.SerializeObject(
                    new
                    {
                        total = 1,
                        items = new[]
                        {
                            new
                            {
                                identifier,
                                title = identifier,
                                item_count = 12,
                                month = 1,
                            },
                        },
                    }
                );
        for (var i = 0; i < 2; i++)
        {
            var handle = await host
                .Services.GetRequiredService<TemporalIngestionClient>()
                .DiscoverArchiveArtistsAsync(new DiscoverArchiveArtists());
            (await handle.GetResultAsync()).Should().Be(1);
        }
        (
            await db.WithWriteConnection(c =>
                c.QuerySingleAsync<int>(
                    "SELECT count(*) FROM artists_upstream_sources WHERE upstream_source_id=1 AND upstream_identifier=@identifier",
                    new { identifier }
                )
            )
        )
            .Should()
            .Be(1);
    }

    private async Task<Dictionary<string, string[]>> Snapshot()
    {
        var queries = new Dictionary<string, string>
        {
            ["sources"] =
                "SELECT jsonb_build_array(uuid,upstream_identifier,display_date,description,taper_notes,avg_rating,num_reviews)::text FROM sources WHERE artist_id=@artistId ORDER BY upstream_identifier",
            ["tracks"] =
                "SELECT jsonb_build_array(uuid,title,track_position,mp3_url,duration)::text FROM source_tracks WHERE artist_id=@artistId AND NOT is_orphaned ORDER BY mp3_url",
            ["shows"] =
                "SELECT jsonb_build_array(uuid,display_date)::text FROM shows WHERE artist_id=@artistId ORDER BY display_date",
            ["setlists"] =
                "SELECT jsonb_build_array(ss.upstream_identifier,ss.date,v.name,t.name)::text FROM setlist_shows ss LEFT JOIN venues v ON v.id=ss.venue_id LEFT JOIN tours t ON t.id=ss.tour_id WHERE ss.artist_id=@artistId ORDER BY ss.upstream_identifier",
            ["songs"] =
                "SELECT jsonb_build_array(name,slug,upstream_identifier)::text FROM setlist_songs WHERE artist_id=@artistId ORDER BY slug",
            ["plays"] =
                "SELECT jsonb_build_array(ss.upstream_identifier,s.slug)::text FROM setlist_songs_plays p JOIN setlist_shows ss ON ss.id=p.played_setlist_show_id JOIN setlist_songs s ON s.id=p.played_setlist_song_id WHERE ss.artist_id=@artistId ORDER BY ss.upstream_identifier,s.slug",
            ["tours"] =
                "SELECT jsonb_build_array(name,start_date,end_date)::text FROM tours WHERE artist_id=@artistId ORDER BY name",
            ["reviews"] =
                "SELECT jsonb_build_array(r.author,r.review,r.rating)::text FROM source_reviews r JOIN sources s ON s.id=r.source_id WHERE s.artist_id=@artistId ORDER BY r.author,r.review",
        };
        var result = new Dictionary<string, string[]>();
        foreach (var (name, sql) in queries)
            result[name] = await db.WithWriteConnection(async c =>
                (await c.QueryAsync<string>(sql, new { artistId })).ToArray()
            );
        return result;
    }

    [Test]
    public async Task TemporalApiAdmissionKeepsTheExistingResponseAndHangfireEntryDoesNoWork()
    {
        using var scope = host.Services.CreateScope();
        var controller = ActivatorUtilities.CreateInstance<Relisten.Controllers.ImportController>(
            scope.ServiceProvider
        );
        controller.ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext(),
        };
        var response = (Microsoft.AspNetCore.Mvc.ObjectResult)
            await controller.Post(artistUuid.ToString());
        response.StatusCode.Should().Be(201);
        response.Value.Should().Be($"Queued as job ingest/artist/{artistUuid}!");
        await host
            .Services.GetRequiredService<ITemporalClient>()
            .GetWorkflowHandle<ArtistRefreshWorkflow, ArtistImportResult>(
                "ingest/artist/" + artistUuid
            )
            .GetResultAsync();
        var requests = upstream.Requests;
        await scope
            .ServiceProvider.GetRequiredService<ScheduledService>()
            .RefreshArtist(artistUuid.ToString(), false, null);
        upstream.Requests.Should().Be(requests);
        (await Catalog()).Should().ContainSingle();
        (await controller.Post(artistUuid.ToString(), deleteOldContent: true))
            .Should()
            .BeOfType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>();
    }

    [TestCase(2000, null)]
    [TestCase(null, "missing-item")]
    public async Task ThinAndTargetedArchiveImportsDoNotReconcileUnselectedSources(
        int? year,
        string? item
    )
    {
        await Import();
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? "{\"errcode\":104}" : EmptyListing;
        var result = await Import(item, year);
        result.FailedItems.Should().Be(item == null ? 0 : 1);
        (await Catalog()).Should().ContainSingle();
    }

    private async Task<ArtistImportResult> Import(
        string? item = null,
        int? year = null,
        bool backfill = false,
        int? deletionLimit = null
    )
    {
        var client = host.Services.GetRequiredService<TemporalIngestionClient>();
        var artist = new ArtistId(artistUuid);
        var handle =
            backfill ? await client.RepairJerryVenuesAsync(new RepairJerryVenues(artist))
            : item != null
                ? await client.ImportArchiveItemAsync(
                    new ImportArchiveItem(artist, new ArchiveItemId(item))
                )
            : year.HasValue
                ? await client.RefreshAsync(new RefreshArchiveArtist(artist, year, deletionLimit))
            : await client.RefreshAsync(new RefreshArtist(artist, deletionLimit));
        return await handle.GetResultAsync();
    }

    private Task<CatalogRow[]> Catalog() =>
        db.WithWriteConnection(async c =>
            (
                await c.QueryAsync<CatalogRow>(
                    """
                    SELECT s.uuid source_uuid,t.uuid track_uuid,sh.uuid show_uuid,t.title
                    FROM sources s JOIN source_tracks t ON t.source_id=s.id JOIN shows sh ON sh.id=s.show_id
                    WHERE s.artist_id=@artistId AND NOT t.is_orphaned
                    """,
                    new { artistId }
                )
            ).ToArray()
        );

    public class CatalogRow
    {
        public Guid source_uuid { get; set; }
        public Guid track_uuid { get; set; }
        public Guid show_uuid { get; set; }
        public string title { get; set; } = "";
    }

    private const string EmptyListing =
        """{"responseHeader":{"status":0},"response":{"numFound":0,"start":0,"docs":[]}}""";
    private const string Listing =
        """{"responseHeader":{"status":0},"response":{"numFound":1,"start":0,"docs":[{"identifier":"fixture-2000-01-01","date":"2000-01-01T00:00:00Z","addeddate":"2026-10-06T00:00:00Z","max_updated_at":"2026-10-06T00:00:00Z"}]}}""";

    private static string Metadata(string title) =>
        JsonConvert.SerializeObject(
            new
            {
                metadata = new
                {
                    identifier = "fixture-2000-01-01",
                    date = "2000-01-01",
                    title = "Fixture recording",
                },
                files = new[]
                {
                    new
                    {
                        name = "track.mp3",
                        title,
                        format = "VBR MP3",
                        length = "2:03",
                        md5 = "fixture",
                    },
                },
            }
        );
}
