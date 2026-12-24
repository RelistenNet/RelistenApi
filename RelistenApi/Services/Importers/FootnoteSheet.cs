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
    public IReadOnlyDictionary<string, (int First, int Last)> Ranges { get; }
    private readonly FootnoteLegend legend = new();
    private readonly Dictionary<(string Song, string Marker), HashSet<int>> lines = new();
    private readonly Dictionary<int, int> positions = new();

    public FootnoteSheet(
        string[] text,
        string? source = null,
        IEnumerable<PrintedSong>? printed = null
    )
    {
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

        var ranges = new Dictionary<string, (int First, int Last)>();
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
                    ranges[marker] = ranges.TryGetValue(marker, out var previous)
                        ? (previous.First, i + 1)
                        : (i + 1, i + 1);
                    var key = (TitleNormalizer.Normalize(part.Name, false), reference.Marker);
                    if (!lines.TryGetValue(key, out var citations))
                    {
                        lines[key] = citations = [];
                    }
                    citations.Add(i + 1);
                }
            }
        }

        Ranges = ranges;
        legend.Read(text, ranges, expanded: true);
    }

    public FootnoteLegend.Reading? Explain(string song, string marker, int line) =>
        legend.Explain(marker, song, line);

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
