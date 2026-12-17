using System.Threading.Tasks;
using Relisten.Api.Models;
using Relisten.Ingestion.Intake;
using Temporalio.Workflows;

namespace Relisten.Ingestion.Workflows;

public sealed record ArchiveIntakeResult(IntakeScanResult Scan, IntakeSyncResult Sync);

[Workflow]
public class ArchiveIntakeWorkflow
{
    public const string Id = "ingest/archive-intake";

    [WorkflowRun]
    public Task<ArchiveIntakeResult> RunAsync() =>
        ScanAndSyncAsync(ImportWorkflowOptions.AssignExecution(null));

    internal static async Task<ArchiveIntakeResult> ScanAndSyncAsync(IngestionExecution execution)
    {
        ImportWorkflowOptions.RequireActive(execution);
        var scan = await Workflow.ExecuteActivityAsync(
            (IntakeActivities activities) => activities.Scan(),
            ImportWorkflowOptions.Activity(IngestionQueues.Providers[UpstreamProvider.ArchiveOrg])
        );

        ImportWorkflowOptions.RequireActive(execution);
        var sync = await Workflow.ExecuteActivityAsync(
            (IntakeSyncActivities activities) =>
                activities.SyncLabels(execution, scan.UnmappedCreators),
            ImportWorkflowOptions.Activity(IngestionQueues.Database)
        );
        return new(scan, sync);
    }
}
