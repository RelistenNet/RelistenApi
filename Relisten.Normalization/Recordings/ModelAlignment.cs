using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

/// Check the file links in one model response. A cited song can survive in
/// the printed order even when its file and section cannot be established.
internal sealed partial class ModelAlignment
{
    private readonly RecordingMaterial material;
    private readonly Dictionary<int, string> withheld = [];
    private readonly List<PrintedSong> rows;
    private readonly ILookup<int, PrintedSong> groups;
    private readonly int shifted;
    private readonly int firstShuffledFile;
    private readonly string? timingProblem;

    private ModelAlignment(RecordingMaterial material, NamedTrack[] proposed)
    {
        this.material = material;
        rows = CitedSongs(material, proposed, withheld);
        RejectUnsupportedChains();
        groups = rows.Where(s => s.Track.HasValue).ToLookup(s => s.Track!.Value);
        timingProblem = DisplacedList(groups, material.Tracks);
        shifted = ShiftedDisc(material.Codes, groups);
        firstShuffledFile =
            material.Tracks.FirstOrDefault(t => material.OutOfOrder(t.Position))?.Position
            ?? int.MaxValue;
    }

    internal sealed class Placements
    {
        public List<ModelTitle> Proposals { get; } = [];
        public List<ModelSection> SectionProposals { get; } = [];
        public List<NameClaim> Names { get; } = [];
        public List<StartClaim> Starts { get; } = [];
        public List<PrintedSong> Setlist { get; } = [];
    }

    public static Placements Read(RecordingMaterial material, Reading answer)
    {
        var result = new Placements();
        var alignment = new ModelAlignment(material, answer.Titles);
        alignment.PlaceCitedFiles(result, answer.Titles);
        alignment.RecordModelDecisions(result, answer.Titles);
        alignment.ReadSections(result, answer.Sections);
        return result;
    }

    private void PlaceCitedFiles(Placements result, NamedTrack[] proposed)
    {
        CheckCitedOrder();
        var files = material.Tracks;
        var matchesTags = material.MatchesTrackTags(
            groups
                .OrderBy(g => g.Key)
                .Select(g => SheetNotation.ExplicitLocator(g.First().Evidence.Quote))
        );
        var typical =
            files.Length == 0
                ? 0
                : files.Select(f => f.File.Seconds).Order().ElementAt(files.Length / 2);
        var gap = HasUnplacedMusic(proposed, Math.Max(180, typical));
        var prefix = gap ? AnchoredPrefix(files, rows, typical) : 0;
        var opener = gap && prefix == 0 && StartsWithPrintedOpener();
        var split = UnmarkedSplit(groups, files);
        var overflow = SkippedRows(material, groups);
        var slots = PrintedPositions().ToLookup(row => row.Evidence, row => row.Position);

        foreach (var group in groups)
        {
            var position = group.Key;
            // A medley is one proposal. A bad citation invalidates its
            // whole title, but the other cited parts still account for
            // this file in the list and stay in print without a link.
            if (withheld.ContainsKey(position))
            {
                continue;
            }

            var first = group.First().Evidence;
            var title = string.Join(" > ", group.Select(s => s.Title));
            var file = files[position - 1];
            var named = file.NeedsTitle && RecordingFileNames.Confirms(file.File.Name, title);
            var problem =
                SheetNotation.TentativeTitle().IsMatch(title)
                    ? "The notes describe this title as a guess."
                : split
                    ? "The songs span several files. No number, time or heading marks where to split the list."
                : files[position - 1].NeedsTitle && group.Any(s => overflow.Contains(s.Evidence))
                    ? "The sheet numbers more tracks than there are files. The missing or joined song could shift this title."
                : group.Any(s =>
                    slots.Contains(s.Evidence) && !slots[s.Evidence].Contains(position)
                )
                    ? "The file numbers and the printed order put this song elsewhere, counting gaps and blank rows."
                : CheckPlacement(material, group, file, title, matchesTags)
                    ?? timingProblem
                    ?? (named ? null : CheckFileOrder(position, first));
            if (
                problem == null
                && gap
                && position > prefix
                && !(opener && position == 1)
                && file.NeedsTitle
                && !named
                && !HasIndependentPosition(first.Quote, title)
                && !BetweenNamedFiles(files, position)
            )
            {
                problem = "A song-length file has no label. The list could be shifted here.";
            }

            if (problem != null)
            {
                withheld[position] = problem;
                continue;
            }

            var evidence = first with
            {
                Quote = string.Join("\n", group.Select(s => s.Evidence.Quote).Distinct()),
            };
            var reason =
                named ? "The printed song is also in this filename."
                : opener && position == 1
                    ? "The printed list opens with this song. File 1 is long enough for music. A later gap leaves the following positions uncertain."
                : position <= prefix
                    ? "The opening list fits through the only short interlude on this tape."
                : groups.Count == files.Length
                    ? "The model found a printed title for each playable file."
                : "The model linked this line to the file in a partial list.";
            result.Names.Add(
                new(position, title, new(Confidence.Likely, reason, evidence), LinkBasis.Model)
            );
        }
    }

    // A model can cover every file by citing one row repeatedly or
    // reversing part of a list. Neither file in a crossed pair is located
    // by order alone. A separate document has its own line numbering.
    private void CheckCitedOrder()
    {
        // A medley can cite the song in the list and extra parts in a
        // footnote. Only its first citation locates the file in the list.
        var openings = groups.OrderBy(g => g.Key).Select(g => g.First());
        foreach (var document in openings.GroupBy(r => r.Evidence.Source))
        {
            var citations = document.GroupBy(r => (r.Evidence.Line, r.Title));
            foreach (var repeated in citations.Where(c => c.Count() > 1))
            {
                // A printed segue may return to the same song.
                if (PrintedOccurrences(repeated.First()) < repeated.Count())
                {
                    foreach (var row in repeated)
                    {
                        Hold(
                            row,
                            "The same printed song on one line was assigned to several files."
                        );
                    }
                }
            }

            var ordered = document
                .Where(r => material.Tracks[r.Track!.Value - 1].NeedsTitle)
                .ToArray();
            // Check in both directions to catch both ends of an inversion.
            CheckOrder(ordered, forward: true);
            CheckOrder(ordered.Reverse(), forward: false);
        }

        void CheckOrder(IEnumerable<PrintedSong> sequence, bool forward)
        {
            var limit = forward ? int.MinValue : int.MaxValue;
            foreach (var row in sequence)
            {
                var line = row.Evidence.Line;
                if (forward ? line < limit : line > limit)
                {
                    Hold(row, "The printed songs and the proposed files are in different orders.");
                }
                else
                {
                    limit = line;
                }
            }
        }

        void Hold(PrintedSong song, string reason)
        {
            var position = song.Track!.Value;
            var track = material.Tracks[position - 1];
            if (
                track.NeedsTitle
                && !HasIndependentPosition(song.Evidence.Quote, song.Title)
                && !RecordingFileNames.Confirms(track.File.Name, song.Title)
            )
            {
                withheld.TryAdd(position, reason);
            }
        }
    }

    // Match the text that supplied the citation, with superscript footnotes
    // removed. A wrapped title has a combined quote and no single source line.
    private string CitedText(Evidence evidence) =>
        material.Lines.FirstOrDefault(l => l.Evidence == evidence)?.Text ?? evidence.Quote;

    private int PrintedOccurrences(PrintedSong song)
    {
        var quote = " " + TitleNormalizer.Normalize(CitedText(song.Evidence)) + " ";
        var title = " " + TitleNormalizer.Normalize(song.Title) + " ";
        var count = 0;
        var offset = 0;
        while ((offset = quote.IndexOf(title, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += title.Length - 1;
        }
        return count;
    }

    private bool HasUnplacedMusic(NamedTrack[] proposed, int minimumSeconds)
    {
        var files = material.Tracks;
        var missing = files
            .Where(t =>
                t.NeedsTitle && !groups.Contains(t.Position) && t.File.Seconds >= minimumSeconds
            )
            .Select(t => t.Position)
            .ToHashSet();
        if (missing.Count == 0)
        {
            return false;
        }

        // A song spilling past the last file is independent evidence of
        // a shift. A printed blank cannot account for this discrepancy.
        if (proposed.Any(t => t.File < 1 || t.File > files.Length))
        {
            return true;
        }

        foreach (var blank in proposed.Where(t => missing.Contains(t.File)))
        {
            if (PrintedBlank(blank, proposed))
            {
                missing.Remove(blank.File);
            }
        }
        return missing.Count > 0;
    }

    // A printed "?" between two identified cuts accounts for a file.
    // The placeholder itself must never appear as a proposed title.
    private bool PrintedBlank(NamedTrack proposal, NamedTrack[] proposed)
    {
        if (material.Line(proposal.Line) is not { } line)
        {
            return false;
        }

        if (
            material.Sheets.Any(s =>
                s.Entries.Count > material.Tracks.Length && s.Entries.Any(e => e.Line == line)
            )
        )
        {
            return false;
        }

        if (SheetNotation.IsPlaceholder(line.Text))
        {
            // Several consecutive songs can be unidentified. The line
            // numbers still have to advance with the file positions.
            bool Adjacent(int offset) =>
                material.Line(proposal.Line + offset)?.Evidence.Source == line.Evidence.Source
                && proposed.Any(t =>
                    t.File == proposal.File + offset && t.Line == proposal.Line + offset
                );
            return Adjacent(-1) && Adjacent(1);
        }
        if (
            groups[proposal.File - 1].LastOrDefault() is not { } before
            || groups[proposal.File + 1].FirstOrDefault() is not { } after
            || before.Evidence != line.Evidence
            || after.Evidence != line.Evidence
        )
        {
            return false;
        }

        var songs = SheetNotation.InlineList().Split(line.Text);
        for (var i = 1; i < songs.Length - 1; i++)
        {
            if (
                SheetNotation.IsUnidentifiedSlot(songs[i])
                && EvidenceText.ContainsWords(songs[i - 1], before.Title)
                && EvidenceText.ContainsWords(songs[i + 1], after.Title)
            )
            {
                return true;
            }
        }
        return false;
    }

    // A number that belongs to the song ("3-Eyed Serpent", "46 Days")
    // cannot place the song when the rest of the list has a gap.
    private static bool HasIndependentPosition(string text, string title) =>
        SheetNotation.HasLocator(text)
        && (
            !EvidenceText.StartsWithWords(text, title) || SheetNotation.PrintedSeconds(text) != null
        );

    // A missing song later in a list is a reason to stop counting, but
    // does not by itself displace the opener. Require the first words
    // of a list, a song-length opening file and a consistent start.
    private bool StartsWithPrintedOpener()
    {
        var files = material.Tracks;
        if (
            files.Length < 3
            || files[0].File.Seconds < 180
            || files[0].Code is { Number: not 1 } or { Disc: > 1 } or { Set: > 1 }
            || rows is not [{ Track: 1 } first, { Track: 2 } second, { Track: 3 } third, ..]
            || first.Evidence.Source != second.Evidence.Source
            || second.Evidence.Source != third.Evidence.Source
            || first.Evidence.Line > second.Evidence.Line
            || second.Evidence.Line > third.Evidence.Line
        )
        {
            return false;
        }

        var description = material.Lines.FirstOrDefault(l =>
            l.Evidence.Source == "metadata.description"
        );
        var printed = description?.Text ?? "";
        var colon = printed.IndexOf(':');
        if (colon > 0 && SheetNotation.ListTitle().IsMatch(printed[..colon]))
        {
            printed = printed[(colon + 1)..];
        }

        return EvidenceText.StartsWithWords(printed, first.Title)
            || material.Sheets.Any(s =>
                s.Entries is [{ Title: { } title } row, ..]
                && (row.Heading?.Label == "Set 1" || row.Disc == 1)
                && material.Titles.SameSongs(title, first.Title)
            );
    }

    // A later disc can play in order even when the first disc does
    // not. An unplaced song earlier in the list leaves the cross-disc
    // count uncertain. Extra songs after the recording ends do not.
    private bool SkippedSong(int position, Evidence evidence) =>
        position > firstShuffledFile
        && rows.Any(r =>
            r.Track == null
            && r.Evidence.Source == evidence.Source
            && r.Evidence.Line < evidence.Line
        );

    private string? CheckFileOrder(int position, Evidence evidence)
    {
        var text = evidence.Quote;
        if (position >= shifted)
        {
            return "The disc and the printed list restart at different files.";
        }

        if (SheetNotation.PrintedSeconds(text) != null)
        {
            return null;
        }

        var code = SheetNotation.ExplicitLocator(text);
        if (!code.HasValue && material.FollowsGap(position))
        {
            return "The filenames skip a number. This line has no track number or time to locate it after the gap.";
        }

        if (material.CassetteNumbers is { } numbers && code?.Number != numbers[position - 1])
        {
            return "The tape sides and the files have different numbering. This line does not identify this file.";
        }

        if (material.Interleaved)
        {
            return "Repeated track numbers interleave multiple lists. No time identifies this file.";
        }

        var outOfOrder = material.OutOfOrder(position);
        if ((outOfOrder || SkippedSong(position, evidence)) && !SheetNotation.HasLocator(text))
        {
            return "The files play out of order. The cited line has no number or duration.";
        }

        if (
            (outOfOrder || material.RepeatedNumber != null)
            && code.HasValue
            && (
                code.Value.Number == material.RepeatedNumber
                || code.Value.Number != material.Codes[position - 1]?.Number
            )
        )
        {
            return "A repeated or out-of-order number prevents a unique match to this file.";
        }

        return null;
    }

    // A model can name every file by silently dropping a numbered song.
    // Check the original rows in the same set or disc, including omissions
    // from the answer. A timed row or explicit file code can stand alone.
    private static HashSet<Evidence> SkippedRows(
        RecordingMaterial material,
        ILookup<int, PrintedSong> groups
    )
    {
        var uncertain = new HashSet<Evidence>();
        var cited = groups.SelectMany(g => g.Select(s => s.Evidence)).ToHashSet();
        foreach (var sheet in material.Sheets)
        {
            var numbered = sheet.Entries.Where(e => e.Code != null && e.Title != null).ToArray();
            if (
                numbered.Length <= material.Tracks.Length
                && !material.Codes.Any(c => c?.Set != null)
            )
            {
                continue;
            }

            foreach (var block in numbered.GroupBy(e => (e.Disc, e.Set)))
            {
                // A recording can simply end early. The contradiction is
                // a skipped line *inside* the stretch assigned to files.
                var span = block
                    .SkipWhile(e => !cited.Contains(e.Line.Evidence))
                    .Reverse()
                    .SkipWhile(e => !cited.Contains(e.Line.Evidence));
                if (span.All(e => cited.Contains(e.Line.Evidence)))
                {
                    continue;
                }

                var files = material.Tracks.AsEnumerable();
                if (block.Key.Disc is int disc && material.Codes.Any(c => c?.Disc == disc))
                {
                    files = files.Where(f => f.Code?.Disc == disc);
                }
                else if (block.Key.Set is int set && material.Codes.Any(c => c?.Set == set))
                {
                    files = files.Where(f => f.Code?.Set == set);
                }

                if (block.Select(e => e.Code!.Value.Number).Distinct().Count() <= files.Count())
                {
                    continue;
                }

                foreach (var entry in block)
                {
                    if (entry.Seconds == null && entry.Code is { Set: null, Disc: null })
                    {
                        uncertain.Add(entry.Line.Evidence);
                    }
                }
            }
        }
        return uncertain;
    }

    // Two sides of a tape can have ten songs between them. Knowing all
    // ten names does not tell us which song starts the second side.
    private static bool UnmarkedSplit(ILookup<int, PrintedSong> groups, RecordingTrack[] files)
    {
        if (files.Length < 2 || groups.Count != files.Length || files.Any(t => !t.NeedsTitle))
        {
            return false;
        }

        Evidence? previous = null;
        foreach (var group in groups.OrderBy(g => g.Key))
        {
            var first = group.First().Evidence;
            if (
                group.Last().Evidence.Line == first.Line
                || group.Any(s => SheetNotation.HasLocator(s.Evidence.Quote))
                || previous != null
                    && (previous.Source != first.Source || previous.Line + 1 != first.Line)
            )
            {
                return false;
            }
            previous = group.Last().Evidence;
        }

        return true;
    }

    // The diagnostic view retains rejected proposals, while only supported
    // lines can appear in the printed list. File links reflect what passed.
    private void RecordModelDecisions(Placements result, NamedTrack[] proposals)
    {
        foreach (
            var group in proposals
                .Where(a => a.File > 0 && a.File <= material.Tracks.Length)
                .GroupBy(a => a.File)
        )
        {
            result.Proposals.Add(
                new(
                    group.Key,
                    string.Join(" > ", group.Select(t => t.Title)).Replace('\0', '\uFFFD'),
                    withheld.GetValueOrDefault(group.Key)
                )
            );
        }

        var placed = result.Names.Select(n => n.Track).ToHashSet();
        // Only a single flat list has a common printed order. Multiple
        // documents have independent line numbers, and a footnote can
        // supply a later part of an earlier medley.
        var flat =
            rows.Select(s => s.Evidence.Source).Distinct().Count() == 1
            && groups.All(g => g.Count() == 1);
        IEnumerable<PrintedSong> printed = flat ? rows.OrderBy(s => s.Evidence.Line) : rows;
        foreach (var song in printed)
        {
            if (
                song.Track is int file
                && !placed.Contains(file)
                && result.Setlist.LastOrDefault() is { Track: null } last
                && last.Title == song.Title
                && last.Evidence == song.Evidence
                && PrintedOccurrences(song) == 1
            )
            {
                continue;
            }
            result.Setlist.Add(
                song.Track is { } track && !placed.Contains(track)
                    ? song with
                    {
                        Track = null,
                    }
                    : song
            );
        }
    }

    // Counted placements can run through the missing end of a disc.
    // Continuous sheet numbering across discs is normal. A restart in
    // both sequences at *different* files is the contradictory evidence.
    private static int ShiftedDisc(TrackCode?[] codes, ILookup<int, PrintedSong> groups)
    {
        int? unmatched = null;
        int? previous = null;
        for (var i = 0; i < codes.Length; i++)
        {
            var printed = groups[i + 1].FirstOrDefault() is { } song
                ? SheetNotation.ExplicitLocator(song.Evidence.Quote)?.Number
                : null;
            var fileRestart =
                i > 0
                && codes[i] is { Disc: int disc, Number: 1 }
                && codes[i - 1]?.Disc == disc - 1;
            var printedRestart = printed == 1 && previous > 1;
            if (fileRestart && printed > 1)
            {
                unmatched = i + 1;
            }
            if (printedRestart && !fileRestart && unmatched.HasValue && codes[i]?.Number > 1)
            {
                return unmatched.Value;
            }

            previous = printed;
        }

        return int.MaxValue;
    }

    private static List<PrintedSong> CitedSongs(
        RecordingMaterial material,
        NamedTrack[] answers,
        Dictionary<int, string> withheld
    )
    {
        var cited = new List<PrintedSong>();
        foreach (var answer in answers)
        {
            if (answer.Title.Contains('\0'))
            {
                withheld[answer.File] = "The proposed title contains an unreadable character.";
                continue;
            }

            var line = material.Line(answer.Line);
            var title = SheetNotation.PrintedTitle(
                answer.Title,
                line != null && SheetNotation.ExplicitLocator(line.Text).HasValue
            );
            if (title == null)
            {
                withheld[answer.File] =
                    "The proposed words looked like a number, file code or annotation.";
                continue;
            }

            var evidence = line == null ? null : FindQuote(material, line, title, answer.File);
            if (evidence == null || SheetNotation.IsTechnicalReport(evidence.Quote))
            {
                withheld[answer.File] =
                    evidence == null
                        ? "The proposed words were absent from the cited line and its neighbors."
                        : "The cited line is part of a technical report or credit.";
                continue;
            }

            if (material.IsHeader(evidence))
            {
                withheld[answer.File] = "This line identifies the venue or location.";
                continue;
            }

            if (SheetNotation.IsUnknownRow(evidence.Quote, title))
            {
                withheld[answer.File] = "The notes leave this song unidentified.";
                continue;
            }

            int? position =
                answer.File >= 1 && answer.File <= material.Tracks.Length ? answer.File : null;
            cited.Add(new(title, position, null, evidence));
        }

        // A taper can print an entire performance as one segue chain.
        // Only attach the remaining parts when there is a single playable
        // file and the complete, ordered chain accounts for the whole line.
        if (
            material.Tracks is [var only]
            && cited.Count > 1
            && only.File.Seconds >= 60 * cited.Count
            && cited.Any(song => song.Track == 1)
            && cited.Any(song => song.Track == null)
            && cited.All(song => song.Evidence == cited[0].Evidence)
            && cited[0].Evidence.Quote is { Length: <= 240 } lineText
            && lineText.Contains('>')
            && material.Titles.SameSongs(lineText, string.Join(" > ", cited.Select(s => s.Title)))
        )
        {
            return cited.Select(song => song with { Track = 1 }).ToList();
        }

        return cited;
    }

    // Separate claims can split a single song or reverse a medley. Reject
    // those parts before they reach the printed list. A footnote on another
    // line can still supply a separate part of the same file.
    private void RejectUnsupportedChains()
    {
        var lines = rows.Where(s => s.Track.HasValue)
            .ToLookup(s => (File: s.Track!.Value, s.Evidence));
        foreach (var line in lines.Where(g => g.Count() > 1))
        {
            var (file, evidence) = line.Key;
            var chain = string.Join(" > ", line.Select(s => s.Title));
            if (!CitesTitle(CitedText(evidence), chain, file))
            {
                withheld[file] =
                    "The proposed songs do not follow the printed order and song boundaries.";
                rows.RemoveAll(s => s.Track == file && s.Evidence == evidence);
            }
        }
    }

    // When the model has displaced a timed list, its untimed rows and jumps
    // are unsafe too. The parser can still place independently aligned rows.
    private static string? DisplacedList(ILookup<int, PrintedSong> groups, RecordingTrack[] files)
    {
        var timed = groups
            .Where(g => SheetNotation.PrintedSeconds(g.First().Evidence.Quote) != null)
            .ToArray();
        var conflicts = timed.Count(g => TimeDisagrees(g.First().Evidence, files[g.Key - 1].File));
        return conflicts >= 3 && conflicts * 2 > timed.Length
            ? $"{conflicts} of the {timed.Length} printed times contradict the model’s file positions."
            : null;
    }

    private static string? CheckPlacement(
        RecordingMaterial material,
        IEnumerable<PrintedSong> group,
        RecordingTrack track,
        string title,
        bool matchesTags
    )
    {
        var first = group.First().Evidence;
        if (group.Any(s => SheetNotation.MissingCue().IsMatch(s.Evidence.Quote)))
        {
            return "The sheet explicitly marks this song as missing.";
        }

        if (
            group.Any(s => DisagreesWithPosition(material, s.Evidence, track.Position, matchesTags))
        )
        {
            return "The printed track code points to a different file.";
        }

        if (
            group.Any(s =>
                s.Evidence.Source != first.Source || Math.Abs(s.Evidence.Line - first.Line) > 8
            )
        )
        {
            return "The titles for one file came from different lists or distant lines.";
        }

        if (
            track.File.Seconds is > 0 and < 10
            && SheetNotation.PrintedSeconds(first.Quote) == null
            && !Interlude().IsMatch(title)
        )
        {
            return "The untimed list does not identify what plays in this short fragment.";
        }

        var contradiction = group
            .Select(s => s.Evidence)
            .FirstOrDefault(e => TimeDisagrees(e, track.File));
        if (contradiction != null)
        {
            return $"This file lasts {track.File.Seconds}s. The line says {SheetNotation.PrintedSeconds(contradiction.Quote)}s.";
        }

        return title.Length > 480 ? "The proposed title was too long for one track." : null;
    }

    private static bool DisagreesWithPosition(
        RecordingMaterial material,
        Evidence evidence,
        int position,
        bool matchesTags = false
    )
    {
        var printed = SheetNotation.ExplicitLocator(evidence.Quote);
        return !matchesTags && SheetNotation.PrintedSeconds(evidence.Quote) == null
            ? material.ContradictsPosition(printed, position)
            : printed?.Contradicts(material.Codes[position - 1]) == true;
    }

    private static bool TimeDisagrees(Evidence evidence, RecordingFile file) =>
        SheetNotation.PrintedSeconds(evidence.Quote, file.Seconds) is { } time
        && !RecordingTiming.FitsPrintedTime(file.Seconds, time);

    // A uniquely short interlude far enough into a continuous printed
    // run can establish the preceding order. It says nothing about later
    // files. A short file by itself is never a reason to name it.
    private static int AnchoredPrefix(RecordingTrack[] files, List<PrintedSong> cited, int typical)
    {
        var shortFiles = files
            .Where(f => f.File.Seconds > 0 && f.File.Seconds <= Math.Min(120, typical / 3))
            .ToArray();
        if (
            shortFiles is not [var only]
            || only.Position < 3
            || only.Position > cited.Count
            || !Interlude().IsMatch(cited[only.Position - 1].Title)
        )
        {
            return 0;
        }

        var opening = cited.Take(only.Position).ToArray();
        for (var i = 0; i < opening.Length; i++)
        {
            if (
                opening[i].Track != i + 1
                || opening[i].Evidence.Source != opening[0].Evidence.Source
                || i > 0 && opening[i].Evidence.Line <= opening[i - 1].Evidence.Line
                || i < opening.Length - 1
                    && (
                        files[i].File.Seconds < only.File.Seconds * 2
                        || Interlude().IsMatch(opening[i].Title)
                    )
            )
            {
                return 0;
            }
        }

        return only.Position;
    }

    [GeneratedRegex(
        @"\b(?:intro|introduction|tuning|crowd|applause|banter|chat|interlude|announcer|announcement)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Interlude();

    private static bool BetweenNamedFiles(RecordingTrack[] files, int position) =>
        files.Take(position - 1).Any(t => !t.NeedsTitle && !t.IsBreak)
        && files.Skip(position).Any(t => !t.NeedsTitle && !t.IsBreak);

    private static Evidence? FindQuote(
        RecordingMaterial material,
        RecordingLine line,
        string title,
        int position
    )
    {
        if (CitesTitle(line.Text, title, position))
        {
            return line.Evidence;
        }

        // An adjacent line number is sometimes cited for a wrapped song.
        // Use the actual quote and reject multiple possible locations.
        var nearby = new[] { material.Line(line.Id - 1), material.Line(line.Id + 1) };
        var matches = nearby
            .OfType<RecordingLine>()
            .Where(l =>
                l.Evidence.Source == line.Evidence.Source && CitesTitle(l.Text, title, position)
            )
            .ToArray();
        if (matches.Length != 0)
        {
            return matches.Length == 1 ? matches[0].Evidence : null;
        }

        // Comma-separated summaries can wrap in the middle of a title.
        // Preserve both original lines and never cross a song separator.
        if (TitleParser.SegueSplit().IsMatch(title))
        {
            return null;
        }

        return WrappedTitle(nearby[0], line, title) ?? WrappedTitle(line, nearby[1], title);
    }

    private static Evidence? WrappedTitle(RecordingLine? first, RecordingLine? second, string title)
    {
        if (
            first == null
            || second == null
            || first.Evidence.Source != second.Evidence.Source
            || first.Evidence.Line + 1 != second.Evidence.Line
            || !first.Text.Contains(',')
            || !second.Text.Contains(',')
            || !char.IsLetterOrDigit(first.Text[^1])
            || !char.IsLetter(second.Text[0])
            || SectionNotation.HeadingLabel(second.Text) != null
        )
        {
            return null;
        }

        var lastWord = first.Text[(first.Text.LastIndexOf(',') + 1)..];
        var continuation = second.Text[..second.Text.IndexOf(',')];
        if (!EvidenceText.ContainsWords(lastWord + " " + continuation, title))
        {
            return null;
        }
        return first.Evidence with { Quote = first.Evidence.Quote + "\n" + second.Evidence.Quote };
    }

    private static bool CitesTitle(string text, string title, int position)
    {
        if (!TitleParser.SegueSplit().IsMatch(title))
        {
            return EvidenceText.ContainsWords(text, title);
        }

        // Preserve the split during word matching. The normal song key
        // removes punctuation, so "Fire > on the Mountain" would otherwise
        // match "Fire on the Mountain". A comma list can include other songs.
        if (EvidenceText.ContainsWords(WithSegues(text), WithSegues(title)))
        {
            return true;
        }

        // A credit in "A > B (writer) > A" can interrupt a literal quote.
        var row = text[SheetNotation.Numbered().Match(text).Length..].TrimStart();
        var time = SheetNotation.TimeBefore().Match(row);
        var printed = TitleParser.Parse(time.Success ? row[time.Length..] : text, position).Parts;
        var proposed = TitleParser.Parse(title).Parts;
        if (proposed.Count < 2 || printed.Count < proposed.Count)
        {
            return false;
        }

        // A set summary may put several chains on one line. The proposed
        // chain still has to occur as consecutive, complete songs.
        for (var i = 0; i <= printed.Count - proposed.Count; i++)
        {
            if (printed.Skip(i).Zip(proposed).All(p => NamesPart(p.First, p.Second)))
            {
                return true;
            }
        }
        return false;

        static string WithSegues(string line) =>
            TitleParser.SegueSplit().Replace(line.Replace('<', '>'), " segue ");

        static bool NamesPart(TitlePart part, TitlePart claim)
        {
            if (part.Key == claim.Key)
            {
                return true;
            }
            var open = part.Text.LastIndexOf(" (", StringComparison.Ordinal);
            return open > 0
                && part.Text.EndsWith(')')
                && TitleNormalizer.Normalize(part.Text[..open]) == claim.Key;
        }
    }

    private IEnumerable<(Evidence Evidence, int Position)> PrintedPositions()
    {
        foreach (var sheet in material.Sheets)
        {
            var missing = material.MissingOpening(sheet.Entries);
            if (missing == 0 && !material.HasNumberedSlots(sheet.Entries))
            {
                continue;
            }

            for (var i = 0; i < sheet.Entries.Count; i++)
            {
                yield return (sheet.Entries[i].Line.Evidence, i + 1 - missing);
            }
        }
    }
}
