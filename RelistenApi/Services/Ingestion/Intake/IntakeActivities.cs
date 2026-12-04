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
