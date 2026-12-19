using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

internal static class EvidenceText
{
    internal static bool StartsWithWords(string text, string value)
    {
        var key = TitleNormalizer.Normalize(value);
        return key.Length > 0
            && (TitleNormalizer.Normalize(text) + " ").StartsWith(
                key + " ",
                StringComparison.Ordinal
            );
    }

    internal static bool ContainsWords(string text, string value)
    {
        var key = TitleNormalizer.Normalize(value);
        return key.Length > 0
            && (" " + TitleNormalizer.Normalize(text) + " ").Contains(
                " " + key + " ",
                StringComparison.Ordinal
            );
    }
}
