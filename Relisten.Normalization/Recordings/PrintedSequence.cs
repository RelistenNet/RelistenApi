using System;
using System.Collections.Generic;
using System.Linq;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

/// A tape can cut a jam or applause into separate files the taper never
/// listed. Other transfers can locate the printed songs but cannot supply one.
public sealed class PrintedSequence
{
    private const int MinimumSongs = 5;
    private const int MaxCutDifference = 60;
    private const int CloseCut = 15;
    private readonly long[] starts;
    private readonly RecordingTitles songs;
    private readonly string[] keys;

    private PrintedSequence(int[] durations, RecordingTitles songs, string[] keys)
    {
        starts = FromEnd(durations);
        this.songs = songs;
        this.keys = keys;
    }

    public static PrintedSequence? Read(
        RecordingFile[] files,
        PrintedSong[] printed,
        RecordingTitles songs
    )
    {
        if (
            printed.Length < MinimumSongs
            || printed.Length >= files.Length
            || files.Any(f => f.Seconds <= 0 || f.Name != f.Title)
            || printed.Any(s =>
                s.Evidence.Line <= 0
                || !s
                    .Evidence.Quote.TrimStart()
                    .StartsWith(s.Title, StringComparison.OrdinalIgnoreCase)
                || SheetNotation.ExplicitLocator(s.Evidence.Quote) != null
            )
        )
        {
            return null;
        }

        // A filename can itself name a song, even without a title tag.
        var input = new RecordingInput(
            "",
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            files,
            []
        );
        var policy = new RecordingTitlePolicy(input, songs);
        if (files.Any(file => policy.Classify(file.Position) != ExistingTitle.BareFilename))
        {
            return null;
        }

        var rows = printed.Select(s => TitleParser.Parse(s.Title)).ToArray();
        if (rows.Any(r => r.Parts is not [{ Hint: PartHint.Song }]))
        {
            return null;
        }
        return new PrintedSequence(
            files.Select(f => f.Seconds).ToArray(),
            songs,
            rows.Select(songs.Key).ToArray()
        );
    }

    // Walk back from the encore. One taper may trim an entire set break
    // that another kept. Stop at the first unsupported song, even if the
    // recordings line up again earlier. A duplicate encoding gets one vote.
    public int[]? Locate(IEnumerable<RecordingFile[]> references)
    {
        var readings = references
            .DistinctBy(r => string.Join(',', r.Select(f => f.Seconds)))
            .Select(Placement)
            .Where(p => p.Length >= MinimumSongs)
            .OrderByDescending(p => p.Length)
            .ToArray();
        if (readings.Length < 2)
        {
            return null;
        }

        var agreed = readings[1];
        return readings.All(r => r.Zip(agreed).All(pair => pair.First == pair.Second))
            ? agreed.Reverse().ToArray()
            : null;
    }

    private int[] Placement(RecordingFile[] reference)
    {
        if (reference.Any(f => f.Seconds <= 0))
        {
            return [];
        }

        var times = FromEnd(reference.Select(f => f.Seconds).ToArray());
        var positions = new List<int>();
        var close = 0;
        for (var i = reference.Length - 1; i >= 0 && positions.Count < keys.Length; i--)
        {
            var track = reference[i];
            var title = TitleParser.Parse(track.Title, track.Position);
            if (!title.HasText || songs.Key(title) != keys[^(positions.Count + 1)])
            {
                continue;
            }

            var nearest = ClosestCut(times[i]);
            if (nearest < 0 || positions.Count > 0 && nearest + 1 >= positions[^1])
            {
                break;
            }

            positions.Add(nearest + 1);
            if (Math.Abs(starts[nearest] - times[i]) <= CloseCut)
            {
                close++;
            }
        }

        // Most cuts must agree tightly. A fade or transition can move an
        // individual start further, provided no nearby file competes for it.
        return close * 4 >= positions.Count * 3 ? positions.ToArray() : [];
    }

    private int ClosestCut(long time)
    {
        var candidates = Enumerable
            .Range(0, starts.Length)
            .Select(i => (Index: i, Distance: Math.Abs(starts[i] - time)))
            .OrderBy(c => c.Distance)
            .Take(2)
            .ToArray();
        var best = candidates[0];
        return
            best.Distance <= MaxCutDifference && candidates[1].Distance > best.Distance + CloseCut
            ? best.Index
            : -1;
    }

    // Count back from the end so a trimmed introduction doesn't shift
    // every following song. A missing set or break fails the timing test.
    private static long[] FromEnd(int[] durations)
    {
        var result = new long[durations.Length];
        long time = 0;
        for (var i = durations.Length - 1; i >= 0; i--)
        {
            time += durations[i];
            result[i] = time;
        }
        return result;
    }
}
