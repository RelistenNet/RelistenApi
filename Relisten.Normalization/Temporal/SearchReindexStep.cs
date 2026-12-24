using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Temporalio.Common;
using Temporalio.Exceptions;
using Temporalio.Workflows;

namespace Relisten.Normalization.Temporal;

/// <summary>Schedules the host's optional search refresh after catalog mutations commit.</summary>
public static class SearchReindexStep
{
    public const string FinderActivity = "CatalogSearch.RebuildShowFinder";
    public const string ActivityName = "CatalogSearch.ReindexArtist";

    private static ActivityOptions Options(int minutes) =>
        new()
        {
            TaskQueue = NormalizationQueues.Database,
            StartToCloseTimeout = TimeSpan.FromMinutes(minutes),
            ScheduleToCloseTimeout = TimeSpan.FromMinutes(minutes + 2),
            HeartbeatTimeout = TimeSpan.FromSeconds(30),
            CancellationType = ActivityCancellationType.WaitCancellationCompleted,
            RetryPolicy = new RetryPolicy { MaximumAttempts = 1 },
        };

    public static async Task BestEffort(Guid artist)
    {
        await Run(ActivityName, artist, Options(5));
        if (Workflow.Patched("show-finder-artist-v1"))
        {
            await Run(FinderActivity, artist, Options(5));
        }
    }

    public static Task RepairFinder() => Run(FinderActivity, null, Options(45));

    private static async Task Run(string activity, Guid? artist, ActivityOptions options)
    {
        try
        {
            await Workflow.ExecuteActivityAsync(activity, [artist], options);
        }
        catch (ActivityFailureException exception)
            when (!TemporalException.IsCanceledException(exception))
        {
            // The committed catalog work is complete. The daily build repairs search.
            Workflow.Logger.LogWarning(
                exception,
                "Could not run {Activity} for artist {Artist}",
                activity,
                artist
            );
        }
    }
}
