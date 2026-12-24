using System;
using System.Collections.Generic;
using System.Linq;
using Relisten.Normalization;
using Relisten.Normalization.Recordings;
using static Relisten.Normalization.Recordings.TrackNotation;

namespace Relisten.Import;

// Symbols are local to one printed sheet. Two tapers can use the same
// symbol for different guests, even in documents on a single recording.
internal sealed class FootnoteSheet
{
    public string Source { get; }
    public IReadOnlyDictionary<string, (int First, int Last)> Ranges { get; }
    private readonly string[] body;
    private readonly FootnoteSections sections = new();

    private readonly FootnoteLegend legend = new();
    private readonly Dictionary<(string Song, string Marker), HashSet<int>> lines = new();
    private readonly Dictionary<int, int> positions = new();

    public FootnoteSheet(string[] text, string source, IEnumerable<PrintedSong>? printed = null)
    {
        Source = source;
        body = text;
        foreach (var entry in printed ?? [])
        {
            var evidence = entry.Evidence;
            if (
                entry.Track is int position
                && evidence.Source == source
                && evidence.Line > 0
                && evidence.Line <= text.Length
                && text[evidence.Line - 1] == FootnoteLines.Clean(evidence.Quote)
            )
            {
                positions[evidence.Line] = position;
            }
        }

        var references = new Dictionary<string, List<int>>();
        for (int i = 0; i < text.Length; i++)
        {
            if (!FootnoteLines.HasMarker(text[i]))
            {
                continue;
            }

            foreach (var part in Parts(PrintedLabel(text[i])))
            {
                foreach (var reference in part.References)
                {
                    var marker = reference.Marker;
                    if (!references.TryGetValue(marker, out var marked))
                    {
                        references[marker] = marked = [];
                    }
                    if (marked.Count == 0 || marked[^1] != i + 1)
                    {
                        marked.Add(i + 1);
                    }
                    var key = (TitleNormalizer.Normalize(part.Name, false), reference.Marker);
                    if (!lines.TryGetValue(key, out var citations))
                    {
                        lines[key] = citations = [];
                    }
                    citations.Add(i + 1);
                }
            }
        }

        Ranges = references.ToDictionary(k => k.Key, k => (k.Value[0], k.Value[^1]));
        legend.Read(text, Ranges, expanded: true, sections.Define);
        sections.Index(text, references);
        sections.IndexOrderedLegend(references, positions);
    }

    // Infer a reading for a repeated song only if its marker singles out
    // one return. A linked file still wins over the unique-marker shortcut.
    public (FootnoteLegend.Reading? Reading, bool Inferred) Read(
        string song,
        string marker,
        int line,
        int position,
        bool uniqueSong,
        bool uniqueMarker
    )
    {
        var reading = legend.Explain(marker, song, line);
        bool unlinkedReturn = !uniqueSong && positions.GetValueOrDefault(line) != position;
        if (!unlinkedReturn && reading != null)
        {
            return (reading, false);
        }
        // A unique song or a linked line can locate a section even when
        // the final title has no symbol. Only an unlinked return needs one.
        if (unlinkedReturn && !uniqueMarker)
        {
            return default;
        }
        reading ??= FootnoteLegend.Scoped(song, sections.Explain(marker, line));
        return
            unlinkedReturn
            && reading is { } credit
            && !FootnoteLegend.DescribesPerformance(credit.Text)
            ? default
            : (reading, true);
    }

    // Some files put several definitions on one line. Check an independently
    // known marker and its exact text without guessing where to split the line.
    public bool Confirms(int citation, string marker, string explanation)
    {
        for (int i = citation; i < body.Length; i++)
        {
            var line = body[i];
            var start = line.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0 || start > 0 && line[start - 1] != ' ')
            {
                continue;
            }

            // A later set can redefine the symbol. Stop at the first legend
            // that defines it, even if a later legend would match.
            var entry = FootnoteLegend.Definition().Match(line);
            if (!entry.Success)
            {
                continue;
            }
            var definition = line.AsSpan(start + marker.Length).TrimStart();
            if (!definition.StartsWith(explanation, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            var rest = definition[explanation.Length..].TrimStart(", ");
            return rest.IsEmpty || FootnoteLines.HasMarker(rest[..1].ToString());
        }
        return false;
    }

    public int? Citation(string song, string marker, int position, bool unique)
    {
        if (!lines.TryGetValue((song, marker), out var citations))
        {
            return null;
        }

        // When a song repeats, the link must point to this occurrence.
        foreach (var line in citations)
        {
            if (positions.GetValueOrDefault(line) == position)
            {
                return line;
            }
        }

        var unambiguous =
            unique
            && song.Length >= 3
            && citations.Count == 1
            && !positions.ContainsKey(citations.Single());
        return unambiguous ? citations.Single() : null;
    }
}
