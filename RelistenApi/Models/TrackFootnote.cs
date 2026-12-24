using System.Text.Json;
using Newtonsoft.Json.Serialization;

namespace Relisten.Api.Models;

/// Offsets count UTF-16 code units in the returned title. A zero-length range
/// inserts a marker from the printed sheet. Equal positions retain sheet order.
[Newtonsoft.Json.JsonObject(NamingStrategyType = typeof(SnakeCaseNamingStrategy))]
public sealed record TrackFootnote(
    string Marker,
    [property: Newtonsoft.Json.JsonProperty(
        NullValueHandling = Newtonsoft.Json.NullValueHandling.Include
    )]
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never
    )]
        string? Text,
    int Start,
    int Length
)
{
    internal static TrackFootnote[] Read(string? json) =>
        json == null
            ? []
            : JsonSerializer.Deserialize<TrackFootnote[]>(json, JsonSerializerOptions.Web) ?? [];
}
