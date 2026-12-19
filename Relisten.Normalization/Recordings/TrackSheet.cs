using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Titles;
using static Relisten.Normalization.Recordings.SheetNotation;

namespace Relisten.Normalization.Recordings;

internal sealed record Heading(string Label, RecordingLine Line, bool IsEncore)
{
    public bool PrecedesMainShow =>
        Label is "Soundcheck" or "Opening act"
        || Label.EndsWith(" set", StringComparison.OrdinalIgnoreCase)
            && !Label.Equals("One Set", StringComparison.OrdinalIgnoreCase);
}

internal sealed record SheetEntry(
    RecordingLine Line,
    TrackCode? Code,
    int? Seconds,
    string? Title,
    Heading? Heading,
    int? Disc,
    int? Set
)
{
    public string Key { get; init; } = "";
    public bool ContinuesEncore { get; init; }

    // A row can inherit its disc and set from a heading.
    public bool MatchesSection(TrackCode? file) =>
        (Disc == null || file?.Disc == null || Disc == file.Value.Disc)
        && (Set == null || file?.Set == null || Set == file.Value.Set);
}

internal sealed record TrackSheet(
    string Source,
    List<SheetEntry> Entries,
    bool FromParagraphs = false
);

/// Decode one document at a time. Indexing a heading is a separate operation
/// from finding the audio it introduces. An unnamed row still occupies a slot.
internal sealed partial class TrackSheetReader(RecordingMaterial material)
{
    private readonly List<SheetEntry> entries = [];
    private readonly HashSet<string> noteNumbers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> parenthesizedNotes = new(StringComparer.OrdinalIgnoreCase);
    private int? disc;
    private int? set;
    private Heading? pending;
    private bool insideList;
    private bool finished;
    private bool repeatedIndices;
    private bool discTrackPairs;
    private bool romanHeadings;
    private bool inlineList;
    private string? currentHeading;

    public static IEnumerable<TrackSheet> Read(RecordingMaterial material)
    {
        foreach (var document in material.Lines.GroupBy(l => l.Evidence.Source))
        {
            var reader = new TrackSheetReader(material);
            if (reader.ReadDocument(document.Key, document.ToArray()) is { } sheet)
            {
                yield return sheet;
            }
        }
    }

    private TrackSheet? ReadDocument(string source, RecordingLine[] lines)
    {
        CollectNoteNumbers(source, lines);
        if (Playlist().IsMatch(source))
        {
            ReadPlaylist(lines);
            return new TrackSheet(source, entries);
        }

        ReadTrackRows(lines);
        TrimExtraSlots();
        if (TryReadSetParagraphs(lines) is { } paragraphs)
        {
            return paragraphs;
        }

        StripPerformerInitials();
        GroupNumberedEncores();
        FindPlainList(lines);
        KeepOneTitlePerLine();
        JoinWrappedSongs();
        TrimAfterList();

        return entries.Count > 0 ? new TrackSheet(source, entries) : null;
    }

    private void CollectNoteNumbers(string source, IEnumerable<RecordingLine> lines)
    {
        // archive.org can put the list in description and the key
        // to its guest annotations in notes. Other sheets stand alone.
        if (source == "metadata.description")
        {
            lines = lines.Concat(material.Lines.Where(l => l.Evidence.Source == "metadata.notes"));
        }

        foreach (var line in lines)
        {
            if (NumberedNote().Match(line.Text) is not { Success: true } note)
            {
                continue;
            }

            var number = note.Groups["n"].Value;
            noteNumbers.Add(number);
            if (note.Value.StartsWith('('))
            {
                parenthesizedNotes.Add(number);
            }
        }
    }

    private void ReadTrackRows(RecordingLine[] lines)
    {
        repeatedIndices = lines.Count(l => RepeatedIndex().IsMatch(l.Text)) >= 3;
        // 1-1, 1-2, ... identify files. A single "9-5" can be a song.
        discTrackPairs = lines.Count(l => DiscTrackPair().IsMatch(l.Text)) >= 3;
        romanHeadings = lines.Any(l => l.Text == "I") && lines.Any(l => l.Text == "II");

        for (var i = 0; i < lines.Length; i++)
        {
            if (TryFiller(lines, ref i))
            {
                continue;
            }

            ReadLine(lines[i], i + 1 < lines.Length ? lines[i + 1].Text : "");
            if (finished)
            {
                break;
            }
        }
    }

    private void TrimExtraSlots()
    {
        // A leading empty [0] can be a set marker. Count a real t00
        // or a titled intro, and require the remaining rows to fit.
        if (
            entries.Count == material.Tracks.Length + 1
            && entries[0] is { Code.Number: 0, Title: null, Seconds: null, Heading: null }
            && material.Codes.All(c => c?.Number != 0)
            && entries
                .Skip(1)
                .Select(e => e.Code?.Number ?? 0)
                .SequenceEqual(Enumerable.Range(1, material.Tracks.Length))
        )
        {
            entries.RemoveAt(0);
        }

        while (entries.Count > material.Tracks.Length && entries[^1].Title == null)
        {
            entries.RemoveAt(entries.Count - 1);
        }
    }

    // Bonus material from a different show can have a short set summary
    // above the actual numbered rows. The two describe the same audio.
    // Skip the summary only if the numbered list resumes where it left off.
    private bool TryFiller(RecordingLine[] lines, ref int index)
    {
        var line = lines[index];
        if (!FillerHeading().IsMatch(line.Text) || entries.Count == 0)
        {
            return false;
        }

        currentHeading = "Filler";
        pending = new Heading(currentHeading, line, false);
        insideList = true;
        if (entries[^1].Code is not { } last)
        {
            return true;
        }

        for (var i = index + 1; i < lines.Length - 1 && i <= index + 5; i++)
        {
            var first = Numbered().Match(lines[i].Text);
            var next = Numbered().Match(lines[i + 1].Text);
            if (
                first.Success
                && next.Success
                && TrackCode.Read(first).Number == last.Number + 1
                && TrackCode.Read(next).Number == last.Number + 2
            )
            {
                index = i - 1;
                break;
            }

            if (!SummaryRow().IsMatch(lines[i].Text))
            {
                break;
            }
        }

        return true;
    }

    [GeneratedRegex(
        @"^filler\s*[-:]\s*\d{1,4}[./-]\d{1,2}[./-]\d{1,4}\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex FillerHeading();

    [GeneratedRegex(
        @"^(?:[1-4]|[iv]{1,3}|e|encore)\s*:\s*\p{L}",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SummaryRow();

    // "(JK)" or "(RM)" can mark the singer on every song. A lone
    // parenthetical can belong to the title. Require independent audio
    // labels on three different songs before stripping these credits.
    private void StripPerformerInitials()
    {
        var credits = new List<(int Index, string Title, string Key)>();
        for (var i = 0; i < entries.Count; i++)
        {
            if (
                entries[i].Title is not { } title
                || PerformerInitials().Match(title) is not { Success: true } suffix
            )
            {
                continue;
            }

            var shorter = title[..suffix.Index].TrimEnd(' ', '>');
            var key = material.Titles.Key(TitleParser.Parse(shorter));
            if (key.Length > 0 && material.Tracks.Any(t => !t.NeedsTitle && t.Identity == key))
            {
                credits.Add((i, shorter, key));
            }
        }

        if (credits.Select(c => c.Key).Distinct().Count() < 3)
        {
            return;
        }

        foreach (var (index, title, key) in credits)
        {
            entries[index] = entries[index] with { Title = title, Key = key };
        }
    }

    [GeneratedRegex(
        @"\s+\((?!II+|IV|VI+)(?:[A-Z]{2,3}|All)\)$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex PerformerInitials();

    // Some sheets number every encore song E1, E2, E3, even across
    // a segue. Collapse only a consecutive run of inline song numbers.
    // Standalone headings, breaks and separately labeled encores survive.
    private void GroupNumberedEncores()
    {
        for (var i = 0; i + 2 < entries.Count; i++)
        {
            if (InlineEncoreNumber(entries[i]) != 1)
            {
                continue;
            }

            var end = i + 1;
            while (end < entries.Count && InlineEncoreNumber(entries[end]) == end - i + 1)
            {
                end++;
            }

            if (end - i < 3)
            {
                continue;
            }

            for (var j = i + 1; j < end; j++)
            {
                var row = entries[j];
                var title = row.Title == null ? null : InlineEncore().Replace(row.Title, "").Trim();
                entries[j] = row with
                {
                    Heading = null,
                    ContinuesEncore = true,
                    Title = title,
                    Key = title == null ? "" : material.Titles.Key(TitleParser.Parse(title)),
                };
            }
        }
    }

    private static int? InlineEncoreNumber(SheetEntry entry)
    {
        if (entry.Title == null || BreakTrack().IsMatch(entry.Title))
        {
            return null;
        }

        var match = InlineEncore().Match(entry.Line.Text);
        return match.Success ? match.Groups["n"].Value[0] - '0' : null;
    }

    [GeneratedRegex(@"(?:^|\s)e(?<n>[1-9]):\s*(?=\p{L})", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex InlineEncore();

    // Trading notes, credits and checksum reports often run straight on
    // after a numbered list. Do not use their lines to match a file count.
    private void TrimAfterList()
    {
        var last = entries.FindLastIndex(e => e.Code.HasValue || e.Seconds.HasValue);
        if (last < 2 || entries.Count(e => e.Code.HasValue) < 3)
        {
            return;
        }

        if (
            entries
                .Skip(last + 1)
                .Any(e =>
                    e.Heading != null
                    || e.Key.Length > 0
                        && material.Tracks.Any(t => !t.NeedsTitle && t.Identity == e.Key)
                )
        )
        {
            return;
        }

        entries.RemoveRange(last + 1, entries.Count - last - 1);
    }

    // CUE and extended M3U have their own grammar. "TRACK 01 AUDIO"
    // reserves a slot, including when no TITLE follows it.
    private void ReadPlaylist(RecordingLine[] lines)
    {
        var cue = TrackCodeFromCue(lines);
        if (cue.Count > 0)
        {
            foreach (var (code, line, title) in cue)
            {
                Add(line, title ?? "", code);
            }

            return;
        }

        foreach (var line in lines)
        {
            var info = ExtendedInfo().Match(line.Text);
            if (!info.Success)
            {
                continue;
            }

            var title = info.Groups["title"].Value;
            var separator = title.IndexOf(" - ", StringComparison.Ordinal);
            if (
                separator > 0
                && material.Input.Artist is { } artist
                && EvidenceText.ContainsWords(title[..separator], artist)
            )
            {
                title = title[(separator + 3)..];
            }

            var length = int.Parse(info.Groups["length"].Value, CultureInfo.InvariantCulture);
            var code = new TrackCode(null, null, entries.Count + 1);
            Add(line, $"{title} [{length / 60}:{length % 60:00}]", code);
        }
    }

    private static List<(TrackCode Code, RecordingLine Line, string? Title)> TrackCodeFromCue(
        RecordingLine[] lines
    )
    {
        var rows = new List<(TrackCode Code, RecordingLine Line, string? Title)>();
        foreach (var line in lines)
        {
            var track = CueTrack().Match(line.Text);
            if (track.Success)
            {
                rows.Add((TrackCode.Read(track), line, null));
            }
            else if (
                rows.Count > 0
                && line.Text.StartsWith("TITLE ", StringComparison.OrdinalIgnoreCase)
            )
            {
                var title = line.Text[6..].Trim().Trim('"');
                if (!IdentifierTitle().IsMatch(title))
                {
                    rows[^1] = (rows[^1].Code, line, title);
                }
            }
        }

        return rows;
    }

    // A wrapped segue belongs to one file when only its first line has a
    // number and the following number resumes the sequence. Preserve both
    // lines as evidence, even when the duration occurs before the wrap.
    private void JoinWrappedSongs()
    {
        for (var start = entries.Count - 2; start >= 0; start--)
        {
            var row = entries[start];
            if (row.Title == null || !Continues(row))
            {
                continue;
            }

            var end = start + 1;
            while (
                end < entries.Count
                && entries[end].Code == null
                && entries[end].Heading == null
                && end - start < 10
                && entries[end].Title != null
                && entries[end].Seconds == null
                && Continues(entries[end - 1])
            )
            {
                end++;
            }

            if (end == start + 1)
            {
                continue;
            }

            var parts = entries.GetRange(start, end - start);
            var title = string.Join(" > ", parts.Select(e => e.Title));
            var key = material.Titles.Key(TitleParser.Parse(title));
            var singleNumber =
                row.Code.HasValue
                && end < entries.Count
                && entries[end].Code?.Number == row.Code.Value.Number + 1;
            // A trailing arrow alone could mean a segue across files.
            // For unnumbered songs, require the whole chain on one file.
            if (
                !singleNumber
                && !material.Tracks.Any(t =>
                    !t.NeedsTitle && (t.Identity == key || t.FilenameSpells(title))
                )
            )
            {
                continue;
            }

            var evidence = row.Line.Evidence with
            {
                Quote = string.Join("\n", parts.Select(e => e.Line.Evidence.Quote).Distinct()),
            };
            entries[start] = row with
            {
                Title = title,
                Key = key,
                Line = row.Line with { Evidence = evidence },
            };
            entries.RemoveRange(start + 1, end - start - 1);
        }
    }

    private static bool Continues(SheetEntry entry) =>
        Duration().Replace(entry.Line.Text, "").TrimEnd().EndsWith('>');

    private void ReadLine(RecordingLine line, string next)
    {
        var text = line.Text.Trim(' ', '\t', '|');
        if (pending != null && Divider().IsMatch(text))
        {
            return;
        }

        if (
            text.Length > 2
            && text.StartsWith('{')
            && text.EndsWith('}')
            && SectionMarker().IsMatch(text[1..^1])
        )
        {
            text = text[1..^1];
        }

        if (
            EndList(text)
            || ReadListMarker(line, text, next)
            || ReadFilenameOrFooter(line, ref text)
        )
        {
            return;
        }

        // A show label can also be the name of a song. An actual
        // track named "Late Show" should stay in the printed order.
        var namedSong =
            text.Equals("Late Show", StringComparison.OrdinalIgnoreCase)
            && material.Tracks.Any(t => t.Key == "late show")
            && !entries.Any(e => e.Heading?.Label == "Early Show");
        if (romanHeadings && text is "I" or "II" or "III" or "IV")
        {
            text += ":";
        }

        var heading = !namedSong && !BreakTrack().IsMatch(text) && TakeHeading(line, ref text);

        // A review can name the opener in a sentence. Its remaining
        // clauses are not more songs separated by commas.
        if (heading && QuotedOpener().Match(text) is { Success: true } opener)
        {
            Add(line, opener.Groups["title"].Value, null);
            insideList = false;
            return;
        }

        if (!IsHeadingOnly(heading, text, next))
        {
            ReadSong(line, text, next, heading);
        }
    }

    private bool ReadListMarker(RecordingLine line, string text, string next)
    {
        if (
            text.Equals("from the soundcheck", StringComparison.OrdinalIgnoreCase)
            && material.Codes.Any(c => c?.Set == 0)
        )
        {
            currentHeading = "Soundcheck";
            set = 0;
            pending = new Heading(currentHeading, line, false);
            insideList = true;
            return true;
        }

        if (pending != null && RunningTime().IsMatch(text))
        {
            return true;
        }

        if (entries.Count == 0 && OpeningAct().IsMatch(text))
        {
            currentHeading = "Opening act";
            pending = new Heading(currentHeading, line, false);
            return true;
        }

        if (ListTitle().IsMatch(text))
        {
            insideList = true;
            return true;
        }

        if (TapeFlip().IsMatch(text))
        {
            return true;
        }

        if (
            entries.Count > 0
            && currentHeading is null or "Set 1"
            && Numbered().IsMatch(next)
            && SetBreakDivider().IsMatch(text)
        )
        {
            // A divider before a numbered crowd file locates the break
            // more precisely than a summary naming only the next song.
            currentHeading = "Set 2";
            set = 2;
            pending = new Heading(currentHeading, line, false);
            return true;
        }

        if (TrySpecialHeading(line, text, next))
        {
            return true;
        }

        if (IsTechnicalReport(text))
        {
            return true;
        }

        return false;
    }

    private bool EndList(string text)
    {
        if (entries.Count < 3 || !EndOfList().IsMatch(text))
        {
            return false;
        }
        if (entries.Count(e => e.Code.HasValue) < 3 && !entries.Any(e => e.Heading != null))
        {
            // Stop counting prose as songs after a plain list. A numbered
            // track sheet can still follow the recording credits.
            insideList = false;
            pending = null;
            return true;
        }

        if (Technical().IsMatch(text) && OnlyIntroductoryNotes())
        {
            // A source description can have a separate rig for each set.
            // Do not mistake that for the only set list in the document.
            entries.Clear();
            pending = null;
            insideList = false;
            currentHeading = null;
            set = null;
            disc = null;
            return true;
        }

        finished = true;
        return true;
    }

    // "Set 2 files renamed" in transfer notes can look like a set
    // heading. A later Set 1 may start the real list. Preserve numbered
    // and timed entries, actual song matches and opening performances.
    private bool OnlyIntroductoryNotes() =>
        !entries.Any(e =>
            e.Code.HasValue
            || e.Seconds.HasValue
            || e.Heading?.Label == "Set 1"
            || e.Heading?.PrecedesMainShow == true
            || e.Key.Length > 0 && material.Tracks.Any(t => !t.NeedsTitle && t.Identity == e.Key)
        );

    private bool ReadFilenameOrFooter(RecordingLine line, ref string text)
    {
        var filename = NamedEntry().Match(text);
        if (
            filename.Success
            && !ChecksumLine().IsMatch(text)
            && TrackCode.FromFile(filename.Groups["file"].Value) is { } codeFromFile
        )
        {
            Add(line, text[filename.Length..], codeFromFile);
            return true;
        }

        if (
            text.StartsWith("-- ", StringComparison.Ordinal)
                && SectionMarker().Match(text).Length != text.Length
            || EndMatter().IsMatch(text)
            // "II: Drums > ..." is a set opener, not a musician credit.
            || (
                Footer().IsMatch(text)
                && !Numbered().IsMatch(text)
                && !SectionMarker().IsMatch(text)
            )
        )
        {
            insideList = false;
            pending = null;
            return true;
        }

        if (
            insideList
            && (
                StarPrefix().IsMatch(text)
                || text.StartsWith('#')
                    && text.Length > 1
                    && char.IsLetter(text[1])
                    && text.EndsWith('>')
            )
        )
        {
            text = text.TrimStart('*', '#', ' ');
        }

        // Brackets also mark footnotes. A numbered row with its own
        // duration is a track even if it starts with "[01]".
        var timedTrack =
            text.StartsWith('[') && Numbered().IsMatch(text) && Duration().IsMatch(text);
        if (
            text.Length == 0
            || (!timedTrack && Technical().IsMatch(text) && !SectionMarker().IsMatch(text))
        )
        {
            insideList = false;
            pending = null;
            return true;
        }

        return false;
    }

    // A heading can occupy a line by itself, include production notes,
    // or introduce the first song on that same line.
    private bool IsHeadingOnly(bool heading, string text, string next)
    {
        if (
            pending != null
            && (
                SectionDescription().IsMatch(text)
                || text.TrimEnd(':').Equals("only", StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            return true;
        }
        if (
            heading
            && (
                text.Equals("acoustic", StringComparison.OrdinalIgnoreCase)
                || text.Equals("electric", StringComparison.OrdinalIgnoreCase)
            )
            && Numbered().IsMatch(next)
        )
        {
            return true;
        }
        if (
            heading
            && (
                HeadingNote().IsMatch(text)
                || text == "[removed]"
                || material.Input.Artist is { } artist
                    && EvidenceText.ContainsWords(text, artist)
                    && Numbered().IsMatch(next)
            )
        )
        {
            return true;
        }
        return text.Length == 0;
    }

    private void ReadSong(RecordingLine line, string text, string next, bool heading)
    {
        if (text.StartsWith('{') && Numbered().IsMatch(text) && BracedIndex().IsMatch(text))
        {
            // These lists can omit the comma between files. Commas
            // and segues inside a numbered file belong to its title.
            foreach (var item in BracedIndex().Split(text))
            {
                TryReadNumberedEntry(line, item, "");
            }
            return;
        }

        // A parenthesized track is still numbered, for example "(9: crowd)".
        if (text.StartsWith('(') && text.EndsWith(')') && Numbered().IsMatch(text[1..^1]))
        {
            text = text[1..^1].Trim();
        }

        var side = DiscSong().Match(text);
        if (side.Success && (insideList || DiscSong().IsMatch(next)))
        {
            disc = int.Parse(side.Groups["disc"].Value, CultureInfo.InvariantCulture);
            Add(line, text[side.Length..], null);
            return;
        }

        if (TryReadNumberedEntry(line, text, next))
        {
            return;
        }

        // Show notes after the music often mention songs. Don't split
        // a paragraph of commentary into more tracks at each comma.
        if (
            insideList
            && (inlineList || text.Length > 120 && text.Contains(". ", StringComparison.Ordinal))
            && !heading
            && pending == null
            && text.EndsWith('.')
            && text.Contains(' ')
            && !text.Contains('>')
            && !Duration().IsMatch(text)
            && !NamedFile(text)
        )
        {
            insideList = false;
            return;
        }

        var commas = text.Count(c => c == ',');
        var proseList =
            (commas >= 2 && (insideList || text.Contains('>') || text.Length > 80))
            || (inlineList && insideList && text.Contains('>') && (commas > 0 || pending != null));
        if (
            proseList && !entries.Any(e => e.Code.HasValue)
            || heading && InlineList().IsMatch(text) && PrintedSeconds(text) == null
        )
        {
            ReadInline(line, text);
            return;
        }

        if (heading && currentHeading == "Opening act" && Numbered().IsMatch(next))
        {
            return;
        }

        if (text.Length <= 120 && (insideList || Duration().IsMatch(text) || NamedFile(text)))
        {
            Add(line, text, null);
        }
    }

    [GeneratedRegex(@"(?<=.)(?=\{\d{1,3}\})", RegexOptions.None, RecordingText.MatchTimeoutMs)]
    private static partial Regex BracedIndex();

    private bool TryReadNumberedEntry(RecordingLine line, string text, string next)
    {
        var number = Numbered().Match(text);
        if (!number.Success && discTrackPairs)
        {
            number = DiscTrackPair().Match(text);
        }
        if (!number.Success && NumberBeforeNumericSong().Match(text) is { Success: true } prefix)
        {
            // "19.7 Seas" and "20-40 Days" resemble times or dates.
            // Require both neighbors to establish the track number.
            var n = TrackCode.Read(prefix).Number;
            if (
                entries.LastOrDefault()?.Code?.Number == n - 1
                && ExplicitLocator(next)?.Number == n + 1
            )
            {
                number = prefix;
            }
        }

        if (!number.Success || !IsIndex(number, text, next))
        {
            return false;
        }

        var code = TrackCode.Read(number);
        // In a disc list, "06: Fa Fa, E07: Backyard, E08: ..." continues
        // the disc numbering. Only the first E starts the encore.
        if (number.Groups["encoreTrack"].Success && currentHeading != "Encore")
        {
            currentHeading = "Encore";
            pending = new Heading(currentHeading, line, true);
        }

        var duplicate = repeatedIndices ? RepeatedIndex().Match(text) : Match.Empty;
        var offset = duplicate.Success ? duplicate.Length : number.Length;
        // "4.46 Days" normally looks like disc 4, track 46. Within
        // a run of 3, 4, 5 the 46 belongs to the title.
        if (
            code.Disc is int printed
            && text.StartsWith($"{printed}.", StringComparison.Ordinal)
            && entries.LastOrDefault()?.Code?.Number == printed - 1
            && ExplicitLocator(next)?.Number == printed + 1
        )
        {
            code = new TrackCode(null, null, printed);
            offset = text.IndexOf('.') + 1;
        }

        text = text[offset..].Trim();
        if (
            code.Number == 1
            && entries.Count >= material.Tracks.Length
            && pending == null
            && entries.LastOrDefault()?.Code is { } last
            && last.Number > 2
            && code.Disc == last.Disc
            && code.Set == last.Set
            && disc == entries[^1].Disc
            && set == entries[^1].Set
        )
        {
            // A complete list can be followed by another set of liner
            // notes or the same titles repeated for derivative formats.
            finished = true;
            return true;
        }
        if (code.Disc.HasValue)
        {
            disc = code.Disc;
        }
        if (code.Set.HasValue)
        {
            set = code.Set;
        }

        if (
            code.Number == 1
            && entries.Count == 0
            && HeadingLabel(next) == "Set 1"
            && TitleParser
                .Parse(text)
                .Parts.Any(p => p.Qualifiers.Contains(TrackQualifier.Soundcheck))
        )
        {
            currentHeading = "Soundcheck";
            pending = new Heading(currentHeading, line, false);
        }
        else if (TitleParser.EncoreSuffix().IsMatch(text))
        {
            text = TitleParser.EncoreSuffix().Replace(text, "");
            if (currentHeading != "Encore")
            {
                currentHeading = "Encore";
                pending = new Heading(currentHeading, line, true);
            }
        }
        else if (!BreakTrack().IsMatch(text))
        {
            TakeHeading(line, ref text);
        }

        Add(line, text, code);
        return true;
    }

    private bool TrySpecialHeading(RecordingLine line, string text, string next)
    {
        var match = SpecialHeading().Match(text.Trim('(', ')'));
        if (!match.Success)
        {
            return false;
        }

        var label = match.Groups["label"].Value;
        if (
            label.Equals("sound check", StringComparison.OrdinalIgnoreCase)
            || label.Equals("soundcheck", StringComparison.OrdinalIgnoreCase)
        )
        {
            label = "Soundcheck";
        }

        // File 00 can contain a separately printed soundcheck before
        // an unnumbered Set 1. The list must still fit the actual files.
        var soundcheck =
            label == "Soundcheck"
            && (
                SectionMarker().Match(next).Groups["disc"].Success
                || entries.Count == 0
                    && material.Codes.FirstOrDefault() is { Number: 0 } or { Set: 0 }
            );
        if (!soundcheck && !Numbered().IsMatch(next))
        {
            return false;
        }

        if (label.Equals("show", StringComparison.OrdinalIgnoreCase))
        {
            if (currentHeading != "Soundcheck")
            {
                return false;
            }
            label = "Set 1";
        }
        else if (label != "Soundcheck" && SectionMarker().IsMatch(label))
        {
            return false;
        }

        if (
            !match.Groups["continued"].Success
            && !string.Equals(label, currentHeading, StringComparison.OrdinalIgnoreCase)
        )
        {
            currentHeading = label;
            if (label == "Soundcheck")
            {
                set = 0;
            }
            pending = new Heading(label, line, false);
        }

        insideList = true;
        return true;
    }

    private bool IsIndex(Match number, string text, string next)
    {
        // A repeated number is still a distinct row when a timestamp
        // immediately follows it. Joining it to a segue corrupts both songs.
        if (!number.Groups["bare"].Success || TimeBefore().IsMatch(text[number.Length..]))
        {
            return true;
        }

        var current = TrackCode.Read(number).Number;
        var prior = entries.LastOrDefault(e => e.Code.HasValue);
        if (
            current == 1
            && number.Groups["n"].Value.Length == 2
            && (pending != null || prior?.Disc != disc || HeadingLabel(next) != null)
        )
        {
            return true;
        }
        var previous = prior?.Code;
        if (previous != null && previous.Value.Number + 1 == current)
        {
            return true;
        }

        var following = Numbered().Match(next);
        if (!following.Success)
        {
            return false;
        }

        var after = TrackCode.Read(following).Number;
        return after == current + 1 || previous?.Number == current && after == current + 2;
    }

    // A blank line is a weak signal. Only use paragraphs on an unmarked
    // sheet when the files independently identify every set. A segue
    // can make the line and file counts differ.
    private TrackSheet? TryReadSetParagraphs(RecordingLine[] lines)
    {
        if (
            entries.Any(e => e.Code.HasValue || e.Heading != null || e.Seconds.HasValue)
            || material.Codes.Any(c => c?.Set == null)
        )
        {
            return null;
        }

        var sets = material.Codes.GroupBy(c => c!.Value.Set!.Value).ToArray();
        if (
            sets.Length < 2
            || !sets.Select(s => s.Key).SequenceEqual(Enumerable.Range(1, sets.Length))
            || !material.Codes.SequenceEqual(sets.SelectMany(s => s))
            || sets.Any(s =>
                !s.Select(c => c!.Value.Number).SequenceEqual(Enumerable.Range(1, s.Count()))
            )
        )
        {
            return null;
        }

        var paragraphs = lines
            .Select((line, i) => (line, group: line.Evidence.Line - i))
            .GroupBy(p => p.group, p => p.line)
            .Where(p =>
                p.Count() >= 4
                && p.All(l =>
                    l.Text.Length <= 100
                    && !NonSong().IsMatch(l.Text)
                    && !SectionMarker().IsMatch(l.Text)
                    && !IsTechnicalReport(l.Text)
                )
            )
            .ToArray();
        if (
            paragraphs.Length != sets.Length
            || !paragraphs.Zip(sets).Any(p => p.First.Count() == p.Second.Count())
        )
        {
            return null;
        }

        var reader = new TrackSheetReader(material);
        foreach (var (paragraph, files) in paragraphs.Zip(sets))
        {
            reader.set = files.Key;
            var start = reader.entries.Count;
            foreach (var line in paragraph)
            {
                reader.Add(line, line.Text, null);
            }

            var count = reader.entries.Count - start;
            if (
                count != paragraph.Count()
                || count > files.Count()
                || count < files.Count()
                    && !reader.entries.Skip(start).Any(e => e.Key.Contains('|'))
            )
            {
                return null;
            }
        }

        return new(lines[0].Evidence.Source, reader.entries, FromParagraphs: true);
    }

    private void FindPlainList(RecordingLine[] lines)
    {
        // A later heading such as Encore can be the only part the first
        // pass found. A list already starting at Set 1 has a known start.
        // Extending it backwards can turn a credit into the first song.
        if (
            entries.Count >= material.Tracks.Length
            || entries.Any(e => e.Code.HasValue || e.Heading?.Label == "Set 1")
        )
        {
            return;
        }

        // An unnumbered list sometimes starts just after the city or transfer
        // details. Require an exact count between natural document boundaries.
        var runs = new List<List<RecordingLine>>();
        var run = new List<RecordingLine>();
        foreach (var line in lines)
        {
            if (
                line.Text.Length > 105
                || ListTitle().IsMatch(line.Text)
                || Technical().IsMatch(line.Text)
                || material.IsHeader(line.Evidence)
                || IsTechnicalReport(line.Text)
                || EndMatter().IsMatch(line.Text)
                || NonSong().IsMatch(line.Text)
            )
            {
                if (run.Count > 0)
                {
                    runs.Add(run);
                    run = [];
                }
            }
            else
            {
                // A separately printed intro can mark the start of the
                // music after an unlabelled list of performers.
                if (
                    run.Count > 0
                    && line.Evidence.Line > run[^1].Evidence.Line + 1
                    && line.Text.Equals("Intro", StringComparison.OrdinalIgnoreCase)
                )
                {
                    runs.Add(run);
                    run = [];
                }
                run.Add(line);
            }
        }

        runs.Add(run);
        var matches = runs.Where(r =>
            {
                // "Encore: Ripple" contributes a song. A heading on its
                // own, even with a section duration, does not.
                // A named opening set can play after the main show. Its
                // heading cannot count as a song or anchor the whole list.
                if (r.Any(l => l.Text.EndsWith(':') && SpecialHeading().IsMatch(l.Text)))
                {
                    return false;
                }

                var count = r.Count(l => !IsStandaloneHeading(l.Text));
                return count == material.Tracks.Length
                    || count == material.PerformerTracks?.Length
                    || material.FitsNumberOrder(count);
            })
            .ToArray();
        if (matches.Length != 1 || material.Tracks.Length < 4)
        {
            return;
        }

        entries.Clear();
        insideList = true;
        pending = null;
        set = null;
        currentHeading = null;
        disc = null;
        foreach (var line in matches[0])
        {
            // A time by itself in the middle of an otherwise complete
            // list can be a song title. Keep the place without assuming
            // it is either a title or the duration of the next song.
            if (
                material.NumberOrder != null
                && Duration().Match(line.Text).Length == line.Text.Length
            )
            {
                entries.Add(new(line, null, null, null, pending, disc, set));
                pending = null;
                continue;
            }
            ReadLine(line, "");
        }
    }

    private void ReadInline(RecordingLine line, string text)
    {
        // In prose, separators identify candidate song boundaries. Only alignment
        // can establish whether these were also file boundaries.
        inlineList = true;
        var parts = InlineList().Split(text);
        foreach (var part in parts)
        {
            var title = Continuation().Replace(part.Trim(), "");
            if (title.Length == 0)
            {
                continue;
            }

            TakeHeading(line, ref title);
            var marker = Numbered().Match(title);
            if (marker.Success && title.StartsWith('{'))
            {
                Add(line, title[marker.Length..], TrackCode.Read(marker));
                continue;
            }

            if (title.Length != 0)
            {
                Add(line, title, null);
            }
        }
    }

    // An unnumbered list can contain a title with several commas. Treat
    // them as punctuation when each physical row, including an unknown
    // song, accounts for exactly one file. Keep real set summaries split.
    private void KeepOneTitlePerLine()
    {
        // A list of musicians can have the same length by accident.
        // Require the layout to be identified as part of the show.
        if (
            !inlineList
            || material.Tracks.Length < 4
            || entries.Count <= material.Tracks.Length
            || entries.Any(e => e.Code != null)
            || !entries.Any(e => e.Disc != null || e.Heading != null)
        )
        {
            return;
        }

        var rows = entries.GroupBy(e => e.Line).ToArray();
        if (rows.Length != material.Tracks.Length)
        {
            return;
        }

        var restored = new List<SheetEntry>();
        foreach (var row in rows)
        {
            var first = row.First();
            if (row.Count() == 1)
            {
                restored.Add(first);
                continue;
            }

            if (
                !row.Key.Text.Contains(',')
                || row.Key.Text.Contains('>')
                || row.Any(e => e.Seconds.HasValue || e.Heading?.Line == row.Key)
                || PrintedTitle(row.Key.Text) is not { } title
            )
            {
                return;
            }

            restored.Add(
                first with
                {
                    Title = title,
                    Key = material.Titles.Key(TitleParser.Parse(title)),
                }
            );
        }

        entries.Clear();
        entries.AddRange(restored);
    }

    private bool NamedFile(string text)
    {
        var key = TitleNormalizer.Normalize(text);
        return key.Length >= 2 && material.Tracks.Any(t => !t.NeedsTitle && t.Key == key);
    }

    private bool TakeHeading(RecordingLine line, ref string text)
    {
        if (ReadHeading(text) is not { } heading)
        {
            return false;
        }

        text = heading.Remainder;
        insideList = true;
        if (heading.Disc is int number)
        {
            disc = number;
            if (
                disc == 1
                && entries.All(e => e.Disc == null && e.Heading == null && e.Code == null)
            )
            {
                // Liner notes can mention a song before the actual disc list.
                entries.Clear();
            }
        }

        if (heading.Section != null)
        {
            ApplySection(line, heading.Section);
        }

        return true;
    }

    private void ApplySection(RecordingLine line, Match match)
    {
        var isEncore = match.Groups["enc"].Success;
        var label = Label(match);
        if (!isEncore)
        {
            set = Ordinal(match.Groups["set"].Value);
        }

        // Lists with "Set 2" on every numbered row and continued discs
        // share a single heading. Standalone repeat encores are distinct.
        if (
            currentHeading == label
            && (!isEncore || match.Length < line.Text.Length || pending != null)
        )
        {
            return;
        }

        if (
            !isEncore
            && currentHeading?.StartsWith("Encore", StringComparison.Ordinal) == true
            && entries.Any(e => e.Heading?.Label == label)
            && (
                ContinuationMarker().IsMatch(line.Text)
                || match.Groups["part"].Success
                    && !match.Groups["part"].Value.Equals("a", StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            // An encore can be stored at the end of the preceding
            // disc, followed by a return to the interrupted set.
            label += " (continued)";
        }

        currentHeading = label;
        if (label == "Set 1" && entries.Count > 1 && ContinuationMarker().IsMatch(line.Text))
        {
            return;
        }

        if (
            label == "Set 1"
            && entries.Count > 1
            && entries.All(e => e.Heading?.PrecedesMainShow != true)
        )
        {
            if (entries.Any(e => e.Heading != null) && !OnlyIntroductoryNotes())
            {
                finished = true;
                return;
            }

            if (!entries.Any(e => e.Code.HasValue))
            {
                entries.Clear();
            }
        }

        pending = new Heading(label, line, isEncore);
    }

    private void Add(RecordingLine line, string text, TrackCode? code)
    {
        text = text.Trim(' ', '\t', ',', '.', '-', '→', '>', '<', '»', '~', '_');
        var duration = TrackTime(text);

        if (!duration.Success && code.HasValue)
        {
            var attached = AttachedDuration().Match(text);
            if (attached.Success)
            {
                var secondsOnSheet = ReadSeconds(attached);
                if (material.Tracks.Any(t => Math.Abs((long)t.File.Seconds - secondsOnSheet) <= 2))
                {
                    duration = attached;
                }
            }
        }
        int? seconds = null;
        if (duration.Success)
        {
            seconds = ReadSeconds(
                duration,
                material.Tracks is [var only] ? only.File.Seconds : null
            );
            text = text.Remove(duration.Index, duration.Length);
        }

        if (text.Length > 240 || text.Length == 0 && code == null)
        {
            return;
        }

        // Parentheses can also be part of a song name. Strip a group
        // of footnotes only when their numbers are defined on this sheet.
        var notes = NoteGroup().Match(text);
        // "1) Song" also numbers tracks. Accept a single "(1)" suffix
        // only when the document defines a note with both parentheses.
        var markers = notes.Groups["n"].Captures;
        var defined = markers.Count == 1 ? parenthesizedNotes : noteNumbers;
        if (notes.Success && markers.All(n => defined.Contains(n.Value)))
        {
            text = text[..notes.Index];
        }

        var title = PrintedTitle(text.TrimEnd(',', ';'), code.HasValue);
        if (code == null && title == null && !IsPlaceholder(text))
        {
            return;
        }

        // A duplicated blank "02." conveys the same locator twice.
        // Do not collapse repeated numbers that actually name songs.
        if (
            title == null
            && code != null
            && seconds == null
            && pending == null
            && entries.LastOrDefault() is { Title: null, Seconds: null } prior
            && prior.Code == code
            && prior.Disc == (code?.Disc ?? disc)
            && prior.Set == (code?.Set ?? set)
        )
        {
            return;
        }

        entries.Add(
            new SheetEntry(
                line,
                code,
                seconds,
                title,
                pending,
                code?.Disc ?? disc,
                code?.Set ?? set
            )
            {
                Key = title == null ? "" : material.Titles.Key(TitleParser.Parse(title)),
            }
        );
        pending = null;
        insideList = true;
    }

    [GeneratedRegex(@"^\(?(?<n>\d{1,2}[a-z]?)\)\s+", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex NumberedNote();

    [GeneratedRegex(
        @"(?:\s+\((?<n>\d{1,2}[a-z]?)(?:\s*[,&]\s*(?<n>\d{1,2}[a-z]?))*\))+(?=\s*[-→>»]*\s*$)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex NoteGroup();

    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(
        @"^(?:con['’]?t(?:inued|[.’']?d)?\b|continued\b|[\[(]cont|[|&]|requires?\b|\([^)]{12,}\)\s*:?$|\d+\s*(?:ft|feet)\b|.*(?:\b(?:khz|24bit|mixpre|sound devices|akg|xlr|schoeps|master dat|tascam)\b))",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex HeadingNote();

    [GeneratedRegex(@"\bcon['’]?t(?:inued|[.’']?d)?\b", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex ContinuationMarker();

    [GeneratedRegex(
        @"^\(?(?:acoustic|electric)(?: set(?: [1-4])?)?\)?\s*:?$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SectionDescription();

    [GeneratedRegex(
        @"^(?:opens?|begins?|starts?) with\s+[""“](?<title>[^""”]{1,150})[""”]",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex QuotedOpener();

    [GeneratedRegex(
        @"^(?:another\s+)?\d{1,3}:\d{2}\s+min(?:ute)?s?\.?$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex RunningTime();

    [GeneratedRegex(
        @"^(?:(?:this|the) (?:show|performance|concert) (?:featured|included|was)\b|(?:this|that) (?:is|was) (?:my|our) (?:\w+\s+){0,3}(?:show|concert|recording|tape)\b|to fit (?:this|the) (?:show|concert)\b|comment[s]?\s*$|show with\b|transfer+ed by\b|opened for\b|opening for\b|audience recording\b|flac\s*(?:fingerprint|checksum)|fingerprints?|md5|ffp|shntool|length\s+expanded|line[- ]?up|r\.i\.p\.|press any key|[-_]{4,}|.*\b(?:on (?:guitar|vocals?|keys)|transferred by|mastered by|was performed|was recorded|recorded by)\b|[^:]{1,44}:\s*(?:drums|piano|reeds|bass|guitar|vocals?|keyboard|violin)\b)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Footer();

    [GeneratedRegex(
        @"^(?:\*\s*-\s+|[* -]*(?:(?:(?:show |restoration |taper['’]?s? |technical |transfer )?notes?|flaws|sources?|aud|sbd|lineage|transfer|personnel|shntool|equipment|credits|band|musicians|known issues)\s*:|comments?(?: (?:from|by) |\s*:\s*$)|length\s+expanded|notes?\s*$|[* -]*patch(?:es| from)?\s*:|(?:the )?following info file|original (?:text|info)|posted to |exact audio copy\b))",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex EndOfList();

    [GeneratedRegex(@"^[-_=*~]{3,}$", RegexOptions.None, RecordingText.MatchTimeoutMs)]
    private static partial Regex Divider();

    [GeneratedRegex(
        @"^(?<n>[0-9]{1,3})[.-](?=\d{1,4}\s+\p{L})",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex NumberBeforeNumericSong();

    [GeneratedRegex(@"\.(?:cue|m3u8?)$", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex Playlist();

    [GeneratedRegex(
        @"^TRACK\s+(?<n>[0-9]{1,3})\s+AUDIO$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex CueTrack();

    [GeneratedRegex(
        @"^#EXTINF:(?<length>[0-9]{1,5}),\s*(?<title>.+)$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex ExtendedInfo();

    [GeneratedRegex(
        @"(?:19|20)\d\d[-_.]\d\d[-_.]\d\d[_-]",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex IdentifierTitle();

    [GeneratedRegex(
        @"^(?<disc>[1-9])-(?<n>\d{1,2})\s+(?=\p{L})",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex DiscTrackPair();

    [GeneratedRegex(
        @"^from set\s*(?:[0-9]+|i{1,3})\s*[-:]\s*",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Continuation();

    [GeneratedRegex(
        @"^\s*[-(]?\s*(?:t\.?f\.?|tape flip)\s*[-)]?\s*$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex TapeFlip();

    [GeneratedRegex(
        @"^[-=*]{2,}\s*set\s*break\s*[-=*]{2,}$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SetBreakDivider();

    [GeneratedRegex(
        @"^[* -]*(?:(?:opening (?:band|act) )?(?<label>filler)|(?<label>sound\s*check|show|acoustic|electric(?:[ -]?[1-4])?|[\p{L}&.' -]{2,30} set))(?<continued> continued)?[:* -]*$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SpecialHeading();

    [GeneratedRegex(
        @"^(?:disc|disk|cd)\s*(?:one|1)\s+(?:is|contains)\s+(?:the\s+)?(?:warm[ -]?up|opening)\s+(?:band|act)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex OpeningAct();

    [GeneratedRegex(
        @"^(?:\d+[.:]\d{2}\s*second|[a-z]:\\|[\w.-]+\.(?:flac|shn|wav|mp3)\s*[:=]|(?:teases|note|total time|band members|equipment|comments?|shntool)\s*:|[·]|.{1,60}\bwas (?:played|performed)|press any key|please (?:give )?support\b|this recording is\b)|\b[0-9a-f]{32,64}\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex EndMatter();

    [GeneratedRegex(
        @"^\*{1,4}\s+(?!with\b|guest\b|featuring\b|w/)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex StarPrefix();

    [GeneratedRegex(
        @",\s*[A-Z]{2}(?:\s+USA)?$|(?:is|was|members):$|\b(?i:flac|dat|sbd|aud|cd-r|master|transfer|recorded|fades|dither|vocals|guitar)\b|(?:19|20)[0-9]{2}(?!\s+\p{L})\b|^.+\d{1,2}/\d{1,2}/\d{2,4}",
        RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex NonSong();

    [GeneratedRegex(@"^d(?<disc>[1-9])\s*-\s*(?=\p{L})", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex DiscSong();
}
