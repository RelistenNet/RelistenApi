using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Relisten.Normalization.Recordings;

/// A track number is local to a disc or a set. These are separate coordinates. A disc can begin with the last song of the preceding set.
public readonly partial record struct TrackCode(int? Disc, int? Set, int Number)
{
    public static TrackCode? FromFile(string name)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(name);
        stem = RecordingFileNames.BeforeFileTitle(stem);
        var match = CompactSuffix().Match(stem);
        if (!match.Success)
        {
            match = TrackSuffix().Match(stem);
        }

        if (!match.Success)
        {
            match = NumericSuffix().Match(stem);
        }

        return match.Success ? Read(match) : null;
    }

    // When the sheet supplies the complete song suffix, the remaining stem
    // must end at a track number. A set or disc can restart its numbering.
    internal static bool EndsInTrackNumber(string stem, int position, TrackCode? printed)
    {
        var track = TrackSuffix().Match(stem);
        if (track.Success)
        {
            // Do not consume a leading digit of the song ("T027Below")
            // or an extension after the number ("T02.Verse2").
            var number = track.Groups["n"];
            if (
                number.Length > 2
                || number.Index + number.Length != stem.Length
                || track.Index > 0 && char.IsLetter(stem[track.Index - 1])
            )
            {
                return false;
            }

            var code = Read(track);
            // An unpadded pair could be track 2 followed by "7 Below".
            return !code.Contradicts(printed)
                && (code.Number < 10 || code.Number == position || code.Number == printed?.Number);
        }

        return stem.Length is 1 or 2
            && int.TryParse(stem, NumberStyles.None, CultureInfo.InvariantCulture, out var bare)
            && bare == position;
    }

    /// Accept a joined prefix such as "101tuning" only in a consecutive
    /// series. Keep the number as printed. 201 can mean disc 2 or set 2.
    public static TrackCode?[] FromFiles(IReadOnlyList<RecordingFile> files)
    {
        // "01-46 Days" alone can mean track 1, song "46 Days". Only
        // read two indices when that layout repeats across the transfer.
        if (files.Count >= 3 && DiscPair(files[0].Name).Success)
        {
            var pairs = files.Select(f => DiscPair(f.Name)).ToArray();
            if (pairs.All(m => m.Success) && pairs.Select(Read).Distinct().Count() >= 3)
            {
                return pairs.Select(m => (TrackCode?)Read(m)).ToArray();
            }
        }

        var codes = new TrackCode?[files.Count];
        var last = 0;
        for (var i = 0; i < files.Count; i++)
        {
            var name = System.IO.Path.GetFileName(files[i].Name);
            if (
                files.Count < 3
                || name.Length < 4
                || char.IsDigit(name[3])
                || !int.TryParse(
                    name.AsSpan(0, 3),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var n
                )
                || (i == 0 ? n != 101 : n != last + 1 && n != (last / 100 + 1) * 100 + 1)
            )
            {
                return files.Select(f => FromFile(f.Name)).ToArray();
            }

            codes[i] = new TrackCode(null, null, n);
            last = n;
        }

        return codes;
    }

    // A trailing number in "Venue01" is ambiguous. A gap in an otherwise
    // ordered series warns against counting, but the suffix alone should
    // never assign a song. Return the first affected playback position.
    internal static int? SuffixGap(IReadOnlyList<RecordingTrack> files)
    {
        if (files.Count is < 4 or > 99)
        {
            return null;
        }

        var first = System.IO.Path.GetFileNameWithoutExtension(files[0].File.Name);
        if (
            first.Length < 3
            || !char.IsLetter(first[^3])
            || !first.EndsWith("01", StringComparison.Ordinal)
        )
        {
            return null;
        }

        int? gap = null;
        int previous = 0;
        for (var i = 0; i < files.Count; i++)
        {
            var stem = System.IO.Path.GetFileNameWithoutExtension(files[i].File.Name);
            if (
                stem.Length != first.Length
                || !stem.AsSpan(..^2).SequenceEqual(first.AsSpan(..^2))
                || !int.TryParse(
                    stem.AsSpan(^2..),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var n
                )
                || n <= previous
            )
            {
                return null;
            }

            if (n > previous + 1)
            {
                gap ??= files[i].Position;
            }
            previous = n;
        }

        return gap;
    }

    // A set can span two discs. Compare track numbers only when both
    // codes use the same coordinate system.
    internal bool Contradicts(TrackCode? other) =>
        other is { } file
        && (
            Disc.HasValue && file.Disc.HasValue && (Disc != file.Disc || Number != file.Number)
            || Set.HasValue && file.Set.HasValue && (Set != file.Set || Number != file.Number)
        );

    // A separately numbered soundcheck has its own coordinate even
    // when playback puts it after the encore and the notes put it first.
    internal static TrackCode Read(Match match) =>
        new(
            NumberOf(match, "disc"),
            match.Groups["check"].Success ? 0 : NumberOf(match, "set"),
            NumberOf(match, "n")!.Value
        );

    private static int? NumberOf(Match match, string name) =>
        match.Groups[name].Success
            ? int.Parse(match.Groups[name].Value, CultureInfo.InvariantCulture)
            : null;

    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(
        @"(?:(?:(?:set|s)\s*(?<set>[0-9]{1,2})|(?<check>sound[ _-]?check|sndchk|schk))[._ -]*(?:(?:mtx|aud|sbd)[._ -]+)?)?(?:(?:disc|cd|d)(?<disc>[0-9]{1,2})[._ -]*)?t(?:r(?:ack|k)?)?[._ -]*(?<n>[0-9]{1,3})(?:[._ -]?(?:fixed|repaired|corrected))?(?:\.(?:[a-z][\w-]{0,15}|(?:16|24)bit)){0,4}$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex TrackSuffix();

    [GeneratedRegex(
        @"(?:(?:set|(?<![a-z])s)[ _-]*0?(?<set>[1-9])|(?:disc|(?<![a-z])d)[ _-]*0?(?<disc>[1-9]))[._ -]*(?<n>[0-9]{2})$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex CompactSuffix();

    [GeneratedRegex(
        @"(?:^|[ ._-])(?<n>[0-9]{1,3})$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex NumericSuffix();

    internal static Match DiscPair(string name) =>
        DiscPairTitle().Match(System.IO.Path.GetFileNameWithoutExtension(name));

    [GeneratedRegex(
        @"^(?<disc>0?[1-9])-(?<n>\d{2})[. _-]+(?<song>\p{L}[^/\\]{0,179})$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex DiscPairTitle();
}
