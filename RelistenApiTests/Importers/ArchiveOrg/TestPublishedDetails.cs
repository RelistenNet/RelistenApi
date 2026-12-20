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
    public void ApiIncludesEvidenceAndOmitsUncitedDetails()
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
        var next = RecordingDetailsProjection.Read(policy, details);
        var source = new Source { recording_details = JsonSerializer.Serialize(next) };
        var wire = Newtonsoft.Json.Linq.JObject.FromObject(source);
        wire.SelectToken("recording_details.equipment.evidence.line")!.Value<int>().Should().Be(4);
        source.RecordingDetails!.mix.Should().BeNull();
    }
}
