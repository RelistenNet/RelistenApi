using System;
using System.Collections.Generic;
using System.Linq;

namespace Relisten.Normalization.Recordings;

internal sealed partial class SheetAlignment
{
    // A second folder can repeat an entire transfer. Counting across the
    // folder boundary lets a shifted tag in one copy mislabel the other.
    // Require the printed numbers and BOTH copies to agree independently.
    private bool MatchRepeatedList()
    {
        var count = entries.Count;
        if (count != material.PerformanceTrackCount || count == tracks.Length)
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            if (
                entries[i].Code?.Number != i + 1
                || !entries[i].MatchesSection(codes[i])
                || !entries[i].MatchesSection(codes[i + count])
                || !TimeAgrees(entries[i], i)
                || !TimeAgrees(entries[i], i + count)
            )
            {
                return false;
            }
        }

        for (var i = 0; i < count; i++)
        {
            Link(i, i + 1, LinkBasis.RepeatedList);
        }
        return true;
    }

    private bool MatchMissingOpening()
    {
        var missing = material.MissingOpening(entries);
        if (missing == 0 || links.Any(l => l.Key != l.Value.Position + missing - 1))
        {
            return false;
        }

        // A blank or an unexpected restart may be a disc label. Keep the
        // supported prefix, then let times and explicit codes place the rest.
        for (var i = 0; i < tracks.Length; i++)
        {
            var row = entries[i + missing];
            var file = codes[i]!.Value;
            if (
                row.Title == null
                || row.Code is { } printed
                    && printed.Number != file.Number
                    && printed.Number != i + missing + 1
            )
            {
                return false;
            }

            Link(i + missing, i + 1, LinkBasis.MissingOpening);
        }
        return true;
    }

    // The notes can put a separately numbered soundcheck at the end,
    // while playback starts with it. Compare the complete set/track
    // pairs before using titles, which can still follow the printed order.
    private bool MatchNumberedSets()
    {
        if (
            entries.Count != tracks.Length
            || !codes.Any(c => c?.Set == 0)
            || codes.Any(c => c?.Set == null)
            || entries.Any(e => e.Set == null || e.Code == null)
        )
        {
            return false;
        }

        var files = tracks.ToLookup(t => (t.Code!.Value.Set, t.Code.Value.Number));
        var positions = new int[entries.Count];
        for (var i = 0; i < entries.Count; i++)
        {
            var row = entries[i];
            if (
                files[(row.Set, row.Code!.Value.Number)].ToArray() is not [var file]
                || !TimeAgrees(row, file.Position - 1)
                || links.TryGetValue(i, out var link) && link.Position != file.Position
            )
            {
                return false;
            }
            positions[i] = file.Position;
        }

        if (positions.Distinct().Count() != tracks.Length)
        {
            return false;
        }

        for (var i = 0; i < positions.Length; i++)
        {
            Link(i, positions[i], LinkBasis.FileCode);
        }
        return true;
    }

    // Some transfers move the opening soundcheck disc after the concert
    // and renumber the concert discs from 1. Do not match the first audio
    // disc to the soundcheck merely because the counts happen to agree.
    private bool MatchSoundcheckDisc()
    {
        if (
            entries.Count != tracks.Length
            || entries.FirstOrDefault() is not { Disc: 1, Heading.Label: "Soundcheck" }
            || !codes.Any(c => c?.Set == 0)
        )
        {
            return false;
        }

        var files = tracks.OrderBy(t => t.Code?.Set == 0 ? 0 : 1).ToArray();
        var lastDisc = 0;
        var number = 0;
        for (var i = 0; i < files.Length; i++)
        {
            var file = files[i];
            var row = entries[i];
            if (row.Disc is not { } disc || file.Code is not { } code)
            {
                return false;
            }

            if (disc == lastDisc + 1)
            {
                lastDisc = disc;
                number = 0;
            }
            number++;

            if (
                disc != lastDisc
                || (disc == 1 ? code.Set != 0 : code.Disc != disc - 1)
                || code.Number != number
                || row.Code is { } printed && printed.Number != number
                || !TimeAgrees(row, file.Position - 1)
                || links.TryGetValue(i, out var anchor) && anchor.Position != file.Position
            )
            {
                return false;
            }
        }

        for (var i = 0; i < files.Length; i++)
        {
            Link(i, files[i].Position, LinkBasis.SoundcheckDisc);
        }

        return true;
    }

    // Keep the player order. The sheet must account for every file,
    // including a possible unnumbered interlude at the tape flip.
    private void MatchCassetteSides(int[] numbers)
    {
        if (entries.Count != numbers.Max())
        {
            return;
        }

        var number = 0;
        for (var i = 0; i < entries.Count; i++)
        {
            var row = entries[i];
            if (row.Code != null)
            {
                number++;
            }

            if (
                row.Code == null && (i + 1 != numbers[0] || entries.Count != tracks.Length)
                || row.Code is { } code && code.Number != number
            )
            {
                return;
            }
        }

        for (var file = 0; file < numbers.Length; file++)
        {
            var index = numbers[file] - 1;
            if (
                !TimeAgrees(entries[index], file)
                || links.TryGetValue(index, out var linked) && linked.Position != file + 1
            )
            {
                return;
            }
        }

        for (var file = 0; file < numbers.Length; file++)
        {
            Link(numbers[file] - 1, file + 1, LinkBasis.CassetteSide);
        }
    }

    // A gap in the printed codes can be a missing file or a typing
    // mistake. Require a complete second list with the same songs on
    // both sides of the gap before overriding an explicit file code.
    private void MatchSkippedNumber(TrackSheet sheet, IReadOnlyList<TrackSheet> sheets)
    {
        if (entries.Count != tracks.Length || sheets.Count < 2)
        {
            return;
        }

        for (var i = 1; i + 1 < entries.Count; i++)
        {
            if (
                codes[i] is not { Set: not null } file
                || file.Number <= 1
                || codes[i - 1] != (file with { Number = file.Number - 1 })
                || entries[i - 1].Code != codes[i - 1]
                || entries[i].Code != (file with { Number = file.Number + 1 })
            )
            {
                continue;
            }

            var end = i;
            while (end < codes.Length && codes[end]?.Set == file.Set)
            {
                end++;
            }

            var length = end - i;
            if (
                length < 2
                || Enumerable
                    .Range(i, length)
                    .Any(j =>
                        codes[j] != (file with { Number = file.Number + j - i })
                        || entries[j].Code != (file with { Number = file.Number + j - i + 1 })
                        || !TimeAgrees(entries[j], j)
                        || links.ContainsKey(j)
                        || placed.Contains(j + 1)
                    )
            )
            {
                continue;
            }

            var other = sheets.FirstOrDefault(s =>
                s.Source != sheet.Source
                && s.Entries.Count == entries.Count
                && Enumerable
                    .Range(i - 1, length + 1)
                    .All(j =>
                        entries[j].Key.Length > 0
                        && s.Entries[j].Key == entries[j].Key
                        && s.Entries[j].Code?.Contradicts(codes[j]) != true
                        && TimeAgrees(s.Entries[j], j)
                    )
            );
            if (other == null)
            {
                continue;
            }

            for (var j = i; j < end; j++)
            {
                Link(j, j + 1, LinkBasis.SkippedNumber, other.Entries[j].Line.Evidence);
            }
        }
    }

    // A transfer can have fewer discs than the sheet, or the typist
    // can skip a number. In both cases a run of existing titles can
    // place a heading more precisely than the obsolete numbering.
    private void MatchRevisedNumbering()
    {
        if (
            entries.Count < 3
            || tracks.Length < 3
            || entries.Any(e => e.Code?.Disc != null || e.Code?.Set != null)
        )
        {
            return;
        }

        var changedDiscs =
            codes.All(c => c?.Disc != null) && entries.Max(e => e.Disc) > codes.Max(c => c?.Disc);
        if (
            !changedDiscs
            && !entries
                .Zip(entries.Skip(1))
                .Any(p => p.First.Code?.Number + 1 < p.Second.Code?.Number)
        )
        {
            return;
        }

        int run = 0;
        for (var i = 0; i < Math.Min(entries.Count, tracks.Length); i++)
        {
            var row = entries[i];
            var file = tracks[i];
            if (
                file.NeedsTitle
                || row.Key.Length == 0
                || row.Key != file.Identity
                || !TimeAgrees(row, i)
            )
            {
                run = 0;
                continue;
            }
            run++;
            if (run < 3)
            {
                continue;
            }

            for (var j = run == 3 ? i - 2 : i; j <= i; j++)
            {
                if (
                    entries[j].Code?.Number != codes[j]?.Number
                    || entries[j].Disc != codes[j]?.Disc
                )
                {
                    Link(j, j + 1, LinkBasis.TaggedTitle);
                }
            }
        }
    }

    private void MatchFileNumbers(string? date)
    {
        MatchTrackTags();
        MatchDiscRestarts();
        MatchEquivalentCodes();
        MatchCodes();
        MatchNumberedRuns();
        MatchContinuedNumbering();
        MatchCompleteDiscs(date);
    }

    // The uploader may have renumbered a complete transfer without
    // renaming the files. Require the entire list, not a single tag.
    private void MatchTrackTags()
    {
        if (!material.MatchesTrackTags(entries.Select(row => row.Code)))
        {
            return;
        }

        for (var i = 0; i < entries.Count; i++)
        {
            if (
                !TimeAgrees(entries[i], i)
                || links.TryGetValue(i, out var anchor) && anchor.Position != i + 1
            )
            {
                return;
            }
        }

        for (var i = 0; i < entries.Count; i++)
        {
            Link(i, i + 1, LinkBasis.TrackTags);
        }
    }

    // Some files use s1t01 where the text uses d1t01. Require the
    // entire ordered sequence of pairs to agree, including all resets.
    // A missing song without a code stays in the list, unplaced.
    private void MatchEquivalentCodes()
    {
        if (codes.Length < 4 || codes.Any(c => c is not { Set: not null, Disc: null }))
        {
            return;
        }

        var rows = entries.Select((e, i) => (e, i)).Where(x => x.e.Code.HasValue).ToArray();
        if (
            rows.Length != tracks.Length
            || !rows.Any(r => r.e.Code?.Disc != null)
            || codes.Distinct().Count() != codes.Length
            || rows.Where(
                    (row, i) =>
                        row.e.Code is not { } code
                        || code.Disc.HasValue == code.Set.HasValue
                        || (code.Disc ?? code.Set) != codes[i]!.Value.Set
                        || code.Number != codes[i]!.Value.Number
                        || !TimeAgrees(row.e, i)
                        || links.TryGetValue(row.i, out var link) && link.Position != i + 1
                )
                .Any()
        )
        {
            return;
        }

        for (var i = 0; i < rows.Length; i++)
        {
            Link(rows[i].i, i + 1, LinkBasis.Block);
        }
    }

    // A disc boundary alone says nothing about sets. Require a numbered
    // restart on the sheet too. A transfer can split the last section
    // across more discs, but then it must fit all remaining files exactly.
    private void MatchDiscRestarts()
    {
        if (
            entries.Count <= tracks.Length
            || entries.Any(e => e.Code == null)
            || codes.Any(c => c?.Disc == null)
        )
        {
            return;
        }

        var bySet = entries.All(e => e.Set.HasValue);
        var sections = entries
            .Select((e, index) => (e, index))
            .GroupBy(x => bySet ? x.e.Set : x.e.Disc)
            .ToArray();
        var discs = tracks.GroupBy(t => codes[t.Position - 1]!.Value.Disc).ToArray();
        if (
            sections.Length < 2
            || sections.Length > discs.Length
            || !bySet && sections.Length == discs.Length
            || !sections
                .SelectMany(s => s)
                .Select(r => r.index)
                .SequenceEqual(Enumerable.Range(0, entries.Count))
            || discs
                .Where(
                    (d, i) =>
                        d.Key != i + 1
                        || !d.Select(f => f.Code!.Value.Number)
                            .SequenceEqual(Enumerable.Range(1, d.Count()))
                )
                .Any()
        )
        {
            return;
        }

        var candidates = new List<(int Index, int Position)>();
        var complete = false;
        var sameLayout = sections.Length == discs.Length;
        for (var group = 0; group < sections.Length; group++)
        {
            var rows = sections[group].ToArray();
            var acrossDiscs = group == sections.Length - 1 && discs.Length > sections.Length;
            var files = acrossDiscs
                ? discs.Skip(group).SelectMany(d => d).ToArray()
                : discs[group].ToArray();
            if (
                sections[group].Key != group + 1
                || files.Length < 2
                || files.Length > rows.Length
                || acrossDiscs && files.Length != rows.Length
                || rows.Where(
                        (r, i) =>
                            r.e.Code!.Value.Number != i + 1
                            || r.e.Disc.HasValue && r.e.Disc != discs[group].Key
                    )
                    .Any()
            )
            {
                return;
            }

            // If the disc layout changed, a shorter disc may have a
            // joined pair of songs anywhere. Only count complete blocks.
            if (!sameLayout && files.Length != rows.Length)
            {
                continue;
            }

            complete |= files.Length == rows.Length;
            for (var index = 0; index < files.Length; index++)
            {
                var file = files[index];
                var (entry, row) = rows[index];
                if (
                    entry.Code!.Value.Contradicts(file.Code)
                    || !file.NeedsTitle && file.Identity != entry.Key
                    || !TimeAgrees(entry, file.Position - 1)
                    || links.TryGetValue(row, out var link) && link.Position != file.Position
                )
                {
                    return;
                }

                candidates.Add((row, file.Position));
            }
        }

        if (complete && discs.SelectMany(d => d).SequenceEqual(tracks))
        {
            foreach (var (row, position) in candidates)
            {
                Link(row, position, LinkBasis.DiscRestart);
            }
        }
    }

    private void MatchCodes()
    {
        var numbered = entries
            .Select((row, i) => (row, i))
            .Where(x => x.row.Code.HasValue)
            .ToList();
        if (numbered.Count < 2)
        {
            return;
        }

        var fileCodes = codes
            .Select((code, i) => (code, i))
            .Where(x => x.code.HasValue)
            .ToLookup(x => x.code!.Value.Number);
        // A misspelt recording prefix can sort t19 ahead of t01. A
        // one-to-one map of 1..N is independent of playback order.
        var allNumbers = Enumerable.Range(1, tracks.Length);
        var uniqueNumbers =
            fileCodes.Count == tracks.Length
            && fileCodes.All(g => g.Count() == 1)
            && fileCodes.Select(g => g.Key).Order().SequenceEqual(allNumbers)
            && numbered.Select(x => x.row.Code!.Value.Number).SequenceEqual(allNumbers);

        // One duplicated number can be an extra unlisted song. Leave
        // both copies open and use only the other unique printed codes.
        var singleRepeat =
            material.RepeatedNumber.HasValue
            && numbered
                .Select(x => x.row.Code!.Value.Number)
                .SequenceEqual(Enumerable.Range(1, tracks.Length - 1));

        foreach (var (row, i) in numbered)
        {
            var printed = row.Code!.Value;
            var files = fileCodes[printed.Number]
                .Where(f =>
                {
                    var code = f.code!.Value;
                    // A disc heading can group files that encode only
                    // the set. A printed s2t03 still locates s2t03.
                    return (
                            row.Disc == null
                            || code.Disc == row.Disc
                            || code.Disc == null && printed.Set.HasValue && printed.Set == code.Set
                        ) && (row.Set == null || code.Set == null || code.Set == row.Set);
                })
                .ToArray();
            if (files.Length > 1 && row.Seconds.HasValue)
            {
                // Two edits can share a file code. Only one can have
                // the duration printed next to that code.
                files = files.Where(f => TimeAgrees(row, f.i)).ToArray();
            }
            if (files.Length != 1)
            {
                continue;
            }

            var (file, index) = files[0];
            var code = file!.Value;
            var local = printed.Disc.HasValue || printed.Set.HasValue;
            if (
                local
                && (
                    printed.Set.HasValue && printed.Set != code.Set
                    || printed.Disc.HasValue && printed.Disc != code.Disc
                )
            )
            {
                continue;
            }

            var block = numbered.Where(x =>
                (code.Disc == null || x.row.Disc == row.Disc)
                && (code.Set == null || x.row.Set == row.Set)
            );
            if (block.Count(x => x.row.Code!.Value.Number == printed.Number) != 1)
            {
                continue;
            }

            if (!local)
            {
                // A bare T01 can recur in several folders without an explicit
                // disc number. The last file of a longer folder is not T13 of
                // the show simply because it is the only T13 in the item.
                if (
                    !singleRepeat
                    && code.Disc == null
                    && code.Set == null
                    && fileCodes.Any(g => g.Count() > 1)
                )
                {
                    continue;
                }

                var blockFiles = codes.Where(c =>
                    c.HasValue && c.Value.Disc == code.Disc && c.Value.Set == code.Set
                );
                if (
                    !uniqueNumbers
                    && !singleRepeat
                    && !material.HasNumberGap(code)
                    && !row.Seconds.HasValue
                    // Some tapers number only the blanks. “Track 02” and
                    // “Track 04” can locate the named song between them.
                    && !(block.Count() >= 2 && block.All(x => x.row.Title == null))
                    && !block
                        .Select(x => x.row.Code!.Value.Number)
                        .SequenceEqual(blockFiles.Select(c => c!.Value.Number))
                )
                {
                    continue;
                }
            }

            if (TimeAgrees(row, index))
            {
                Link(i, index + 1, local ? LinkBasis.FileCode : LinkBasis.Number);
            }
        }
    }

    // A damaged line need not invalidate an entire list. Require one
    // printed row per audio file, and independent consecutive filenames.
    // Never reinterpret an explicit disc or set locator.
    private void MatchNumberedRuns()
    {
        if (entries.Count != tracks.Length || entries.Count < 5 || codes.Any(c => c == null))
        {
            return;
        }

        var errors = new List<int>();
        var anchors = 0;
        for (var i = 0; i < entries.Count; i++)
        {
            var row = entries[i];
            var file = codes[i]!.Value;
            if (
                row.Code is { Disc: not null } or { Set: not null }
                || row.Disc != null && file.Disc != null && row.Disc != file.Disc
                || row.Set != null && file.Set != null && row.Set != file.Set
                || !TimeAgrees(row, i)
                || links.TryGetValue(i, out var existing) && existing.Position != i + 1
            )
            {
                return;
            }

            var prior = i > 0 ? codes[i - 1] : null;
            var restart = prior?.Disc != file.Disc || prior?.Set != file.Set;
            if (file.Number != (i == 0 || restart ? 1 : prior!.Value.Number + 1))
            {
                return;
            }

            if (row.Code?.Number != file.Number)
            {
                errors.Add(i);
            }

            if (row.Seconds != null || !tracks[i].NeedsTitle && row.Key == tracks[i].Identity)
            {
                anchors++;
            }
        }

        if (errors.Count == 0)
        {
            return;
        }

        if (errors is [var index] && IsLocalTypo(index, anchors))
        {
            for (var i = 0; i < tracks.Length; i++)
            {
                Link(i, i + 1, LinkBasis.MistypedNumber);
            }
            return;
        }

        // Count in from the ends only when the filenames count straight
        // through. A repeated bare number could refer to either row.
        if (codes[^1]?.Number != tracks.Length)
        {
            return;
        }

        var numbers = entries.ToLookup(e => e.Code?.Number);
        LinkRun(0, errors[0]);
        LinkRun(errors[^1] + 1, entries.Count);

        void LinkRun(int first, int end)
        {
            if (end - first < 3)
            {
                return;
            }

            for (var i = first; i < end; i++)
            {
                if (numbers[i + 1].Count() == 1)
                {
                    Link(i, i + 1, LinkBasis.Number);
                }
            }
        }
    }

    private bool IsLocalTypo(int index, int anchors)
    {
        if (codes[index] is not { Number: > 1 } file || entries[index].Code is not { Number: > 1 })
        {
            return false;
        }

        // At a boundary, only allow a repeated number with independent anchors.
        var next = index + 1 < entries.Count ? codes[index + 1] : null;
        var repeated = entries[index - 1].Code == entries[index].Code;
        return next?.Number == file.Number + 1 || repeated && anchors >= 2;
    }

    // A disc split sometimes changes d2t07 to d3t07 without changing
    // the numbering. Only permit a different disc for an intact suffix
    // after a verified prefix. A restart at 01 remains a hard boundary.
    private void MatchContinuedNumbering()
    {
        if (entries.Count != tracks.Length || entries.Count < 6)
        {
            return;
        }

        var split = 0;
        while (
            split < entries.Count
            && links.TryGetValue(split, out var link)
            && link.Position == split + 1
        )
        {
            split++;
        }

        if (
            split < 3
            || entries.Count - split < 3
            || codes[split - 1] is not { Disc: int disc, Number: >= 3 } previous
        )
        {
            return;
        }

        for (var i = split; i < entries.Count; i++)
        {
            var number = previous.Number + i - split + 1;
            if (
                entries[i].Code != new TrackCode(disc, null, number)
                || codes[i] != new TrackCode(disc + 1, null, number)
                || !TimeAgrees(entries[i], i)
                || links.ContainsKey(i)
                || placed.Contains(i + 1)
            )
            {
                return;
            }
        }

        for (var i = split; i < entries.Count; i++)
        {
            Link(i, i + 1, LinkBasis.ContinuedNumbering);
        }
    }

    // A sheet that independently states where each disc begins can
    // locate a complete disc even if another disc is incomplete. File tags
    // are frequently drawn from a different list that omits the crowd.
    private void MatchCompleteDiscs(string? date)
    {
        var groups = entries
            .Select((row, i) => (row, i))
            .Where(x => x.row.Disc.HasValue)
            .GroupBy(x => x.row.Disc)
            .ToList();
        foreach (var group in groups)
        {
            var files = tracks.Where(t => codes[t.Position - 1]?.Disc == group.Key).ToArray();
            var basis = LinkBasis.Block;
            if (
                files.Length > group.Count()
                && date != null
                && files.All(t => t.File.FilenameDate != null)
            )
            {
                // An extra file dated the previous night can repeat a disc
                // and track number. Keep it in playback and out of this run.
                files = files.Where(t => t.File.FilenameDate == date).ToArray();
                basis = LinkBasis.DatedDisc;
            }

            if (
                files.Length < 3
                || files.Length != group.Count()
                || group.Any(x => x.row.Code.HasValue)
            )
            {
                continue;
            }

            var rows = group.ToArray();
            if (
                rows.Where(
                        (x, i) =>
                            codes[files[i].Position - 1]?.Number != i + 1
                            || !TimeAgrees(x.row, files[i].Position - 1)
                            || links.TryGetValue(x.i, out var existing)
                                && existing.Position != files[i].Position
                    )
                    .Any()
            )
            {
                continue;
            }

            for (var j = 0; j < rows.Length; j++)
            {
                Link(rows[j].i, files[j].Position, basis);
            }
        }
    }
}
