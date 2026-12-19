using System;
using static Relisten.Normalization.SectionNotation;

namespace Relisten.Normalization.Recordings;

internal static class AudioSections
{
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
}
