using Dapper;
using Npgsql;
using Relisten.Normalization;

namespace RelistenApiTests.Normalization;

[TestFixture]
[Category("LocalIngestion")]
public class TestArtistLabelSchema
{
    private const string Label = "tyler childers";
    private NpgsqlConnection db = null!;
    private NpgsqlTransaction tx = null!;

    [SetUp]
    public async Task Open()
    {
        MigratedTestDatabase.RequireLocalDatabase();
        db = await MigratedTestDatabase.OpenAsync();
        tx = await db.BeginTransactionAsync();
    }

    [TearDown]
    public async Task Close()
    {
        if (db != null)
        {
            await tx.DisposeAsync();
            await db.DisposeAsync();
        }
    }

    [Test]
    public async Task OneActiveDecisionPerLabel()
    {
        var run = await NormStore.BeginAsync(db, tx, AuthorTypes.Moderator, "reviewer");
        var item = await InsertReviewItem(run);
        var decision = await InsertDecision(run, item);

        await tx.SaveAsync("before_duplicate");
        var error = Assert.ThrowsAsync<PostgresException>(() => InsertDecision(run, item));
        Assert.That(error!.SqlState, Is.EqualTo(PostgresErrorCodes.UniqueViolation));
        await tx.RollbackAsync("before_duplicate");

        await db.ExecuteAsync(
            "UPDATE norm.artist_label_decisions SET ended_at = now() WHERE uuid = @decision",
            new { decision },
            tx
        );
        await InsertDecision(run, item);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OneArtistReviewItemPerKey(bool resolved)
    {
        var run = await NormStore.BeginAsync(db, tx, AuthorTypes.Algorithm, "scan");
        await InsertReviewItem(run, resolved);

        var error = Assert.ThrowsAsync<PostgresException>(() => InsertReviewItem(run));
        Assert.That(error!.SqlState, Is.EqualTo(PostgresErrorCodes.UniqueViolation));
    }

    [Test]
    public async Task MachineCannotChangeAModeratorDecision()
    {
        var run = await NormStore.BeginAsync(db, tx, AuthorTypes.Moderator, "reviewer");
        var decision = await InsertDecision(run, await InsertReviewItem(run));
        await NormStore.BeginAsync(db, tx, AuthorTypes.Importer, "importer");

        var error = Assert.ThrowsAsync<PostgresException>(() =>
            db.ExecuteAsync(
                "UPDATE norm.artist_label_decisions SET ended_at = now() WHERE uuid = @decision",
                new { decision },
                tx
            )
        );
        Assert.That(error!.MessageText, Does.Contain("was set by a person"));
    }

    private Task<Guid> InsertReviewItem(NormStore run, bool resolved = false) =>
        db.QuerySingleAsync<Guid>(
            """
            INSERT INTO norm.review_items
                (uuid, subject, question, key, title, resolved_at, resolved_by, run_uuid, author_type, author_ref)
            VALUES (@uuid, 'artist', 'label', @label, 'Tyler Childers',
                    CASE WHEN @resolved THEN now() END, CASE WHEN @resolved THEN @authorRef END,
                    @run, @authorType, @authorRef)
            RETURNING uuid
            """,
            new
            {
                uuid = Guid.CreateVersion7(),
                label = Label,
                resolved,
                run.Run,
                run.AuthorType,
                run.AuthorRef,
            },
            tx
        );

    private Task<Guid> InsertDecision(NormStore run, Guid item) =>
        db.QuerySingleAsync<Guid>(
            """
            INSERT INTO norm.artist_label_decisions
                (uuid, review_item_uuid, normalized_label, label, action, run_uuid, author_type, author_ref)
            VALUES (@uuid, @item, @label, 'Tyler Childers', 'not_a_performer', @run, @authorType, @authorRef)
            RETURNING uuid
            """,
            new
            {
                uuid = Guid.CreateVersion7(),
                item,
                label = Label,
                run.Run,
                run.AuthorType,
                run.AuthorRef,
            },
            tx
        );
}
