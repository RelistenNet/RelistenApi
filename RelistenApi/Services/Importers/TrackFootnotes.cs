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
        foreach (var input in new[] { description, notes })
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
                var sheet = new FootnoteSheet(lines);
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
        var occurrences = titles
            .SelectMany(parts => parts)
            .CountBy(part => Key(part.Name))
            .ToDictionary();
        return tracks
            .Select(
                (track, i) =>
                {
                    var parts = titles[i];
                    var key = Name(parts);
                    var sheet = MatchingLine(track.Position, key, counts[key] == 1);
                    return Attach(track.Title, parts, sheet, track.Position, occurrences);
                }
            )
            .ToArray();
    }

    private TrackFootnote[] Attach(
        string title,
        IReadOnlyList<Part> parts,
        IReadOnlyList<Part>? sheet,
        int position,
        Dictionary<string, int> occurrences
    )
    {
        List<TrackFootnote> result = [];
        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            var song = Key(part.Name);

            foreach (var reference in part.References)
            {
                var marker = reference.Marker;
                var explanation = Explain(song, marker, position, occurrences);
                if (IsReference(title, part, reference, explanation))
                {
                    result.Add(new(marker, explanation, reference.Start, marker.Length));
                }
            }
            if (sheet == null)
            {
                continue;
            }
            foreach (var extra in sheet[i].References)
            {
                // Keep every explanation we can place. A notes-only symbol
                // without an explanation would just add noise to the title.
                var marker = extra.Marker;
                if (
                    !part.References.Any(r => SameSymbol(r.Marker, marker))
                    && Explain(song, marker, position, occurrences) is { } text
                )
                {
                    result.Add(new(marker, text, part.End, 0));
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

    private IReadOnlyList<Part>? MatchingLine(int position, string key, bool unique)
    {
        if (key.Length < 3)
        {
            return null;
        }
        if (
            !linked.TryGetValue(position, out var lines)
            && (!unique || !printed.TryGetValue(key, out lines))
        )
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
        Dictionary<string, int> occurrences
    )
    {
        var text = Resolve(song, marker, position, occurrences);
        if (
            text != null
            && FootnoteLegend.RepairTitle(text) is { } named
            && named != song
            && occurrences.ContainsKey(named)
        )
        {
            return null;
        }
        return text;
    }

    private string? Resolve(
        string song,
        string marker,
        int position,
        Dictionary<string, int> occurrences
    )
    {
        // Prefer a direct definition for a visibly marked song. If the
        // citation exists only on a sheet, check that sheet's legend first.
        var direct = cited.Contains((song, marker)) ? metadata.Explain(marker, song) : null;
        var visibleHere = visible.Contains((song, marker));
        if (visibleHere && direct is { IsFallback: false } known)
        {
            return known.Text;
        }

        string? explanation = null;
        HashSet<string>? fallbacks = null;
        if (visibleHere && direct is { IsFallback: true } credit)
        {
            fallbacks = new(StringComparer.OrdinalIgnoreCase) { credit.Text };
            direct = null;
        }

        foreach (var sheet in sheets)
        {
            if (sheet.Citation(song, marker, position, occurrences[song] == 1) is not int line)
            {
                continue;
            }
            // A star on Drums in the description cannot explain a different
            // song marked only in an attached file.
            if (
                direct != null
                && visible.Any(c => c.Marker == marker && occurrences.ContainsKey(c.Song))
            )
            {
                direct = null;
            }

            if (sheet.Explain(song, marker, line) is not { } reading)
            {
                continue;
            }
            if (reading.IsFallback)
            {
                if (marker.StartsWith('[') && occurrences.ContainsKey(Key(reading.Text)))
                {
                    continue;
                }
                fallbacks ??= new(StringComparer.OrdinalIgnoreCase);
                fallbacks.Add(reading.Text);
                continue;
            }
            if (explanation != null && !SameCredit(explanation, reading.Text))
            {
                return null;
            }
            explanation = reading.Text;
        }
        return explanation ?? direct?.Text ?? CompleteReading(fallbacks);
    }

    // One copy can stop mid-segue or just before a guest's name.
    // Keep the full quote only when every shorter one agrees.
    private static string? CompleteReading(HashSet<string>? readings)
    {
        if (readings == null || readings.Count <= 1)
        {
            return readings?.SingleOrDefault();
        }

        var longest = readings.MaxBy(text => text.Length)!;
        return readings.All(text =>
            text == longest
            || (text.EndsWith('>') || FootnoteLegend.CompleteVerb().IsMatch(text))
                && longest.StartsWith(text + " ", StringComparison.OrdinalIgnoreCase)
        )
            ? longest
            : null;
    }

    // Keep the taper's spelling. Treat "w/ Steve Miller" and "With
    // Steve Miller" as agreement without equating different instruments.
    private static bool SameCredit(string left, string right)
    {
        static string Key(string text) => WithPrefix().Replace(text, "with ").TrimEnd('.');
        return string.Equals(Key(left), Key(right), StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^w/\s*", RegexOptions.IgnoreCase, 250)]
    private static partial Regex WithPrefix();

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
