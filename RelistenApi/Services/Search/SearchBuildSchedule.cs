using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Relisten.Ingestion;
using Relisten.Normalization.Temporal;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Client.Schedules;
using Temporalio.Exceptions;
using Temporalio.Workflows;

namespace Relisten.Search;

internal static class SearchBuildSchedule
{
    internal const string Id = "relisten-search-build";

    internal static async Task RegisterAsync(ITemporalClient client)
    {
        var schedule = new Schedule(
            ScheduleActionStartWorkflow.Create(
                (ScheduledSearchBuildWorkflow workflow) => workflow.RunAsync(),
                new WorkflowOptions(Id, IngestionQueues.Workflows)
            ),
            new ScheduleSpec { CronExpressions = ["0 11 * * *"], TimeZoneName = "UTC" }
        )
        {
            Policy = new SchedulePolicy { Overlap = ScheduleOverlapPolicy.Skip },
            // Enable once the initial catalog index and production search are verified.
            State = new ScheduleState { Paused = true },
        };

        try
        {
            await client.CreateScheduleAsync(Id, schedule);
        }
        catch (ScheduleAlreadyRunningException)
        {
            // Preserve the operator's cadence and pause state.
        }
    }
}

/// <summary>Runs the daily build under the same exclusive ID as a manual build.</summary>
[Workflow]
public sealed class ScheduledSearchBuildWorkflow
{
    [WorkflowRun]
    public Task RunAsync()
    {
        var search = RunSearch();
        return Workflow.Patched("show-finder-daily-v1")
            ? Workflow.WhenAllAsync(new[] { search, SearchReindexStep.RepairFinder() })
            : search;
    }

    private static async Task RunSearch()
    {
        try
        {
            // Serialize scheduled writes with manual publication and retirement.
            var options = new ChildWorkflowOptions { Id = SearchBuildWorkflow.Id };
            if (Workflow.Patched("reconcile-live-catalog"))
            {
                await Workflow.ExecuteChildWorkflowAsync(
                    (SearchReconcileWorkflow workflow) => workflow.RunAsync(),
                    options
                );
            }
            else
            {
                await Workflow.ExecuteChildWorkflowAsync(
                    (SearchBuildWorkflow workflow) => workflow.RunAsync(null),
                    options
                );
            }
        }
        catch (WorkflowAlreadyStartedException)
        {
            Workflow.Logger.LogInformation(
                "Skipped daily search build because the build ID is in use"
            );
        }
    }
}
