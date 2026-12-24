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
    private readonly FootnoteLegend legend = new();
    private readonly Dictionary<int, List<string>> linked = new();
    private readonly Dictionary<string, List<string>> printed = new();
    private readonly HashSet<(string Song, string Marker)> cited = [];

    public TrackFootnotes(string? description, string? notes, IEnumerable<PrintedSong> setlist)
    {
        foreach (var input in new[] { description, notes })
        {
            if (string.IsNullOrWhiteSpace(input) || !PossibleMarker().IsMatch(input))
            {
                continue;
            }
            var lines = ArchiveRecording
                .PlainText(input)
                .ReplaceLineEndings("\n")
                .Split('\n')
                .Select(l =>
                    l.Length > RecordingText.MaxLineLength ? "" : Spaces().Replace(l, " ").Trim()
                )
                .ToArray();
            // Flattening table cells loses the relationship between a credit
            // and the next column. Only plain lines can supply definitions.
            if (!Table().IsMatch(input))
            {
                legend.Read(lines);
            }
            foreach (var line in lines)
            {
                IndexLine(line, null);
            }
        }
        foreach (var entry in setlist)
        {
            if (entry.Track is int position && entry.Evidence.Line > 0)
            {
                IndexLine(entry.Evidence.Quote, position);
            }
        }
    }

    private void IndexLine(string line, int? position)
    {
        if (line.Length > RecordingText.MaxLineLength || !PossibleMarker().IsMatch(line))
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
                cited.Add((Key(part.Name), reference.Marker));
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
        if (linked.Count == 0 && printed.Count == 0)
        {
            return tracks.Select(_ => Array.Empty<TrackFootnote>()).ToArray();
        }

        // "Fee" and "Fee >" are the same candidate for an unlinked
        // printed line. Only a link to this file can distinguish them.
        var titles = tracks
            .Select(t => t.Title.Length > RecordingText.MaxLineLength ? [] : Parts(t.Title))
            .ToArray();
        var counts = titles.CountBy(Name).ToDictionary();
        return tracks
            .Select(
                (track, i) =>
                {
                    var parts = titles[i];
                    var key = Name(parts);
                    var sheet = MatchingLine(track.Position, key, counts[key] == 1);
                    return Attach(track.Title, parts, sheet);
                }
            )
            .ToArray();
    }

    private TrackFootnote[] Attach(
        string title,
        IReadOnlyList<Part> parts,
        IReadOnlyList<Part>? sheet
    )
    {
        List<TrackFootnote> result = [];
        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            foreach (var reference in part.References)
            {
                var marker = reference.Marker;
                if (IsReference(title, part, reference))
                {
                    result.Add(new(marker, legend.Explain(marker), reference.Start, marker.Length));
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
                    && legend.Explain(marker) is { } text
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

    private bool IsReference(string title, Part part, Reference reference)
    {
        var marker = reference.Marker;
        var song = Key(part.Name);
        if (song.Length == 0 || !cited.Contains((song, marker)))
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
        if (marker == "#" && part.References.Count == 1 && legend.Explain(marker) == null)
        {
            return cited.Any(c => c.Marker == marker && c.Song.Length > 0 && c.Song != song);
        }

        // Require a usable definition for ambiguous punctuation like + or !.
        // An explicit citation is enough for conventional endnotes.
        return Conventional().IsMatch(marker) || legend.Explain(marker) != null;
    }

    // In "A New World *live debut*" the closing star belongs to the
    // inline comment. Part.Name has already lost the trailing symbols.
    [GeneratedRegex(@"(?:^|\s)\*+[^\s*][^*]*$", RegexOptions.None, 250)]
    private static partial Regex Emphasis();

    private static string Key(string text) => TitleNormalizer.Normalize(text, false);

    private static string Name(IReadOnlyList<Part> parts) =>
        string.Join("|", parts.Select(p => Key(p.Name)));

    [GeneratedRegex(@"\s+", RegexOptions.None, 250)]
    private static partial Regex Spaces();

    [GeneratedRegex(@"<t[dh]\b", RegexOptions.IgnoreCase, 250)]
    private static partial Regex Table();

    [GeneratedRegex(@"[\[*#^@†‡$%+&!~=]", RegexOptions.None, 250)]
    private static partial Regex PossibleMarker();

    [GeneratedRegex(@"^(?:\[\d{1,2}\]|[*†‡@#^]{1,4})$", RegexOptions.None, 250)]
    private static partial Regex Conventional();
}
