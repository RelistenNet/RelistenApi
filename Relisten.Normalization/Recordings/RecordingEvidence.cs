using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Relisten.Normalization.Recordings;

/// Publication uses the same hardware, patch and microphone-position rules
/// as extraction, including when replaying an earlier stored result.
public static partial class RecordingEvidence
{
    public static bool UsablePlace(string value) =>
        !NotPlace().IsMatch(value) && !CaptureHardware.HasNamedDevice(value);

    [GeneratedRegex(
        @"https?://|www\.|[>→]|\b(?:flac|wav|DAT|lineage|microphones?|soundboard|SBD|AUD|transfer|mastering|taped by)\b|\b\d{1,4}[-./]\d{1,2}[-./]\d{1,4}\b|^\s*\d{8}\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex NotPlace();

    public static (string? Type, bool? Board) Audio(RecordingDetails recording)
    {
        if (!recording.Evidence.TryGetValue("kind", out var kind))
        {
            return (null, null);
        }

        var matrix =
            recording.Kind == "Matrix"
            || recording.Kind == "AUD" && RecordingSignal.NamesMix(kind.Quote);
        if (!matrix)
        {
            return recording.Kind switch
            {
                "SBD" or "FM" => (recording.Kind, true),
                "AUD" => ("AUD", false),
                _ => (null, null),
            };
        }

        var feeds = recording
            .Evidence.Where(pair => pair.Key is "kind" or "source" or "mix")
            .Select(pair => RecordingSignal.BoardInMix(pair.Value.Quote))
            .ToArray();
        return (
            "Matrix",
            feeds.Contains(true) ? true
            : feeds.Contains(false) ? false
            : null
        );
    }
}
