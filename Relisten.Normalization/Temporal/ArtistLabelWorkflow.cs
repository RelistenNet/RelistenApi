using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Relisten.Normalization.Artists;
using Temporalio.Activities;
using Temporalio.Common;
using Temporalio.Exceptions;
using Temporalio.Workflows;

namespace Relisten.Normalization.Temporal;

public sealed record ProposeArtistLabels(
    int? MaxChunks = null,
    string[]? Reask = null,
    ReviewedArtistLabel[]? Reviewed = null
);

public sealed record ArtistLabelResult(
    int AlgorithmProposals,
    int ModelProposals,
    int ModeratorOwned,
    int Chunks,
    int FailedChunks,
    long InputTokens,
    long OutputTokens,
    string[] UnknownArtistSlugs,
    string[] IneligibleArtistSlugs,
    string[] NativeArtistLabels
);

[Workflow]
public class ArtistLabelWorkflow
{
    public const string Id = "norm/artist-labels";
    private const int ConsecutiveFailureLimit = 3;

    private static readonly ActivityOptions DatabaseStep = new()
    {
        TaskQueue = NormalizationQueues.Database,
        StartToCloseTimeout = TimeSpan.FromMinutes(5),
        HeartbeatTimeout = TimeSpan.FromSeconds(30),
        RetryPolicy = new RetryPolicy
        {
            MaximumAttempts = 3,
            InitialInterval = TimeSpan.FromSeconds(10),
        },
    };

    private static readonly ActivityOptions ModelStep = new()
    {
        TaskQueue = NormalizationQueues.Database,
        StartToCloseTimeout = TimeSpan.FromMinutes(10),
        HeartbeatTimeout = TimeSpan.FromSeconds(30),
        // If a reply or write is lost, a Temporal retry would pay for another call.
        RetryPolicy = new RetryPolicy { MaximumAttempts = 1 },
    };

    [WorkflowRun]
    public async Task<ArtistLabelResult> RunAsync(ProposeArtistLabels request)
    {
        if (request.Reviewed != null)
        {
            return await ApplyReviewedAsync(request.Reviewed);
        }

        var (exact, moderatorOwned, settled) = await ApplyExactAsync(request.Reask);
        var model = await RunModelPassAsync(request.MaxChunks, request.Reask, settled);
        return new(
            exact,
            model.Written,
            moderatorOwned,
            model.Chunks,
            model.FailedChunks,
            model.InputTokens,
            model.OutputTokens,
            [],
            [],
            []
        );
    }

    private static async Task<ArtistLabelResult> ApplyReviewedAsync(ReviewedArtistLabel[] rows)
    {
        var written = 0;
        var moderatorOwned = 0;
        var unknown = new SortedSet<string>(StringComparer.Ordinal);
        var ineligible = new SortedSet<string>(StringComparer.Ordinal);
        var nativeArtistLabels = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var batch in rows.Chunk(ArtistLabelProposals.ExactPageSize))
        {
            var result = await Workflow.ExecuteActivityAsync(
                (ArtistLabelActivities a) => a.ApplyReviewed(batch),
                DatabaseStep
            );
            written += result.Written;
            moderatorOwned += result.SkippedModeratorOwned;
            unknown.UnionWith(result.UnknownArtistSlugs);
            ineligible.UnionWith(result.IneligibleArtistSlugs);
            nativeArtistLabels.UnionWith(result.NativeArtistLabels);
        }
        return new(
            written,
            0,
            moderatorOwned,
            0,
            0,
            0,
            0,
            unknown.ToArray(),
            ineligible.ToArray(),
            nativeArtistLabels.ToArray()
        );
    }

    private static async Task<(int Written, int ModeratorOwned, Guid[] Settled)> ApplyExactAsync(
        string[]? only
    )
    {
        var written = 0;
        var moderatorOwned = 0;
        var settled = new List<Guid>();
        Guid? after = null;
        do
        {
            var page = await Workflow.ExecuteActivityAsync(
                (ArtistLabelActivities a) => a.ApplyExactPage(after, only),
                DatabaseStep
            );
            written += page.Written;
            moderatorOwned += page.SkippedModeratorOwned;
            settled.AddRange(page.Settled);
            after = page.After;
        } while (after != null);
        return (written, moderatorOwned, settled.ToArray());
    }

    private static async Task<ModelPass> RunModelPassAsync(
        int? maxChunks,
        string[]? only,
        Guid[] settled
    )
    {
        var total = new ModelPass(0, 0, 0, 0, 0);
        var consecutiveFailures = 0;
        Guid? after = null;
        while (maxChunks == null || total.Chunks < maxChunks)
        {
            var ids = await Workflow.ExecuteActivityAsync(
                (ArtistLabelActivities a) => a.SelectChunk(after, only, settled),
                DatabaseStep
            );
            if (ids.Length == 0)
            {
                break;
            }
            after = ids[^1];

            try
            {
                var chunk = await Workflow.ExecuteActivityAsync(
                    (ArtistLabelActivities a) => a.ModelChunk(ids, only != null),
                    ModelStep
                );
                consecutiveFailures = 0;
                total = new(
                    total.Chunks + (chunk.Asked > 0 ? 1 : 0),
                    total.FailedChunks,
                    total.Written + chunk.Written,
                    total.InputTokens + chunk.InputTokens,
                    total.OutputTokens + chunk.OutputTokens
                );
            }
            catch (ActivityFailureException error)
                when (error.InnerException is not CanceledFailureException)
            {
                // The selected UUIDs let this execution continue with the next page. A later
                // operator run can revisit labels whose failed chunk left them without proposals.
                total = total with
                {
                    Chunks = total.Chunks + 1,
                    FailedChunks = total.FailedChunks + 1,
                };
                if (++consecutiveFailures == ConsecutiveFailureLimit)
                {
                    throw;
                }
            }
        }
        return total;
    }

    private sealed record ModelPass(
        int Chunks,
        int FailedChunks,
        int Written,
        long InputTokens,
        long OutputTokens
    );
}

public sealed class ArtistLabelActivities(ArtistLabelProposals proposals, ArtistLabelLlm llm)
{
    [Activity("ArtistLabels.ApplyReviewed")]
    public async Task<ReviewedArtistLabelResult> ApplyReviewed(ReviewedArtistLabel[] rows)
    {
        using var heartbeat = new ActivityHeartbeat();
        return await proposals.ApplyReviewedAsync(
            rows,
            ActivityExecutionContext.Current.CancellationToken
        );
    }

    [Activity("ArtistLabels.ApplyExactPage")]
    public async Task<ArtistExactPage> ApplyExactPage(Guid? after, string[]? only)
    {
        using var heartbeat = new ActivityHeartbeat();
        return await proposals.ApplyExactPageAsync(
            after,
            only,
            ActivityExecutionContext.Current.CancellationToken
        );
    }

    [Activity("ArtistLabels.SelectChunk")]
    public async Task<Guid[]> SelectChunk(Guid? after, string[]? only, Guid[] settled)
    {
        using var heartbeat = new ActivityHeartbeat();
        return await llm.SelectChunkAsync(
            after,
            only,
            settled,
            ActivityExecutionContext.Current.CancellationToken
        );
    }

    [Activity("ArtistLabels.ModelChunk")]
    public async Task<ArtistLabelChunkResult> ModelChunk(Guid[] selected, bool reask)
    {
        using var heartbeat = new ActivityHeartbeat();
        return await llm.RunChunkAsync(
            selected,
            ActivityExecutionContext.Current.CancellationToken,
            reask
        );
    }
}
