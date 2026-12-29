using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Relisten.Data;
using Relisten.Import;
using Relisten.Normalization;
using Relisten.Normalization.Songs;
using Relisten.Services.Indexing;
using Relisten.Services.Live;
using Relisten.Services.Normalization;
using Relisten.Services.Notifications;
using Relisten.Services.Popularity;
using Relisten.Vendor.ArchiveOrg;

namespace Relisten.Ingestion;

/// <summary>Shares catalog services between the API and ingestion host without starting web or Hangfire services.</summary>
public static class IngestionServiceRegistration
{
    /// <summary>Registers scoped catalog services. Hosts supply their own database, Redis and configuration singletons.</summary>
    public static IServiceCollection AddRelistenCatalogServices(this IServiceCollection services)
    {
        services.AddScoped<CatalogRebuildService>();
        services.AddNormalization();
        services.AddSingleton<INormalizationDatabase, DbServiceNormalizationDatabase>();
        services.AddScoped<SetlistShowService, SetlistShowService>();
        services.AddScoped<VenueService, VenueService>();
        services.AddScoped<TourService, TourService>();
        services.AddScoped<SetlistSongService, SetlistSongService>();
        services.AddScoped<SetlistFmImporter, SetlistFmImporter>();
        services.AddScoped<RecordingIngestor>();
        services.AddKeyedScoped<ICatalogueModel>(
            nameof(RecordingIngestor),
            (sp, _) =>
                OpenAiCatalogueModel.SingleAttempt(
                    sp.GetRequiredService<IConfiguration>(),
                    32768,
                    defaultModel: "gpt-6-luna"
                )
        );
        services
            .AddHttpClient("RecordingSheets")
            .ConfigurePrimaryHttpMessageHandler(() =>
                new System.Net.Http.HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false,
                }
            )
            .RemoveAllLoggers();
        services.AddScoped<PhishinImporter, PhishinImporter>();
        services.AddScoped<ShowService, ShowService>();
        services.AddScoped<ArchivePlaybackWriter>();
        services.AddScoped<ArchiveOrgImporter, ArchiveOrgImporter>();
        services.AddScoped<SourceService, SourceService>();
        services.AddScoped<SourceReviewService, SourceReviewService>();
        services.AddScoped<SourceSetService, SourceSetService>();
        services.AddScoped<SourceTrackService, SourceTrackService>();
        services.AddScoped<PhishNetImporter, PhishNetImporter>();
        services.AddScoped<PhantasyTourImporter, PhantasyTourImporter>();
        services.AddScoped<LocalImporter, LocalImporter>();
        services.AddScoped<YearService, YearService>();
        services.AddScoped<EraService, EraService>();
        services.AddScoped<ImporterService, ImporterService>();
        services.AddScoped<JerryGarciaComImporter, JerryGarciaComImporter>();
        services.AddScoped<ArtistService, ArtistService>();
        services.AddScoped<UpstreamSourceService, UpstreamSourceService>();
        services.AddScoped<IUpstreamSourceLookup>(sp =>
            sp.GetRequiredService<UpstreamSourceService>()
        );
        services.AddScoped<IArchiveOrgCollectionIndexClient, ArchiveOrgCollectionIndexClient>();
        services.AddScoped<IArchiveOrgArtistIndexRepository, ArchiveOrgArtistIndexRepository>();
        services.AddScoped<ArchiveOrgArtistIndexer, ArchiveOrgArtistIndexer>();
        services.AddScoped<PopularityCacheService, PopularityCacheService>();
        services.AddScoped<PopularityService, PopularityService>();
        services.AddScoped(sp => new Lazy<PopularityService>(
            sp.GetRequiredService<PopularityService>
        ));
        services.AddScoped<PopularityJobs, PopularityJobs>();
        services.AddScoped<ScheduledService, ScheduledService>();
        services.AddScoped<SearchService, SearchService>();
        services.AddScoped<CatalogReferenceResolver, CatalogReferenceResolver>();
        services.AddScoped<LinkService, LinkService>();
        services.AddScoped<SourceTrackPlaysService, SourceTrackPlaysService>();
        services.AddScoped<LiveSummaryService, LiveSummaryService>();
        services
            .AddHttpClient<IDiscordWebhookNotifier, DiscordWebhookNotifier>(client =>
                client.Timeout = TimeSpan.FromSeconds(10)
            )
            .RemoveAllLoggers();
        return services;
    }
}
