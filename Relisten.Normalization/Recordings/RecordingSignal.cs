using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Relisten.Normalization.Recordings;

/// The recording type describes the original feed. A repair, a transfer deck
/// and the spot where a taper stood are not additional feeds.
internal static partial class RecordingSignal
{
    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    public static string? Kind(string text)
    {
        var primary = Primary(text);
        var first = SectionSource().Match(primary);
        if (
            !first.Success
            || (first.Index == 0 ? !first.NextMatch().Success : primary[first.Index] != '(')
        )
        {
            return Feed(primary);
        }

        var kinds = SectionFeeds(primary, first).Distinct().ToArray();
        return kinds is [var same] ? same : null;
    }

    private static string? Feed(string source)
    {
        if (
            source.Length == 0
            || Uncertain().IsMatch(source)
            || NonRecording().IsMatch(source)
            || NegatedMix().IsMatch(source)
        )
        {
            return null;
        }

        var signal = BoardLocation().Replace(source, " ");
        var board = HasBoardFeed(signal);
        var audience = HasMicFeed(signal);
        var matrix = Blend().IsMatch(signal);

        if (
            Radio().IsMatch(signal)
            && !PreBroadcast().IsMatch(signal)
            && !matrix
            && !(audience && board)
        )
        {
            return !board || Broadcast().IsMatch(signal) ? "FM" : null;
        }

        if (board && (audience || RoomInput().IsMatch(signal)))
        {
            return matrix || CombinesInputs(signal) ? "Matrix" : null;
        }

        // A multi-mic audience mix is still AUD. Keep the taper's description
        // independently so the channel layout isn't lost.
        if (
            audience
            || !board
                && (
                    AudiencePosition().IsMatch(signal)
                    || BoardLocation().IsMatch(source) && CaptureHardware.HasEquipment(signal)
                )
        )
        {
            return "AUD";
        }

        if (matrix)
        {
            return "Matrix";
        }

        return board ? "SBD" : null;
    }

    // "Source 1" and "Source 2" describe concurrent inputs on a typical
    // multichannel tape. Require a mix reference as well. Two separate
    // masters, sets or a patch list are not evidence of a blend.
    public static DetailClaim? MixedInputs(
        string identifier,
        IEnumerable<RecordingLine> captureLines,
        IReadOnlyList<RecordingLine> lines
    )
    {
        foreach (var doc in captureLines.GroupBy(l => l.Evidence.Source))
        {
            var sources = doc.Where(l =>
                    SourceLabel().IsMatch(l.Text) || ChannelAssignments().IsMatch(l.Text)
                )
                .ToArray();
            if (
                sources.Length < 2
                || sources[^1].Id - sources[0].Id > 10
                || sources.Any(s => IsRepair(s.Text))
                || !sources
                    .Select(s => Kind(s.Text))
                    .OfType<string>()
                    .ToHashSet()
                    .SetEquals(["SBD", "AUD"])
            )
            {
                continue;
            }

            // The transfer path can name the mix operation even though
            // its hardware cannot identify the microphones or board.
            var context = lines.Where(l =>
                l.Evidence.Source == doc.Key && !OtherVersion().IsMatch(l.Text)
            );
            if (context.Any(l => NegatedMix().IsMatch(l.Text)))
            {
                continue;
            }
            var mix = context.FirstOrDefault(l => IsMixStep(l.Text));
            var parallel = sources.All(l =>
                !SourceLabel().IsMatch(l.Text) && ChannelAssignments().IsMatch(l.Text)
            );
            if (!parallel && mix == null && !Blend().IsMatch(identifier.Replace('_', ' ')))
            {
                continue;
            }

            var proof = sources[0].Evidence with
            {
                Quote = string.Join(
                    "\n",
                    sources
                        .Append(mix)
                        .OfType<RecordingLine>()
                        .Distinct()
                        .Select(s => s.Evidence.Quote)
                ),
            };
            return new("kind", "Matrix", proof);
        }
        return null;
    }

    public static string Primary(string text)
    {
        var end = EndOfRecording().Match(text);
        var repair = Repair().Match(text);
        var length = Math.Min(
            end.Success ? end.Index : text.Length,
            repair.Success ? repair.Index : text.Length
        );
        return text[..length].TrimEnd();
    }

    public static bool IsRepair(string text) => Repair().IsMatch(text);

    public static bool IsMixStep(string text) =>
        MixedTogether().IsMatch(text)
        && !IsRepair(text)
        && !NegatedMix().IsMatch(text)
        && !OtherVersion().IsMatch(text);

    // A station address in the notes can identify the venue. A source tag
    // already states what was recorded, but a free-text citation needs context.
    public static bool SupportsCitation(string text, string kind)
    {
        if (ScopedFeed().IsMatch(text) || OtherVersion().IsMatch(text) || Kind(text) != kind)
        {
            return false;
        }

        return kind != "FM"
            || Broadcast().IsMatch(text)
            || text.Contains('>')
            || text.Trim().Equals("FM", StringComparison.OrdinalIgnoreCase);
    }

    // A patch replaces a specific interval. A live patch into a board
    // or another taper's recorder is a feed, not a repair.
    public static bool IsLocatedRepair(string text) => PatchInput().IsMatch(text);

    public static string? RepairKind(string text)
    {
        var match = PatchInput().Match(text);
        if (match.Groups["aud"].Success)
        {
            return "AUD";
        }

        return match.Groups["sbd"].Success ? "SBD" : null;
    }

    public static bool IsMix(string text) =>
        (
            Blend().IsMatch(text)
            || Channels().IsMatch(text)
            || CombinesInputs(text) && Kind(text) == "Matrix"
        ) && !MixCredit().IsMatch(text);

    // Without a source heading or signal path, only accept the concise
    // "SBD + mic model" notation or a mix ratio naming both inputs.
    public static bool NamesBothFeeds(string text) =>
        text.Length <= 160
        && (text.Contains('+') || text.Contains('%'))
        && HasBoardFeed(text)
        && HasMicFeed(text)
        && !MixCredit().IsMatch(text)
        && Kind(text) == "Matrix";

    // A technical identifier is a fallback. A literal "matrix" in a
    // concert title could be the venue, and "aud" in a word is not a tag.
    public static DetailClaim? Identifier(string id)
    {
        var labels = IdentifierLabel().Matches(id).Select(m => m.Value).ToArray();
        if (labels.Length == 0)
        {
            return null;
        }

        var kind = Kind(string.Join(" ", labels));
        return kind == null ? null : new("kind", kind, new("metadata.identifier", 0, id));
    }

    public static string? Resolve(
        RecordingMaterial material,
        List<DetailClaim> claims,
        Dictionary<string, Evidence> evidence,
        List<Conflict> review
    )
    {
        var readings = claims.Where(c => c.Field == "kind").Distinct().ToList();
        // A populated source tag is available to all three methods. Keep
        // it separate from both readers' interpretations of the notes.
        var tag = material.Input.Source;
        if (tag != null && material.SourceKind is { } type)
        {
            readings.Insert(0, new("kind", type, new("metadata.source", 0, tag)));
        }

        // A transfer can list every tape used, even if the second tape
        // supplies only a missing interval. In that case require a mixing
        // step before letting lineage override the primary recording.
        if (
            claims.Any(c => c.Field == "patch" && IsLocatedRepair(c.Evidence.Quote))
            && readings.Any(c =>
                c.Value is "SBD" or "AUD" && c.Evidence.Source != "metadata.identifier"
            )
        )
        {
            readings.RemoveAll(ListsRepairInputs);
        }

        // A broadcast can be mentioned in the set list even if this copy
        // comes from the pre-broadcast master or an internet stream.
        if (
            tag != null
                && (
                    PreBroadcast().IsMatch(tag)
                    || NonRecording().IsMatch(tag)
                    || Uncertain().IsMatch(tag)
                )
            || readings.Any(c => c.Value == "FM")
                && material.Lines.Any(l => PreBroadcast().IsMatch(l.Text))
        )
        {
            readings.RemoveAll(c => c.Value == "FM");
        }

        if (ConflictingSections(material) is { } conflict)
        {
            review.Add(conflict);
            return null;
        }

        if (readings.Count == 0)
        {
            return null;
        }

        var preferred =
            readings.FirstOrDefault(c => c.Evidence.Source != "metadata.identifier") ?? readings[0];
        // A matrix can have separate lines for its constituent feeds. A
        // generic "matrix" label alone does not turn a mic mix into a board
        // recording. Resolve conflicts before returning a listener-facing type.
        var blend = readings.FirstOrDefault(HasBoardMix);
        if (blend != null)
        {
            preferred = blend;
        }
        else if (
            preferred.Value == "Matrix"
            && readings.FirstOrDefault(c => c.Value == "AUD" && Blend().IsMatch(c.Evidence.Quote))
                is { } micMix
        )
        {
            preferred = micMix;
        }

        var disputed = false;
        foreach (var other in readings.Where(c => c.Value != preferred.Value))
        {
            if (
                preferred.Value == "Matrix" && other.Value is "SBD" or "AUD"
                || other.Evidence.Source == "metadata.identifier"
                || other.Value == "Matrix" && preferred.Value == "AUD" && !HasBoardMix(other)
            )
            {
                continue;
            }

            review.Add(
                new(
                    "kind",
                    null,
                    preferred.Value,
                    other.Value,
                    "The sources describe different recording types.",
                    other.Evidence
                )
                {
                    CurrentEvidence = preferred.Evidence,
                }
            );
            disputed = true;
        }

        if (disputed)
        {
            return null;
        }

        evidence.Add("kind", preferred.Evidence);
        return preferred.Value;
    }

    private static bool HasBoardMix(DetailClaim claim) =>
        claim.Value == "Matrix" && HasBoardFeed(BoardLocation().Replace(claim.Evidence.Quote, " "));

    private static bool ListsRepairInputs(DetailClaim claim)
    {
        var text = claim.Evidence.Quote;
        return claim.Value == "Matrix"
            && (
                claim.Evidence.Source == "metadata.lineage"
                || text.TrimStart().StartsWith("lineage", StringComparison.OrdinalIgnoreCase)
            )
            && !MixedTogether().IsMatch(text)
            && !MixRatio().IsMatch(text);
    }

    internal static bool GenericMix(string text) => Blend().Match(text).Length == text.Length;

    internal static bool NamesMix(string text) => Blend().IsMatch(Primary(text));

    internal static bool? BoardInMix(string text)
    {
        var feed = BoardLocation().Replace(Primary(text), " ");
        if (Uncertain().IsMatch(feed) || OtherVersion().IsMatch(feed) || NegatedMix().IsMatch(feed))
        {
            return null;
        }
        if (HasBoardFeed(feed) || IsBroadcastMix(text))
        {
            return true;
        }
        // One named microphone tells us nothing about the other input.
        // Clear a board flag only for an audience mix or two identified mic feeds.
        if (AudienceMix().IsMatch(feed))
        {
            return false;
        }

        return CombinedInputs().Split(feed).Count(HasMicFeed) >= 2 ? false : null;
    }

    [GeneratedRegex(
        @"\b(?:(?:d?aud|audience|mid[- ]side|\d+[ -]?mics?(?: surround)?)\s+(?:matrix|mtx)|(?:matrix|mtx) (?:of )?(?:d?aud|audience))\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex AudienceMix();

    private static bool HasBoardFeed(string signal) =>
        Board().IsMatch(signal) || CaptureHardware.HasConsole(signal);

    private static bool HasMicFeed(string signal) =>
        Audience().IsMatch(signal) || CaptureHardware.HasMicrophones(signal);

    // A slash often separates channels, but it also appears in "24/96",
    // "L/R" and "X/Y". Only treat it as joining distinct inputs when
    // there is a feed on each side.
    private static bool CombinesInputs(string signal)
    {
        if (
            CombinedInputs().IsMatch(signal)
            || ChannelAssignments().Matches(signal).Count >= 2
            || MixRatio().Matches(signal).Count >= 2
        )
        {
            return true;
        }

        // A board cannot feed a microphone. Some tapers write their two
        // inputs in sequence before the recorder ("SBD > AKG > Zoom").
        // The reverse ordering can be a microphone routed through a desk.
        var first = signal.IndexOf('>');
        if (first > 0 && HasBoardFeed(signal[..first]))
        {
            var next = signal.IndexOf('>', first + 1);
            var input = next < 0 ? signal[(first + 1)..] : signal[(first + 1)..next];
            if (
                CaptureHardware.HasMicrophones(input)
                && (next < 0 || CaptureHardware.HasEquipment(signal[(next + 1)..]))
            )
            {
                return true;
            }
        }

        foreach (Match separator in InputSeparator().Matches(signal))
        {
            var left = signal[..separator.Index];
            var right = signal[(separator.Index + separator.Length)..];
            if (HasBoardFeed(left) && HasMicFeed(right) || HasMicFeed(left) && HasBoardFeed(right))
            {
                return true;
            }
        }

        return false;
    }

    // Split at the headings, not the punctuation. A slash may separate
    // shows ("Early: AUD / Late: SBD") or inputs ("AUD / SBD").
    private static IEnumerable<string?> SectionFeeds(string text, Match heading)
    {
        // A parenthetical exception also scopes the preceding feed.
        // "AUD (second set is SBD)" does not describe a blended source.
        if (heading.Index > 0)
        {
            yield return Feed(text[..heading.Index]);
        }

        while (heading.Success)
        {
            var next = heading.NextMatch();
            var end = next.Success ? next.Index : text.Length;
            yield return Feed(text[heading.Index..end]);
            heading = next;
        }
    }

    private static Conflict? ConflictingSections(RecordingMaterial material)
    {
        DetailClaim? first = null;
        var tag = material.Input.Source ?? "";
        foreach (
            var line in material
                .Lines.Select(l => l.Evidence)
                .Prepend(new Evidence("metadata.source", 0, tag))
        )
        {
            if (!SectionSource().IsMatch(line.Quote))
            {
                continue;
            }
            var source = Primary(line.Quote);
            var heading = SectionSource().Match(source);
            // A list of sets within one input is not a second source.
            // Only the primary source can declare an inline exception.
            if (
                !heading.Success
                || heading.Index != 0
                    && (source[heading.Index] != '(' || line.Source != "metadata.source")
            )
            {
                continue;
            }

            foreach (var type in SectionFeeds(source, heading).OfType<string>())
            {
                first ??= new("kind", type, line);
                if (first.Value != type)
                {
                    return new(
                        "kind",
                        null,
                        first.Value,
                        type,
                        "The notes give different feeds for different sets or versions.",
                        line
                    )
                    {
                        CurrentEvidence = first.Evidence,
                    };
                }
            }
        }
        return null;
    }

    [GeneratedRegex(
        @"(?<![a-z0-9])(?:d?sbd|soundboard|d?aud|audience|(?:ultra)?matrix|mtx|fm)(?![a-z0-9])",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex IdentifierLabel();

    private const string BoardName = @"(?:d?sbd|sdbd?|snd?bd|sndbrd|sound\s*board)";

    // A bare "SB" can also be part of a sound card or battery box model.
    // Only accept the short form as an input in a signal path.
    [GeneratedRegex(
        @"\b(?:"
            + BoardName
            + @"|(?<!sp[ -])sb(?=\s*(?:$|[/>+&]|matrix\b))|stereo foh|(?:stereo )?(?:board|foh) (?:feed|mix|out|channels?|L/R)"
            + @"|line feed|house (?:board|snb)|(?:recorded|multitrack|feed) from (?:the )?board"
            + @"|pa head|(?:pa|monitor) out(?:put)?|(?<=\+\s*)\d+sbd"
            + @"|stage split of (?:all )?(?:instruments|vocals)|all channels(?=\s*\+\s*\d*\s*ambient mics))\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Board();

    [GeneratedRegex(
        @"(?:@|\b(?:
            at|by|near|behind|above|below|beside|inside|outside|next\ to|resting\ on|
            (?:front|rear|side|back|left|right|corner)\ of|under|left|right|
            (?:left|right|front|back|rear)[ -]?side(?:\s+of)?|
            (?:feet|ft|meters?)\ from|adjacent\ to|atop|between(?:\s+\w+){1,5}\s+and|
            (?:dina?|ortf|dfc|xy|nos)\s*[,/](?=\s*(?:sbd|sb|soundboard)\s*[\])])|
            (?:mic\s*stand|clamped|mounted)[,\s]+(?:sl|sr|stage\s+(?:left|right))
        ))\s*(?:the\s+)?(?:"
            + BoardName
            + @"|board|sb|foh\s+(?:desk|console))\b
        |\bfoh\s+mix\s+(?:position|location)\b
        |\bbetween\s+(?:the\s+)?"
            + BoardName
            + @"(?:\s+platform)?\s+and\s+(?:the\s+)?stage\b
        |\b(?:"
            + BoardName
            + @"|sb)\s+(?:cage|area|section|rail|position|location|booth|clamp(?:ed)?|(?:left|right|rear|front)\s+corner)\b",
        IgnoreCase | RegexOptions.IgnorePatternWhitespace,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex BoardLocation();

    [GeneratedRegex(
        @"\b(?:d?aud|audience|internals?|(?:cell ?)?phone recording|(?:X/Y|XY) pair)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Audience();

    [GeneratedRegex(
        @"(?:[+&]|\bplus\b)\s*(?:stereo )?room\b|\broom\s*(?:\+|&|plus\b)|\bon[ -]?stage mix\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex RoomInput();

    [GeneratedRegex(
        @"\b(?:fob|ots|dfc|tapers?['’]?\s+section|on[- ]?stage|stage[- ]?lip|front of stage|from (?:front|back) (?:left|right)|(?:facing|aimed at) (?:the )?(?:monitors?|stacks?|stage))\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex AudiencePosition();

    [GeneratedRegex(@"\b(?:ultra[- ]?)?(?:matrix|mtx)\b", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex Blend();

    [GeneratedRegex(
        @"^(?:source\s*#?(?:\d+|one|two|three|four)|(?:aud(?:ience)?|"
            + BoardName
            + @")\.?\s+source)\s*[:=-]",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SourceLabel();

    // A taper may link to another mix of the same show. Its feed
    // describes the linked recording, even when the notes are shared.
    [GeneratedRegex(
        @"\b(?:also available|separate (?:recording|version)|(?:recording|version|matrix) (?:is )?here|(?:version|recording) can be found)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    internal static partial Regex OtherVersion();

    [GeneratedRegex(
        @"(?:^|\s)(?:ch(?:annels?)?\.?\s*)?\d{1,2}(?:\s*[-&/]\s*\d{1,2})?\s*:\s+(?=[A-Za-z])",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex ChannelAssignments();

    [GeneratedRegex(
        @"(?:^(?:source(?: info)?\s*:\s*)?|[;/|,\n(+&])\s*(?:(?:early|late)(?:\s+(?:set|show))?|(?:[1-4](?:st|nd|rd|th)|first|second|third) set|set [#]?(?:[1-4]|i{1,3}|iv))\s*(?:[-:(\[]|is\s+)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SectionSource();

    // A feed for part of the show or one entry in a list of circulating
    // recordings cannot describe the entire tape.
    [GeneratedRegex(
        @"\b(?:tracks?\s*#?\d+\s*[-–:]+|(?:except|excluding)\s+(?:tr(?:ack|k)?s?\.?|#)\s*\d+)|^\s*(?:(?:[1-4](?:st|nd|rd|th)|first|second|third) set\b|set #?[1-4]\b|\d+\)\s+(?:post[- ]recording|source))",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex ScopedFeed();

    [GeneratedRegex(
        @"\b(?:played through|digital radio|website|streamed from|(?:web|media|internet) (?:stream|signal)|podcast|downloaded from)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex NonRecording();

    [GeneratedRegex(@"\bpre[ -]?fm\b", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex PreBroadcast();

    // A "board mix" only describes that input. Look for combining the
    // sources or a mixing step in a processing chain ("mix, resample").
    [GeneratedRegex(
        @"\b(?:matrix|mtx|mixdown|mix of|mixing process|source\s*\d+\s*\+\s*source\s*\d+|(?:mixing|mixed|blended|combined) (?:in|together|with|to|down|the (?:two|sources)))\b|(?:^|[(,>])\s*mix(?:ing|ed)?\s*[,)>]",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex MixedTogether();

    [GeneratedRegex(
        @"\b(?:no|not|never|without|wasn't|weren't|didn't)\s+(?:a\s+)?(?:mix(?:ed|ing|down)?|combin(?:e|ed)|blend(?:ed)?|matrix|mtx)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex NegatedMix();

    [GeneratedRegex(
        @"\+|\s&\s|,\s*"
            + BoardName
            + @"\b|\b(?:plus|and|blended|mixed|mix of|w/.*\bmix|source\s*#?(?:2|two))\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex CombinedInputs();

    [GeneratedRegex(@"\b\d{1,2}\s*%", RegexOptions.None, RecordingText.MatchTimeoutMs)]
    private static partial Regex MixRatio();

    [GeneratedRegex(
        @"(?<!\b[LX])(?:(?<!\d)/|/(?!\d))|\s+\|\s+|;(?=\S)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex InputSeparator();

    [GeneratedRegex(
        @"\b(?:\d+[ -]?(?:ch(?:annel)?s?|mics?)|stereo mix|mono mix|surround|[25]\.1)\b|\d+\s*%",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Channels();

    [GeneratedRegex(
        @"\b(?:by|engineer|mastered|transferred|edited|software|fades?|align|compression|normalize)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex MixCredit();

    [GeneratedRegex(@"(?<!am/)\bfm\b(?!/am)", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex Radio();

    [GeneratedRegex(
        @"\b(?:broadcast|b['’]?cast|recorded (?:from|off)|fm signal|(?:source|signal)\s*[:=-])",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Broadcast();

    [GeneratedRegex(
        @"\b(?:sbd|matrix|aud(?:ience)?|soundboard|fm|rig)\s*\?|\b(?:no|without|not)\s+(?:d?sbd|sound\s*board|aud(?:ience)?|fm)\b|\b(?:unknown source|uncertain|unconfirmed|not an?|possibl[ye]|probably|usually|almost definitely|suspect|different mix|another recording|supplies|fix)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Uncertain();

    [GeneratedRegex(
        @"\b(?:transfer(?:red)?(?: info)?|playback|mastering|conversion|lineage)\s*[:>-]|\b(?:filler|alternate source)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex EndOfRecording();

    [GeneratedRegex(
        @"\b(?:(?:with|plus|and|using)\s+)?(?:(?:d?aud(?:ience)?|d?sbd|sound\s*board)\s+)?(?<!card )patch(?:ed|es)?\b(?!\s*(?:[-=]?>|→|out|bay|panel|cable|cord|from the board))",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Repair();

    [GeneratedRegex(
        @"\b(?:(?:(?<aud>d?aud(?:ience)?)|(?<sbd>d?sbd|sound\s*board))\s+patch(?:es)?|patch (?:source|tape))\b"
            + @"(?=.{0,55}(?:\d+:\d+|\b(?:missing|gap|dropout|cut|tape flip|seconds?|minutes?)\b|\bd\d+t\d+))",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex PatchInput();
}
