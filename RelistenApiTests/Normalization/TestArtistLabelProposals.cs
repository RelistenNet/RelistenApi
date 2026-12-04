using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;
using Npgsql;
using Relisten.Normalization;
using Relisten.Normalization.Artists;
using Relisten.Normalization.Songs;
using Relisten.Normalization.Temporal;
using Temporalio.Testing;
using Temporalio.Worker;

namespace RelistenApiTests.Normalization;

[TestFixture]
[Category("LocalIngestion")]
public class TestArtistLabelProposals
{
    private NpgsqlConnection db = null!;
    private ArtistLabelProposals proposals = null!;
    private readonly CancellationToken token = CancellationToken.None;

    [SetUp]
    public async Task Open()
    {
        MigratedTestDatabase.RequireLocalDatabase();
        db = await MigratedTestDatabase.OpenAsync();
        proposals = new ArtistLabelProposals(new TestDatabase());
    }

    [TearDown]
    public async Task Close()
    {
        if (db != null)
        {
            await db.DisposeAsync();
        }
    }

    [Test]
    public async Task ExactNameProposesThatArtistWithFullConfidence()
    {
        var artist = await AddArtist("The Jam-Forward Four", "jam-forward-four");
        var item = await AddItem("jamforward four", "Jam-Forward Four");

        var result = await proposals.ApplyExactPageAsync(null, ["jamforward four"], token);

        result.Written.Should().Be(1);
        var row = await ReadItem(item);
        ((Guid?)row.Proposal!["artist"]).Should().Be(artist);
        ((string?)row.Proposal["action"]).Should().Be("artist");
        row.AuthorType.Should().Be("algorithm");
        row.Confidence.Should().Be(1);
    }

    [Test]
    public async Task ModelProposalOutsideTheCandidatesIsDiscarded()
    {
        var outsider = await AddArtist("Quartet on Mars", "quartet-on-mars", "QuartetOnMars");
        var item = await AddItem("quartets mars", "Quartets Mars");
        var model = new LabelModel(_ => Answer("quartets mars", "artist", artist: outsider));

        var result = await RunModel(model, item);

        result.Written.Should().Be(0);
        (await ReadItem(item)).Proposal.Should().BeNull();
        var outcome = await db.QuerySingleAsync<string>(
            "SELECT outcome::text FROM norm.model_calls WHERE provider_request_id = @requestId",
            new { model.RequestId }
        );
        ((string?)JsonNode.Parse(outcome)!["rejected"]!["quartets mars"]!)
            .Should()
            .Be("outside_candidates");
    }

    [Test]
    public async Task ModelCannotProposeANativeArchiveActAsANewArtist()
    {
        await AddArtist("The Harbor-Point Trio", "harbor-point-trio", "HarborPointTrio");
        var item = await AddItem("harborpint trio", "Harborpint Trio");
        var model = new LabelModel(_ =>
            Answer("harborpint trio", "new_artist", name: "Harborpoint Trio")
        );

        (await RunModel(model, item)).Written.Should().Be(0);
        (await ReadItem(item)).Proposal.Should().BeNull();
        var outcome = await db.QuerySingleAsync<string>(
            "SELECT outcome::text FROM norm.model_calls WHERE provider_request_id = @requestId",
            new { model.RequestId }
        );
        ((string?)JsonNode.Parse(outcome)!["rejected"]!["harborpint trio"]!)
            .Should()
            .Be("native_artist_name");
    }

    [Test]
    public async Task ReviewedLabelCannotProposeANativeArchiveActAsANewArtist()
    {
        await AddArtist("The Bridge-Pond Duo", "bridge-pond-duo", "BridgePondDuo");
        var item = await AddItem("brdgepond duo", "Brdgepond Duo");
        var rows = ArtistLabelDecisionCsv.Read(
            new StringReader(
                """
                normalized_label,label,action,artist_slug,new_artist_name,promote,author_ref,reason
                brdgepond duo,Brdgepond Duo,new_artist,,Bridgepond Duo,false,reviewer,Correct the spelling
                """
            )
        );

        var result = await proposals.ApplyReviewedAsync(rows, token);

        result.Written.Should().Be(0);
        result.NativeArtistLabels.Should().Equal("brdgepond duo");
        (await ReadItem(item)).Proposal.Should().BeNull();
    }

    [Test]
    public async Task ProposalsNeverWriteDecisions()
    {
        var item = await AddItem("south river four", "South River Four");
        var model = new LabelModel(_ =>
            Answer("south river four", "new_artist", name: "South River Four")
        );

        var result = await RunModel(model, item);

        result.Written.Should().Be(1);
        var row = await ReadItem(item);
        ((string?)row.Proposal!["name"]).Should().Be("South River Four");
        row.AuthorType.Should().Be("llm");
        row.Answer.Should().BeNull();
        row.ResolvedAt.Should().BeNull();
        (
            await db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM norm.artist_label_decisions WHERE review_item_uuid = @item",
                new { item }
            )
        )
            .Should()
            .Be(0);
    }

    [Test]
    public async Task ArchiveArtistIsNeverACandidate()
    {
        var native = await AddArtist("North Ferry Ensemble", "north-ferry", "NorthFerryEnsemble");
        var intake = await AddArtist("North Ferry Trio", "north-ferry-trio", "taperssection");
        var item = await AddItem("north ferry ensemble", "North Ferry Ensemble");
        var model = new LabelModel(request =>
        {
            var candidates = request["labels"]![0]!["candidates"]!.AsArray();
            candidates
                .Select(candidate => (Guid)candidate!["artist"]!)
                .Should()
                .Contain(intake)
                .And.NotContain(native);
            return Answer("north ferry ensemble", "artist", artist: intake);
        });

        (await proposals.ApplyExactPageAsync(null, ["north ferry ensemble"], token))
            .Written.Should()
            .Be(0);
        (await RunModel(model, item)).Written.Should().Be(1);
        ((Guid?)(await ReadItem(item)).Proposal!["artist"]).Should().Be(intake);
    }

    [Test]
    public async Task SheetPromotionsCarryPromote()
    {
        var pav = await AddItem("pavement", "Pavement");
        var live = await AddItem("live", "Līve");
        var various = await AddItem("various artists", "Various Artists");
        var califone = await AddItem("califone", "Califone");
        await AddArtist("Pavement", "fixture-pavement");
        var model = new LabelModel(_ => Answer("live", "new_artist", name: "Live"));

        await proposals.ApplyExactPageAsync(null, ["pavement", "live", "various artists"], token);
        await RunModel(model, live);

        ((bool?)(await ReadItem(pav)).Proposal!["promote"]).Should().BeTrue();
        ((bool?)(await ReadItem(live)).Proposal!["promote"]).Should().BeTrue();
        var dismissal = await ReadItem(various);
        ((string?)dismissal.Proposal!["action"]).Should().Be("not_a_performer");
        ((bool?)dismissal.Proposal["promote"]).Should().BeFalse();
        dismissal.AuthorType.Should().Be("algorithm");

        var modelDismissal = new LabelModel(_ => Answer("califone", "not_a_performer"));
        (await RunModel(modelDismissal, califone)).Written.Should().Be(0);
        (await ReadItem(califone)).Proposal.Should().BeNull();
    }

    [Test]
    public async Task ReviewedLabelsBecomeFullConfidenceProposals()
    {
        var artist = await AddArtist("Needle Lake Band", "needle-lake-band");
        var found = await AddItem("needle lake", "Needle Lake");
        var missing = await AddItem("alder fish", "Alder Fish");
        var added = await AddItem("cedar berry", "Cedar Berry");
        var dismissed = await AddItem("bolts and nails", "Bolts & Nails");
        var rows = ArtistLabelDecisionCsv.Read(
            new StringReader(
                """
                normalized_label,label,action,artist_slug,new_artist_name,promote,author_ref,reason
                needle lake,Needle Lake,artist,needle-lake-band,,true,reviewer,"Same band, shorter credit"
                alder fish,Alder Fish,artist,missing-artist,,false,reviewer,No longer listed
                cedar berry,Cedar Berry,new_artist,,The Cedar Berry,false,reviewer,Local band
                bolts and nails,Bolts & Nails,not_a_performer,,,false,reviewer,Concert title
                """
            )
        );

        var result = await proposals.ApplyReviewedAsync(rows, token);

        result.Written.Should().Be(3);
        result.UnknownArtistSlugs.Should().Equal("missing-artist");
        var row = await ReadItem(found);
        ((Guid?)row.Proposal!["artist"]).Should().Be(artist);
        ((bool?)row.Proposal["promote"]).Should().BeTrue();
        ((string?)row.Proposal["reason"])
            .Should()
            .Be("reviewed locally by reviewer: Same band, shorter credit");
        row.AuthorType.Should().Be("algorithm");
        row.Confidence.Should().Be(1);
        (await ReadItem(missing)).Proposal.Should().BeNull();
        ((string?)(await ReadItem(added)).Proposal!["name"]).Should().Be("The Cedar Berry");
        ((string?)(await ReadItem(dismissed)).Proposal!["action"]).Should().Be("not_a_performer");
    }

    [Test]
    public async Task VariantLabelProposesThePendingNewArtist()
    {
        var known = await AddItem("allman brothers band", "Allman Brothers Band");
        var variant = await AddItem("allman brother band", "Allman Brother Band");
        await RunModel(
            new LabelModel(_ =>
                Answer("allman brothers band", "new_artist", name: "The Allman Brothers Band")
            ),
            known
        );
        var model = new LabelModel(request =>
        {
            request["labels"]![0]!["pending_names"]!
                .AsArray()
                .Select(name => (string)name!)
                .Should()
                .Contain("The Allman Brothers Band");
            return Answer("allman brother band", "new_artist", name: "The Allman Brothers Band");
        });

        (await RunModel(model, variant)).Written.Should().Be(1);
        ((string?)(await ReadItem(variant)).Proposal!["name"])
            .Should()
            .Be("The Allman Brothers Band");
    }

    [Test]
    public async Task LateModelReplyLeavesTheAnswerAlone()
    {
        var item = await AddItem("open harbor", "Open Harbor");
        var model = new LabelModel(_ => Answer("open harbor", "new_artist", name: "Open Harbor"));
        model.BeforeReply = async () =>
        {
            await using var tx = await db.BeginTransactionAsync();
            var run = await NormStore.BeginAsync(
                db,
                tx,
                AuthorTypes.Moderator,
                "fixture-moderator"
            );
            await run.AnswerReviewItemAsync(
                item,
                new JsonObject { ["action"] = "not_a_performer" }
            );
            await run.FinishAsync();
            await tx.CommitAsync();
        };

        (await RunModel(model, item)).Written.Should().Be(0);

        var row = await ReadItem(item);
        row.Proposal.Should().BeNull();
        ((string?)row.Answer!["action"]).Should().Be("not_a_performer");
        row.AuthorType.Should().Be("moderator");
    }

    [Test]
    public async Task ModelReplyCannotUseEvidenceThatTheScanReplaced()
    {
        var item = await AddItem("maple bridge band", "Maple Bridge Band");
        var model = new LabelModel(_ =>
            Answer("maple bridge band", "new_artist", name: "Maple Bridge Band")
        );
        model.BeforeReply = () => AddItem("maple bridge band", "The Maple Bridge Band");

        (await RunModel(model, item)).Written.Should().Be(0);

        var row = await ReadItem(item);
        row.Proposal.Should().BeNull();
        row.ResolvedAt.Should().BeNull();
    }

    [Test]
    public async Task WorkflowCountsAFailedCallAndContinuesWithTheNextPage()
    {
        var keys = Enumerable.Range(1, 101).Select(i => $"fixture band number {i}").ToArray();
        foreach (var key in keys)
        {
            await AddItem(key, key);
        }
        var asked = new List<string[]>();
        var model = new LabelModel(request =>
        {
            var batch = request["labels"]!
                .AsArray()
                .Select(label => (string)label!["key"]!)
                .ToArray();
            asked.Add(batch);
            return asked.Count == 1
                ? throw new InvalidOperationException("Fixture model call failed")
                : Answer(batch[0], "new_artist", name: "Recovered Band");
        });
        await using var temporal = await WorkflowEnvironment.StartLocalAsync();
        using var workflows = new TemporalWorker(
            temporal.Client,
            new TemporalWorkerOptions(
                NormalizationQueues.Workflows
            ).AddWorkflow<ArtistLabelWorkflow>()
        );
        using var database = new TemporalWorker(
            temporal.Client,
            new TemporalWorkerOptions(NormalizationQueues.Database).AddAllActivities(
                new ArtistLabelActivities(proposals, new ArtistLabelLlm(new TestDatabase(), model))
            )
        );

        var result = await workflows.ExecuteAsync(() =>
            database.ExecuteAsync(async () =>
            {
                var workflow = await new NormalizationClient(
                    temporal.Client
                ).ProposeArtistLabelsAsync(new(MaxChunks: 2, Reask: keys));
                return await workflow.GetResultAsync().WaitAsync(TimeSpan.FromSeconds(30));
            })
        );

        result.Chunks.Should().Be(2);
        result.FailedChunks.Should().Be(1);
        result.ModelProposals.Should().Be(1);
        asked.Select(batch => batch.Length).Should().Equal(50, 50);
        asked.SelectMany(batch => batch).Should().OnlyHaveUniqueItems();
    }

    private Task<ArtistLabelChunkResult> RunModel(LabelModel model, Guid item) =>
        new ArtistLabelLlm(new TestDatabase(), model).RunChunkAsync([item], token);

    private async Task<Guid> AddArtist(string name, string slug, string? collection = null)
    {
        var uuid = Guid.NewGuid();
        var artist = await db.QuerySingleAsync<int>(
            "INSERT INTO artists (uuid, name, slug, updated_at) VALUES (@uuid, @name, @slug, now()) RETURNING id",
            new
            {
                uuid,
                name,
                slug,
            }
        );
        if (collection != null)
        {
            await db.ExecuteAsync(
                """
                INSERT INTO upstream_sources (id, name) VALUES (1, 'archive.org') ON CONFLICT DO NOTHING;
                INSERT INTO artists_upstream_sources (artist_id, upstream_source_id, upstream_identifier) VALUES (@artist, 1, @collection);
                """,
                new { artist, collection }
            );
        }
        return uuid;
    }

    private async Task<Guid> AddItem(string key, string label)
    {
        await using var tx = await db.BeginTransactionAsync();
        var run = await NormStore.BeginAsync(db, tx, AuthorTypes.Algorithm, "fixture-scan");
        await run.WriteReviewItemsAsync([
            new ReviewRecord(
                null,
                label,
                Key: key,
                Subject: ReviewSubjects.Artist,
                Question: ReviewQuestions.Label,
                Refs: new JsonObject
                {
                    ["label"] = label,
                    ["items"] = new JsonArray(new JsonObject { ["title"] = "Show" }),
                }
            ),
        ]);
        var item = await db.QuerySingleAsync<Guid>(
            "SELECT uuid FROM norm.review_items WHERE subject = 'artist' AND key = @key",
            new { key },
            tx
        );
        await run.FinishAsync();
        await tx.CommitAsync();
        return item;
    }

    private async Task<(
        JsonNode? Proposal,
        JsonNode? Answer,
        string AuthorType,
        float? Confidence,
        DateTime? ResolvedAt
    )> ReadItem(Guid item)
    {
        var row = await db.QuerySingleAsync<(
            string? Proposal,
            string? Answer,
            string AuthorType,
            float? Confidence,
            DateTime? ResolvedAt
        )>(
            "SELECT proposal, answer::text, author_type, confidence, resolved_at FROM norm.review_items WHERE uuid = @item",
            new { item }
        );
        return (
            row.Proposal == null ? null : JsonNode.Parse(row.Proposal),
            row.Answer == null ? null : JsonNode.Parse(row.Answer),
            row.AuthorType,
            row.Confidence,
            row.ResolvedAt
        );
    }

    private static JsonObject Answer(
        string key,
        string action,
        string? name = null,
        Guid? artist = null
    ) =>
        new()
        {
            ["key"] = key,
            ["action"] = action,
            ["name"] = name,
            ["artist"] = artist,
            ["reason"] = "Fixture evidence",
            ["confidence"] = 0.95f,
        };

    private sealed class TestDatabase : INormalizationDatabase
    {
        public NpgsqlConnection CreateWriteConnection() => new(LocalTestDatabase.ConnectionString);
    }

    private sealed class LabelModel(Func<JsonNode, JsonObject> reply) : ICatalogueModel
    {
        public string ModelId => "fixture-artists";
        public string RequestId { get; } = Guid.NewGuid().ToString();
        public Func<Task>? BeforeReply { get; set; }

        public async Task<ModelReply> CompleteAsync(
            string instructions,
            string data,
            string schemaName,
            string schemaJson,
            CancellationToken cancellationToken
        )
        {
            if (BeforeReply != null)
            {
                await BeforeReply();
            }
            var json = new JsonObject { ["labels"] = new JsonArray(reply(JsonNode.Parse(data)!)) };
            return new ModelReply(json.ToJsonString(), 100, 20) { RequestId = RequestId };
        }
    }
}
