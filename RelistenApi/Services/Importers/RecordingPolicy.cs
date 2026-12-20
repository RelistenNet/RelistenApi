using Microsoft.Extensions.Configuration;

namespace Relisten.Import;

internal enum PublicationMode
{
    Hold,
    Publish,
    Withdraw,
}

internal sealed record RecordingPolicy(bool Extract, bool Rollback, IConfiguration Settings)
{
    public bool Titles => Mode("Titles") == PublicationMode.Publish;
    public bool Sets => Mode("Sets") == PublicationMode.Publish;

    public PublicationMode Mode(string field)
    {
        var credit = field is "Taper" or "Transfer" or "Source" or "Lineage";
        bool On(string key) => bool.TryParse(Settings[key], out var value) && value;
        if (Rollback || On("Rollback" + field) || credit && On("RollbackCredits"))
        {
            return PublicationMode.Withdraw;
        }
        // The original group switch supplies the default. An individual
        // switch can freeze one credit while the other three keep publishing.
        var publish = bool.TryParse(Settings["Publish" + field], out var explicitValue)
            ? explicitValue
            : credit && On("PublishCredits");
        return Extract && publish ? PublicationMode.Publish : PublicationMode.Hold;
    }

    public static RecordingPolicy Read(IConfiguration configuration)
    {
        var settings = configuration.GetSection("RecordingMetadata");
        var rollback = bool.TryParse(settings["Rollback"], out var value) && value;
        return new(!rollback && settings["Mode"] is "Parser" or "Combined", rollback, settings);
    }
}
