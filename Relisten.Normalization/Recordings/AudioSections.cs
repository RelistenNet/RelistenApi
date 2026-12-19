using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

internal static partial class AudioSections
{
    [GeneratedRegex(
        @"^\W*enc(?:ore)?[ ._-]+(?:break|call)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex EncoreBreak();

    [GeneratedRegex(
        @"\p{L}.*(?:\|\s*encore\s*$|\(encore (?:applause|break) (?:is )?cut\)\s*$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex EncoreAfterSong();

    internal static string? FromTag(RecordingMaterial material, int index, string title)
    {
        var label = FileLabel(title);
        // E1: … > E2: … numbers two songs within one continuous encore.
        if (index > 0 && label?.StartsWith("Encore ", StringComparison.Ordinal) == true)
        {
            var previous = material.Tracks[index - 1];
            if (
                previous.File.Title.TrimEnd().EndsWith('>')
                && FileLabel(previous.NameFromFile ?? previous.File.Title)
                    ?.StartsWith("Encore", StringComparison.Ordinal) == true
            )
            {
                return null;
            }
        }
        return label;
    }

    internal static string? FileLabel(string title)
    {
        if (
            title
                .TrimStart(' ', '[', '(')
                .StartsWith("second encore", StringComparison.OrdinalIgnoreCase)
        )
        {
            return "Encore 2";
        }

        // A sheet may distinguish encores only on the applause rows.
        // Keep "Encore Break (two)" separate from the first break.
        if (
            EncoreBreak().Match(title) is { Success: true } markerBreak
            && SheetNotation.Ordinal(
                title[markerBreak.Length..].Trim(' ', '(', ')', '[', ']', ':', '.', '#')
            )
                is int encore
        )
        {
            return encore == 1 ? "Encore" : $"Encore {encore}";
        }

        var ordinal = OrdinalEncore().Match(title);
        if (ordinal.Success)
        {
            var number = ordinal.Groups["number"].Value;
            return number == "1" ? "Encore" : $"Encore {number}";
        }

        var match = FileMarker().Match(title);
        if (!match.Success || SheetNotation.SectionComment().IsMatch(title[match.Length..]))
        {
            return null;
        }

        var marker = match.Groups["marker"].Value;
        if (marker.EndsWith(')') || marker.EndsWith(']'))
        {
            return "Encore";
        }

        return marker.EndsWith("second set", StringComparison.OrdinalIgnoreCase)
            ? "Set 2"
            : SheetNotation.HeadingLabel(marker);
    }

    [GeneratedRegex(
        @"^[[( ]*(?<number>[1-4])(?:st|nd|rd|th)[. -]+encore\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex OrdinalEncore();

    [GeneratedRegex(
        @"^[\s*#\[(\-]*(?:\d{1,3}[.) -]+\s*)?(?<marker>(?:encore|enc|e)\s*\d?\s*(?:[:>\-]|\.(?!\p{L}\.))|\(?e[\])]|encore[1-4]?(?=\s+\p{L})|set\s*(?:[234]|ii|iii|iv|two|three|four)\b|(?:intro(?:duction)? to )?second set\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex FileMarker();
}
