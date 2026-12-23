using System;
using System.Collections.Generic;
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

    // Preserve compact archive.org identifiers like dsbd16 while excluding
    // microphone locations and equipment names like the ART USBDual Pre.
    public static bool MentionsSoundboard(string? text) =>
        text?.Contains("sbd", StringComparison.OrdinalIgnoreCase) == true
        && RecordingSignal
            .BoardLocation()
            .Replace(text, " ")
            .Replace("USB", " ", StringComparison.OrdinalIgnoreCase)
            .Contains("sbd", StringComparison.OrdinalIgnoreCase);

    /// Re-read the original sheet only for old surround proposals that
    /// discarded the first feed's set citation.
    public static bool NeedsSetEvidence(
        RecordingDetails recording,
        IReadOnlyList<Conflict> review
    ) =>
        recording.Kind == null
        && review.Any(RecordingSignal.MissingSetCitation)
        && RecordingSignal.SurroundMix(recording, review);

    /// A null board decision preserves the provider's flag. Only pass a
    /// soundboard tag when the provider explicitly supplies one.
    public static (string? Type, bool? Board) Audio(
        RecordingDetails recording,
        IReadOnlyList<Conflict>? review = null,
        string? taperNotes = null,
        bool soundboardTag = false
    )
    {
        recording.Evidence.TryGetValue("kind", out var citation);
        var kind = citation == null ? null : recording.Kind;

        // Older proposals read “Rightside of the SBD > MK41VS” as two
        // inputs. Recheck the citation, including any genuine board channel.
        if (
            kind is "SBD" or "Matrix"
            && citation != null
            && recording.Mix == null
            && RecordingSignal.BoardLocation().IsMatch(citation.Quote)
            && RecordingSignal.Kind(citation.Quote) == "AUD"
            && RecordingSignal.BoardInMix(recording.Source ?? "") != true
        )
        {
            kind = "AUD";
        }

        if (
            kind == "Matrix"
            || kind == "AUD" && citation != null && RecordingSignal.NamesMix(citation.Quote)
        )
        {
            return Matrix(recording);
        }

        var type = RecordingSignal.PublishedKind(
            recording,
            kind,
            review ?? [],
            taperNotes,
            soundboardTag
        );
        return type switch
        {
            "SBD" or "FM" or "Matrix" => (type, true),
            "AUD" => ("AUD", false),
            _ => (null, null),
        };
    }

    private static (string Type, bool? Board) Matrix(RecordingDetails recording)
    {
        if (RecordingSignal.IsBroadcastMix(recording.Source ?? ""))
        {
            return ("Matrix", true);
        }

        var feeds = recording
            .Evidence.Where(pair => pair.Key is "kind" or "source" or "mix")
            .Select(pair => pair.Value.Quote)
            .Select(RecordingSignal.BoardInMix)
            .ToArray();
        return (
            "Matrix",
            feeds.Contains(true) ? true
            : feeds.Contains(false) ? false
            : null
        );
    }
}
