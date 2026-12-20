using System;
using System.Linq;
using Relisten.Normalization.Recordings;

namespace Relisten.Import;

// Keep archive.org's two independent fields until the importer builds its
// normal venue key. A city copied into the name is still just a city.
internal sealed record ArchivePlace(string? Venue, string? Coverage)
{
    public bool MissingName =>
        string.IsNullOrWhiteSpace(Venue)
        || Venue.Trim().Equals("Unknown Venue", StringComparison.OrdinalIgnoreCase)
        || Venue.Trim().Equals(Coverage?.Trim(), StringComparison.OrdinalIgnoreCase);
    public bool MissingLocation =>
        string.IsNullOrWhiteSpace(Coverage)
        || Coverage.Trim().Equals("Unknown Location", StringComparison.OrdinalIgnoreCase);

    public string Name =>
        string.IsNullOrEmpty(Venue)
            ? string.IsNullOrEmpty(Coverage)
                ? "Unknown Venue"
                : Coverage
            : Venue;
    public string Location => string.IsNullOrEmpty(Coverage) ? "Unknown Location" : Coverage;
    public string UpstreamId =>
        Name + (string.IsNullOrEmpty(Coverage) ? "blank coverage" : Coverage);

    public ArchivePlace Fill(RecordingPolicy policy, RecordingProposal proposal)
    {
        string? Read(string field, string? value, string? current) =>
            policy.Publishes(field)
            && !string.IsNullOrWhiteSpace(value)
            && RecordingEvidence.UsablePlace(value)
                ? value.Trim()
                : current;
        var candidate = proposal.Venue;
        if (
            MissingName
            && candidate != null
            && candidate.Trim().Equals(Coverage?.Trim(), StringComparison.OrdinalIgnoreCase)
        )
        {
            // Older extractions retained the city as the venue and recorded
            // the printed venue as a conflicting reading.
            var printed = proposal
                .Review.Where(c =>
                    c.Field == "venue" && c.Current == candidate && c.OtherIdentifier == null
                )
                .Select(c => c.Proposed)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            candidate = printed is [var only] ? only : null;
        }
        var name = MissingName ? Read("Venue", candidate, Venue) : Venue;
        var location = MissingLocation ? Read("Location", proposal.Location, Coverage) : Coverage;
        return new(name, location);
    }
}
