using System;
using System.Collections.Generic;
using System.Linq;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

internal sealed partial class SheetAlignment
{
    // A tagger can omit one printed song and assign each later title
    // one file early until the next disc or set. Require a complete
    // sheet and a run of matching names ending at a blank or a duplicated
    // last title. For a duplicate, require printed numbers throughout.
    private void MatchDroppedTag()
    {
        if (
            entries.Count != tracks.Length
            || entries.Count < 5
            || material.Interleaved
            || material.Reordered
        )
        {
            return;
        }

        for (var end = 3; end < tracks.Length; end++)
        {
            if (
                entries[end].Key != tracks[end - 1].Identity
                || !tracks[end].NeedsTitle
                    && (
                        end != tracks.Length - 1
                        || tracks[end].Identity != tracks[end - 1].Identity
                        || entries.Where((row, i) => row.Code?.Number != i + 1).Any()
                    )
            )
            {
                continue;
            }

            var start = end;
            var shifted = 0;
            while (start > 0)
            {
                var tag = tracks[start - 1];
                if (tag.NeedsTitle || tag.Identity == entries[start - 1].Key)
                {
                    break;
                }

                if (tag.Identity == entries[start].Key)
                {
                    shifted++;
                }

                start--;
            }

            if (shifted < 3 || shifted * 5 < 4 * (end - start))
            {
                continue;
            }

            var run = Enumerable.Range(start, end - start + 1);
            if (
                run.Any(i =>
                    !TimeAgrees(entries[i], i)
                    || entries[i].Title == null
                    || material.ContradictsPosition(entries[i].Code, i + 1)
                    || links.TryGetValue(i, out var link) && link.Position != i + 1
                )
            )
            {
                continue;
            }

            foreach (var row in run)
            {
                Link(row, row + 1, LinkBasis.OmittedTag);
            }
        }
    }

    // A track tag can join songs which the taper printed on separate
    // lines. An extra file earlier in the set can hide this split by
    // making the overall counts agree. Require the whole chain and both
    // neighbors. A repeated chain or a conflicting duration stays open.
    private void MatchJoinedSongs()
    {
        for (var i = 1; i + 1 < tracks.Length; i++)
        {
            var file = tracks[i];
            var count = file.Parsed.Parts.Count;
            if (
                file.NeedsTitle
                || count < 2
                || placed.Contains(file.Position)
                || tracks[i - 1].NeedsTitle
                || tracks[i + 1].NeedsTitle
            )
            {
                continue;
            }

            var matches = Enumerable
                .Range(1, Math.Max(0, entries.Count - count - 1))
                .Where(row =>
                    entries[row - 1].Key == tracks[i - 1].Identity
                    && entries[row + count].Key == tracks[i + 1].Identity
                    && string.Join('|', entries.Skip(row).Take(count).Select(e => e.Key))
                        == file.Identity
                )
                .Take(2)
                .ToArray();
            if (matches is not [var first] || tracks.Count(t => t.Identity == file.Identity) > 1)
            {
                continue;
            }

            var parts = entries.GetRange(first, count);
            if (
                parts.Skip(1).Any(e => e.Heading != null)
                || parts.Any(e =>
                    e.Seconds != null
                    || e.Code?.Contradicts(file.Code) == true
                    || SheetNotation.MissingCue().IsMatch(e.Line.Text)
                )
                || Enumerable.Range(first, count).Any(links.ContainsKey)
                || !CanAnchor(first - 1, i - 1)
                || !CanAnchor(first + count, i + 1)
            )
            {
                continue;
            }

            Link(first - 1, i, LinkBasis.TaggedTitle);
            Link(first + count, i + 2, LinkBasis.TaggedTitle);
            placed.Add(file.Position);
            for (var row = first; row < first + count; row++)
            {
                links.Add(row, new FileLink(file.Position, LinkBasis.JoinedSongs));
            }
        }

        bool CanAnchor(int row, int file) =>
            entries[row].Key.Length > 0
            && TimeAgrees(entries[row], file)
            && entries[row].Code?.Contradicts(codes[file]) != true
            && !SheetNotation.MissingCue().IsMatch(entries[row].Line.Text)
            && (
                links.TryGetValue(row, out var existing)
                    ? existing.Position == file + 1
                    : !placed.Contains(file + 1)
            );
    }

    private void MatchTagOmissions()
    {
        MatchShiftedTags();
        MatchSkippedOpenings();
        MatchOmittedLeadIns();
        MatchOmittedFragment();
    }

    // Some archive.org tags skip introductions or unidentified tracks. A
    // title match then points to the previous file, even for a set opener.
    // Test the omission directly against the whole sheet before trusting
    // those tags. This changes placements, never the tags themselves.
    private void MatchShiftedTags()
    {
        if (entries.Count != tracks.Length || entries.Count < 5)
        {
            return;
        }

        var numberedBlanks = material.HasNumberedSlots(entries);
        var same = 0;
        var shifted = 0;
        var music = 0;
        for (var i = 0; i < entries.Count; i++)
        {
            var row = entries[i];
            var file = codes[i];
            if (
                !TimeAgrees(row, i)
                || row.Code?.Contradicts(file) == true
                || row.Disc.HasValue && file?.Disc != null && row.Disc != file.Value.Disc
                || row.Set.HasValue && file?.Set != null && row.Set != file.Value.Set
                || links.TryGetValue(i, out var link) && link.Position != i + 1
            )
            {
                return;
            }

            // A blank at the end of a set can absorb the earlier
            // omission. Count the next section from its own first file.
            if (i > 0 && row.Heading != null && tracks[i - 1].NeedsTitle)
            {
                music = i;
            }

            if (!tracks[i].NeedsTitle && tracks[i].Identity == row.Key)
            {
                same++;
            }

            if (
                row.Title == null
                    ? numberedBlanks
                    : RecordingTrack.IsLeadIn(TitleNormalizer.Normalize(row.Title), true)
            )
            {
                continue;
            }

            if (music < i && !tracks[music].NeedsTitle && tracks[music].Identity == row.Key)
            {
                shifted++;
            }

            music++;
        }

        if (shifted >= 3 && shifted > same * 2 && shifted * 2 >= tracks.Count(t => !t.NeedsTitle))
        {
            for (var i = 0; i < entries.Count; i++)
            {
                Link(i, i + 1, LinkBasis.SheetOrder);
            }
        }
    }

    // Tags copied straight from an unnumbered set list can skip a file
    // at the start of each set. Require consecutive filenames throughout
    // and evidence of the omitted audio, not just a difference in counts.
    private void MatchSkippedOpenings()
    {
        var extra = tracks.Length - entries.Count;
        if (
            extra < 1
            || entries.Count < 8
            || links.Count != 0
            || entries.Any(e =>
                e.Set == null
                || e.Seconds != null
                || e.Code is { Disc: not null } or { Set: not null }
            )
            || tracks.Skip(entries.Count).Any(t => !t.NeedsTitle)
            || entries.Where((e, i) => e.Key == tracks[i].Identity).Count() < 0.8 * entries.Count
            || entries[^1].Key != tracks[entries.Count - 1].Identity
        )
        {
            return;
        }

        var sets = entries.GroupBy(e => e.Set).ToArray();
        var files = tracks.GroupBy(t => DiscNumber(codes[t.Position - 1]).Disc).ToArray();
        if (sets.Length != files.Length || sets.Length < 2 || extra > sets.Length)
        {
            return;
        }

        var positions = new List<int>();
        var hasLeadIn = false;
        for (var i = 0; i < sets.Length; i++)
        {
            var rows = sets[i].ToArray();
            var block = files[i].ToArray();
            var skip = block.Length - rows.Length;
            if (
                sets[i].Key != i + 1
                || files[i].Key != i + 1
                || skip is < 0 or > 1
                || rows.Length < 3
                || block.Where((t, j) => DiscNumber(codes[t.Position - 1]).Number != j + 1).Any()
                || rows.Where((row, j) => row.Code is { } c && c.Number != j + 1).Any()
            )
            {
                return;
            }

            if (skip == 1)
            {
                var first = block[0].File;
                var namedIntro =
                    RecordingFileNames.FileTitle(first.Name) is { } label
                    && RecordingTrack.IsLeadIn(TitleNormalizer.Normalize(label), true);
                if (first.Seconds is <= 0 or > 180 || block[1].File.Seconds < first.Seconds * 2)
                {
                    return;
                }
                hasLeadIn |= namedIntro || first.Seconds <= 30;
            }
            positions.AddRange(block.Skip(skip).Select(f => f.Position));
        }

        if (!hasLeadIn || !positions.SequenceEqual(positions.Order()))
        {
            return;
        }

        for (var i = 0; i < positions.Count; i++)
        {
            Link(i, positions[i], LinkBasis.OmittedIntro);
        }
    }

    // Archive tags often skip a short lead-in. Matching each of those
    // tags independently would move the encore onto the break. Test the
    // omission against the entire local run before treating tags as anchors.
    private void MatchOmittedLeadIns()
    {
        // A short file before a single continuous list can account for
        // the only unnamed file being at the end. Every existing title
        // must agree with the unshifted list and every song be far longer.
        if (
            entries.Count >= 5
            && tracks.Length == entries.Count + 1
            && tracks[0].File.Seconds is > 0 and <= 90
            && tracks.Skip(1).All(t => t.File.Seconds >= tracks[0].File.Seconds * 3)
            && entries
                .Select((e, i) => e.Code?.Number == i + 1 && e.Key == tracks[i].Identity)
                .All(ok => ok)
            && codes.Select((code, i) => code?.Number == i + 1).All(ok => ok)
            && CanShift(0, 0, entries.Count)
        )
        {
            for (var row = 0; row < entries.Count; row++)
            {
                Link(row, row + 2, LinkBasis.OmittedIntro);
            }
            return;
        }

        var candidates = new List<(int Row, int File, int Length)>();
        foreach (
            var disc in entries
                .Select((row, i) => (row.Disc, i))
                .Where(x => x.Disc.HasValue)
                .GroupBy(x => x.Disc)
        )
        {
            var files = tracks.Where(t => codes[t.Position - 1]?.Disc == disc.Key).ToArray();
            if (
                disc.Count() < 4
                || files.Length != disc.Count() + 1
                || disc.Last().i - disc.First().i + 1 != disc.Count()
                || files[^1].Position - files[0].Position != disc.Count()
                || files[0].File.Seconds is <= 0 or > 135
                || files[1].File.Seconds < files[0].File.Seconds * 3
                || !CanShift(disc.First().i, files[0].Position - 1, disc.Count())
            )
            {
                continue;
            }

            candidates.Add((disc.First().i, files[0].Position - 1, disc.Count()));
        }

        foreach (var (row, file, length) in candidates)
        {
            // Repeated short openings on separate discs, or a listed
            // crowd track that otherwise lands on a long song.
            if (
                candidates.Count < 2
                && !Enumerable
                    .Range(0, length)
                    .Any(k =>
                        entries[row + k].Title is { } name
                        && RecordingTrack.IsLeadIn(TitleNormalizer.Normalize(name), true)
                        && ShortBreak(file + k + 1)
                        && tracks[file + k].File.Seconds > tracks[file + k + 1].File.Seconds * 3
                    )
            )
            {
                continue;
            }

            for (var k = 0; k < length; k++)
            {
                Link(row + k, file + k + 2, LinkBasis.OmittedIntro);
            }
        }

        // A single-song encore after a dedicated break. The sole extra
        // file must be at the end of an otherwise aligned run.
        if (
            entries.Count >= 4
            && tracks.Length >= 5
            && entries[^1].Heading?.IsEncore == true
            && ShortBreak(tracks.Length - 2)
            && tracks[^1].File.Seconds >= tracks[^2].File.Seconds * 2
            && CanShift(entries.Count - 4, tracks.Length - 5, 4)
        )
        {
            Link(entries.Count - 1, tracks.Length, LinkBasis.OmittedBreak);
        }
    }

    private bool CanShift(int row, int file, int count)
    {
        if (!tracks[file + count].NeedsTitle)
        {
            return false;
        }

        var agree = 0;
        for (var i = 0; i < count; i++)
        {
            var entry = entries[row + i];
            var tag = tracks[file + i];
            if (
                links.ContainsKey(row + i)
                || entry.Seconds != null
                || entry.Code is { } code && (code.Set != null || code.Disc != null)
                || (
                    entry.Disc != null
                    && codes[file + i]?.Disc != null
                    && codes[file + i]?.Disc != entry.Disc
                )
            )
            {
                return false;
            }

            if (!tag.NeedsTitle && tag.Identity == entry.Key)
            {
                agree++;
            }
        }

        return agree >= 3
            && agree * 4 >= count * 3
            && tracks[file + count - 1].Identity == entries[row + count - 1].Key;
    }

    // The sheet and tags can agree because both omit a stray fragment.
    // Do not shift past an independently coded or timed row, or treat a
    // listed interlude as an omission.
    private void MatchOmittedFragment()
    {
        if (tracks.Length != entries.Count + 1 || tracks.Length < 6 || !tracks[^1].NeedsTitle)
        {
            return;
        }

        var gap = Array.FindIndex(tracks, t => t.File.Seconds is > 0 and < 10);
        if (
            gap < 1
            || gap > entries.Count - 4
            || tracks[gap].IsBreak
            || tracks.Skip(gap + 1).Any(t => t.File.Seconds < 45)
            || entries[gap].Title == null
            || !CanShift(gap, gap, entries.Count - gap)
        )
        {
            return;
        }

        for (var i = gap; i < entries.Count; i++)
        {
            Link(i, i + 2, LinkBasis.OmittedFragment);
        }
    }

    private void MatchTitles()
    {
        static string? FilenameSong(RecordingTrack track) =>
            RecordingFileNames.FileTitle(System.IO.Path.GetFileName(track.File.Name), track.Code);

        var byName = tracks.Where(t => !t.NeedsTitle).ToLookup(t => t.Identity);
        var printed = entries.ToLookup(e => e.Key);
        var byFilename = tracks
            .Select(t => (Track: t, Song: FilenameSong(t)))
            .Where(x => x.Song != null)
            .ToLookup(x => material.Titles.Key(TitleParser.Parse(x.Song!)), x => x.Track);

        for (var i = 0; i < entries.Count; i++)
        {
            var row = entries[i];
            if (row.Key.Length == 0 || printed[row.Key].Count() != 1)
            {
                continue;
            }

            var matches = byFilename[row.Key].ToArray();
            if (matches.Length == 0)
            {
                matches = byName[row.Key].ToArray();
            }
            else if (matches is [var first, var second] && SameCut(first, second))
            {
                // An alias can make two encodings match. Prefer the taper's
                // literal filename spelling when it identifies exactly one copy.
                matches = matches
                    .Where(t =>
                        string.Equals(
                            FilenameSong(t),
                            row.Title,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    .ToArray();
            }

            if (matches.Length == 0 && row.Key.Contains('|') && row.Title != null)
            {
                matches = tracks.Where(t => t.FilenameSpells(row.Title)).ToArray();
            }

            if (matches is [var file])
            {
                Link(i, file.Position, LinkBasis.TaggedTitle);
            }
        }
    }

    private static bool SameCut(RecordingTrack first, RecordingTrack second) =>
        first.Position + 1 == second.Position
        && first.Code != null
        && first.Code == second.Code
        && first.File.Seconds > 0
        && second.File.Seconds > 0
        && RecordingTiming.SameAudio(first.File.Seconds, second.File.Seconds);
}
