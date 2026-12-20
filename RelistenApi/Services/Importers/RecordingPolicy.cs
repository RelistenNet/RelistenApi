using Microsoft.Extensions.Configuration;

namespace Relisten.Import;

enum PublicationMode
{
    Hold,
    Publish,
    Withdraw,
}

internal sealed record RecordingPolicy(
    bool Extract,
    bool Credits,
    bool Titles,
    bool Sets,
    bool Rollback
)
{
    private IConfiguration? Settings { get; init; }

    public PublicationMode Mode(string field)
    {
        bool On(string key) => bool.TryParse(Settings?[key], out var value) && value;
        if (Rollback || On("Rollback" + field))
        {
            return PublicationMode.Withdraw;
        }
        return Extract && On("Publish" + field) ? PublicationMode.Publish : PublicationMode.Hold;
    }

    public static RecordingPolicy Read(IConfiguration configuration)
    {
        var settings = configuration.GetSection("RecordingMetadata");
        bool On(string name) => bool.TryParse(settings[name], out var value) && value;
        // Rollback is explicit. Disabling either extraction or publication freezes prior fills.
        if (On("Rollback"))
        {
            return new(false, false, false, false, true);
        }
        var enabled = settings["Mode"] is "Parser" or "Combined";
        return new(
            enabled,
            enabled && On("PublishCredits"),
            enabled && On("PublishTitles"),
            enabled && On("PublishSets"),
            false
        )
        {
            Settings = settings,
        };
    }
}
