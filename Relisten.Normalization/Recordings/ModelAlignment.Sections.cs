using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

internal sealed partial class ModelAlignment
{
    private void ReadSections(Placements result, IEnumerable<Section> sections)
    {
        foreach (var section in sections)
        {
            if (
                section.File <= 1
                || section.File > material.Tracks.Length
                || !SectionLabel().IsMatch(section.Label)
                || SheetNotation.HeadingLabel(section.Label) is not { } label
                || label == "Set 1"
            )
            {
                continue;
            }

            var track = material.Tracks[section.File - 1].File;
            var evidence =
                section.Line == 0
                && AudioSections.FromTag(material, section.File - 1, track.Title) == label
                    ? new Evidence(track.Name, 0, track.Title)
                    : material.Line(section.Line)?.Evidence;
            var standalone = evidence != null && SheetNotation.IsStandaloneHeading(evidence.Quote);
            var problem =
                timingProblem
                ?? (material.Interleaved ? "Repeated numbers interleave several lists." : null)
                ?? (
                    evidence != null
                    && SkippedSong(section.File, evidence)
                    && withheld.ContainsKey(section.File)
                        ? "An unplaced song makes this section's starting file uncertain."
                        : null
                )
                ?? (
                    section.File >= shifted
                        ? "The printed list and the disc restart at different files."
                        : null
                )
                ?? CheckSection(material, section, label, evidence, standalone);

            if (problem != null || evidence == null)
            {
                result.SectionProposals.Add(new(section.File, label, problem));
                continue;
            }

            PlaceSection(result, section, label, evidence, standalone);
        }
    }

    private void PlaceSection(
        Placements result,
        Section section,
        string label,
        Evidence evidence,
        bool standalone
    )
    {
        var proposed = section.File;
        if (InlineOpener(evidence, label) is { Track: int named } song)
        {
            if (named < proposed || !CanStartAtOpener(proposed, named))
            {
                Reject(
                    $"The heading names {song.Title} on file {named}. The proposed jump would skip it or start on a different song."
                );
                return;
            }

            Place(named, StartBasis.Heading, $"The heading names {song.Title} on file {named}.");
            return;
        }

        if (standalone && PrintedOpener(section, evidence) is { Track: int first } opener)
        {
            if (
                first < proposed
                && (first != proposed - 1 || !ConfirmedEarlierOpener(first, opener.Evidence))
            )
            {
                Reject(
                    $"The first song after this heading was assigned to file {first}, before the proposed jump."
                );
                return;
            }
            if (first > proposed + 1)
            {
                Reject(
                    "The printed opener was assigned several files later. The intervening audio is unidentified."
                );
                return;
            }

            // An extra file before the named opener can contain applause
            // or the previous song. Respect an explicit printed heading.
            if (
                (first < proposed || first == proposed + 1 && !groups.Contains(proposed))
                && !withheld.ContainsKey(first)
            )
            {
                Place(
                    first,
                    StartBasis.ModelHeading,
                    $"The heading immediately precedes {opener.Title} on file {first}."
                );
                return;
            }
        }

        var heading =
            SheetNotation.IntroducesSong(evidence.Quote, label)
            || standalone && HeadingStartsAtSong(material, section);
        Place(
            proposed,
            heading ? StartBasis.ModelHeading : StartBasis.Model,
            "The model linked this section marker to the file."
        );

        void Reject(string reason) => result.SectionProposals.Add(new(proposed, label, reason));

        void Place(int file, StartBasis basis, string reason)
        {
            // A corrected jump is useful even though the proposed file
            // remains withheld. Review shows both decisions separately.
            result.SectionProposals.Add(new(proposed, label, file == proposed ? null : reason));
            result.Starts.Add(
                new(
                    label,
                    file,
                    new Support(Confidence.Likely, reason, evidence),
                    basis,
                    // Line zero cites an audio tag. Only a validated document
                    // citation belongs in the model heading audit.
                    HeadingMatch: evidence.Line > 0 ? HeadingMatch.Model : null
                )
            );
        }
    }

    // "E: Fire" can be cited for both the song and a jump to the applause
    // before it. Only an independently accepted title can locate the song.
    private PrintedSong? InlineOpener(Evidence evidence, string label)
    {
        if (
            SheetNotation.ReadHeading(evidence.Quote)
                is not { Section: not null, Remainder.Length: > 0 } heading
            || SheetNotation.Label(heading.Section) != label
        )
        {
            return null;
        }

        var matches = rows.Where(r =>
                r.Evidence == evidence
                && r.Track is int file
                && !withheld.ContainsKey(file)
                && EvidenceText.StartsWithWords(heading.Remainder, r.Title)
            )
            .Take(2)
            .ToArray();
        return matches is [var opener] ? opener : null;
    }

    // A heading can locate its named song without identifying the previous
    // file. Crossing multiple unnamed cuts requires evidence of a short
    // break. A zero duration is missing data, not evidence of a short cut.
    private bool CanStartAtOpener(int start, int end)
    {
        long unlabelledSeconds = 0;
        for (var i = start; i < end; i++)
        {
            var track = material.Tracks[i - 1];
            if (track.IsBreak)
            {
                continue;
            }
            if (!track.NeedsTitle || track.SeriesTitle != null || groups.Contains(i))
            {
                return false;
            }
            unlabelledSeconds += track.File.Seconds;
            if (end - start > 1 && (track.File.Seconds == 0 || unlabelledSeconds > 150))
            {
                return false;
            }
        }
        return true;
    }

    // A heading followed by track 10 can locate d2t10 even if the
    // proposed jump skips to filler on d2t11. If d1t10 also exists,
    // require a matching run on the same disc.
    private bool ConfirmedEarlierOpener(int first, Evidence evidence)
    {
        if (
            first <= 1
            || withheld.ContainsKey(first)
            || SheetNotation.ExplicitLocator(evidence.Quote) is not { } printed
            || material.Codes[first - 1] is not { } file
            || printed.Number != file.Number
            || material.Codes.Count(c => c == file) != 1
        )
        {
            return false;
        }

        if (material.Codes.Count(c => c?.Number == printed.Number) == 1)
        {
            return true;
        }

        return !withheld.ContainsKey(first - 1)
            && material.Codes[first - 2] == file with { Number = file.Number - 1 }
            && groups[first - 1].LastOrDefault()?.Evidence is { } previous
            && previous.Source == evidence.Source
            && previous.Line < evidence.Line
            && SheetNotation.ExplicitLocator(previous.Quote)?.Number == file.Number - 1;
    }

    private PrintedSong? PrintedOpener(Section section, Evidence heading)
    {
        if (
            section.Line == 0
            || !material.Tracks[section.File - 1].NeedsTitle
            || material.Line(section.Line + 1) is not { } opener
            || opener.Evidence.Source != heading.Source
        )
        {
            return null;
        }

        // A comma-separated list can cite the same line for the entire set.
        var cited = rows.Where(r => r.Evidence == opener.Evidence).ToArray();
        return cited.Length <= 1
            ? cited.FirstOrDefault()
            : cited.FirstOrDefault(r => EvidenceText.StartsWithWords(opener.Text, r.Title));
    }

    private static bool HeadingStartsAtSong(RecordingMaterial material, Section section)
    {
        // A tape can open with Set II. Its first tuning file belongs to
        // that set even when the first song is on the second file.
        var earlier = material.Tracks.Take(section.File - 1);
        if (earlier.All(t => t.IsBreak))
        {
            return false;
        }

        // A model can name the first song even when the taper explicitly
        // printed an intro immediately after the set heading.
        var previous = material.Tracks[section.File - 2];
        return !previous.IsBreak
            || material.Line(section.Line + 1) is not { } first
            || !EvidenceText.ContainsWords(first.Text, previous.Key);
    }

    private static string? CheckSection(
        RecordingMaterial material,
        Section section,
        string label,
        Evidence? evidence,
        bool standalone
    )
    {
        if (evidence == null)
        {
            return "The cited heading is missing.";
        }

        if (section.File > material.PerformanceTrackCount)
        {
            return "This folder repeats the first transfer.";
        }

        if (section.Line == 0)
        {
            // AudioSection already verified the section in the audio tag.
            return null;
        }

        if (
            label.StartsWith("Encore ", StringComparison.Ordinal)
            && material.Sheets.Any(s =>
                s.Entries.Any(e => e.ContinuesEncore && e.Line.Evidence == evidence)
            )
        )
        {
            return "The sheet numbers songs in the same encore.";
        }

        if (!SheetNotation.SupportsSection(evidence.Quote, label))
        {
            return "The cited line does not identify this section.";
        }

        if (standalone)
        {
            // Some descriptions call the encore "Set III" and then
            // introduce the very same songs with "E:". Those adjacent
            // headings cannot justify two different playback positions.
            if (
                material.Line(section.Line + 1) is { } next
                && next.Evidence.Source == evidence.Source
                && SheetNotation.HeadingLabel(next.Text) is { } following
                && following != label
            )
            {
                return "The next line starts another section without any intervening music.";
            }

            return HeadingContradictsFile(material, section, evidence)
                ? "The numbered list places the heading elsewhere."
                : null;
        }

        if (DisagreesWithPosition(material, evidence, section.File))
        {
            return "The cited file number points elsewhere.";
        }

        return TimeDisagrees(evidence, material.Tracks[section.File - 1].File)
            ? "The printed duration disagrees with the file."
            : null;
    }

    private static bool HeadingContradictsFile(
        RecordingMaterial material,
        Section section,
        Evidence evidence
    )
    {
        // A standalone heading describes what follows. A dangling
        // “Encore” below the last numbered file cannot place a jump.
        var next = material.Line(section.Line + 1);
        if (next == null || next.Evidence.Source != evidence.Source)
        {
            return true;
        }

        var previous = material.Line(section.Line - 1);
        if (
            previous == null
            || previous.Evidence.Source != evidence.Source
            || SheetNotation.ExplicitLocator(previous.Text) is not { } before
        )
        {
            return false;
        }

        // A list can restart per disc or set. Only compare absolute
        // positions if both the files and the printed list count through.
        if (material.Codes.Where((code, i) => code?.Number != i + 1).Any())
        {
            return false;
        }

        if (before.Number == material.Tracks.Length)
        {
            return true;
        }

        if (
            SheetNotation.ExplicitLocator(next.Text) is not { } after
            || after.Number != before.Number + 1
        )
        {
            return false;
        }

        // The printed numbers can follow the original cut. Use the same
        // title and timing check as the sheet parser before trusting a
        // conflicting MP3 number, even on a complete list.
        if (
            after.Number > 0
            && after.Number <= material.Tracks.Length
            && material.Tracks[after.Number - 1].File.Original is { } original
            && EvidenceText.ContainsWords(next.Text, original.Title)
            && RecordingClaims
                .RetimedOriginals(material)
                .FirstOrDefault(n => n.Support.Evidence.Source == original.Name)
                is { } placed
        )
        {
            return section.File != placed.Track;
        }

        if (after.Number == section.File)
        {
            return false;
        }

        // An omitted interlude or a repeated number can offset the
        // entire sheet. Trust counts only on a complete numbered list.
        var numbers = material
            .Lines.Where(l => l.Evidence.Source == evidence.Source)
            .Select(l => SheetNotation.ExplicitLocator(l.Text)?.Number)
            .OfType<int>();
        return numbers.SequenceEqual(Enumerable.Range(1, material.Tracks.Length));
    }

    [GeneratedRegex(
        @"^(?:(?:set|encore)\s*(?:\d|i{1,3}|iv|one|two|three|four)?|late (?:show|set)|second set)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SectionLabel();
}
