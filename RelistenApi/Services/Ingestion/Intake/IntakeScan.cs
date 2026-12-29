using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Extensions.Logging;
using Npgsql;
using Relisten.Normalization;
using Relisten.Normalization.Artists;
using Relisten.Vendor.ArchiveOrg;

namespace Relisten.Ingestion.Intake;

public sealed record IntakeScanResult(
    int Listed,
    int Waiting,
    int Labels,
    int SkippedModeratorOwned
)
{
    public Dictionary<string, string[]> UnmappedCreators { get; init; } =
        new(StringComparer.Ordinal);
}

public sealed class IntakeScan(INormalizationDatabase database, ILogger<IntakeScan> log)
{
    private const string Author = "archive-intake-scan@1";

    public async Task<IntakeScanResult> RunAsync(
        ArchiveItemScrapeClient client,
        CancellationToken cancellationToken
    )
    {
        List<IntakeItem> items = [];
        foreach (var collection in ArchiveItemScrapeClient.IntakeCollections)
        {
            var listing = await client.ListCollectionAsync(collection, cancellationToken);
            items.AddRange(listing);
            log.LogInformation(
                "Archive intake listed {Listed} items in {Collection}",
                listing.Count,
                collection
            );
        }

        // A short or failed listing must never close questions from the previous scan.
        await using var connection = database.CreateWriteConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var result = await ApplyAsync(connection, transaction, items, cancellationToken, log);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    internal static async Task<IntakeScanResult> ApplyAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<IntakeItem> items,
        CancellationToken cancellationToken,
        ILogger? log = null
    )
    {
        await ReconcileMembershipAsync(connection, transaction, items, cancellationToken);

        // A tape can belong to several collections. Keep every membership above, but
        // count the recording once for review, using the first listing's metadata.
        var recordings = items.DistinctBy(item => item.Identifier).ToArray();
        var state = await ReadCatalogAsync(connection, transaction, recordings, cancellationToken);
        var classified = Classify(recordings, state);
        var run = await NormStore.BeginAsync(
            connection,
            transaction,
            AuthorTypes.Algorithm,
            Author
        );

        await AddCreatorVariantsAsync(
            connection,
            transaction,
            classified.Decided,
            cancellationToken
        );
        var questions = classified
            .Waiting.GroupBy(tape => tape.Label, StringComparer.Ordinal)
            .Select(ReviewQuestion)
            .ToArray();
        var moderatorOwned = await RefreshQueueAsync(
            connection,
            transaction,
            run,
            questions,
            cancellationToken
        );
        await run.FinishAsync();

        ReportWaitingByCollection(items, classified.Waiting, log);
        return new(recordings.Length, classified.Waiting.Count, questions.Length, moderatorOwned)
        {
            UnmappedCreators = CreatorsForNewMappings(classified.Decided, state.MaterializedLabels),
        };
    }

    // All listings are complete here. Review classification skips already imported
    // tapes, but their membership can change without any other metadata changing.
    private static Task ReconcileMembershipAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<IntakeItem> items,
        CancellationToken token
    ) =>
        connection.ExecuteAsync(
            new CommandDefinition(
                """
                WITH listed AS (
                    SELECT identifier, array_agg(DISTINCT collection ORDER BY collection) AS tags
                    FROM unnest(@identifiers, @names) AS item(identifier, collection)
                    GROUP BY identifier
                ), changes AS (
                    SELECT s.id, listed.tags
                    FROM sources s
                    LEFT JOIN listed ON listed.identifier = s.upstream_identifier
                    WHERE (listed.tags IS NOT NULL OR s.upstream_collections && @scanned)
                      AND EXISTS (SELECT FROM links l WHERE l.source_id = s.id AND l.upstream_source_id = 1)
                )
                UPDATE sources s
                SET upstream_collections = ARRAY(
                    SELECT name FROM unnest(s.upstream_collections) name WHERE name <> ALL(@scanned)
                    UNION SELECT unnest(c.tags)
                    ORDER BY 1
                )
                FROM changes c
                WHERE s.id = c.id
                  AND ARRAY(SELECT name FROM unnest(s.upstream_collections) name
                            WHERE name = ANY(@scanned) ORDER BY name)
                      IS DISTINCT FROM coalesce(c.tags, '{}'::text[])
                """,
                new
                {
                    identifiers = items.Select(i => i.Identifier).ToArray(),
                    names = items.Select(i => i.Collection).ToArray(),
                    scanned = ArchiveItemScrapeClient.IntakeCollections,
                },
                transaction,
                cancellationToken: token
            )
        );

    private static void ReportWaitingByCollection(
        IReadOnlyList<IntakeItem> items,
        IReadOnlyList<LabeledTape> waiting,
        ILogger? log
    )
    {
        if (log == null)
        {
            return;
        }

        var labels = waiting.ToDictionary(tape => tape.Item.Identifier, tape => tape.Label);
        foreach (var collection in ArchiveItemScrapeClient.IntakeCollections)
        {
            var pending = items
                .Where(item => item.Collection == collection)
                .Select(item => labels.GetValueOrDefault(item.Identifier))
                .OfType<string>()
                .ToArray();

            log.LogInformation(
                "Archive intake has {Waiting} items waiting in {Collection} across {Labels} labels",
                pending.Length,
                collection,
                pending.Distinct().Count()
            );
        }
    }

    // Sync needs variants from this scan even before a just-approved label has a mapping.
    private static Dictionary<string, string[]> CreatorsForNewMappings(
        IReadOnlyList<LabeledTape> decided,
        HashSet<string> materializedLabels
    ) =>
        decided
            .Where(tape => !materializedLabels.Contains(tape.Label))
            .GroupBy(tape => tape.Label, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group =>
                    group
                        .Select(tape => ArtistLabel.RawCreator(tape.Item.Creators))
                        .Distinct(StringComparer.Ordinal)
                        .ToArray(),
                StringComparer.Ordinal
            );

    private static async Task<CatalogState> ReadCatalogAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<IntakeItem> items,
        CancellationToken cancellationToken
    )
    {
        using var result = await connection.QueryMultipleAsync(
            new CommandDefinition(
                """
                SELECT upstream_identifier FROM sources WHERE upstream_identifier = ANY(@identifiers)
                UNION
                SELECT archive_identifier FROM norm.archive_item_decisions
                WHERE ended_at IS NULL AND archive_identifier = ANY(@identifiers);

                SELECT a.name FROM artists a JOIN artists_upstream_sources mapping ON mapping.artist_id = a.id
                WHERE mapping.upstream_source_id = 1 AND mapping.upstream_identifier IS DISTINCT FROM @intake;

                SELECT normalized_label FROM norm.artist_label_decisions WHERE ended_at IS NULL;

                SELECT l.normalized_label FROM intake_labels l
                JOIN norm.artist_label_decisions d ON d.uuid = l.decision_uuid WHERE d.ended_at IS NULL;
                """,
                new
                {
                    identifiers = items.Select(item => item.Identifier).ToArray(),
                    intake = ArchiveItemScrapeClient.TapersSection,
                },
                transaction,
                cancellationToken: cancellationToken
            )
        );
        var imported = (await result.ReadAsync<string>()).ToHashSet(StringComparer.Ordinal);
        var nativeLabels = (await result.ReadAsync<string>())
            .Select(name => ArtistLabel.Normalize([name]))
            .ToHashSet(StringComparer.Ordinal);
        var decided = (await result.ReadAsync<string>()).ToHashSet(StringComparer.Ordinal);
        var materialized = (await result.ReadAsync<string>()).ToHashSet(StringComparer.Ordinal);
        return new(imported, nativeLabels, decided, materialized);
    }

    private static (List<LabeledTape> Waiting, List<LabeledTape> Decided) Classify(
        IReadOnlyList<IntakeItem> items,
        CatalogState catalog
    )
    {
        List<LabeledTape> waiting = [];
        List<LabeledTape> decided = [];
        foreach (var item in items)
        {
            if (catalog.Imported.Contains(item.Identifier))
            {
                continue;
            }

            var label = ArtistLabel.Normalize(item.Creators);
            if (catalog.NativeLabels.Contains(label))
            {
                continue;
            }

            var tape = new LabeledTape(label, item);
            if (catalog.DecidedLabels.Contains(label))
            {
                decided.Add(tape);
            }
            else
            {
                waiting.Add(tape);
            }
        }
        return (waiting, decided);
    }

    private static ReviewRecord ReviewQuestion(IGrouping<string, LabeledTape> label)
    {
        var tapes = label
            .Select(tape => tape.Item)
            .OrderBy(item => item.Date ?? DateOnly.MaxValue)
            .ThenBy(item => item.Identifier, StringComparer.Ordinal)
            .ThenBy(item => item.Collection, StringComparer.Ordinal)
            .ToArray();
        var display = ArtistLabel.Display(tapes[0].Creators);
        var creators = tapes
            .Select(item => ArtistLabel.RawCreator(item.Creators))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var examples = tapes
            .Take(25)
            .Select(item => new
            {
                collection = item.Collection,
                identifier = item.Identifier,
                date = item.Date,
                title = item.Title,
                venue = item.Venue,
                coverage = item.Coverage,
            });
        return new(
            null,
            display,
            Key: label.Key,
            Shows: tapes.Length,
            Subject: ReviewSubjects.Artist,
            Question: ReviewQuestions.Label,
            Refs: new JsonObject
            {
                ["label"] = display,
                ["creators"] = JsonSerializer.SerializeToNode(creators),
                ["items"] = JsonSerializer.SerializeToNode(examples),
            }
        );
    }

    private static Task AddCreatorVariantsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<LabeledTape> tapes,
        CancellationToken cancellationToken
    )
    {
        var variants = tapes
            .Select(tape => (tape.Label, Creator: ArtistLabel.RawCreator(tape.Item.Creators)))
            .Distinct()
            .ToArray();
        return connection.ExecuteAsync(
            new CommandDefinition(
                """
                WITH observed AS (
                    SELECT label, array_agg(creator) AS creators
                    FROM unnest(@labels, @creators) AS tape(label, creator) GROUP BY label
                )
                UPDATE intake_labels target SET creators = ARRAY(
                    SELECT DISTINCT creator FROM unnest(target.creators || observed.creators) AS t(creator) ORDER BY creator
                )
                FROM observed, norm.artist_label_decisions decision
                WHERE target.normalized_label = observed.label AND target.decision_uuid = decision.uuid
                  AND decision.ended_at IS NULL AND NOT target.creators @> observed.creators
                """,
                new
                {
                    labels = variants.Select(variant => variant.Label).ToArray(),
                    creators = variants.Select(variant => variant.Creator).ToArray(),
                },
                transaction,
                cancellationToken: cancellationToken
            )
        );
    }

    private static async Task<int> RefreshQueueAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        NormStore run,
        ReviewRecord[] questions,
        CancellationToken cancellationToken
    )
    {
        var keys = questions.Select(question => question.Key).ToArray();
        var args = new
        {
            keys,
            run.AuthorRef,
            run.AuthorType,
            run.Run,
        };

        // Only the scan's own superseded items can be reactivated by a scan.
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE norm.review_items
                SET resolved_at = NULL, resolved_by = NULL, resolution = NULL,
                    author_type = @AuthorType, author_ref = @AuthorRef, run_uuid = @Run, updated_at = clock_timestamp()
                WHERE subject = 'artist' AND key = ANY(@keys) AND resolution = 'superseded'
                  AND resolved_by = @AuthorRef AND author_type NOT IN ('user', 'moderator')
                """,
                args,
                transaction,
                cancellationToken: cancellationToken
            )
        );

        cancellationToken.ThrowIfCancellationRequested();
        await run.WriteReviewItemsAsync(questions);

        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE norm.review_items
                SET resolved_at = clock_timestamp(), resolved_by = @AuthorRef, resolution = 'superseded',
                    proposal = NULL, confidence = NULL,
                    author_type = @AuthorType, author_ref = @AuthorRef, run_uuid = @Run, updated_at = clock_timestamp()
                WHERE subject = 'artist' AND NOT key = ANY(@keys)
                  AND resolved_at IS NULL AND author_type NOT IN ('user', 'moderator')
                """,
                args,
                transaction,
                cancellationToken: cancellationToken
            )
        );
        return await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(
                """
                SELECT count(*)::int FROM norm.review_items
                WHERE subject = 'artist' AND resolved_at IS NULL AND author_type IN ('user', 'moderator')
                """,
                transaction: transaction,
                cancellationToken: cancellationToken
            )
        );
    }

    private sealed record CatalogState(
        HashSet<string> Imported,
        HashSet<string> NativeLabels,
        HashSet<string> DecidedLabels,
        HashSet<string> MaterializedLabels
    );

    private sealed record LabeledTape(string Label, IntakeItem Item);
}
