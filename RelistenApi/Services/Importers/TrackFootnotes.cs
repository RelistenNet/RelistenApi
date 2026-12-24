using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Api.Models;
using Relisten.Import.Archive;
using Relisten.Normalization;
using Relisten.Normalization.Recordings;
using static Relisten.Normalization.Recordings.TrackNotation;

namespace Relisten.Import;

/// Match the taper's printed references against the final, possibly curated
/// title. Neither a normalized song nor another tape can supply a footnote.
internal sealed partial class TrackFootnotes
{
    private readonly FootnoteLegend metadata = new();
    private readonly List<FootnoteSheet> sheets = [];
    private readonly Dictionary<int, List<string>> linked = new();
    private readonly Dictionary<string, List<string>> printed = new();
    private readonly HashSet<(string Song, string Marker)> cited = [];
    private readonly HashSet<(string Song, string Marker)> listEndings = [];
    private readonly HashSet<(string Song, string Marker)> visible = [];

    public TrackFootnotes(
        string? description,
        string? notes,
        IEnumerable<PrintedSong> setlist,
        IReadOnlyList<RecordingText>? attachments = null
    )
    {
        var entries = setlist.ToArray();
        foreach (var document in attachments ?? [])
        {
            if (document.ExcludedReason == null && FootnoteLines.HasMarker(document.Text))
            {
                sheets.Add(
                    new FootnoteSheet(FootnoteLines.Read(document.Text), document.Name, entries)
                );
            }
        }
        foreach (
            var (input, source) in new[]
            {
                (description, "archive.org description"),
                (notes, "Taper notes"),
            }
        )
        {
            if (string.IsNullOrWhiteSpace(input) || !FootnoteLines.HasMarker(input))
            {
                continue;
            }
            var body = ArchiveRecording.PlainText(input);
            var lines = FootnoteLines.Read(body);
            // Flattening table cells loses the relationship between a credit
            // and the next column. Only plain lines can supply definitions.
            if (!Table().IsMatch(input))
            {
                var sheet = new FootnoteSheet(lines, source);
                metadata.Read(lines, sheet.Ranges, expanded: false);
                sheets.Add(sheet);
            }
            foreach (var line in lines)
            {
                IndexLine(line, null);
            }
        }
        foreach (var entry in entries)
        {
            if (entry.Track is int position && entry.Evidence.Line > 0)
            {
                IndexLine(entry.Evidence.Quote, position);
            }
        }
    }

    private void IndexLine(string line, int? position)
    {
        if (line.Length > RecordingText.MaxLineLength || !FootnoteLines.HasMarker(line))
        {
            return;
        }
        var label = PrintedLabel(line);
        var parts = Parts(label);
        if (!parts.Any(p => p.References.Count > 0))
        {
            return;
        }
        foreach (var part in parts)
        {
            foreach (var reference in part.References)
            {
                var citation = (Key(part.Name), reference.Marker);
                cited.Add(citation);
                if (position == null)
                {
                    visible.Add(citation);
                    // A comma can belong to a title. Use the last name in a list only
                    // to confirm a symbol already printed on the playable track.
                    var comma = part.Name.LastIndexOf(',');
                    if (comma > 0)
                    {
                        listEndings.Add((Key(part.Name[(comma + 1)..]), reference.Marker));
                    }
                }
            }
        }
        if (position is int track)
        {
            if (!linked.TryGetValue(track, out var quotes))
            {
                linked[track] = quotes = [];
            }
            quotes.Add(label);
        }
        else
        {
            var key = Name(parts);
            if (!printed.TryGetValue(key, out var quotes))
            {
                printed[key] = quotes = [];
            }
            quotes.Add(label);
        }
    }

    public TrackFootnote[][] Read(IReadOnlyList<(int Position, string Title)> tracks)
    {
        if (linked.Count == 0 && printed.Count == 0 && sheets.Count == 0)
        {
            return tracks.Select(_ => Array.Empty<TrackFootnote>()).ToArray();
        }

        // "Fee" and "Fee >" are the same candidate for an unlinked
        // printed line. Only a link to this file can distinguish them.
        var titles = tracks
            .Select(t => t.Title.Length > RecordingText.MaxLineLength ? [] : Parts(t.Title))
            .ToArray();
        var counts = titles.CountBy(Name).ToDictionary();
        // A unique medley can contain a song that appears on another file.
        var occurrences = new Dictionary<string, int>();
        var marked = new Dictionary<(string, string), int>();
        foreach (var parts in titles)
        {
            foreach (var part in parts)
            {
                var song = Key(part.Name);
                occurrences[song] = occurrences.GetValueOrDefault(song) + 1;
                foreach (var reference in part.References)
                {
                    var key = (song, reference.Marker);
                    marked[key] = marked.GetValueOrDefault(key) + 1;
                }
            }
        }

        return tracks
            .Select(
                (track, i) =>
                {
                    var parts = titles[i];
                    var key = Name(parts);
                    return Attach(
                        track.Title,
                        parts,
                        track.Position,
                        counts[key] == 1 ? key : null,
                        occurrences,
                        marked
                    );
                }
            )
            .ToArray();
    }

    private TrackFootnote[] Attach(
        string title,
        IReadOnlyList<Part> parts,
        int position,
        string? uniqueTitle,
        Dictionary<string, int> occurrences,
        Dictionary<(string, string), int> marked
    )
    {
        // A position identifies a repeated song, but a stale position must never
        // hide a unique title in the description. Match both lines independently.
        var byTitle =
            uniqueTitle == null
                ? null
                : MatchingLine(printed.GetValueOrDefault(uniqueTitle), uniqueTitle);
        var byFile = MatchingLine(linked.GetValueOrDefault(position), uniqueTitle ?? Name(parts));

        List<TrackFootnote> result = [];
        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            var first = result.Count;
            var song = Key(part.Name);

            foreach (var reference in part.References)
            {
                var marker = reference.Marker;
                var explanation = Explain(
                    song,
                    marker,
                    position,
                    occurrences,
                    marked[(song, marker)] == 1,
                    part.References.Count > 1
                );
                if (IsReference(title, part, reference, explanation))
                {
                    result.Add(new(marker, explanation, reference.Start, marker.Length));
                }
            }

            var beforeDescription = result.Count;
            AddMissing(byTitle?[i]);
            var descriptionContributed = result.Count > beforeDescription;
            AddMissing(byFile?[i], descriptionContributed ? byTitle?[i] : null);

            void AddMissing(Part? line, Part? primary = null)
            {
                if (line == null)
                {
                    return;
                }

                // Compare against earlier documents only. One line can legitimately
                // assign different credits to * and ** on the same song.
                var previousEnd = result.Count;
                foreach (var reference in line.References)
                {
                    var marker = reference.Marker;
                    if (part.References.Any(r => SameSymbol(r.Marker, marker)))
                    {
                        continue;
                    }
                    if (
                        primary != null
                        && !CanSupplement(song, marker, position, occurrences, primary, line)
                    )
                    {
                        continue;
                    }

                    var text = Explain(song, marker, position, occurrences);
                    if (text != null && !AlreadyAttached(result, first, previousEnd, marker, text))
                    {
                        result.Add(new(marker, text, part.End, 0));
                    }
                }
            }
        }
        // An insertion can precede a marker already printed on that part.
        // Stable sorting keeps simultaneous insertions in sheet order.
        return result.OrderBy(reference => reference.Start).ToArray();
    }

    // If the file says * and the sheet says **, inserting ** would
    // manufacture ***. Numbered references like [1] and [2] stay distinct.
    private static bool SameSymbol(string left, string right) =>
        left == right || (left[0] != '[' && left[0] == right[0]);

    // Another list can supply a missing symbol, but it cannot reuse the
    // description's credit for a different song without its own citation.
    private bool CanSupplement(
        string song,
        string marker,
        int position,
        Dictionary<string, int> occurrences,
        Part primary,
        Part linkedPart
    )
    {
        if (sheets.Any(s => s.Citation(song, marker, position, occurrences[song] == 1) != null))
        {
            return true;
        }
        if (
            visible.Any(c =>
                c.Marker == marker && occurrences.ContainsKey(c.Song) && c.Song != song
            )
        )
        {
            return false;
        }
        return primary.References.Any(r => linkedPart.References.Any(l => r.Marker == l.Marker));
    }

    private static bool AlreadyAttached(
        List<TrackFootnote> notes,
        int first,
        int previousEnd,
        string marker,
        string text
    )
    {
        for (var i = first; i < previousEnd; i++)
        {
            var note = notes[i];
            if (
                SameSymbol(note.Marker, marker)
                || note.Text is { } existing && FootnoteReadings.SameCredit(existing, text)
            )
            {
                return true;
            }
        }
        return false;
    }

    private static IReadOnlyList<Part>? MatchingLine(List<string>? lines, string key)
    {
        if (key.Length < 3 || lines == null)
        {
            return null;
        }
        // The printed and playable titles must have the same parts in order.
        // If the taper marked only one of two returns, never guess which.
        var choices = lines.Distinct().Select(Parts).Where(p => Name(p) == key).Take(2).ToArray();
        return choices.Length == 1 ? choices[0] : null;
    }

    private string? Explain(
        string song,
        string marker,
        int position,
        Dictionary<string, int> occurrences,
        bool uniqueMarker = false,
        bool multipleMarkers = false
    )
    {
        var direct = cited.Contains((song, marker)) ? metadata.Explain(marker, song) : null;
        if (direct is { } candidate && NamesAnotherSong(candidate.Text))
        {
            direct = null;
        }
        var visibleHere = visible.Contains((song, marker));
        if (visibleHere && direct is { IsFallback: false } known)
        {
            return known.Text;
        }

        var readings = new FootnoteReadings();
        if (visibleHere && direct is { } credit)
        {
            readings.AddMetadata(credit);
            direct = null;
        }

        FootnoteReadings? supplemental = null;
        var uniqueSong = occurrences[song] == 1;
        foreach (var sheet in sheets)
        {
            if (sheet.Citation(song, marker, position, uniqueSong || uniqueMarker) is not int line)
            {
                continue;
            }
            // A marker reused for another playable song cannot borrow
            // that song's definition from the provider's notes.
            if (
                direct != null
                && visible.Any(c => c.Marker == marker && occurrences.ContainsKey(c.Song))
                && !sheet.Confirms(line, marker, direct.Value.Text)
            )
            {
                direct = null;
            }

            var (reading, inferred) = sheet.Read(
                song,
                marker,
                line,
                position,
                uniqueSong,
                uniqueMarker
            );
            if (
                reading is not { } note
                || note.IsFallback
                    && marker.StartsWith('[')
                    && occurrences.ContainsKey(Key(note.Text))
            )
            {
                continue;
            }
            if (!NamesAnotherSong(note.Text))
            {
                var target = inferred ? supplemental ??= new() : readings;
                target.Add(sheet.Source, note);
            }
        }

        if (!readings.HasExplicit && direct != null)
        {
            return direct.Value.Text;
        }
        var chosen = (readings.Empty ? supplemental : readings)?.Choose(multipleMarkers);
        if (uniqueMarker && direct is { } detail && listEndings.Contains((song, marker)))
        {
            return FootnoteReadings.WithDetail(chosen, detail.Text);
        }
        return chosen;

        bool NamesAnotherSong(string text) =>
            FootnoteLegend.RepairTitle(text) is { } named
            && named != song
            && occurrences.ContainsKey(named);
    }

    private bool IsReference(string title, Part part, Reference reference, string? explanation)
    {
        var marker = reference.Marker;
        var song = Key(part.Name);
        if (song.Length == 0 || (explanation == null && !cited.Contains((song, marker))))
        {
            return false;
        }
        // Symmetric decoration such as *crowd* must survive even if a
        // different track uses that symbol for a real guest credit.
        var trimmed = title.Trim();
        if (
            (
                trimmed.StartsWith(marker, StringComparison.Ordinal)
                && trimmed.EndsWith(marker, StringComparison.Ordinal)
            ) || (marker.StartsWith('*') && Emphasis().IsMatch(part.Name))
        )
        {
            return false;
        }
        // A lone # can spell “number” in the name. Without a definition
        // require another marked song or a cluster of symbols in this title.
        if (marker == "#" && part.References.Count == 1 && explanation == null)
        {
            return cited.Any(c => c.Marker == marker && c.Song.Length > 0 && c.Song != song);
        }

        // Require a usable definition for ambiguous punctuation like + or !.
        // An explicit citation is enough for conventional endnotes.
        return Conventional().IsMatch(marker) || explanation != null;
    }

    // In "A New World *live debut*" the closing star belongs to the
    // inline comment. Part.Name has already lost the trailing symbols.
    [GeneratedRegex(@"(?:^|\s)\*+[^\s*][^*]*$", RegexOptions.None, 250)]
    private static partial Regex Emphasis();

    private static string Key(string text) => TitleNormalizer.Normalize(text, false);

    private static string Name(IReadOnlyList<Part> parts) =>
        string.Join("|", parts.Select(p => Key(p.Name)));

    [GeneratedRegex(@"<t[dh]\b", RegexOptions.IgnoreCase, 250)]
    private static partial Regex Table();

    [GeneratedRegex(@"^(?:\[\d{1,2}\]|[*†‡@#^]{1,4})$", RegexOptions.None, 250)]
    private static partial Regex Conventional();
}
