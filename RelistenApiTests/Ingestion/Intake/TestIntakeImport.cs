using Dapper;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Relisten.Api.Models;
using Relisten.Ingestion;
using Relisten.Ingestion.Intake;
using Relisten.Ingestion.Providers.Archive;
using Relisten.Ingestion.Workflows;
using Relisten.Normalization;
using Relisten.Normalization.Artists;
using Temporalio.Client;
using Temporalio.Testing;

namespace RelistenApiTests.Ingestion;

public partial class TestIngestionPersistence
{
    [Test, Category("ArchiveIntake")]
    public async Task ReviewedTapeWithNoArchiveDateImportsOnTheConfirmedShowDate()
    {
        const string id = "TheseArePowers2009-01-23.nyctaper";
        var creator = $"Powers {artistId}";
        await MapIntakeArtist(creator);
        var details = JObject.Parse(FixtureMetadata(id));
        details["metadata"]!["date"] = null;
        details["metadata"]!["collection"] = "NYCTaper";
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/")
                ? details.ToString()
                : IntakeListing((id, creator));

        (await Import(item: id)).CompletedItems.Should().Be(1);
        var date = await db.WithWriteConnection(c =>
            c.QuerySingleAsync<string>(
                "SELECT display_date FROM sources WHERE artist_id=@artistId AND upstream_identifier=@id",
                new { artistId, id }
            )
        );
        date.Should().Be("2009-01-23");
    }

    [Test, Category("ArchiveIntake")]
    public async Task NewArtistDecisionCreatesOneArtistAcrossReruns()
    {
        var label = $"alice {artistId}";
        await AddIntakeDecision(label, "new_artist", name: label);
        await SyncIntake();
        var first = (await SyncedArtists(label)).Should().ContainSingle().Subject;
        await SyncIntake();

        (await SyncedArtists(label)).Should().Equal(first);
        first.Featured.Should().Be((int)ArtistFeaturedFlags.AutoCreated);
        first.Listed.Should().BeFalse();
        first.Mapping.Should().Be("taperssection");
        first.MultipleSources.Should().BeTrue();
        first.PerSourceVenues.Should().BeTrue();
    }

    [Test, Category("ArchiveIntake")]
    public async Task NewArtistDecisionsWithOneNameShareAnArtist()
    {
        var first = $"allman brothers band {artistId}";
        var second = $"allman brother band {artistId}";
        var firstDecision = await AddIntakeDecision(
            first,
            "new_artist",
            name: $"The Allman Brothers Band {artistId}"
        );
        var secondDecision = await AddIntakeDecision(
            second,
            "new_artist",
            name: $"Allman Brothers Band {artistId}"
        );
        await SyncIntake();

        var rows = await SyncedArtists(first, second);
        rows.Should().HaveCount(2);
        var sharedArtist = rows.Select(row => row.Id).Distinct().Should().ContainSingle().Subject;

        await EndIntakeDecision(firstDecision);
        await EndIntakeDecision(secondDecision);
        await SyncIntake();
        // A moderator can feature the artist while it has no active labels.
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                "UPDATE artists SET featured = 1 WHERE id = @sharedArtist",
                new { sharedArtist }
            )
        );
        await AddIntakeDecision(first, "new_artist", name: $"Allman Brothers Band {artistId}");
        await SyncIntake();

        (await SyncedArtists(first)).Should().ContainSingle().Which.Id.Should().Be(sharedArtist);
    }

    [Test, Category("ArchiveIntake")]
    public async Task SyncCannotCreateAnArtistWithAnExistingNativeArchiveName()
    {
        var name = $"Native Archive Act {artistId}";
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                "UPDATE artists SET name = @name WHERE id = @artistId",
                new { name, artistId }
            )
        );
        var label = $"archive act misspelling {artistId}";
        var proposed = $"The Native Archive Act {artistId}.";
        await AddIntakeDecision(label, "new_artist", name: proposed);

        await SyncIntake();

        (await SyncedArtists(label)).Should().BeEmpty();
        (
            await db.WithWriteConnection(c =>
                c.ExecuteScalarAsync<bool>(
                    "SELECT EXISTS (SELECT 1 FROM artists WHERE name = @proposed)",
                    new { proposed }
                )
            )
        )
            .Should()
            .BeFalse();
    }

    [Test, Category("ArchiveIntake")]
    public async Task SameNameArchiveArtistDoesNotEvictAnExistingIntakeLabel()
    {
        var name = $"The Riverbank Quartet {artistId}.";
        var label = $"riverbank quartet {artistId}";
        await AddIntakeDecision(label, "new_artist", name: name);
        await SyncIntake();
        var original = (await SyncedArtists(label)).Should().ContainSingle().Subject;

        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                """
                WITH native AS (
                    INSERT INTO artists (uuid, name, slug, updated_at)
                    VALUES (@uuid, @name, @slug, now()) RETURNING id
                )
                INSERT INTO artists_upstream_sources (artist_id, upstream_source_id, upstream_identifier)
                SELECT id, 1, @collection FROM native
                """,
                new
                {
                    uuid = Guid.NewGuid(),
                    name = $"Riverbank Quartet {artistId}",
                    slug = $"native-riverbank-{artistId}",
                    collection = $"RiverbankQuartet{artistId}",
                }
            )
        );
        var sibling = $"river-bank quartet {artistId}";
        await AddIntakeDecision(sibling, "new_artist", name: name);

        await SyncIntake();

        (await SyncedArtists(label)).Should().Equal(original);
        (await SyncedArtists(sibling)).Should().BeEmpty();
    }

    [Test, Category("ArchiveIntake")]
    public async Task FirstSyncKeepsACreatorVariantSeenAfterApproval()
    {
        var original = $"New variant {artistId}";
        var variant = $"The {original}.";
        var label = ArtistLabel.Normalize([original]);
        await AddIntakeDecision(label, "new_artist", name: original, creators: [original]);
        upstream.Respond = uri =>
            QueryHelpers.ParseQuery(uri.Query)["q"] == "collection:taperssection"
                ? JsonConvert.SerializeObject(
                    new
                    {
                        total = 1,
                        items = new[]
                        {
                            new { identifier = TestTape("variant"), creator = variant },
                        },
                    }
                )
                : """{"total":0,"items":[]}""";

        await host
            .Services.GetRequiredService<ITemporalClient>()
            .ExecuteWorkflowAsync(
                (ArchiveIntakeWorkflow workflow) => workflow.RunAsync(),
                new WorkflowOptions(ArchiveIntakeWorkflow.Id, IngestionQueues.Workflows)
            );

        var creators = await db.WithWriteConnection(c =>
            c.QuerySingleAsync<string[]>(
                "SELECT creators FROM intake_labels WHERE normalized_label = @label",
                new { label }
            )
        );
        creators.Should().BeEquivalentTo(original, variant);
    }

    [Test, Category("ArchiveIntake")]
    public async Task AliasDecisionMapsTheExistingArtist()
    {
        var label = $"alias {artistId}";
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                "DELETE FROM artists_upstream_sources WHERE artist_id = @artistId",
                new { artistId }
            )
        );
        await AddIntakeDecision(label, "artist", artist: artistUuid);
        await SyncIntake();

        var row = (await SyncedArtists(label)).Should().ContainSingle().Subject;
        row.Id.Should().Be(artistId);
        row.Mapping.Should().Be("taperssection");
        row.MultipleSources.Should().BeTrue();
        row.PerSourceVenues.Should().BeFalse();
    }

    [Test, Category("ArchiveIntake")]
    public async Task EndedDecisionRemovesTheLabelButKeepsTheTapes()
    {
        var creator = $"Ending label {artistId}";
        var decision = await MapIntakeArtist(creator);
        var first = TestTape("first");
        var second = TestTape("second");
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/")
                ? FixtureMetadata(uri.Segments.Last())
                : IntakeListing((first, creator), (second, creator));
        await Import();
        (await IntakeSourceKeys()).Should().BeEquivalentTo(first, second);

        await EndIntakeDecision(decision);

        var requests = upstream.Requests;
        (await Import()).CompletedItems.Should().Be(0);
        upstream.Requests.Should().Be(requests);
        (await IntakeSourceKeys()).Should().BeEquivalentTo(first, second);
    }

    [Test, Category("ArchiveIntake")]
    public async Task SelectedTapeIsSkippedWhenSyncEndsItsLabelBeforeTheItemRuns()
    {
        var creator = $"Previously approved {artistId}";
        var decision = await MapIntakeArtist(creator);
        var identifier = TestTape("selected-before-sync");
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/")
                ? FixtureMetadata(identifier)
                : IntakeListing((identifier, creator));
        var archive = host.Services.GetRequiredService<ArchiveActivities>();
        var activities = new ActivityEnvironment();
        var context = new ProviderWorkflowContext(
            new ArtistId(artistUuid),
            new IngestionExecution(Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.AddMinutes(1))
        );
        var selection = await activities.RunAsync(() => archive.DiscoverRecordings(context, null));
        var selected = selection.Items.Should().ContainSingle().Subject;

        await EndIntakeDecision(decision);
        var result = await activities.RunAsync(() =>
            archive.ImportItem(context, new DiscoveredArchiveItem(selected))
        );

        result.Disposition.Should().Be(ItemDisposition.Skipped);
        (await IntakeSourceKeys()).Should().BeEmpty();
    }

    [Test, Category("ArchiveIntake")]
    public async Task CombinedRefreshKeepsTheItemsOwnCollectionsAndPreservesScanCorrectionsOnRetry()
    {
        var creator = $"Approved {artistId}";
        await MapIntakeArtist(creator);
        var first = TestTape("first");
        var shared = TestTape("shared");
        var second = TestTape("second");
        var input = new Dictionary<string, JToken>
        {
            [first] = "taperssection",
            [second] = "NYCTaper",
            [shared] = new JArray("taperssection", "fav-private", "aadamjacobs", "aadamjacobs"),
        };

        upstream.Respond = uri =>
        {
            if (uri.AbsolutePath.StartsWith("/metadata/"))
            {
                var id = uri.Segments.Last();
                var metadata = JObject.Parse(FixtureMetadata(id));
                metadata["metadata"]!["collection"] = input[id];
                return metadata.ToString();
            }

            var query = QueryHelpers.ParseQuery(uri.Query)["q"].ToString();
            if (query.Contains("identifier:"))
            {
                return IntakeListing((shared, creator));
            }
            return query.StartsWith(
                "(collection:taperssection OR collection:aadamjacobs OR collection:NYCTaper) AND year:2000 AND creator:("
            )
                ? IntakeListing(
                    (first, creator),
                    (second, creator),
                    (shared, creator),
                    (TestTape("other"), creator + " Trio")
                )
                : IntakeListing();
        };

        (await Import(year: 2000)).CompletedItems.Should().Be(3);
        await using var connection = await MigratedTestDatabase.OpenAsync();
        var tags = await connection.QueryAsync<string>(
            """
            SELECT array_to_string(upstream_collections,',') FROM sources WHERE artist_id=@artistId
            """,
            new { artistId }
        );
        tags.Should().BeEquivalentTo("NYCTaper", "taperssection", "aadamjacobs,taperssection");

        await connection.ExecuteAsync(
            """
            UPDATE sources SET upstream_collections=ARRAY['taperssection'] WHERE upstream_identifier=@shared
            """,
            new { shared }
        );
        input[shared] = new JArray("aadamjacobs", "Mekons");
        (await Import(item: shared)).CompletedItems.Should().Be(1);
        var corrected = await connection.QuerySingleAsync<string[]>(
            "SELECT upstream_collections FROM sources WHERE upstream_identifier=@shared",
            new { shared }
        );
        corrected.Should().Equal("Mekons", "taperssection");
    }

    [Test, Category("ArchiveIntake")]
    public async Task NativeArtistKeepsItsCollectionAndCanRefreshAnAssignedTapeById()
    {
        var id = TestTape("extra");
        using var scope = host.Services.CreateScope();
        var sync = scope.ServiceProvider.GetRequiredService<IntakeLabelSync>();
        await AssignExtraTape(sync, id);

        (await Import()).CompletedItems.Should().Be(2);
        (await IntakeSourceKeys()).Should().BeEquivalentTo(id, TestTape("native"));
        await using var connection = await MigratedTestDatabase.OpenAsync();
        Task<(Guid, Guid)> Recording() =>
            connection.QuerySingleAsync<(Guid, Guid)>(
                """
                SELECT s.uuid,t.uuid FROM sources s JOIN source_tracks t ON t.source_id=s.id
                WHERE s.upstream_identifier=@id AND NOT coalesce(t.is_orphaned,false)
                """,
                new { id }
            );
        var original = await Recording();
        (await Import(item: id)).CompletedItems.Should().Be(1);
        (await Recording()).Should().Be(original);
    }

    [Test, Category("ArchiveIntake")]
    public async Task AssignmentReportsUnmovedRecordingsEvenWhenDecisionsAreUnchanged()
    {
        using var scope = host.Services.CreateScope();
        var sync = scope.ServiceProvider.GetRequiredService<IntakeLabelSync>();
        var owned = await AssignExtraTape(sync, TestTape("owned"));
        (await Import()).CompletedItems.Should().Be(2);

        var batch = new[]
        {
            owned,
            owned with
            {
                ArchiveIdentifier = TestTape("new"),
            },
            owned with
            {
                ArchiveIdentifier = TestTape("native"),
                Action = "new_artist",
                ArtistSlug = null,
                NewArtistName = $"Other band {artistId}",
            },
        };
        var first = await sync.AssignAsync(batch, "reviewer", default);
        first.DecisionsChanged.Should().Be(2);
        first.NotImported.Should().Be(1);
        first.AlreadyImported.Should().Be(1);
        first.RequiresMove.Should().Equal(TestTape("native"));

        // A historical copy elsewhere does not require moving a tape already here.
        await AddBareSource(TestTape("owned"), otherArtist: true);
        var repeat = await sync.AssignAsync(batch, "reviewer", default);
        repeat.DecisionsChanged.Should().Be(0);
        repeat.AlreadyImported.Should().Be(1);
        repeat.RequiresMove.Should().Equal(TestTape("native"));
        (await IntakeSourceKeys()).Should().BeEquivalentTo(TestTape("owned"), TestTape("native"));
    }

    [Test, Category("ArchiveIntake")]
    public async Task ReassignedTapeSkipsTheStaleWriteAndImportsOnlyForItsNewArtist()
    {
        var id = TestTape("assigned");
        using var scope = host.Services.CreateScope();
        var sync = scope.ServiceProvider.GetRequiredService<IntakeLabelSync>();
        var assignment = await AssignExtraTape(sync, id);

        var archive = host.Services.GetRequiredService<ArchiveActivities>();
        var activities = new ActivityEnvironment();
        var context = new ProviderWorkflowContext(
            new ArtistId(artistUuid),
            new IngestionExecution(Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.AddMinutes(1))
        );
        var selection = await activities.RunAsync(() => archive.DiscoverRecordings(context, null));
        selection
            .ObservedIdentifiers.Select(i => i.Value)
            .Should()
            .BeEquivalentTo(TestTape("native"), id);
        var selected = selection.Items.Single(i => i.Id.Value == id);

        var replacement = assignment with
        {
            Action = "new_artist",
            ArtistSlug = null,
            NewArtistName = $"New billing {artistId}",
        };
        await sync.AssignAsync([replacement], "applying-moderator", default);
        var skipped = await activities.RunAsync(() =>
            archive.ImportItem(context, new DiscoveredArchiveItem(selected))
        );
        skipped.Disposition.Should().Be(ItemDisposition.Skipped);
        (await IntakeSourceKeys()).Should().BeEmpty();

        await using var connection = await MigratedTestDatabase.OpenAsync();
        using var csv = new StringWriter();
        await ArtistLabelExport.WriteAsync(connection, csv);
        var reviewed = ArtistLabelDecisionCsv
            .Read(new StringReader(csv.ToString()))
            .Single(x => x.ArchiveIdentifier == id);
        reviewed.Should().Be(replacement);
        (await sync.AssignAsync([reviewed], "reviewer", default)).DecisionsChanged.Should().Be(0);
        var owner = await connection.QuerySingleAsync<Guid>(
            "SELECT artist_uuid FROM norm.archive_item_decisions WHERE ended_at IS NULL AND archive_identifier=@id",
            new { id }
        );
        var handle = await host
            .Services.GetRequiredService<TemporalIngestionClient>()
            .RefreshAsync(new RefreshArchiveArtist(new ArtistId(owner)));
        (await handle.GetResultAsync()).CompletedItems.Should().Be(1);
        (await Import(item: id)).FailedItems.Should().Be(1);

        // Even a later native listing must not create a second owner.
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/")
                ? FixtureMetadata(id)
                : IntakeListing((id, "Fixture"));
        (await Import(item: id)).SkippedItems.Should().Be(1);
        (await IntakeSourceKeys()).Should().BeEmpty();
    }

    [Test, Category("ArchiveIntake")]
    public async Task RefreshImportsOnlyTheArtistsLabels()
    {
        var creator = $"Tyler Childers {artistId}";
        await MapIntakeArtist(creator);
        var correct = TestTape("tyler");
        var wrong = TestTape("food-stamps");
        var listingQuery = "";
        upstream.Respond = uri =>
        {
            if (uri.AbsolutePath.StartsWith("/metadata/"))
            {
                return FixtureMetadata(uri.Segments.Last());
            }
            listingQuery = QueryHelpers.ParseQuery(uri.Query)["q"].ToString();
            return IntakeListing((correct, creator), (wrong, creator + " & The Food Stamps"));
        };

        (await Import()).CompletedItems.Should().Be(1);
        listingQuery
            .Should()
            .Contain("collection:taperssection")
            .And.Contain($"creator:(\"{creator}\")");
        (await IntakeSourceKeys()).Should().Equal(correct);
    }

    [Test, Category("ArchiveIntake")]
    public async Task RefreshSkipsATapeUnderAnotherArtist()
    {
        var creator = $"Shared label {artistId}";
        await MapIntakeArtist(creator);
        var identifier = TestTape("shared");
        await AddBareSource(identifier, otherArtist: true);
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/")
                ? FixtureMetadata(uri.Segments.Last())
                : IntakeListing((identifier, creator));

        (await Import()).CompletedItems.Should().Be(0);
        (await IntakeSourceKeys()).Should().BeEmpty();
    }

    [Test, Category("ArchiveIntake")]
    public async Task TargetedImportRequiresTheArtistsLabel()
    {
        var creator = $"Approved {artistId}";
        await MapIntakeArtist(creator);
        var wrong = TestTape("wrong");
        var shared = TestTape("shared");
        var allowed = TestTape("accepted");
        await AddBareSource(shared, otherArtist: true);
        upstream.Respond = uri =>
        {
            if (uri.AbsolutePath.StartsWith("/metadata/"))
            {
                return FixtureMetadata(uri.Segments.Last());
            }
            var query = QueryHelpers.ParseQuery(uri.Query)["q"].ToString();
            if (query.Contains(wrong, StringComparison.Ordinal))
            {
                return IntakeListing((wrong, "Other Performer"));
            }
            return query.Contains(shared, StringComparison.Ordinal)
                ? IntakeListing((shared, creator))
                : IntakeListing((allowed, creator));
        };

        (await Import(item: wrong)).FailedItems.Should().Be(1);
        (await Import(item: shared)).FailedItems.Should().Be(1);
        (await Import(item: allowed)).CompletedItems.Should().Be(1);
        (await IntakeSourceKeys()).Should().Equal(allowed);
    }

    [Test, Category("ArchiveIntake")]
    public async Task DeletionCheckIgnoresOtherProvidersSources()
    {
        var creator = $"Withdrawal label {artistId}";
        await MapIntakeArtist(creator);
        var withdrawn = TestTape("withdrawn");
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/")
                ? FixtureMetadata(uri.Segments.Last())
                : IntakeListing((withdrawn, creator));
        (await Import()).CompletedItems.Should().Be(1);

        var otherKeys = Enumerable.Range(0, 6).Select(i => TestTape($"other-{i}")).ToArray();
        foreach (var key in otherKeys)
        {
            await AddBareSource(key);
        }

        var checkedKeys = new List<string>();
        upstream.Respond = uri =>
        {
            if (!uri.AbsolutePath.StartsWith("/metadata/"))
            {
                return EmptyListing;
            }
            checkedKeys.Add(uri.Segments.Last());
            return """{"errcode":104}""";
        };
        var client = host.Services.GetRequiredService<Relisten.Ingestion.TemporalIngestionClient>();
        var handle = await client.RefreshAsync(
            new Relisten.Ingestion.RefreshArchiveArtist(new(artistUuid))
        );
        (await handle.GetResultAsync()).FailedItems.Should().Be(0);
        checkedKeys.Should().Equal(withdrawn);
        (await IntakeSourceKeys()).Should().BeEquivalentTo(otherKeys);
    }

    [Category("ArchiveIntake")]
    [TestCase("Phish<br />October 22nd, 1996<br />Madison Square Garden", "1996-10-22")]
    [TestCase("Phish<br />October 22nd, 1996<br />Madison Square Garden", "1996-10-22", true)]
    [TestCase("Phish<br />1/1/2000<br />Master dated 10/22/1996", "2000-01-01")]
    [TestCase("Phish<br />Madison Square Garden<br />Transfer<br />10/22/1996", "2000-01-01")]
    public async Task PhishTapeDateNeedsAgreementFromTheRecordingHeader(
        string description,
        string expectedDate,
        bool alreadyImported = false
    )
    {
        var creator = $"Phish {artistId}";
        await MapIntakeArtist(creator);
        var identifier = $"phish1996-10-22.fixture-{artistId}";
        var details = JObject.Parse(FixtureMetadata(identifier));
        details["metadata"]!["description"] = description;
        var metadataRequests = 0;
        upstream.Respond = uri =>
        {
            if (!uri.AbsolutePath.StartsWith("/metadata/"))
            {
                return IntakeListing((identifier, creator));
            }

            metadataRequests++;
            return details.ToString();
        };

        Guid? showBeforeRepair = null;
        if (alreadyImported)
        {
            (await Import()).CompletedItems.Should().Be(1);
            showBeforeRepair = (await Catalog()).Should().ContainSingle().Which.show_uuid;
        }

        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                "UPDATE artists SET slug = 'phish' WHERE id = @artistId",
                new { artistId }
            )
        );

        (await Import()).CompletedItems.Should().Be(1);
        var dates = await db.WithWriteConnection(c =>
            c.QuerySingleAsync<(string Source, string Show)>(
                """
                SELECT s.display_date, sh.display_date
                FROM sources s JOIN shows sh ON sh.id = s.show_id
                WHERE s.artist_id = @artistId
                """,
                new { artistId }
            )
        );
        dates.Should().Be((expectedDate, expectedDate));
        if (showBeforeRepair is { } priorShow)
        {
            (await Catalog()).Should().ContainSingle().Which.show_uuid.Should().NotBe(priorShow);
        }

        await Import();
        metadataRequests.Should().Be(alreadyImported ? 2 : 1);
    }

    [Test, Category("ArchiveIntake")]
    public async Task TapeWithNoPlayableTracksIsSkipped()
    {
        var creator = $"Filtered label {artistId}";
        await MapIntakeArtist(creator);
        var identifier = TestTape("no-playable");
        var details = JObject.Parse(FixtureMetadata(identifier));
        ((JObject)details["files"]![0]!).Remove("length");
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/")
                ? details.ToString()
                : IntakeListing((identifier, creator));

        var result = await Import();
        result.SkippedItems.Should().Be(1);
        (await IntakeSourceKeys()).Should().BeEmpty();
    }

    [Test, Category("ArchiveIntake")]
    public async Task APlayableTrackSurvivesAMalformedSibling()
    {
        var creator = $"Mixed files {artistId}";
        await MapIntakeArtist(creator);
        var identifier = TestTape("mixed-files");
        var details = JObject.Parse(FixtureMetadata(identifier));
        ((JArray)details["files"]!).Add(
            new JObject { ["format"] = "VBR MP3", ["length"] = "2:03" }
        );
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/")
                ? details.ToString()
                : IntakeListing((identifier, creator));

        (await Import()).CompletedItems.Should().Be(1);
        (await Catalog()).Should().ContainSingle();
    }

    [Test, Category("ArchiveIntake")]
    public async Task RefreshFollowsEveryCreatorVariant()
    {
        var firstCreator = $"Variant {artistId}";
        var secondCreator = $"The {firstCreator}.";
        await MapIntakeArtist(firstCreator, secondCreator);
        var first = TestTape("first-spelling");
        var second = TestTape("second-spelling");
        upstream.Respond = uri =>
        {
            if (uri.AbsolutePath.StartsWith("/metadata/"))
            {
                return FixtureMetadata(uri.Segments.Last());
            }
            var query = QueryHelpers.ParseQuery(uri.Query)["q"].ToString();
            return IntakeListing(
                new[] { (first, firstCreator), (second, secondCreator) }
                    .Where(tape => query.Contains($"\"{tape.Item2}\"", StringComparison.Ordinal))
                    .ToArray()
            );
        };

        (await Import()).CompletedItems.Should().Be(2);
        (await IntakeSourceKeys()).Should().BeEquivalentTo(first, second);
    }

    private async Task<ReviewedArtistLabel> AssignExtraTape(IntakeLabelSync sync, string id)
    {
        var assignment = new ReviewedArtistLabel(
            "",
            "",
            "artist",
            "fixture-" + artistUuid,
            null,
            false,
            "reviewer",
            "A billed set",
            id
        );
        await sync.AssignAsync([assignment], "reviewer", default);
        upstream.Respond = uri =>
        {
            if (uri.AbsolutePath.StartsWith("/metadata/"))
            {
                return FixtureMetadata(uri.Segments.Last());
            }
            var query = QueryHelpers.ParseQuery(uri.Query)["q"].ToString();
            if (query.StartsWith("collection:Fixture"))
            {
                return query.Contains("identifier:")
                    ? IntakeListing()
                    : IntakeListing((TestTape("native"), "Fixture"));
            }
            return IntakeListing((id, "Various Artists"));
        };

        return assignment;
    }

    private async Task<Guid> MapIntakeArtist(params string[] creators)
    {
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                "DELETE FROM artists_upstream_sources WHERE artist_id = @artistId",
                new { artistId }
            )
        );
        var decision = await AddIntakeDecision(
            ArtistLabel.Normalize([creators[0]]),
            "artist",
            artistUuid,
            creators: creators
        );
        await SyncIntake();
        return decision;
    }

    private async Task<Guid> AddIntakeDecision(
        string label,
        string action,
        Guid? artist = null,
        string? name = null,
        string[]? creators = null
    )
    {
        await using var connection = await MigratedTestDatabase.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        var run = await NormStore.BeginAsync(
            connection,
            tx,
            AuthorTypes.Moderator,
            "fixture-reviewer"
        );
        await run.WriteReviewItemsAsync([
            new(
                null,
                label,
                Key: label,
                Subject: ReviewSubjects.Artist,
                Question: ReviewQuestions.Label,
                Refs: new()
                {
                    ["creators"] = System.Text.Json.JsonSerializer.SerializeToNode(
                        creators ?? [label]
                    ),
                }
            ),
        ]);
        var decision = await connection.QuerySingleAsync<Guid>(
            """
            INSERT INTO norm.artist_label_decisions
                (uuid, review_item_uuid, normalized_label, label, action, artist_uuid, new_artist_name, author_type, author_ref, run_uuid)
            SELECT @uuid, uuid, @label, @label, @action, @artist, @name, @authorType, @authorRef, @run
            FROM norm.review_items WHERE subject = 'artist' AND key = @label
            RETURNING uuid
            """,
            new
            {
                uuid = Guid.NewGuid(),
                label,
                action,
                artist,
                name,
                run.AuthorType,
                run.AuthorRef,
                run.Run,
            },
            tx
        );
        await run.FinishAsync();
        await tx.CommitAsync();
        return decision;
    }

    private async Task SyncIntake()
    {
        using var scope = host.Services.CreateScope();
        await scope
            .ServiceProvider.GetRequiredService<IntakeLabelSync>()
            .RunAsync(DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);
    }

    private async Task EndIntakeDecision(Guid decision)
    {
        await using var connection = await MigratedTestDatabase.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await NormStore.BeginAsync(connection, tx, AuthorTypes.Moderator, "fixture-reviewer");
        await connection.ExecuteAsync(
            "UPDATE norm.artist_label_decisions SET ended_at = now() WHERE uuid = @decision",
            new { decision },
            tx
        );
        await tx.CommitAsync();
        await SyncIntake();
    }

    private Task<
        IEnumerable<(
            int Id,
            int Featured,
            bool Listed,
            string Mapping,
            bool MultipleSources,
            bool PerSourceVenues
        )>
    > SyncedArtists(params string[] labels) =>
        db.WithWriteConnection(c =>
            c.QueryAsync<(int, int, bool, string, bool, bool)>(
                """
                SELECT a.id, a.featured, a.listed, mapping.upstream_identifier, f.multiple_sources, f.per_source_venues
                FROM intake_labels l JOIN artists a ON a.id = l.artist_id
                JOIN artists_upstream_sources mapping ON mapping.artist_id = a.id AND mapping.upstream_source_id = 1
                JOIN features f ON f.artist_id = a.id
                WHERE l.normalized_label = ANY(@labels)
                """,
                new { labels }
            )
        );

    private Task AddBareSource(string identifier, bool otherArtist = false) =>
        db.WithWriteConnection(async c =>
        {
            var owner = otherArtist
                ? await c.QuerySingleAsync<int>(
                    "INSERT INTO artists (name, slug, uuid, updated_at) VALUES ('Other', @slug, @uuid, now()) RETURNING id",
                    new { slug = "other-" + Guid.NewGuid(), uuid = Guid.NewGuid() }
                )
                : artistId;
            await c.ExecuteAsync(
                """
                INSERT INTO upstream_sources (id, name) VALUES (2, 'phish.in') ON CONFLICT DO NOTHING;
                WITH source AS (
                    INSERT INTO sources (uuid, artist_id, upstream_identifier, display_date, updated_at, is_soundboard, is_remaster, has_jamcharts)
                    VALUES (@uuid, @owner, @identifier, '2000-01-01', now(), false, false, false) RETURNING id
                )
                INSERT INTO links (source_id, upstream_source_id, url, label, for_source, for_ratings, for_reviews)
                SELECT id, 2, 'https://phish.in/', 'Phish.in', true, false, false FROM source
                """,
                new
                {
                    owner,
                    identifier,
                    uuid = Guid.NewGuid(),
                }
            );
        });

    private Task<IEnumerable<string>> IntakeSourceKeys() =>
        db.WithWriteConnection(c =>
            c.QueryAsync<string>(
                "SELECT upstream_identifier FROM sources WHERE artist_id = @artistId",
                new { artistId }
            )
        );

    private string TestTape(string suffix) => $"intake-{artistId}-{suffix}";

    private static string FixtureMetadata(string identifier) =>
        Metadata("Fixture audio")
            .Replace("fixture-2000-01-01", identifier, StringComparison.Ordinal);

    private static string IntakeListing(params (string Identifier, string Creator)[] tapes) =>
        JsonConvert.SerializeObject(
            new
            {
                responseHeader = new { status = 0 },
                response = new
                {
                    numFound = tapes.Length,
                    start = 0,
                    docs = tapes.Select(tape => new
                    {
                        identifier = tape.Identifier,
                        creator = tape.Creator,
                        date = "2000-01-01T00:00:00Z",
                        addeddate = "2026-07-01T00:00:00Z",
                    }),
                },
            }
        );
}
