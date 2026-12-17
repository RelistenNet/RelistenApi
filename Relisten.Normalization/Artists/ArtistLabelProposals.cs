using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Npgsql;

namespace Relisten.Normalization.Artists;

public sealed record ArtistExactPage(
    Guid? After,
    int Written,
    int SkippedModeratorOwned,
    Guid[] Settled
);

public sealed record ReviewedArtistLabelResult(
    int Written,
    int SkippedModeratorOwned,
    string[] UnknownArtistSlugs,
    string[] IneligibleArtistSlugs,
    string[] NativeArtistLabels
);

internal sealed record ArtistReviewItem(
    Guid Uuid,
    string Key,
    DateTime UpdatedAt,
    string Title,
    string? Examples,
    bool HumanOwned
);

internal sealed record ArtistProposal(
    string Action,
    Guid? Artist,
    string? Name,
    bool Promote,
    string Reason
)
{
    public const string Existing = "artist";
    public const string New = "new_artist";
    public const string Dismiss = "not_a_performer";

    public static bool ValidAction(string action, string? artist, string? name, bool promote) =>
        action switch
        {
            Existing => artist != null && name == null,
            New => artist == null && name != null,
            Dismiss => artist == null && name == null && !promote,
            _ => false,
        };
}

internal sealed record ArtistProposalWrite(
    ArtistReviewItem Item,
    ArtistProposal Proposal,
    float Confidence
);

internal sealed record ArtistProposalWrites(
    Guid? Run,
    string[] Written,
    Dictionary<string, string> Rejected,
    Dictionary<string, string> Skipped
);

/// Writes proposals to the open review queue. The moderator is the only source of decisions.
public sealed class ArtistLabelProposals(INormalizationDatabase db)
{
    private static readonly JsonSerializerOptions ProposalJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal const int ExactPageSize = 250;
    internal const string AlgorithmAuthor = ArtistLabelLlm.PromptVersion;
    internal const string ReviewedAuthor = AlgorithmAuthor + "+reviewed-decisions";

    internal const string OpenLabels =
        "subject = 'artist' AND question = 'label' AND resolved_at IS NULL";
    internal const string MachineOwners = "author_type NOT IN ('user', 'moderator')";

    // An existing intake mapping is eligible. Every other Archive mapping belongs to the
    // artist's own collection, even when a label tries to propose the act as a new artist.
    internal const string EligibleArtist = "NOT " + HasNativeArchiveMapping;
    private const string HasNativeArchiveMapping = """
        EXISTS (
            SELECT 1 FROM artists_upstream_sources mapping
            WHERE mapping.artist_id = artist.id AND mapping.upstream_source_id = 1
              AND mapping.upstream_identifier IS DISTINCT FROM 'taperssection'
        )
        """;

    public async Task<ArtistExactPage> ApplyExactPageAsync(
        Guid? after,
        string[]? only,
        CancellationToken token
    )
    {
        await using var connection = db.CreateWriteConnection();
        await connection.OpenAsync(token);
        var items = (
            await connection.QueryAsync<ArtistReviewItem>(
                new CommandDefinition(
                    $"""
                    SELECT uuid, key, updated_at AS UpdatedAt, title, NULL::text AS Examples,
                           NOT ({MachineOwners}) AS HumanOwned
                    FROM norm.review_items
                    WHERE {OpenLabels} AND (@after::uuid IS NULL OR uuid > @after)
                      AND ((@only::text[] IS NULL AND (proposal IS NULL OR NOT ({MachineOwners}))) OR key = ANY(@only))
                    ORDER BY uuid LIMIT {ExactPageSize}
                    """,
                    new { after, only },
                    cancellationToken: token
                )
            )
        ).ToArray();
        if (items.Length == 0)
        {
            return new(null, 0, 0, []);
        }

        var eligible = await connection.QueryAsync<(Guid Uuid, string Name)>(
            new CommandDefinition(
                $"SELECT uuid, name FROM artists artist WHERE {EligibleArtist}",
                cancellationToken: token
            )
        );
        var exact = eligible
            .GroupBy(artist => ArtistLabel.Normalize([artist.Name]), StringComparer.Ordinal)
            .Where(group => group.Key != ArtistLabel.Missing && group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Uuid, StringComparer.Ordinal);
        var proposals = new List<ArtistProposalWrite>();
        foreach (var item in items.Where(item => !item.HumanOwned))
        {
            var sheet = ArtistPromotionSheet.Find(item.Key);
            var proposal =
                sheet?.DismissalReason is { } reason
                    ? new ArtistProposal(ArtistProposal.Dismiss, null, null, false, reason)
                : exact.TryGetValue(item.Key, out var uuid)
                    ? new ArtistProposal(
                        ArtistProposal.Existing,
                        uuid,
                        null,
                        sheet?.Promote == true,
                        "Exact normalized artist name"
                    )
                : null;
            if (proposal != null)
            {
                proposals.Add(new(item, proposal, 1));
            }
        }

        await using var tx = await connection.BeginTransactionAsync(token);
        var result = await WriteAsync(
            connection,
            tx,
            proposals,
            AuthorTypes.Algorithm,
            AlgorithmAuthor,
            token
        );
        await tx.CommitAsync(token);
        var settled =
            only == null
                ? []
                : proposals
                    .Where(p =>
                        !result.Skipped.ContainsKey(p.Item.Key)
                        && !result.Rejected.ContainsKey(p.Item.Key)
                    )
                    .Select(p => p.Item.Uuid)
                    .ToArray();
        return new(
            items[^1].Uuid,
            result.Written.Length,
            items.Count(item => item.HumanOwned),
            settled
        );
    }

    public async Task<ReviewedArtistLabelResult> ApplyReviewedAsync(
        IReadOnlyList<ReviewedArtistLabel> rows,
        CancellationToken token
    )
    {
        await using var connection = db.CreateWriteConnection();
        await connection.OpenAsync(token);
        var keys = rows.Select(row => row.NormalizedLabel).ToArray();
        var items = (
            await connection.QueryAsync<ArtistReviewItem>(
                new CommandDefinition(
                    $"""
                    SELECT uuid, key, updated_at AS UpdatedAt, title, NULL::text AS Examples,
                           NOT ({MachineOwners}) AS HumanOwned
                    FROM norm.review_items WHERE {OpenLabels} AND key = ANY(@keys)
                    """,
                    new { keys },
                    cancellationToken: token
                )
            )
        ).ToDictionary(item => item.Key, StringComparer.Ordinal);
        var slugs = rows.Select(row => row.ArtistSlug).OfType<string>().Distinct().ToArray();
        var artists = (
            await connection.QueryAsync<(Guid Uuid, string Slug)>(
                new CommandDefinition(
                    "SELECT uuid, slug FROM artists WHERE slug = ANY(@slugs)",
                    new { slugs },
                    cancellationToken: token
                )
            )
        ).ToDictionary(artist => artist.Slug, artist => artist.Uuid, StringComparer.Ordinal);

        var proposals = new List<ArtistProposalWrite>();
        var unknown = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!items.TryGetValue(row.NormalizedLabel, out var item) || item.HumanOwned)
            {
                continue;
            }
            if (row.ArtistSlug is { } slug && !artists.ContainsKey(slug))
            {
                unknown.Add(slug);
                continue;
            }

            Guid? artist = row.ArtistSlug is { } target ? artists[target] : null;
            var proposal = new ArtistProposal(
                row.Action,
                artist,
                row.NewArtistName,
                row.Promote,
                $"reviewed locally by {row.AuthorRef}: {row.Reason}"
            );
            proposals.Add(new(item, proposal, 1));
        }

        await using var tx = await connection.BeginTransactionAsync(token);
        var result = await WriteAsync(
            connection,
            tx,
            proposals,
            AuthorTypes.Algorithm,
            ReviewedAuthor,
            token
        );
        await tx.CommitAsync(token);
        var ineligible = rows.Where(row =>
                result.Rejected.GetValueOrDefault(row.NormalizedLabel) == "artist_unavailable"
            )
            .Select(row => row.ArtistSlug!)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();
        return new(
            result.Written.Length,
            items.Values.Count(item => item.HumanOwned),
            unknown.ToArray(),
            ineligible,
            result
                .Rejected.Where(row => row.Value == "native_artist_name")
                .Select(row => row.Key)
                .Order(StringComparer.Ordinal)
                .ToArray()
        );
    }

    internal static async Task<ArtistProposalWrites> WriteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        IReadOnlyList<ArtistProposalWrite> proposals,
        string authorType,
        string author,
        CancellationToken token
    )
    {
        var rejected = new Dictionary<string, string>(StringComparer.Ordinal);
        var skipped = new Dictionary<string, string>(StringComparer.Ordinal);
        if (proposals.Count == 0)
        {
            return new(null, [], rejected, skipped);
        }

        var (locked, eligible, nativeNames) = await LockProposalTargetsAsync(
            connection,
            tx,
            proposals,
            token
        );

        // Nothing held over the model call. An intervening scan, moderator action, or
        // proposal write wins, so the receipt can say which suggestions became stale.
        var writable = new List<ArtistProposalWrite>();
        foreach (var row in proposals)
        {
            if (
                !locked.TryGetValue(row.Item.Uuid, out var timestamp)
                || timestamp != row.Item.UpdatedAt
            )
            {
                skipped[row.Item.Key] = "review_changed";
            }
            else if (row.Proposal.Artist is { } artist && !eligible.Contains(artist))
            {
                rejected[row.Item.Key] = "artist_unavailable";
            }
            else if (
                row.Proposal.Name is { } name
                && nativeNames.Contains(ArtistLabel.Normalize([name]))
            )
            {
                rejected[row.Item.Key] = "native_artist_name";
            }
            else
            {
                writable.Add(row);
            }
        }
        if (writable.Count == 0)
        {
            return new(null, [], rejected, skipped);
        }

        var (run, written) = await SaveProposalsAsync(
            connection,
            tx,
            writable,
            authorType,
            author,
            token
        );
        return new(run, written, rejected, skipped);
    }

    private static async Task<(
        Dictionary<Guid, DateTime> LockedReviews,
        HashSet<Guid> EligibleArtists,
        HashSet<string> NativeNames
    )> LockProposalTargetsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        IReadOnlyList<ArtistProposalWrite> proposals,
        CancellationToken token
    )
    {
        var ids = proposals.Select(row => row.Item.Uuid).ToArray();
        var locked = (
            await connection.QueryAsync<(Guid Uuid, DateTime UpdatedAt)>(
                new CommandDefinition(
                    $"""
                    SELECT uuid, updated_at FROM norm.review_items
                    WHERE {OpenLabels} AND {MachineOwners} AND uuid = ANY(@ids)
                    ORDER BY uuid FOR UPDATE
                    """,
                    new { ids },
                    tx,
                    cancellationToken: token
                )
            )
        ).ToDictionary(row => row.Uuid, row => row.UpdatedAt);
        var artistIds = proposals
            .Select(row => row.Proposal.Artist)
            .OfType<Guid>()
            .Distinct()
            .ToArray();
        var eligible = (
            await connection.QueryAsync<Guid>(
                new CommandDefinition(
                    $"SELECT uuid FROM artists artist WHERE uuid = ANY(@artistIds) AND {EligibleArtist}",
                    new { artistIds },
                    tx,
                    cancellationToken: token
                )
            )
        ).ToHashSet();

        var nativeNames = proposals.Any(row => row.Proposal.Action == ArtistProposal.New)
            ? await ReadNativeNameKeysAsync(connection, tx, token)
            : [];

        return (locked, eligible, nativeNames);
    }

    private static async Task<(Guid Run, string[] Written)> SaveProposalsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        IReadOnlyList<ArtistProposalWrite> writable,
        string authorType,
        string author,
        CancellationToken token
    )
    {
        var run = await NormStore.BeginAsync(connection, tx, authorType, author);
        var written = (
            await connection.QueryAsync<string>(
                new CommandDefinition(
                    """
                    UPDATE norm.review_items item
                    SET proposal = next.proposal, confidence = next.confidence, author_type = @AuthorType,
                        author_ref = @AuthorRef, run_uuid = @Run, updated_at = clock_timestamp()
                    FROM unnest(@items, @answers, @confidences) AS next(uuid, proposal, confidence)
                    WHERE item.uuid = next.uuid AND (item.proposal, item.confidence, item.author_type, item.author_ref)
                       IS DISTINCT FROM (next.proposal, next.confidence, @AuthorType, @AuthorRef)
                    RETURNING item.key
                    """,
                    new
                    {
                        run.AuthorType,
                        run.AuthorRef,
                        run.Run,
                        items = writable.Select(row => row.Item.Uuid).ToArray(),
                        answers = writable
                            .Select(row => JsonSerializer.Serialize(row.Proposal, ProposalJson))
                            .ToArray(),
                        confidences = writable.Select(row => row.Confidence).ToArray(),
                    },
                    tx,
                    cancellationToken: token
                )
            )
        ).ToArray();
        await run.FinishAsync();
        return (run.Run, written);
    }

    private static async Task<HashSet<string>> ReadNativeNameKeysAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        CancellationToken token
    ) =>
        (
            await connection.QueryAsync<string>(
                new CommandDefinition(
                    $"SELECT artist.name FROM artists artist WHERE {HasNativeArchiveMapping}",
                    transaction: tx,
                    cancellationToken: token
                )
            )
        )
            .Select(name => ArtistLabel.Normalize([name]))
            .ToHashSet(StringComparer.Ordinal);
}
