using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Relisten.Vendor.ArchiveOrg;
using Temporalio.Activities;

namespace Relisten.Ingestion.Intake;

public sealed class IntakeActivities(
    IntakeScan scan,
    IngestionHttpClientFactory httpClients,
    ILogger<IntakeActivities> log
)
{
    [Activity("Intake.Scan")]
    public async Task<IntakeScanResult> Scan()
    {
        using var heartbeat = new ActivityHeartbeat();
        var token = ActivityExecutionContext.Current.CancellationToken;
        using var http = httpClients.Create(token);
        var result = await scan.RunAsync(new ArchiveItemScrapeClient(http), token);
        log.LogInformation(
            "Archive intake scan listed {Listed} tapes, with {Waiting} waiting across {Labels} labels and {ModeratorOwned} open moderator-owned items left unchanged",
            result.Listed,
            result.Waiting,
            result.Labels,
            result.SkippedModeratorOwned
        );
        return result;
    }
}

public sealed class IntakeSyncActivities(IntakeLabelSync sync, ILogger<IntakeSyncActivities> log)
{
    [Activity("Intake.SyncLabels")]
    public async Task<IntakeSyncResult> SyncLabels(
        IngestionExecution execution,
        Dictionary<string, string[]> observedCreators
    )
    {
        using var heartbeat = new ActivityHeartbeat();
        var result = await sync.RunAsync(
            execution.Deadline,
            ActivityExecutionContext.Current.CancellationToken,
            observedCreators
        );
        log.LogInformation(
            "Archive intake created {ArtistsCreated} artists, synchronized {LabelsAdded} labels and removed {LabelsRemoved} labels",
            result.ArtistsCreated,
            result.LabelsAdded,
            result.LabelsRemoved
        );
        return result;
    }
}
