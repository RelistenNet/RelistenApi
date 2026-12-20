using System.Linq;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace Relisten.Api.Models;

[JsonObject(
    NamingStrategyType = typeof(SnakeCaseNamingStrategy),
    ItemNullValueHandling = NullValueHandling.Ignore
)]
public sealed partial record SourceDetails(
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = JsonIgnoreCondition.WhenWritingNull
    )]
        string? Equipment,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = JsonIgnoreCondition.WhenWritingNull
    )]
        string? MicPosition,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = JsonIgnoreCondition.WhenWritingNull
    )]
        string? Mix,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = JsonIgnoreCondition.WhenWritingNull
    )]
        SourceIssueSummary[]? Issues
)
{
    internal static SourceDetails? Read(string? json)
    {
        if (StoredSourceDetails.Read(json) is not { } stored)
        {
            return null;
        }

        var issues = stored
            .issues?.Select(i => new SourceIssueSummary(
                i.kind,
                ListMarker().Replace(i.description.Trim(), "")
            ))
            .Where(i => i.Description.Length > 0)
            .ToArray();
        var details = new SourceDetails(
            stored.equipment?.value,
            stored.mic_position?.value,
            stored.mix?.value,
            issues is { Length: > 0 } ? issues : null
        );
        return details == new SourceDetails(null, null, null, null) ? null : details;
    }

    // Keep track numbers and times such as "2:14" in the taper's wording.
    [GeneratedRegex(@"^(?:[-*•–—]|\d{1,2}[.)])\s+", RegexOptions.CultureInvariant, 250)]
    private static partial Regex ListMarker();
}

[JsonObject(NamingStrategyType = typeof(SnakeCaseNamingStrategy))]
public sealed record SourceIssueSummary(string Kind, string Description);
