using System;
using System.Collections.Generic;
using System.Linq;
using Relisten.Normalization.Recordings;

namespace Relisten.Import;

// Under explicit source and lineage keys the same marker identifies
// two parts of one signal chain. A duplicate invalidates only that marker.
internal sealed class FootnoteSources
{
    private readonly Dictionary<string, Dictionary<string, string>> keys = new();

    public static string? Heading(string line) =>
        line.Equals("Source Key:", StringComparison.OrdinalIgnoreCase) ? "source"
        : line.Equals("Lineage Key:", StringComparison.OrdinalIgnoreCase) ? "lineage"
        : null;

    public void Add(string heading, string marker, string text)
    {
        if (!keys.TryGetValue(marker, out var values))
        {
            keys[marker] = values = new();
        }
        if (!values.TryAdd(heading, text))
        {
            values[heading] = "";
        }
    }

    public string? Explain(string marker)
    {
        if (
            !keys.TryGetValue(marker, out var values)
            || values.Values.Any(v =>
                v.Length > 512
                || !v.Any(char.IsLetter)
                || v.Contains("[removed]", StringComparison.Ordinal)
                || RecordingTextFilter.Filter(v) != v
            )
        )
        {
            return null;
        }
        return string.Join(" · ", values.Values);
    }
}
