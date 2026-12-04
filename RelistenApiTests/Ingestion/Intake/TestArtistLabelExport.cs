using Dapper;
using FluentAssertions;
using Npgsql;
using Relisten.Ingestion.Intake;
using Relisten.Normalization;
using Relisten.Normalization.Artists;

namespace RelistenApiTests.Ingestion.Intake;

[TestFixture]
[Category("LocalIngestion")]
public class TestArtistLabelExport
{
    [Test]
    public async Task ExportRoundTripsThroughFromDecisions()
    {
        MigratedTestDatabase.RequireLocalDatabase();
        await using var db = await MigratedTestDatabase.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        var artist = Guid.NewGuid();
        await db.ExecuteAsync(
            """
            INSERT INTO artists(uuid, name, slug, featured, listed, updated_at)
            VALUES (@artist, 'Existing Act', 'existing-act', 0, false, now())
            """,
            new { artist },
            tx
        );

        ReviewedArtistLabel[] expected =
        [
            new("alias", "Alias", "artist", "existing-act", null, false, "codex", "Same trio."),
            new(
                "new act",
                "New Act",
                "new_artist",
                null,
                "New Act",
                true,
                "codex",
                "Billed as \"New Act\", in both sets."
            ),
            new(
                "venue",
                "Venue",
                "not_a_performer",
                null,
                null,
                false,
                "codex",
                "Different performers."
            ),
        ];
        var run = await NormStore.BeginAsync(db, tx, AuthorTypes.Moderator, "codex");
        foreach (var row in expected)
        {
            await AddDecision(db, tx, run, row, row.ArtistSlug == null ? null : artist);
        }
        var ended = expected[2] with { NormalizedLabel = "old venue", Label = "Old Venue" };
        await AddDecision(db, tx, run, ended, null, ended: true);
        await run.FinishAsync();

        using var output = new StringWriter();
        (await ArtistLabelExport.WriteAsync(db, output, tx)).Should().Be(expected.Length);
        ArtistLabelDecisionCsv.Read(new StringReader(output.ToString())).Should().Equal(expected);
    }

    private static async Task AddDecision(
        NpgsqlConnection db,
        NpgsqlTransaction tx,
        NormStore run,
        ReviewedArtistLabel row,
        Guid? artist,
        bool ended = false
    )
    {
        var review = Guid.NewGuid();
        await db.ExecuteAsync(
            """
            INSERT INTO norm.review_items (uuid, subject, question, key, title, author_type, author_ref, run_uuid)
            VALUES (@review, 'artist', 'label', @NormalizedLabel, @Label, @AuthorType, @AuthorRef, @Run)
            """,
            new
            {
                review,
                row.NormalizedLabel,
                row.Label,
                run.AuthorType,
                run.AuthorRef,
                run.Run,
            },
            tx
        );
        await run.AnswerReviewItemAsync(
            review,
            new() { ["action"] = row.Action, ["reason"] = row.Reason }
        );
        await db.ExecuteAsync(
            """
            INSERT INTO norm.artist_label_decisions
                (uuid, review_item_uuid, normalized_label, label, action, artist_uuid, new_artist_name,
                 promote, ended_at, author_type, author_ref, run_uuid)
            VALUES (gen_random_uuid(), @review, @NormalizedLabel, @Label, @Action, @artist, @NewArtistName,
                    @Promote, CASE WHEN @ended THEN now() END, @AuthorType, @AuthorRef, @Run)
            """,
            new
            {
                review,
                row.NormalizedLabel,
                row.Label,
                row.Action,
                artist,
                row.NewArtistName,
                row.Promote,
                ended,
                run.AuthorType,
                run.AuthorRef,
                run.Run,
            },
            tx
        );
    }
}
