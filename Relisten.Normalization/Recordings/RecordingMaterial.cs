using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

internal sealed record RecordingLine(int Id, Evidence Evidence, string Text)
{
    public bool Secondary { get; init; }
}

/// The sheet reader and model share this index over one recording. File positions
/// are one-based. Playback keeps every encoding, while Tracks counts each cut once.
internal sealed partial class RecordingMaterial
{
    public RecordingInput Input { get; }
    public RecordingTrack[] Playback { get; }
    public RecordingTrack[] Tracks { get; }
    public int PerformanceTrackCount { get; }
    public int[] FirstFile { get; }
    public TrackCode?[] Codes { get; }
    private readonly Dictionary<(int? Disc, int? Set), int> firstNumberAfterGap = [];
    private readonly int? suffixGap;
    private readonly HashSet<int> outOfOrder = [];
    private bool HasCompleteTags { get; }
    public bool Interleaved { get; }
    public int? RepeatedNumber { get; }
    public bool Reordered { get; }
    public RecordingTrack[]? NumberOrder { get; }
    public RecordingTrack[]? PerformerTracks { get; }
    public int[]? CassetteNumbers { get; }
    public List<RecordingLine> Lines { get; }
    public DetailClaim[] Header { get; }
    public IReadOnlyList<TrackSheet> Sheets => sheets ??= TrackSheetReader.Read(this).ToArray();
    private TrackSheet[]? sheets;

    public RecordingTitles Titles { get; }
    public string? SourceKind { get; }

    public RecordingMaterial(RecordingInput input, RecordingTitles? titles = null)
    {
        Input = input;
        SourceKind = input.Source == null ? null : RecordingSignal.Kind(input.Source);
        Titles = titles ?? RecordingTitles.TextOnly;
        Lines = ReadLines(input.Documents);
        // A patch can include a complete second track sheet. Its credits belong
        // to that transfer, even many lines after the heading.
        var secondary = false;
        for (int i = 0; i < Lines.Count; i++)
        {
            var line = Lines[i];
            if (i == 0 || line.Evidence.Source != Lines[i - 1].Evidence.Source)
            {
                secondary = false;
            }
            secondary |= OtherTransfer().IsMatch(line.Text);
            if (secondary)
            {
                Lines[i] = line with { Secondary = true };
            }
        }
        Header = ConcertHeader.Read(input, Lines).ToArray();

        var repeated = RepeatedTitles(input);
        var codes = TrackCode.FromFiles(input.Files);
        var filenames = new RecordingFileNames(input.Files);
        Playback = input
            .Files.Select(
                (file, i) =>
                    new RecordingTrack(
                        file,
                        i + 1,
                        repeated.Contains(file.Position),
                        codes[i],
                        Titles,
                        filenames
                    )
            )
            .ToArray();
        (Tracks, FirstFile) = IndexTracks(Playback);
        PerformanceTrackCount = RepeatedFolder(Tracks) ? Tracks.Length / 2 : Tracks.Length;
        Codes = Tracks.Select(t => t.Code).ToArray();
        PerformerTracks = SeparatePerformer();
        suffixGap = Codes.All(c => c == null) ? TrackCode.SuffixGap(Tracks) : null;
        IndexFileOrder();
        CassetteNumbers = ReadCassetteNumbers(Tracks);
        HasCompleteTags =
            (firstNumberAfterGap.Count > 0 || suffixGap.HasValue)
            && CountsEveryFile(Tracks.Select(t => t.File.TrackNumber));

        if (
            Codes.FirstOrDefault() is { } first
            && Codes.All(c => c is { } code && code.Disc == first.Disc && code.Set == first.Set)
        )
        {
            // One position each for 1,10,11,2,... is recoverable. Two
            // lists sorted into 1,1,2,2,... cannot be read by counting.
            var numbers = Codes.Select(c => c!.Value.Number).ToArray();
            var firstNumber = numbers.Contains(0) ? 0 : 1;
            var order = Enumerable.Range(firstNumber, numbers.Length);
            Reordered = !numbers.SequenceEqual(order) && numbers.Order().SequenceEqual(order);
            // Some recorders name the first file 00 while the tags count
            // from 1. Require the same offset across the entire recording.
            if (
                Reordered
                && Tracks.All(t => t.Code!.Value.Number + 1 - firstNumber == t.File.TrackNumber)
            )
            {
                NumberOrder = Tracks.OrderBy(t => t.File.TrackNumber).ToArray();
            }

            var repeatedNumbers = numbers
                .Zip(numbers.Skip(1))
                .Where(p => p.First == p.Second)
                .Select(p => p.First)
                .Distinct()
                .Take(2)
                .ToArray();
            Interleaved = repeatedNumbers.Length == 2;
            if (
                repeatedNumbers is [var repeatedNumber]
                && numbers.SequenceEqual(
                    Enumerable.Range(1, numbers.Length - 1).Append(repeatedNumber).Order()
                )
            )
            {
                RepeatedNumber = repeatedNumber;
            }
        }
    }

    // An extra file at the end can be a continuous copy of the tape.
    // Never assign a song by counting through it in playback order.
    public bool FitsNumberOrder(int count) =>
        NumberOrder is { } files
        && (
            files.Length == count
            || files.Length == count + 1
                && count >= 4
                && files[^1].File.Seconds > 0
                && files.Take(count).All(t => t.File.Seconds > 0)
                && files[^1].File.Seconds >= files.Take(count).Sum(t => (long)t.File.Seconds)
        );

    // A single upload can include the opener and the headliner, each
    // starting at track 1. A bare restart is also common between discs.
    // Only isolate a continuous run named for the artist of this item.
    private RecordingTrack[]? SeparatePerformer()
    {
        if (string.IsNullOrWhiteSpace(Input.Artist) || Codes.Count(c => c?.Number == 1) < 2)
        {
            return null;
        }

        var files = Tracks
            .Where(t =>
                EvidenceText.StartsWithWords(System.IO.Path.GetFileName(t.File.Name), Input.Artist)
            )
            .ToArray();
        if (files.Length < 4 || files.Length == Tracks.Length)
        {
            return null;
        }

        for (var i = 0; i < files.Length; i++)
        {
            if (files[i].Position != files[0].Position + i || files[i].Code?.Number != i + 1)
            {
                return null;
            }
        }

        return files;
    }

    private HashSet<int> RepeatedTitles(RecordingInput input)
    {
        var repeated = input
            .Files.GroupBy(f => RecordingFileNames.NumberedStem(f.Title))
            .Where(g => g.Key != null && g.Select(f => f.Title).Distinct().Count() >= 3)
            .SelectMany(g => g.Select(f => f.Position))
            .ToHashSet();
        repeated.UnionWith(RecordingTrack.RepeatedCaptions(input, Header));
        return repeated;
    }

    // The MP3 can still say "Track 01" after the original was retagged.
    // Check the duration too. An uploader can replace the original with a
    // different cut without regenerating the MP3.
    public IEnumerable<(int Position, OriginalAudio Original, string Title)> OriginalTitles()
    {
        HashSet<int>? repeated = null;
        foreach (var track in Tracks)
        {
            var file = track.File;
            if (
                !track.NeedsTitle
                || file.Original is not { Seconds: > 0 } original
                || file.Seconds == 0
                || !RecordingTiming.SameAudio(file.Seconds, original.Seconds)
                || original.Title == file.Title
                || original.Title == original.Name
                || !original.Title.Any(char.IsLetter)
            )
            {
                continue;
            }

            repeated ??= RepeatedTitles(
                Input with
                {
                    Files = Tracks
                        .Select(t => t.File with { Title = t.File.Original?.Title ?? t.File.Title })
                        .ToArray(),
                }
            );
            var tag = new RecordingTrack(
                file with
                {
                    Name = original.Name,
                    Title = original.Title,
                },
                file.Position,
                repeated.Contains(file.Position),
                track.Code,
                Titles,
                null
            );
            if (tag.NeedsTitle)
            {
                continue;
            }

            var label =
                tag.NameFromFile
                ?? TitleParser.StripTrackNumber(
                    original.Title.Trim(),
                    file.Position,
                    fromFileName: false
                );
            if (SheetNotation.PrintedTitle(label) is { } title)
            {
                yield return (track.Position, original, title);
            }
        }
    }

    // Translate a01..a04, b01..b03 into a single printed order. Both
    // sides must start at one and change sides exactly once. A missing
    // a03 still occupies its slot, even if archive.org plays side B first.
    private static int[]? ReadCassetteNumbers(RecordingTrack[] tracks)
    {
        if (tracks.Length < 4 || !CassetteTrack().IsMatch(tracks[0].File.Name))
        {
            return null;
        }

        var sides = new (bool A, int Number)[tracks.Length];
        var changedSide = false;
        for (var i = 0; i < tracks.Length; i++)
        {
            var side = CassetteTrack().Match(tracks[i].File.Name);
            if (!side.Success || !int.TryParse(side.Groups["n"].Value, out var number))
            {
                return null;
            }

            var sideA = side.Groups["a"].Success;
            if (i > 0 && sides[i - 1].A != sideA)
            {
                if (changedSide || number != 1)
                {
                    return null;
                }
                changedSide = true;
            }
            else if (i == 0 ? number != 1 : number <= sides[i - 1].Number)
            {
                return null;
            }
            sides[i] = (sideA, number);
        }

        if (sides.Count(s => s.A) < 2 || sides.Count(s => !s.A) < 2)
        {
            return null;
        }

        var lastA = sides.Last(s => s.A).Number;
        var positions = sides.Select(s => s.A ? s.Number : lastA + s.Number).ToArray();
        return positions.SequenceEqual(Enumerable.Range(1, tracks.Length)) ? null : positions;
    }

    [GeneratedRegex(
        @"[ ._-](?:(?<a>a)|b)(?<n>[0-9]{1,3})\.mp3$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex CassetteTrack();

    private void IndexFileOrder()
    {
        // A file we cannot parse can occupy the apparent hole, for
        // example "d1t06fixed" between d1t05 and d1t07.
        if (Codes.Contains(null))
        {
            return;
        }

        foreach (var sequence in Tracks.GroupBy(t => (t.Code!.Value.Disc, t.Code.Value.Set)))
        {
            var numbers = sequence.Select(t => t.Code!.Value.Number).ToArray();
            // Lexical playback can put d1t19 between d1t1 and d1t2.
            // Counting is still valid before that point and on disc 2.
            if (numbers.Distinct().Count() == numbers.Length)
            {
                var prefix = numbers
                    .Zip(numbers.Order())
                    .TakeWhile(p => p.First == p.Second)
                    .Count();
                if (prefix < numbers.Length)
                {
                    outOfOrder.UnionWith(sequence.Skip(prefix).Select(t => t.Position));
                    continue;
                }
            }

            // The first disc may start at t02. Counting a sheet from
            // t01 would shift every title, even when the totals match.
            var missingOpening =
                sequence.First().Position == 1
                && (sequence.Key.Disc == 1 || sequence.Key.Set == 1)
                && numbers.Length >= 3
                && numbers[0] > 1;
            if (
                (numbers[0] == 1 || missingOpening)
                && numbers[^1] > numbers.Length
                && numbers.Zip(numbers.Skip(1)).All(p => p.First < p.Second)
            )
            {
                firstNumberAfterGap.Add(
                    sequence.Key,
                    numbers.SkipWhile((n, i) => n == i + 1).First()
                );
            }
        }
    }

    public bool OutOfOrder(int position) => outOfOrder.Contains(position);

    // A run like t01, t03, t04 is missing t02. A three-row sheet can
    // still supply names for t01 and t03. Counting through the hole
    // would shift every title after it, even when the totals agree.
    // If the track tags themselves count every file, a gap in the
    // filenames alone cannot prove a missing song. Explicit disc and
    // set locators must still agree, even when that happens.
    public bool HasNumberGap(TrackCode code) =>
        !HasCompleteTags && firstNumberAfterGap.ContainsKey((code.Disc, code.Set));

    public bool FollowsGap(int position) =>
        !HasCompleteTags
        && (
            position >= suffixGap
            || Codes[position - 1] is { } code
                && firstNumberAfterGap.TryGetValue((code.Disc, code.Set), out var first)
                && code.Number >= first
        );

    // Tags and sheets can count across discs or restart at a disc or
    // set boundary. Neither can have a gap or contradict an explicit code.
    public bool MatchesTrackTags(IEnumerable<TrackCode?> rows) =>
        HasCompleteTags
        && CountsEveryFile(
            rows.Select(c => c is { Disc: null, Set: null } ? c.Value.Number : (int?)null)
        );

    // A transfer can start at d1t02 (or 102). Do not assume a missing song
    // from the first number alone. The surplus rows must exactly account
    // for it, with every later file consecutive, including disc restarts.
    public int MissingOpening(IReadOnlyList<SheetEntry> rows)
    {
        var missing = rows.Count - Tracks.Length;
        if (missing <= 0 || Tracks.Length < 3 || Codes[0] is not { } first)
        {
            return 0;
        }

        var compact = first is { Disc: null, Set: null, Number: >= 101 and < 200 };
        var expected = missing + 1 + (compact ? 100 : 0);
        var previous = first;
        for (var i = 0; i < Tracks.Length; i++)
        {
            if (Codes[i] is not { } code)
            {
                return 0;
            }

            if (code.Disc != previous.Disc || code.Set != previous.Set)
            {
                if (code.Disc < previous.Disc || code.Set < previous.Set)
                {
                    return 0;
                }
                expected = 1;
            }

            var row = rows[i + missing];
            if (
                code.Number != expected
                || !FitsFile(row, code, i)
                || !Tracks[i].NeedsTitle && row.Key.Length > 0 && row.Key != Tracks[i].Identity
            )
            {
                return 0;
            }
            previous = code;
            expected++;
        }
        return missing;
    }

    private bool FitsFile(SheetEntry row, TrackCode file, int index) =>
        row.Code?.Contradicts(file) != true
        && row.MatchesSection(file)
        && (
            row.Seconds is not int time
            || RecordingTiming.SameAudio(Tracks[index].File.Seconds, time)
        );

    // A blank numbered row still occupies a file. archive.org title tags
    // sometimes skip every blank and shift all later songs to earlier files.
    // Use the printed slots only when *both* sequences are complete. The
    // files may restart at a new set even when the sheet keeps counting.
    public bool HasNumberedSlots(IReadOnlyList<SheetEntry> entries)
    {
        if (
            entries.Count < 3
            || entries.Count != Tracks.Length
            || !entries.Any(e => e.Title == null)
            || !CountsEveryFile(Codes.Select(c => c?.Number))
            || !CountsEveryFile(entries.Select(e => e.Code?.Number))
        )
        {
            return false;
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var row = entries[i];
            var file = Codes[i]!.Value;
            if (
                !FitsFile(row, file, i)
                || i > 0 && (file.Disc < Codes[i - 1]?.Disc || file.Set < Codes[i - 1]?.Set)
                || SheetNotation.MissingCue().IsMatch(row.Line.Text)
            )
            {
                return false;
            }
        }

        return true;
    }

    private bool CountsEveryFile(IEnumerable<int?> numbers)
    {
        var index = 0;
        var expected = 1;
        foreach (var number in numbers)
        {
            if (index >= Codes.Length || number == null)
            {
                return false;
            }

            if (
                index > 0
                && number == 1
                && Codes[index - 1] is { } before
                && Codes[index] is { } after
                && (before.Disc != after.Disc || before.Set != after.Set)
            )
            {
                expected = 1;
            }

            if (number != expected)
            {
                return false;
            }

            index++;
            expected++;
        }

        return index == Codes.Length;
    }

    public bool ContradictsPosition(TrackCode? printed, int position)
    {
        var file = Codes[position - 1];
        return printed?.Contradicts(file) == true
            || printed is { } number
                && file is { } code
                && HasNumberGap(code)
                && number.Number != code.Number;
    }

    // Uploads can contain two folders of the same numbered transfer.
    // Both copies need titles, but the second must not start new sets.
    private static bool RepeatedFolder(RecordingTrack[] tracks)
    {
        var count = tracks.Length / 2;
        if (count < 4 || tracks.Length % 2 != 0)
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            var first = tracks[i].File;
            var second = tracks[i + count].File;
            if (
                first.Name == second.Name
                || System.IO.Path.GetFileName(first.Name) != System.IO.Path.GetFileName(second.Name)
                || Math.Min(first.Seconds, second.Seconds) <= 0
                || !RecordingTiming.SameAudio(first.Seconds, second.Seconds)
            )
            {
                return false;
            }

            var stem = System.IO.Path.GetFileNameWithoutExtension(first.Name);
            var number = (i + 1).ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
            if (!stem.EndsWith(number, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    // Older items sometimes have both t01_vbr.mp3 and t01.mp3. The
    // sheet counts the song once. Keep both files for playback, align to
    // the song, and point a section jump at the first encoding.
    private static (RecordingTrack[], int[]) IndexTracks(RecordingTrack[] files)
    {
        if (!files.Any(t => t.File.Name.EndsWith("_vbr.mp3", StringComparison.OrdinalIgnoreCase)))
        {
            return (files, []);
        }

        var indexed = new List<RecordingTrack>();
        var positions = new List<int>();
        for (var i = 0; i < files.Length; i++)
        {
            var track = files[i];
            positions.Add(track.Position);
            if (i + 1 < files.Length && SameEncodingPair(track.File, files[i + 1].File))
            {
                var other = files[++i];
                if (track.NeedsTitle)
                {
                    track = other;
                }
            }

            indexed.Add(track with { File = track.File with { Position = indexed.Count + 1 } });
        }

        return indexed.Count == files.Length
            ? (files, [])
            : (indexed.ToArray(), positions.ToArray());
    }

    private static bool SameEncodingPair(RecordingFile a, RecordingFile b)
    {
        if (a.Seconds == 0 || b.Seconds == 0 || !RecordingTiming.SameAudio(a.Seconds, b.Seconds))
        {
            return false;
        }

        var (longer, shorter) = a.Name.Length > b.Name.Length ? (a.Name, b.Name) : (b.Name, a.Name);
        return longer.EndsWith("_vbr.mp3", StringComparison.OrdinalIgnoreCase)
            && shorter.Equals(longer[..^8] + ".mp3", StringComparison.Ordinal);
    }

    private static List<RecordingLine> ReadLines(IReadOnlyList<RecordingText> documents)
    {
        var result = new List<RecordingLine>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // archive.org can put the superscript key in metadata.notes and
        // the corresponding titles in metadata.description. Never change
        // the quoted line or treat an ordinary digit as a superscript.
        var superscripts = documents
            .Where(d => d.ExcludedReason == null)
            .SelectMany(d => SuperscriptNote().Matches(d.Text))
            .Select(m => m.Value)
            .ToHashSet();
        foreach (var document in documents)
        {
            if (document.ExcludedReason != null || !seen.Add(document.Text.Trim()))
            {
                continue;
            }

            var lines = document.Text.ReplaceLineEndings("\n").Split('\n');
            var notes = lines
                .Select(l => Footnote().Match(l))
                .Where(m => m.Success)
                .Select(m => m.Groups["number"].Value)
                .ToHashSet();
            for (var i = 0; i < lines.Length; i++)
            {
                var text = lines[i].Trim();
                if (text.Length == 0 || text.Length > RecordingText.MaxLineLength)
                {
                    continue;
                }

                var evidence = new Evidence(document.Name, i + 1, text);
                var words =
                    notes.Count == 0
                        ? text
                        : Endnote().Replace(text, m => notes.Contains(m.Value) ? "" : m.Value);
                if (superscripts.Count > 0)
                {
                    words = SuperscriptMarker()
                        .Replace(words, m => superscripts.Contains(m.Value) ? "" : m.Value);
                }
                // Pasting several lists into one description can leave
                // a byte order mark in front of a track number mid-file.
                result.Add(
                    new RecordingLine(
                        result.Count + 1,
                        evidence,
                        words.TrimStart('\uFEFF', '\u200B').TrimStart()
                    )
                );
            }
        }

        return result;
    }

    // "Let Me Lie1" can cite a note printed below the list. Never strip
    // digits on their own. Album titles and song names can end in numbers.
    [GeneratedRegex(
        @"^\s*(?<number>[1-9])\s+(?:(?:first|1st) time (?:played|performed)|with guest|debut)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Footnote();

    [GeneratedRegex(
        @"(?<=\p{L}\p{L})[1-9](?=\s*(?:,|>|$))",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Endnote();

    private const string Superscript = "[¹²³⁴⁵⁶⁷⁸⁹]";

    [GeneratedRegex(
        @"(?<!\S)" + Superscript + @"(?=\.?\s+\p{L})",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SuperscriptNote();

    [GeneratedRegex(
        @"(?<=\p{L})" + Superscript + @"(?=\s*(?:[,;>→]|[\[(]?\d{1,3}:\d{2}|$))",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SuperscriptMarker();

    public RecordingLine? Line(int id) => id > 0 && id <= Lines.Count ? Lines[id - 1] : null;

    // A venue and a song can have the same name. Exclude only the citation
    // from the header, leaving later appearances in the set list eligible.
    public bool IsHeader(Evidence evidence) => Header.Any(h => h.Evidence == evidence);

    [GeneratedRegex(
        @"\b(?:from (?:the )?(?:following|a different|another) source|patched .{0,100}with the following|(?:patch|alternate|filler) source\s*:\s*$)",
        RegexOptions.IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex OtherTransfer();
}
