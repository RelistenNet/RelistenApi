using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Relisten.Import;
using Relisten.Normalization.Recordings;
using File = Relisten.Vendor.ArchiveOrg.Metadata.File;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
internal class TestRecordingProposal
{
    [TestCase(StartBasis.LocatedHeading, StartBasis.ModelHeading, 2)]
    [TestCase(StartBasis.LocatedHeading, StartBasis.LocatedHeading, null)]
    [TestCase(StartBasis.Summary, StartBasis.Summary, null)]
    [TestCase(null, StartBasis.ModelHeading, 3)]
    public void PublishResolvedHeadingsIncludingModelOnlyReadings(
        StartBasis? parserBasis,
        StartBasis modelBasis,
        int? expected
    )
    {
        var files = new[] { "Reba", "Cavern", "Halley's Comet" }
            .Select((song, i) => new RecordingFile(i + 1, $"t0{i + 1}.mp3", 300, song))
            .ToArray();
        var result = RecordingExtractor.Parse(
            new RecordingInput(
                "item",
                "Phish",
                "2010-06-18",
                null,
                null,
                null,
                null,
                null,
                null,
                files,
                []
            )
        );
        var sheet = new Support(
            Confidence.Exact,
            "Set 2 before Cavern",
            new Evidence("show.txt", 2, "Set 2")
        );
        var summary = new Support(
            Confidence.Likely,
            "Set 2 before Halley's Comet",
            new Evidence("description", 3, "Set 2")
        );
        var review = new List<Conflict>();
        var claims = new List<StartClaim>
        {
            new(
                "Set 2",
                3,
                summary,
                modelBasis,
                HeadingMatch: modelBasis == StartBasis.Summary
                    ? HeadingMatch.ExistingTitle
                    : HeadingMatch.Model
            ),
        };
        if (parserBasis != null)
        {
            claims.Add(
                new(
                    "Set 2",
                    2,
                    sheet,
                    parserBasis.Value,
                    HeadingMatch: HeadingMatch.NumberedSequence
                )
            );
        }

        var sets = new SetPlacement(result.Tracks.ToArray(), review).Resolve(claims);
        var proposal = RecordingProposal.From(
            result with
            {
                Sets = sets,
                Review = review,
            },
            null,
            true
        );
        var playback = files
            .Select(f => new ArchivePlayback(
                f.Position,
                new File { name = f.Name },
                null,
                f.Title,
                f.Seconds
            ))
            .ToArray();

        if (parserBasis != null)
        {
            review.Should().Contain(c => c.Field == "section");
        }
        proposal
            .Edits(playback)
            .Sets.Select(s => s.StartTrack)
            .Should()
            .Equal(expected is int position ? [1, position] : []);
    }
}
