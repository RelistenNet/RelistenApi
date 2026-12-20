using Microsoft.Extensions.Configuration;

namespace Relisten.Import;

internal sealed record RecordingPolicy(bool Extract, IConfiguration Settings)
{
    public bool Publishes(string field)
    {
        if (!Extract)
        {
            return false;
        }

        // An individual credit switch overrides the group's default.
        if (bool.TryParse(Settings["Publish" + field], out var enabled))
        {
            return enabled;
        }
        return field is "Taper" or "Transfer" or "Source" or "Lineage"
            && bool.TryParse(Settings["PublishCredits"], out var credits)
            && credits;
    }

    public static RecordingPolicy Read(IConfiguration configuration)
    {
        var settings = configuration.GetSection("RecordingMetadata");
        return new(settings["Mode"] is "Parser" or "Combined", settings);
    }
}
