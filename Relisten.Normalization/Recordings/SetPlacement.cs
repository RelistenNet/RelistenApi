using System;
using System.Collections.Generic;
using System.Linq;

namespace Relisten.Normalization.Recordings;

// Within one kind of marker, a printed break outranks a tag. A separate
// located heading can also place a lead-in before a named opener.
internal enum StartBasis
{
    Model,
    ModelHeading,
    Summary,
    Audio,
    Break,
    DisputedHeading,
    Heading,
    FileSection,
    ExplicitHeading,
    LocatedHeading,
    ConfirmedHeading,
}

internal sealed record StartClaim(
    string Label,
    int Position,
    Support Support,
    StartBasis Basis,
    string? OpeningSong = null,
    HeadingMatch? HeadingMatch = null
)
{
    // A cited heading fixes which side of the applause to start on.
    // An independently aligned sheet still wins a placement dispute.
    public bool Explicit =>
        Basis
            is StartBasis.ModelHeading
                or StartBasis.DisputedHeading
                or StartBasis.Heading
                or StartBasis.FileSection
                or StartBasis.ExplicitHeading
                or StartBasis.LocatedHeading
                or StartBasis.ConfirmedHeading;

    public bool HasPlacement => Explicit || HeadingMatch != null;

    public (bool Standalone, StartBasis Basis, bool Confirmed) Priority(PlayableTrack[] tracks)
    {
        // "Encore", "13. MC", "14. Encore: Trip On" starts at the MC.
        // The repeated prefix on the song does not cancel a located heading.
        var standalone =
            Basis == StartBasis.LocatedHeading
            && (
                SheetNotation.IsStandaloneHeading(Support.Evidence.Quote)
                || SectionNotation.HeadingLabel(tracks[Position - 1].OriginalTitle) == Label
            );
        var confirmed = Basis switch
        {
            StartBasis.Break => Support.Evidence.Line > 0,
            StartBasis.LocatedHeading => HeadingMatch
                is Recordings.HeadingMatch.Duration
                    or Recordings.HeadingMatch.FileCode,
            StartBasis.ExplicitHeading => SheetNotation.IsStandaloneHeading(Support.Evidence.Quote),
            _ => false,
        };
        return (standalone, Basis, confirmed);
    }
}

/// Choose playback positions after track names and lead-ins are known.
internal sealed class SetPlacement(PlayableTrack[] tracks, List<Conflict> review)
{
    public List<SetStart> Resolve(IEnumerable<StartClaim> claims)
    {
        // Settle where each section starts before deciding what to call
        // the file. Otherwise a second label can hide a disputed jump.
        var ranked = claims
            .Select(IncludeLeadIn)
            .Where(s =>
                s.Position > 1 || !s.Label.StartsWith("Encore", StringComparison.OrdinalIgnoreCase)
            )
            .OrderByDescending(s => s.Priority(tracks))
            .ThenBy(s => s.Position)
            .ThenByDescending(s => s.Label.StartsWith("Set ", StringComparison.Ordinal))
            .ThenBy(s => s.Label, StringComparer.Ordinal)
            .ToList();

        var located = ranked
            .GroupBy(s => s.Label, StringComparer.OrdinalIgnoreCase)
            .Select(ChoosePosition)
            .OfType<StartClaim>();
        var candidates = new List<StartClaim>();
        foreach (var claim in located)
        {
            if (candidates.Any(s => AdjacentBreak(s, claim)))
            {
                continue;
            }

            // "Set 2" and "Electric Set" can agree on the jump. Prefer
            // the numbered label when both are equally well placed.
            var existing = candidates.FirstOrDefault(s => s.Position == claim.Position);
            if (existing != null)
            {
                review.Add(
                    new(
                        "section",
                        claim.Position,
                        existing.Label,
                        claim.Label,
                        "Two sources give this jump different names.",
                        claim.Support.Evidence
                    )
                );
                continue;
            }

            candidates.Add(claim);
        }

        var starts = candidates
            .OrderBy(s => s.Position)
            .Select(s => ToSetStart(s, ranked))
            .ToList();
        if (starts.Count > 0 && starts[0].StartTrack != 1)
        {
            // An explicit opening act or soundcheck is retained when present.
            // A partial tape may open with Set 2. A competing label
            // farther in can displace that marker from the ranking.
            var first = ranked.FirstOrDefault(s =>
                s.Position == 1
                && s.Explicit
                && starts.All(t => t.Label != s.Label)
                && !review.Any(c =>
                    c.Field == "section" && c.Current == null && c.Proposed == s.Label
                )
            );
            // An opening stretch of crowd, tuning or introductions belongs to
            // Set 1 unless the notes explicitly identify a separate section.
            if (first == null && starts[0].Label == "Set 1" && SameOpener(1, starts[0].StartTrack))
            {
                starts[0] = starts[0] with { StartTrack = 1 };
                return starts;
            }

            var opening = first?.Label ?? (starts[0].Label == "Set 1" ? "Soundcheck" : "Set 1");
            starts.Insert(0, new SetStart(opening, 1, first?.Support, first?.HeadingMatch));
        }

        return starts;
    }

    // An audio marker can outrank a cited heading. Once the position is
    // settled, retain a document citation for the same label and file.
    private static SetStart ToSetStart(StartClaim winner, List<StartClaim> ranked)
    {
        var citation =
            ranked.FirstOrDefault(c =>
                c.Position == winner.Position
                && c.Label.Equals(winner.Label, StringComparison.OrdinalIgnoreCase)
                && c.HeadingMatch != null
            ) ?? winner;
        return new SetStart(winner.Label, winner.Position, citation.Support, citation.HeadingMatch);
    }

    private StartClaim IncludeLeadIn(StartClaim claim)
    {
        // A song list can omit a short opening file. A new recorder take
        // distinguishes it from an unlabelled tail of the preceding set.
        const int maxIntroSeconds = 60;
        var index = claim.Position - 1;
        if (
            index >= 2
            && index < tracks.Length
            && claim.Basis is StartBasis.Heading or StartBasis.ModelHeading or StartBasis.Summary
            && claim.Label.StartsWith("Set ", StringComparison.Ordinal)
            && tracks[index - 1] is { Title: null, Seconds: > 0 and <= maxIntroSeconds } intro
            && RecordingFileNames.RestartsBefore(
                tracks[index - 2].File,
                intro.File,
                tracks[index].File
            )
        )
        {
            return claim with
            {
                Position = intro.Position,
                Support = claim.Support with
                {
                    Reason =
                        $"{claim.Support.Reason} File {intro.Position} starts a new recording sequence with {intro.Seconds} seconds of unlabelled audio.",
                },
            };
        }

        if (claim.Explicit)
        {
            return claim;
        }

        var start = claim.Position;
        while (start > 1 && tracks[start - 2].IsLeadIn)
        {
            if (
                start < claim.Position
                && tracks[start - 2].Title?.Equals("set break", StringComparison.OrdinalIgnoreCase)
                    == true
            )
            {
                break;
            }
            start--;
        }
        if (start == claim.Position)
        {
            return claim;
        }

        var support = claim.Support with
        {
            Reason =
                $"{claim.Support.Reason} The marker points to file {claim.Position}. The jump includes {tracks[start - 1].Title} on file {start}.",
        };
        return claim with { Position = start, Support = support };
    }

    private StartClaim? ChoosePosition(IEnumerable<StartClaim> ranked)
    {
        var best = ranked.First();
        if (!best.HasPlacement)
        {
            return best;
        }

        // Two headings around a dedicated crowd file still identify the
        // same opening song. The earlier jump wins when support is equal.
        var conflicts = ranked
            .Skip(1)
            .Where(s => s.HasPlacement && !SameOpener(best.Position, s.Position))
            .DistinctBy(s => s.Position)
            .ToArray();
        if (conflicts.Length > 0 && conflicts[0].Priority(tracks) == best.Priority(tracks))
        {
            foreach (var claim in conflicts.Prepend(best))
            {
                review.Add(
                    new(
                        "section",
                        claim.Position,
                        null,
                        claim.Label,
                        "Equally supported headings disagree. The jump stays in review.",
                        claim.Support.Evidence
                    )
                );
            }
            return null;
        }

        foreach (var other in conflicts)
        {
            review.Add(
                new(
                    "section",
                    other.Position,
                    best.Label,
                    other.Label,
                    $"Another list puts the start at file {best.Position}.",
                    other.Support.Evidence
                )
            );
        }
        return best;
    }

    private bool SameOpener(int left, int right)
    {
        for (var position = Math.Min(left, right); position < Math.Max(left, right); position++)
        {
            if (!tracks[position - 1].IsLeadIn)
            {
                return false;
            }
        }

        return true;
    }

    // A generic "encore break" before an explicitly numbered encore
    // must not create a second jump back to the applause.
    private static bool AdjacentBreak(StartClaim selected, StartClaim next) =>
        next.Basis == StartBasis.Break
        && Math.Abs(selected.Position - next.Position) == 1
        && selected.Label.StartsWith("Encore", StringComparison.OrdinalIgnoreCase)
        && next.Label.StartsWith("Encore", StringComparison.OrdinalIgnoreCase);
}
