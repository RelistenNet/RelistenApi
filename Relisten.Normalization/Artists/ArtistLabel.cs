using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Relisten.Normalization.Artists;

/// <summary>Derives a stable review key from Archive's free-text creator values.</summary>
public static class ArtistLabel
{
    public const string Missing = "(no performer)";

    public static string Normalize(IReadOnlyList<string> creators)
    {
        var normalized = string.Join(
            "; ",
            creators
                .Select(NormalizeCreator)
                .Where(name => name.Length > 0)
                .OrderDescending(StringComparer.Ordinal)
        );

        return normalized.Length == 0 ? Missing : normalized;
    }

    public static string NormalizeDisplay(string label) =>
        label == Missing ? Missing : Normalize(label.Split(';'));

    public static string Display(IReadOnlyList<string> creators) =>
        creators.Count == 0 ? Missing : RawCreator(creators);

    public static string RawCreator(IReadOnlyList<string> creators) => string.Join("; ", creators);

    private static string NormalizeCreator(string creator)
    {
        var folded = new StringBuilder(creator.Length);
        foreach (var character in creator.Normalize(NormalizationForm.FormKD).EnumerateRunes())
        {
            if (character.Value == '&')
            {
                folded.Append(" and ");
            }
            else if (Rune.IsLetterOrDigit(character))
            {
                folded.Append(Rune.ToLowerInvariant(character));
            }
            else if (Rune.IsWhiteSpace(character))
            {
                folded.Append(' ');
            }
        }

        var normalized = string.Join(
            ' ',
            folded.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)
        );
        return normalized.StartsWith("the ", StringComparison.Ordinal)
            ? normalized[4..]
            : normalized;
    }
}
