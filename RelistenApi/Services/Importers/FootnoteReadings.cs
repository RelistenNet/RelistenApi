using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization;

namespace Relisten.Import;

// Reconcile only definitions that independently refer to this song and
// symbol. Never turn two different accounts into one invented performance.
internal sealed partial class FootnoteReadings
{
    private readonly Dictionary<string, string> sources = new(StringComparer.OrdinalIgnoreCase);
    private string? specific;
    private string? lastExplicit;
    public bool Empty => sources.Count == 0;
    public bool HasExplicit => lastExplicit != null;

    public void Add(string source, FootnoteLegend.Reading reading)
    {
        if (reading.IsFallback && HasExplicit)
        {
            return;
        }
        if (!reading.IsFallback)
        {
            if (!HasExplicit)
            {
                sources.Clear();
                specific = null;
            }
            lastExplicit = reading.Text;
        }
        sources.TryAdd(reading.Text, source);
        specific ??= reading.Text;
    }

    public void AddMetadata(FootnoteLegend.Reading credit)
    {
        sources.TryAdd(credit.Text, "Recording metadata");
    }

    public string? Choose(bool multipleMarkers)
    {
        if (sources.Count < 2)
        {
            return lastExplicit ?? sources.Keys.FirstOrDefault();
        }

        // Preserve the established preference for the last explicit spelling.
        var texts = sources.Keys.ToArray();
        if (HasExplicit && texts.All(text => SameCredit(texts[0], text)))
        {
            return lastExplicit;
        }

        var longest = texts.MaxBy(text => text.Length)!;
        if (texts.All(text => Continues(text, longest)))
        {
            return longest;
        }

        // A single printed note sometimes includes the rest of the legend,
        // a transfer history or track numbers from a different file order.
        if (texts.Any(text => MixedNotes().IsMatch(text)))
        {
            return null;
        }

        if (ReviewedCredits.Preferred(texts) is { } preferred)
        {
            return preferred;
        }

        var full = Key(longest);
        if (texts.All(text => Included(Key(text), full)))
        {
            // Prefer a role specific to this marker when the original sheet
            // assigns a second role separately, e.g. guitar* and vocals+.
            if (multipleMarkers && specific?.Contains(" - ", StringComparison.Ordinal) == true)
            {
                return specific;
            }
            return texts.FirstOrDefault(text => text.Contains(" · ", StringComparison.Ordinal))
                ?? longest;
        }

        var distinct = sources.DistinctBy(pair => Key(pair.Key));
        return string.Join("\n", distinct.Select(pair => $"{pair.Value} — {pair.Key}"));
    }

    private static bool Continues(string text, string longest)
    {
        if (text == longest)
        {
            return true;
        }
        if (text.EndsWith('>'))
        {
            return longest.StartsWith(text, StringComparison.OrdinalIgnoreCase);
        }
        return FootnoteLegend.CompleteVerb().IsMatch(text)
            && longest.StartsWith(text + " ", StringComparison.OrdinalIgnoreCase);
    }

    // A bare guest name can acquire an instrument. A prefix on its own
    // proves nothing ("first time played" vs "first time played since...").
    private static bool Included(string part, string full)
    {
        if (part == full)
        {
            return true;
        }
        return part.Length >= 6
            && full.StartsWith(part + " ", StringComparison.Ordinal)
            && FootnoteRoster.IsRole(full[(part.Length + 1)..]);
    }

    private static bool SameCredit(string left, string right)
    {
        static string Expand(string text) => WithPrefix().Replace(text, "with ").TrimEnd('.');
        return string.Equals(Expand(left), Expand(right), StringComparison.OrdinalIgnoreCase);
    }

    // Keep the player and instrument together when the order is reversed.
    private static string Key(string text)
    {
        var credit = GuestPrefix().Replace(text.TrimStart(' ', '-'), "");
        var parts = Players().Split(credit);
        return string.Join(
            " | ",
            parts
                .Select(p => TitleNormalizer.Normalize(RoleSeparator().Replace(p, " "), false))
                .Order(StringComparer.Ordinal)
        );
    }

    [GeneratedRegex(@"^w/\s*", RegexOptions.IgnoreCase, 250)]
    private static partial Regex WithPrefix();

    [GeneratedRegex(@"^(?:w/\s*|with |w )", RegexOptions.IgnoreCase, 250)]
    private static partial Regex GuestPrefix();

    [GeneratedRegex(@" · | and (?=[^-]+ - )", RegexOptions.IgnoreCase, 250)]
    private static partial Regex Players();

    [GeneratedRegex(@" on ", RegexOptions.IgnoreCase, 250)]
    private static partial Regex RoleSeparator();

    [GeneratedRegex(
        @";\s*[*#%+$-]|\bunknown taper\b|#\d+ not recorded\b",
        RegexOptions.IgnoreCase,
        250
    )]
    private static partial Regex MixedNotes();
}
