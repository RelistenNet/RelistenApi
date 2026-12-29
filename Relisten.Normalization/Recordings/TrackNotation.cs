using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Relisten.Normalization.Recordings;

/// Printed references and transitions share punctuation. Read whole arrows
/// first so neither the = in => nor the ~ in ~> can become a footnote.
public static partial class TrackNotation
{
    internal const string Arrow = @"(?:=>+|~?>+|-+>|→|»)";
    private const string Token = @"(?:\[\d{1,2}\]|\*+|#+|@+|\^+|†+|‡+|\$+|%+|\++|&+|!+|~+|=+)";
    private const int Timeout = RecordingText.MatchTimeoutMs;

    [GeneratedRegex(Arrow, RegexOptions.None, Timeout)]
    private static partial Regex Transition();

    [GeneratedRegex(Token, RegexOptions.None, Timeout)]
    private static partial Regex Marker();

    [GeneratedRegex(
        Token + @"(?:[ \t,/]*" + Token + @")*[ \t,:]*\z",
        RegexOptions.NonBacktracking,
        Timeout
    )]
    private static partial Regex Suffix();

    // A reference printed after an arrow still belongs to the previous song.
    // Tapers also print escapes or cuts at the edges ("-> \#&@", "> //&").
    internal static bool IsReferenceOnly(string segment) =>
        Suffix().Match(segment.Trim(' ', '\t', '\\', '/', '-')) is { Success: true, Index: 0 };

    [GeneratedRegex(@"\b[A-G]#\z|\d%\z|\p{L}!\z", RegexOptions.IgnoreCase, Timeout)]
    private static partial Regex LiteralSuffix();

    public readonly record struct Reference(string Marker, int Start);

    public sealed record Part(string Name, int End, IReadOnlyList<Reference> References);

    public static string PrintedLabel(string line)
    {
        var label = line.Trim();
        label = label[SheetNotation.Numbered().Match(label).Length..].TrimStart();
        label = label[SheetNotation.TimeBefore().Match(label).Length..];
        var time = SheetNotation.Duration().Match(label);
        return time.Success ? label[..time.Index].TrimEnd() : label;
    }

    public static IReadOnlyList<Part> Parts(string title)
    {
        var parts = new List<Part>();
        var start = 0;
        foreach (Match arrow in Transition().Matches(title))
        {
            ReadPart(title[start..arrow.Index], start, parts);
            start = arrow.Index + arrow.Length;
        }
        ReadPart(title[start..], start, parts);
        return parts;
    }

    // Record UTF-16 offsets before folding case or normalizing combining accents.
    private static void ReadPart(string segment, int offset, List<Part> parts)
    {
        var referenceOnly = parts.Count > 0 && IsReferenceOnly(segment);
        var suffix = Suffix().Match(segment);
        var end =
            referenceOnly ? 0
            : suffix.Success ? suffix.Index
            : segment.Length;
        // The ! in Slipknot!, a musical sharp and a percentage stay in
        // the name, even when followed by a genuine reference.
        if (end > 0 && end < segment.Length && LiteralSuffix().IsMatch(segment[..(end + 1)]))
        {
            end++;
        }
        var name = segment[..end].TrimEnd();
        var references = new List<Reference>();
        var text = name.TrimStart();
        if (text.Length > 1 && text.StartsWith('+'))
        {
            references.Add(new("+", offset + name.Length - text.Length));
            text = text[1..].TrimStart();
        }
        if (referenceOnly || suffix.Success)
        {
            foreach (Match marker in Marker().Matches(segment, end))
            {
                references.Add(new(marker.Value, offset + marker.Index));
            }
        }
        if (name.Length > 0)
        {
            parts.Add(new(text, offset + name.Length, references));
        }
        else if (parts.Count > 0 && references.Count > 0)
        {
            // A taper can print the reference after a segue, e.g. "Fee > [2]".
            var previous = parts[^1];
            parts[^1] = previous with { References = [.. previous.References, .. references] };
        }
    }
}
