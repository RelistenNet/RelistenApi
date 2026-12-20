using System.Collections.Generic;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Relisten.Api.Models;
using Relisten.Api.Models.Api.V4;
using Relisten.Catalog;
using Relisten.Controllers.V4;
using Relisten.Import;
using Relisten.Normalization.Recordings;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
internal class TestPublishedDetails
{
    [Test]
    public void KeepCitationsInStorageAndPublishOnlyCitedValues()
    {
        var policy = RecordingPolicy.Read(
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["RecordingMetadata:Mode"] = "Parser",
                        ["RecordingMetadata:PublishEquipment"] = "true",
                        ["RecordingMetadata:PublishMix"] = "true",
                        ["RecordingMetadata:PublishIssues"] = "true",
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
            [
                new RecordingIssue(
                    "defect",
                    "- dropout at 2:14",
                    new("notes", 6, "- dropout at 2:14")
                ),
            ],
            new Dictionary<string, Evidence> { { "equipment", evidence } }
        );
        var next = RecordingDetailsProjection.Read(policy, details);
        var source = new Source { recording_details = JsonSerializer.Serialize(next) };
        next!.equipment!.evidence.line.Should().Be(4);
        next.issues![0].evidence.quote.Should().Be("- dropout at 2:14");
        var expected = JObject.Parse(
            """
            {"equipment":"AKG 460","issues":[{"kind":"defect","description":"dropout at 2:14"}]}
            """
        );
        var legacy = JObject.FromObject(source);
        var resource = V4CatalogProjection.SourceSummary(
            new CatalogSource { recording_details = source.recording_details }
        );
        var v4 = JObject.Parse(CatalogJsonResult.Serialize(resource));
        foreach (var wire in new[] { legacy, v4 })
        {
            JToken
                .DeepEquals(wire["recording_details"], expected)
                .Should()
                .BeTrue(wire["recording_details"]?.ToString());
        }
    }

    [Test]
    public void OmitEmptyRecordingDetails()
    {
        const string empty = """{"equipment":null,"issues":[]}""";
        JObject
            .FromObject(new Source { recording_details = empty })
            .Property("recording_details")
            .Should()
            .BeNull();
        var resource = V4CatalogProjection.SourceSummary(
            new CatalogSource { recording_details = empty }
        );
        JObject
            .Parse(CatalogJsonResult.Serialize(resource))
            .Property("recording_details")
            .Should()
            .BeNull();
    }
}
