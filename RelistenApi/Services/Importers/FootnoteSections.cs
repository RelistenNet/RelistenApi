using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Relisten.Import;

// Sheets can repeat a symbol for a new set or list several guests under
// the same symbol. Decide which layout we have once per printed sheet.
internal sealed partial class FootnoteSections
{
    private readonly Dictionary<string, List<(int Line, string Text)>> definitions = new();
    private readonly Dictionary<string, List<(int Line, string Text)>> notes = new();
    private readonly Dictionary<(string Marker, int Line), string> resolved = new();

    public void Define(string marker, int line, string text) =>
        Append(definitions, marker, line, text);

    public string? Explain(string marker, int line) => resolved.GetValueOrDefault((marker, line));

    public void Index(string[] lines, Dictionary<string, List<int>> citations)
    {
        if (citations.Count == 0)
        {
            return;
        }

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length < 3 || !FootnoteLines.HasMarker(line))
            {
                continue;
            }
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.EndsWith(line[0]))
            {
                var last = line.LastIndexOf(' ');
                if (last > 1 && citations.ContainsKey(line[(last + 1)..]))
                {
                    AddTrailing(line[..last], line[(last + 1)..], i + 1);
                }
            }
            if (line.Contains(','))
            {
                AddPair(line, i + 1, citations);
            }
        }
        foreach (var (marker, linesWithMarker) in citations)
        {
            IndexMarker(marker, linesWithMarker, definitions.GetValueOrDefault(marker));
        }
    }

    // A taper can use ** twice and put both definitions at the end. Match
    // by order only when the entire legend repeats the song markers exactly
    // and another symbol separates the two uses.
    public void IndexOrderedLegend(
        Dictionary<string, List<int>> citations,
        IReadOnlyDictionary<int, int> positions
    )
    {
        if (
            positions.Count == 0
            || definitions.Count < 2
            || !definitions.Values.Any(group => group.Count == 2)
        )
        {
            return;
        }

        var songs = citations
            .SelectMany(pair => pair.Value.Select(line => (Marker: pair.Key, Line: line)))
            .Where(song => positions.ContainsKey(song.Line))
            .OrderBy(song => song.Line)
            .ToArray();
        var legend = definitions
            .SelectMany(pair => pair.Value.Select(note => (Marker: pair.Key, note.Line, note.Text)))
            .OrderBy(note => note.Line)
            .ToArray();
        if (
            songs.Length != legend.Length
            || !songs.Select(s => s.Marker).SequenceEqual(legend.Select(n => n.Marker))
            || songs[^1].Line >= legend[0].Line
            || songs.DistinctBy(s => s.Line).Count() != songs.Length
        )
        {
            return;
        }

        for (int i = 0; i < songs.Length; i++)
        {
            var marker = songs[i].Marker;
            var adjacent =
                i > 0 && songs[i - 1].Marker == marker
                || i + 1 < songs.Length && songs[i + 1].Marker == marker;
            if (!adjacent && definitions[marker].Count == 2)
            {
                resolved.TryAdd(songs[i], legend[i].Text);
            }
        }
    }

    private void AddTrailing(string body, string marker, int line)
    {
        if (body.StartsWith("- ", StringComparison.Ordinal))
        {
            var text = body[2..];
            if (text.Length <= 165 && FootnoteLegend.DescribesTrack(text))
            {
                Append(notes, marker, line, text);
            }
        }
        else if (body.StartsWith(marker + " ", StringComparison.Ordinal))
        {
            var text = body[(marker.Length + 1)..];
            if (WrappedNote().IsMatch(text))
            {
                Append(notes, marker, line, text);
            }
        }
    }

    private void AddPair(string line, int number, Dictionary<string, List<int>> citations)
    {
        var halves = Separator().Split(line);
        if (halves.Length != 2)
        {
            return;
        }
        var left = FootnoteLegend.Definition().Match(halves[0]);
        var right = FootnoteLegend.Definition().Match(halves[1]);
        if (
            !Valid(left)
            || !Valid(right)
            || left.Groups["marker"].Value == right.Groups["marker"].Value
        )
        {
            return;
        }
        foreach (var match in new[] { left, right })
        {
            Append(notes, match.Groups["marker"].Value, number, match.Groups["text"].Value);
        }

        bool Valid(Match match) =>
            match.Success
            && citations.TryGetValue(match.Groups["marker"].Value, out var references)
            && number > references[^1]
            && !AnotherSymbol().IsMatch(match.Groups["text"].Value)
            && FootnoteLegend.DescribesPerformance(match.Groups["text"].Value);
    }

    private static void Append(
        Dictionary<string, List<(int Line, string Text)>> index,
        string marker,
        int line,
        string text
    )
    {
        if (!index.TryGetValue(marker, out var list))
        {
            index[marker] = list = [];
        }
        list.Add((line, text));
    }

    private void IndexMarker(
        string marker,
        List<int> citations,
        List<(int Line, string Text)>? entries
    )
    {
        if (entries is not { Count: > 1 })
        {
            if (
                entries is [var single]
                && single.Line < citations[0]
                && BeforeSongs().IsMatch(single.Text)
            )
            {
                Assign(single.Text);
            }
            else if (notes.TryGetValue(marker, out var printed))
            {
                var last = printed[^1];
                var previous = printed.Count > 1 ? printed[^2].Line : 0;
                if (entries == null || entries[0].Line == last.Line)
                {
                    foreach (var line in citations)
                    {
                        if (line >= previous && line < last.Line)
                        {
                            resolved[(marker, line)] = last.Text;
                        }
                    }
                }
            }
            return;
        }

        if (
            entries[0].Line > citations[^1]
            && entries[^1].Line - entries[0].Line == entries.Count - 1
            && entries.All(e => GuestRole().IsMatch(e.Text))
        )
        {
            Assign(string.Join(" · ", entries.Select(e => e.Text)));
            return;
        }

        var relevant = entries.Where(e => !Unrelated().IsMatch(e.Text)).Take(2).ToArray();
        if (
            relevant is [var note]
            && note.Line > citations[^1]
            && FootnoteLegend.DescribesTrack(note.Text)
        )
        {
            Assign(note.Text);
            return;
        }

        IndexSets(marker, citations, entries);
        void Assign(string text)
        {
            foreach (var line in citations)
            {
                resolved[(marker, line)] = text;
            }
        }
    }

    // Each group needs a closing definition before another one can begin.
    // Keep repeated definitions in order, even if sets one and three agree.
    private void IndexSets(
        string marker,
        List<int> citations,
        List<(int Line, string Text)> entries
    )
    {
        if (entries.Count > citations.Count || entries[^1].Line <= citations[^1])
        {
            return;
        }

        var cursor = 0;
        foreach (var (end, text) in entries)
        {
            if (
                cursor >= citations.Count
                || citations[cursor] >= end
                || !FootnoteLegend.DescribesTrack(text)
            )
            {
                return;
            }
            while (cursor < citations.Count && citations[cursor] < end)
            {
                cursor++;
            }
        }

        cursor = 0;
        foreach (var line in citations)
        {
            while (entries[cursor].Line <= line)
            {
                cursor++;
            }
            resolved[(marker, line)] = entries[cursor].Text;
        }
    }

    [GeneratedRegex(@",\s+(?=[*#@^]+ )", RegexOptions.None, 250)]
    private static partial Regex Separator();

    [GeneratedRegex(@",\s*[^\w\s]", RegexOptions.None, 250)]
    private static partial Regex AnotherSymbol();

    [GeneratedRegex(@"^(?:with |w/\s*).{2,60}(?: on | - )\w", RegexOptions.IgnoreCase, 250)]
    private static partial Regex GuestRole();

    [GeneratedRegex(
        @"^(?:patch(?:es)? from|first |end from |some (?:left|right) channel|unknown source)",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex WrappedNote();

    [GeneratedRegex(
        @"\b(?:spliced in|on acoustic|first performance|first time played|seconds? patched|patched (?:from|with))\b",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex BeforeSongs();

    [GeneratedRegex(
        @"(?i:^(?:transfer from |patch source:|all tracks are seamless|\+?\d+db gain))|^[a-zA-Z]+[A-Z][a-z]+[A-Z][a-z]+$",
        RegexOptions.None,
        250
    )]
    private static partial Regex Unrelated();
}
