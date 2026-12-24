using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Relisten.Import;

// A review chooses between quotes the taper actually supplied. Never
// apply a correction to a lone quote, a new variant or a different name.
internal static class ReviewedCredits
{
    private static readonly Dictionary<string, string[]> Variants = Load();

    private static Dictionary<string, string[]> Load()
    {
        using var data = typeof(ReviewedCredits).Assembly.GetManifestResourceStream(
            "ReviewedCredits.json"
        )!;
        var entries = JsonSerializer.Deserialize<Dictionary<string, string[]>>(data)!;
        return new(entries, StringComparer.OrdinalIgnoreCase);
    }

    public static string? Preferred(string[] texts) =>
        texts.FirstOrDefault(text =>
            Variants.TryGetValue(text, out var others)
            && texts.All(t => t == text || others.Contains(t, StringComparer.OrdinalIgnoreCase))
        );
}
