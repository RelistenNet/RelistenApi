using System.Collections.Generic;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Relisten.Api.Models;
using Relisten.Import;
using Relisten.Normalization.Recordings;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
internal class TestPublishedDetails
{
    [Test]
    public void PublishCitationsAsObjectsAndWithdrawOnlyUneditedFields()
    {
        var policy = RecordingPolicy.Read(
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["RecordingMetadata:Mode"] = "Parser",
                        ["RecordingMetadata:PublishEquipment"] = "true",
                        ["RecordingMetadata:PublishMix"] = "true",
                    }
                )
                .Build()
        );
        var evidence = new Evidence("notes", 4, "AKG 460 > DAT");
        var details = new RecordingDetails(
            null,
            null,
            null,
            "stereo",
            "AKG 460",
            null,
            [],
            [],
            new Dictionary<string, Evidence> { { "equipment", evidence } }
        );
        var next = PublishedDetails.Resolve(null, null, policy, details);
        var source = new Source { recording_details = JsonSerializer.Serialize(next.Value) };
        var wire = Newtonsoft.Json.Linq.JObject.FromObject(source);
        wire.SelectToken("recording_details.equipment.evidence.line")!.Value<int>().Should().Be(4);
        source.RecordingDetails!.mix.Should().BeNull();
        var rollback = policy with { Rollback = true };
        PublishedDetails
            .Resolve(source.RecordingDetails, next.Owned, rollback, null)
            .Value.Should()
            .BeNull();
        var edited = source.RecordingDetails with
        {
            equipment = source.RecordingDetails.equipment! with { value = "AKG 461" },
        };
        PublishedDetails.Resolve(edited, next.Owned, rollback, null).Value.Should().Be(edited);
    }
}
