using System.Text.RegularExpressions;

namespace Relisten.Normalization.Artists;

/// The intake evidence and names and reasons returned by the model are free text.
public static partial class ArtistLabelText
{
    public static string? RemoveEmail(string? value)
    {
        var cleaned = value == null ? null : EmailPattern().Replace(value, "");
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    internal static string? Clean(string? value)
    {
        if (RemoveEmail(value) is not { } cleaned)
        {
            return null;
        }
        return cleaned.Replace('\0', '\uFFFD').Trim();
    }

    [GeneratedRegex(
        @"[^\s<>""(),;:@]+@[^\s<>""(),;:@]+\.[^\s<>""(),;:@]+",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex EmailPattern();
}
