using System;
using System.Linq;

namespace Relisten.Normalization.Recordings;

internal sealed partial class SheetAlignment
{
    private void MatchParagraphs()
    {
        foreach (
            var group in entries.Select((entry, index) => (entry, index)).GroupBy(x => x.entry.Set)
        )
        {
            var files = tracks.Where(t => codes[t.Position - 1]?.Set == group.Key).ToArray();
            if (files.Length != group.Count())
            {
                continue;
            }

            foreach (var (row, file) in group.Zip(files))
            {
                if (
                    row.entry.Key.Contains('|')
                    || row.entry.Title == null
                    || !file.NeedsTitle && file.Identity != row.entry.Key
                    || !TimeAgrees(row.entry, file.Position - 1)
                )
                {
                    break;
                }

                Link(row.index, file.Position, LinkBasis.Paragraph);
            }
        }
    }

    private void MatchBlocks(bool useSet)
    {
        var groups = entries
            .Select((row, i) => (row, i))
            .GroupBy(x => useSet ? x.row.Set : x.row.Disc)
            .Where(g => g.Key.HasValue);
        foreach (var group in groups)
        {
            var files = tracks
                .Where(t =>
                    (useSet ? codes[t.Position - 1]?.Set : codes[t.Position - 1]?.Disc) == group.Key
                )
                .ToArray();
            var rows = group.Select(x => x.i).ToArray();
            var inferredDisc =
                useSet && files.Length == 0 && group.Key == 1 && FirstSetFitsDisc(rows);
            if (inferredDisc)
            {
                files = tracks[..rows.Length];
            }

            if (rows.Length < 2 || files.Length == 0)
            {
                continue;
            }

            // Match the rest of the set if a documented lead-in or a
            // short fragment is the only thing missing from the list.
            if (useSet && UnlistedIntro(files, rows))
            {
                continue;
            }

            if (useSet && files.Length < rows.Length && MatchIncompleteSet(rows, files))
            {
                continue;
            }

            if (files.Length == rows.Length + 1 && MatchExtraFile(rows, files))
            {
                continue;
            }

            if (files.Length != rows.Length)
            {
                files = files.Where(t => !t.IsBreak && t.File.Seconds > 2).ToArray();
            }

            if (files.Length != rows.Length)
            {
                continue;
            }

            var mixed =
                rows.Any(i => entries[i].Code.HasValue) && !rows.All(i => entries[i].Code.HasValue);
            var numbersAgree = MatchesTimedBlock(rows, files);
            if (
                rows.Where(
                        (row, j) =>
                            mixed
                                && entries[row].Code is { } number
                                && number.Number != codes[files[j].Position - 1]?.Number
                            || !numbersAgree && !TimeAgrees(entries[row], files[j].Position - 1)
                            || links.TryGetValue(row, out var anchor)
                                && anchor.Position != files[j].Position
                    )
                    .Any()
            )
            {
                continue;
            }

            if (
                files
                    .Zip(files.Skip(1))
                    .Any(pair =>
                        codes[pair.First.Position - 1]!.Value.Number
                        >= codes[pair.Second.Position - 1]!.Value.Number
                    )
            )
            {
                continue;
            }

            // A wrapped summary can have the right count by accident.
            // Prefer a complete list or explicit disc and track numbers.
            var countOnly =
                inferredDisc || rows.Select(i => entries[i].Line).Distinct().Count() < rows.Length;
            for (var j = 0; j < rows.Length; j++)
            {
                var row = entries[rows[j]];
                var basis =
                    row.Code == null ? (countOnly ? LinkBasis.SectionCount : LinkBasis.Block)
                    : TimeAgrees(row, files[j].Position - 1) ? LinkBasis.Number
                    : LinkBasis.AlignedNumber;
                Link(rows[j], files[j].Position, basis);
            }
        }
    }

    // A disc or set can include an unlisted introduction or tail. An
    // extra file in the middle has no unique position without a landmark.
    private bool MatchExtraFile(int[] rows, RecordingTrack[] files)
    {
        if (
            rows.Length < 3
            || rows.Select(i => entries[i].Line).Distinct().Count() != rows.Length
            || files.Where((file, index) => file.Code?.Number != index + 1).Any()
        )
        {
            return false;
        }

        var first = files[0].File.Seconds;
        var last = files[^1].File.Seconds;
        var shortTime = Math.Min(first, last);
        if (
            shortTime is <= 0 or > 90
            || files.Count(f => f.File.Seconds < Math.Max(120, 2 * shortTime)) != 1
        )
        {
            return false;
        }

        var offset = first < last ? 1 : 0;
        var edge = entries[offset == 1 ? rows[0] : rows[^1]];
        if (
            edge.Title == null
            || RecordingTrack.IsLeadIn(TitleNormalizer.Normalize(edge.Title), true)
        )
        {
            return false;
        }

        for (var i = 0; i < rows.Length; i++)
        {
            var row = entries[rows[i]];
            var file = files[i + offset];
            if (
                row.Code is { } code && code.Number != file.Code?.Number
                || !TimeAgrees(row, file.Position - 1)
                || links.TryGetValue(rows[i], out var placed) && placed.Position != file.Position
                || !file.NeedsTitle
                    && (row.Title == null || !material.Titles.SameSongs(row.Title, file.File.Title))
            )
            {
                return false;
            }
        }

        for (var i = 0; i < rows.Length; i++)
        {
            Link(rows[i], files[i + offset].Position, LinkBasis.UnlistedEdge);
        }

        return true;
    }

    // Do not infer sets from discs. A printed first set can be placed
    // independently when every song fits disc one and both boundaries
    // agree, even if later sets span discs or omit a song.
    private bool FirstSetFitsDisc(int[] rows)
    {
        if (
            rows.Length < 3
            || rows.Length >= tracks.Length
            || rows.Length >= entries.Count
            || entries[0].Heading?.Label != "Set 1"
            || entries[rows.Length].Heading?.Label != "Set 2"
            || codes[rows.Length] is not { Disc: 2, Number: 1 }
        )
        {
            return false;
        }

        for (var i = 0; i < rows.Length; i++)
        {
            var track = tracks[i];
            if (
                rows[i] != i
                || entries[i].Code != null
                || entries[i].Disc != null
                || codes[i] is not { Disc: 1, Number: var number }
                || number != i + 1
                || !track.NeedsTitle && track.Identity != entries[i].Key
                || track.File.Seconds < 60 && !RecordingTrack.IsLeadIn(entries[i].Key, true)
            )
            {
                return false;
            }
        }
        return true;
    }

    // If s2t05 is missing but s2t06 through the last number are
    // present, leave the fifth song unlinked. Closing up the gap
    // would move every following title and the encore.
    private bool MatchIncompleteSet(int[] rows, RecordingTrack[] files)
    {
        var numbers = files.Select(t => codes[t.Position - 1]!.Value.Number).ToArray();
        if (
            files.Length < 5
            || numbers[0] != 1
            || numbers[^1] != rows.Length
            || numbers.Zip(numbers.Skip(1)).Any(p => p.First >= p.Second)
        )
        {
            return false;
        }

        for (var i = 0; i < files.Length; i++)
        {
            var index = rows[numbers[i] - 1];
            var row = entries[index];
            if (
                row.Code is { } code && code.Number != numbers[i]
                || !TimeAgrees(row, files[i].Position - 1)
                || links.TryGetValue(index, out var link) && link.Position != files[i].Position
            )
            {
                return false;
            }
        }

        foreach (var (number, file) in numbers.Zip(files))
        {
            Link(rows[number - 1], file.Position, LinkBasis.Number);
        }

        return true;
    }

    // Repeated short lead-ins at both set boundaries are evidence against
    // counting unnumbered music from file one. They don't tell us which
    // other songs share a file. Leave that for independent placements.
    private bool UnlistedIntro(RecordingTrack[] files, int[] rows)
    {
        if (
            rows.Length < 4
            || files.Length < 4
            || files[0].File.Seconds is <= 0 or > 120
            || !files[0].NeedsTitle
            || entries[rows[0]].Title is not { } first
            || RecordingTrack.IsLeadIn(TitleNormalizer.Normalize(first), true)
            || rows.Any(i => entries[i].Code != null || entries[i].Seconds != null)
        )
        {
            return false;
        }

        return RepeatedShortStarts();
    }

    private bool RepeatedShortStarts() =>
        tracks.Count(t =>
            codes[t.Position - 1] is { Set: not null, Number: 1 }
            && t.File.Seconds is > 0 and <= 120
            && t.NeedsTitle
            && t.Position < tracks.Length
            && tracks[t.Position].File.Seconds >= t.File.Seconds * 3
        ) >= 2;

    // A transfer can move a cut between two songs. Accept an imperfect
    // timing only inside a complete, independently numbered disc or set.
    private bool MatchesTimedBlock(int[] rows, RecordingTrack[] files)
    {
        var close = 0;
        for (var i = 0; i < rows.Length; i++)
        {
            var row = entries[rows[i]];
            if (row.Code == null || row.Code.Value.Number != codes[files[i].Position - 1]?.Number)
            {
                return false;
            }

            if (
                row.Seconds is { } seconds
                && RecordingTiming.FitsPrintedTime(files[i].File.Seconds, seconds)
            )
            {
                close++;
            }
        }

        return close >= 3 && close * 2 > rows.Length;
    }

    // A global track list can still describe the intact prefix of disc one.
    // Stop at the first missing file. Another disc restarts the numbering.
    private void MatchFirstDisc()
    {
        if (
            codes.FirstOrDefault() is not { Disc: 1, Number: 1 }
            || codes.SkipWhile(c => c?.Disc == 1).Any(c => c?.Disc == 1)
            || entries.Count < tracks.Length
            || entries.Any(e => e.Disc.HasValue)
        )
        {
            return;
        }

        var count = 0;
        while (
            count < tracks.Length
            && codes[count] is { Disc: 1 } code
            && code.Number == count + 1
            && entries[count].Code?.Number == code.Number
            && TimeAgrees(entries[count], count)
            && (!links.TryGetValue(count, out var link) || link.Position == count + 1)
        )
        {
            count++;
        }

        if (
            count >= 3
            && count < tracks.Length
            && codes[count]?.Disc == 1
            && codes[count]?.Number > count + 1
        )
        {
            for (var i = 0; i < count; i++)
            {
                Link(i, i + 1, LinkBasis.Number);
            }
        }
    }

    private void MatchCompleteList()
    {
        var numbered = Enumerable
            .Range(0, entries.Count)
            .Where(i => entries[i].Code.HasValue)
            .ToArray();
        if (numbered.Length >= 2)
        {
            TrySequence(numbered, true);
        }
        else if (entries.Count > 1)
        {
            TrySequence(Enumerable.Range(0, entries.Count).ToArray(), false);
        }
    }

    private void TrySequence(int[] rows, bool numbered)
    {
        if (!numbered && material.FitsNumberOrder(rows.Length))
        {
            MatchKnownOrder(rows, material.NumberOrder!, LinkBasis.NumberOrder);
            return;
        }

        if (!numbered && rows.Length == material.PerformerTracks?.Length)
        {
            MatchKnownOrder(rows, material.PerformerTracks, LinkBasis.Performer);
            return;
        }

        if (!numbered && UnlistedIntro(tracks, rows))
        {
            return;
        }

        var files = tracks;
        if (rows.Length != files.Length)
        {
            files = tracks.Where(t => !t.IsBreak).ToArray();
        }

        if (
            rows.Length != files.Length
            || rows.Length < 2
            || !FileOrderFits(rows, files)
            || (
                !numbered
                && links.Count < 2
                && !rows.Any(i => entries[i].Heading != null)
                && rows.Length < 4
            )
        )
        {
            return;
        }

        for (var j = 0; j < files.Length; j++)
        {
            var row = entries[rows[j]];
            var index = files[j].Position - 1;
            if (
                !TimeAgrees(row, index)
                || (links.TryGetValue(rows[j], out var link) && link.Position != index + 1)
            )
            {
                return;
            }

            if (!row.MatchesSection(codes[index]))
            {
                return;
            }

            if (numbered && j > 0)
            {
                int current = row.Code!.Value.Number;
                int previous = entries[rows[j - 1]].Code!.Value.Number;
                if (current != previous + 1 && current != 1 && current != 0)
                {
                    return;
                }
            }
        }

        for (var j = 0; j < files.Length; j++)
        {
            Link(rows[j], files[j].Position, LinkBasis.CompleteList);
        }
    }

    // A filename like "second-01" can start a new set without a d2 or
    // s2 locator. Only accept that restart at a printed boundary with
    // consecutive file numbers on both sides. Counting through a gap
    // could shift every song up to the heading.
    private bool FileOrderFits(int[] rows, RecordingTrack[] files)
    {
        var implicitRestart = false;
        var gap = false;
        for (var i = 1; i < files.Length; i++)
        {
            if (files[i].Code is not { } code || files[i - 1].Code is not { } prior)
            {
                continue;
            }

            if (code.Disc < prior.Disc || code.Set < prior.Set)
            {
                return false;
            }
            if (code.Disc != prior.Disc || code.Set != prior.Set)
            {
                continue;
            }
            if (code.Number >= prior.Number)
            {
                gap |= code.Number != prior.Number + 1;
                continue;
            }

            var row = entries[rows[i]];
            var newDisc = entries[rows[i - 1]].Disc is int disc && row.Disc == disc + 1;
            if (
                code.Number != 1
                || row.Heading == null && !newDisc
                || row.Code?.Number == 0
                || i + 1 >= files.Length
                || files[i + 1].Code?.Number != 2
            )
            {
                return false;
            }
            implicitRestart = true;
        }

        return !implicitRestart || !gap;
    }

    private void MatchKnownOrder(int[] rows, RecordingTrack[] files, LinkBasis basis)
    {
        for (var i = 0; i < rows.Length; i++)
        {
            var file = files[i];
            if (
                !entries[rows[i]].MatchesSection(file.Code)
                || !TimeAgrees(entries[rows[i]], file.Position - 1)
                || links.TryGetValue(rows[i], out var link) && link.Position != file.Position
                || !file.NeedsTitle && file.Identity != entries[rows[i]].Key
            )
            {
                return;
            }
        }

        for (var i = 0; i < rows.Length; i++)
        {
            Link(rows[i], files[i].Position, basis);
        }
    }

    private void MatchGaps()
    {
        var anchors = links.OrderBy(pair => pair.Key).ToArray();
        for (var i = 1; i < anchors.Length; i++)
        {
            var (left, before) = anchors[i - 1];
            var (right, after) = anchors[i];
            var count = right - left - 1;
            if (count <= 0 || after.Position <= before.Position + 1)
            {
                continue;
            }

            var span = tracks[before.Position..(after.Position - 1)];
            var files = span.Length == count ? span : span.Where(t => !t.IsBreak).ToArray();
            if (
                files.Length != count
                || files.Where((t, j) => !TimeAgrees(entries[left + j + 1], t.Position - 1)).Any()
            )
            {
                continue;
            }

            for (var j = 0; j < count; j++)
            {
                Link(left + j + 1, files[j].Position, LinkBasis.BetweenSongs);
            }
        }
    }
}
