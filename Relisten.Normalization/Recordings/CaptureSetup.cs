using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Relisten.Normalization.Recordings;

/// Read the setup where the sound was captured, before copying, mastering
/// and encoding. Keep the printed path and the original citation separate.
internal static partial class CaptureSetup
{
    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    public static IEnumerable<DetailClaim> Read(
        RecordingMaterial material,
        IReadOnlyList<RecordingLine> lines
    )
    {
        if (RecordingSignal.Identifier(material.Input.Identifier) is { } id)
        {
            yield return id;
        }

        var captureLines = lines
            .Where(l => l.Text.Length <= 1024 && !InOtherSource(material, l))
            .ToArray();
        if (RecordingSignal.MixedInputs(material.Input.Identifier, captureLines, lines) is { } mix)
        {
            yield return mix;
        }

        if (material.Input.Source is { Length: > 0 } source)
        {
            foreach (var fact in ReadLine(source, new("metadata.source", 0, source), true))
            {
                yield return fact;
            }
        }

        if (material.Input.Lineage is { Length: > 0 } lineage)
        {
            // A lineage sometimes starts at the microphones or explicitly
            // names the input mix. Playback gear after DAT is not the rig.
            var capture = BeforeTransfer(lineage);
            var kind = RecordingSignal.Kind(capture);
            var citation = new Evidence("metadata.lineage", 0, lineage);
            if (RecordingSignal.Kind(lineage) == "Matrix" && RecordingSignal.IsMix(lineage))
            {
                yield return new("kind", "Matrix", citation);
            }
            else if (kind != null && material.Input.Source == null)
            {
                foreach (var fact in ReadLine(capture, citation, true))
                {
                    yield return fact;
                }
            }
        }

        foreach (var line in lines)
        {
            if (line.Text.Length <= 280 && RecordingSignal.IsLocatedRepair(line.Text))
            {
                yield return new("patch", line.Text, line.Evidence);
            }
        }

        foreach (var line in captureLines)
        {
            foreach (var fact in ReadLine(line.Text, line.Evidence, false))
            {
                yield return fact;
            }
        }
    }

    internal static string[] PrimaryNotes(string? notes)
    {
        if (notes == null || RecordingTextFilter.Filter(notes) is not { } text)
        {
            return [];
        }

        var primary = new List<string>();
        var lines = RecordingMaterial.ReadLines([new("taper_notes", text)]);
        RecordingLine? previous = null;
        foreach (var line in lines)
        {
            // A new set can follow the preceding set's transfer credit.
            if (
                previous != null
                && previous.Text.StartsWith("transferred by", StringComparison.OrdinalIgnoreCase)
                && SectionNotation.SectionMarker().Match(line.Text).Groups["set"].Success
            )
            {
                previous = null;
            }
            if (!line.Secondary && !InOtherSource(line, previous))
            {
                primary.Add(line.Text);
            }
            previous = line;
        }
        return primary.ToArray();
    }

    // "Patch info:" and "Transfer:" can introduce a technical path on
    // the next line. That path describes a different use of the hardware.
    private static bool InOtherSource(RecordingLine line, RecordingLine? previous) =>
        OtherContext().IsMatch(line.Text)
        || RecordingSignal.OtherVersion().IsMatch(line.Text)
        || previous?.Evidence.Source == line.Evidence.Source
            && (
                SecondaryHeading().IsMatch(previous.Text)
                || RecordingSignal.OtherVersion().IsMatch(previous.Text)
                    && !CaptureLabel().IsMatch(line.Text)
            );

    public static bool InOtherSource(RecordingMaterial material, RecordingLine line)
    {
        if (InOtherSource(line, material.Line(line.Id - 1)))
        {
            return true;
        }

        // Apply this to Luna's citations too. A timed repair can explain
        // the other rig, unless the notes also describe mixing the feeds.
        if (!InputLabel().IsMatch(line.Text) || material.Input.Source == null)
        {
            return false;
        }

        var main = RecordingSignal.Kind(material.Input.Source);
        var other = RecordingSignal.Kind(line.Text);
        return main is "SBD" or "AUD"
            && other is "SBD" or "AUD"
            && main != other
            && material.Lines.Any(l =>
                l.Evidence.Source == line.Evidence.Source
                && RecordingSignal.RepairKind(l.Text) == other
            )
            && !material.Lines.Any(l =>
                l.Evidence.Source == line.Evidence.Source && RecordingSignal.IsMixStep(l.Text)
            );
    }

    private static IEnumerable<DetailClaim> ReadLine(string text, Evidence evidence, bool tag)
    {
        var location = LocationLabel().Match(text);
        if (location.Success)
        {
            var rest = text[location.Length..].Trim();
            // A location and signal path can share one physical line.
            var boundary = InlineSource().Match(rest);
            var value = boundary.Success ? rest[..boundary.Index].TrimEnd() : rest;
            if (HasPosition(value) || BoardOnly().IsMatch(value))
            {
                yield return new("position", value, evidence);
            }

            if (!boundary.Success)
            {
                yield break;
            }

            text = rest[boundary.Index..].TrimStart('.', ';', ' ');
        }

        var prefix = CaptureLabel().Match(text);
        var labeled = tag || prefix.Success;
        var details = text[prefix.Length..].Trim();
        var source =
            labeled || CaptureHeading().IsMatch(details) || RecordingSignal.NamesBothFeeds(details);
        if (!source && !Path().IsMatch(text))
        {
            if (StandalonePosition().IsMatch(text) && HasPosition(text) && text.Length <= 130)
            {
                yield return new("position", text, evidence);
            }
            yield break;
        }
        if (
            OtherContext().IsMatch(details)
            || !labeled && SheetNotation.HasLocator(text) && !IsTechnicalPath(text)
        )
        {
            yield break;
        }

        var primary = RecordingSignal.Primary(details);
        if (primary.Length == 0)
        {
            yield break;
        }

        if (
            labeled
            && primary.Length < details.Length
            && PatchNote().IsMatch(details)
            && (tag || !RecordingSignal.IsLocatedRepair(details))
        )
        {
            yield return new("patch", details[primary.Length..].Trim(' ', ',', ';'), evidence);
        }

        var capture = BeforeTransfer(primary);
        if (!source && !CaptureHardware.HasEquipment(capture))
        {
            yield break;
        }
        if (evidence.Source != "metadata.source" && RecordingSignal.Kind(primary) is { } kind)
        {
            yield return new("kind", kind, evidence);
        }

        if (capture.Length == 0)
        {
            yield break;
        }

        if (MixDescription().Match(primary) is { Success: true } mix)
        {
            yield return new("mix", mix.Value.Trim(), evidence);
        }

        if (Position(primary) is { } position)
        {
            yield return new("position", position, evidence);
        }

        if (CaptureHardware.HasEquipment(capture) && !Comment().IsMatch(capture))
        {
            yield return new("equipment", capture, evidence);
            // An unlabeled path can span both capture and transfer. A recorder
            // alone, or the final medium it wrote to, establishes no transfer.
            if (
                !labeled
                && primary == details
                && IsTechnicalPath(primary)
                && !EndOfChain().IsMatch(primary)
                && primary.StartsWith(capture, StringComparison.Ordinal)
            )
            {
                var transfer = primary[capture.Length..].TrimStart(' ', '-', '>', '→', '~', '=');
                if (Medium().IsMatch(transfer) && HasTransfer(transfer))
                {
                    yield return new("source", capture, evidence);
                    yield return new("lineage", transfer, evidence);
                }
            }
        }
    }

    internal static bool HasTransfer(string text)
    {
        var stages = Path().Split(text).Select(s => s.Trim()).ToArray();
        return stages.Length >= 2
            && stages.All(s => s.Length > 0)
            && stages.Any(s => Medium().IsMatch(s) || Processing().IsMatch(s));
    }

    public static bool SupportsEquipment(string line, string value)
    {
        if (OtherContext().IsMatch(line))
        {
            return false;
        }
        var start = CaptureLabel().Match(line).Length;
        var capture = BeforeTransfer(RecordingSignal.Primary(line[start..]));
        return CaptureHardware.HasEquipment(value)
            && !Comment().IsMatch(value)
            && EvidenceText.ContainsWords(capture, value);
    }

    // Song lists and signal chains both use arrows. A software name
    // inside a song ("Don't Fear the Reaper") needs other gear or media
    // in the chain. A stage starting with the software can stand alone.
    internal static bool IsTechnicalPath(string text)
    {
        if (!Path().IsMatch(text))
        {
            return false;
        }

        var stages = Path().Split(text).Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
        if (stages.Length < 2)
        {
            return false;
        }

        var media = stages.Count(s => Medium().IsMatch(s));
        return media >= 2
            || media == 1
                && (CaptureHardware.HasEquipment(text) || RecordingSignal.Kind(stages[0]) != null)
            || CaptureHardware.HasNamedDevice(text)
                && stages.Count(CaptureHardware.HasEquipment) >= 2
            || Processing().IsMatch(text)
                && (
                    media > 0
                    || CaptureHardware.HasEquipment(text)
                    || stages.Any(stage => Processing().Match(stage) is { Success: true, Index: 0 })
                );
    }

    // An arrow into a storage medium marks the end of the capture chain.
    // A named deck following "DAT >" normally describes the later transfer.
    private static string BeforeTransfer(string path)
    {
        var start = 0;
        var end = EndOfChain().Match(path);
        if (end.Success)
        {
            path = path[..end.Index];
        }
        foreach (Match separator in Path().Matches(path))
        {
            var stage = path[start..separator.Index].Trim();
            if (Medium().IsMatch(stage) || Processing().IsMatch(stage))
            {
                return TrimPath(path[..start]);
            }
            start = separator.Index + separator.Length;
        }

        var last = path[start..].Trim();
        if (Medium().IsMatch(last) || Processing().IsMatch(last))
        {
            return TrimPath(path[..start]);
        }
        return TrimPath(path);
    }

    private static string TrimPath(string text) =>
        text.TrimEnd(' ', '\t', ';', ',', '>', '→', '-', '~', '=').TrimStart();

    private static bool HasPosition(string value) =>
        !Engineer().IsMatch(value)
        && (Placement().IsMatch(value) || RecordingSignal.BoardLocation().IsMatch(value));

    public static bool SupportsPosition(string line, string value) =>
        !OtherContext().IsMatch(line)
        && !RecordingSignal.IsRepair(line)
        && !(BoardOnly().IsMatch(value) && Engineer().IsMatch(line))
        && (HasPosition(value) || LocationLabel().IsMatch(line) && BoardOnly().IsMatch(value));

    private static string? Position(string text)
    {
        foreach (Match group in Parenthetical().Matches(text))
        {
            var part = group.Groups["position"].Value.Trim();
            if (HasPosition(part) && !CaptureHardware.HasEquipment(part))
            {
                return part;
            }
        }

        foreach (var stage in Path().Split(text))
        {
            var part = stage.Trim();
            if (HasPosition(part) && !CaptureHardware.HasEquipment(part) && part.Length <= 130)
            {
                return part;
            }
        }

        var abbreviated = Abbreviation().Match(text);
        return abbreviated.Success ? abbreviated.Value : null;
    }

    [GeneratedRegex(
        @"^\s*(?:(?:mic(?:rophone)?|recording|config[/ ])\s*)?(?:location|position|loc)\s*(?:[|/]\s*setup)?\s*[:=-]\s*",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex LocationLabel();

    [GeneratedRegex(@"[.;]\s*source\s*:", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex InlineSource();

    [GeneratedRegex(
        @"^(?:primary\s+)?(?:source(?:\s*#?\d+)?|recording (?:info|equipment)|mics?|microphones?|mic info|equipment|lineage|setup)\s*[:=-]\s*",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex CaptureLabel();

    [GeneratedRegex(
        @"^(?:aud(?:ience)?|sbd|sound\s*board)\s+source\s*[:=-]",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex InputLabel();

    [GeneratedRegex(
        @"^[*\s-]*(?:master\s+)?(?:d?sbd|d?aud|sound\s*board|audience|fm broadcast|tuner\b.*\bfm signal|(?:\d+ (?:mic|channel) )?matrix|recorded from|fob|dfc|ots)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex CaptureHeading();

    [GeneratedRegex(
        @"^(?:transfer|playback|conversion|patch|filler|alternative|alternate|notes?|line out|dubbing|mastering|remaster|tracking|encoded|seeded|cassette|dat|reel|cd-?r?)\b|\bsupplies\b|https?:|</?\w+>",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex OtherContext();

    [GeneratedRegex(
        @"^(?:(?:(?:aud|sbd)\s+)?(?:patch(?:es)?|transfer|playback|conversion|alternate source|filler)(?:\s+(?:info(?:rmation)?|source))?\s*[:=-]\s*$|(?:converted|transferred|digitized) by\b)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SecondaryHeading();

    [GeneratedRegex(
        @"\b(?:taped by|record(?:ed|ing) by|thanks|supplied|provided|shnid|uploaded|uploader|seeded by|taper:)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Comment();

    [GeneratedRegex(
        @"\b(?:engineer|sound by|mix by|(?:taped|recorded) by|foh\s*(?:[:=-]\s*|board|mix|out|console|feed))\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Engineer();

    [GeneratedRegex(
        @"\b(?:aud(?:ience)?|sbd|sound\s*board)\s+patch(?:es)?\b|\bpatched (?:using|with)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex PatchNote();

    [GeneratedRegex(@"[-~=]?>+|→", RegexOptions.None, RecordingText.MatchTimeoutMs)]
    private static partial Regex Path();

    [GeneratedRegex(
        @"^(?:(?:master|\w+ gen(?:eration)?)\s+)?(?:DAT|CD-?R?\d*|cass?(?:ette)?s?|tape|reel|flac|\.?wav(?:e)?|shn|sd(?:hc|xc)? (?:card|media)|pc|usb|firewire|hdd?|mac|dvd|mp3|pcm(?![- ]?[a-z]\d)|eac|md|cf card)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Medium();

    [GeneratedRegex(
        @"\b(?:resampl\w*|dither\w*|playback|transfer\w*|tracked|edits?|audacity|adobe|sound ?forge|cd ?wave?|wave?lab|wave agent|eac|samplitude|audition|pro ?tools|cool ?edit|xact|ozone|tlh|reaper)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Processing();

    internal static bool IsGearOrProcess(string value) =>
        Processing().IsMatch(value) || CaptureHardware.HasEquipment(value);

    [GeneratedRegex(
        @"[;|]|(?:\s+(?:taped|recorded|mastered|transferred) by\b)|\s+(?:using )?(?:transfer|lineage):",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex EndOfChain();

    [GeneratedRegex(
        @"\b(?:\d+[ -]?(?:mic|channel)s?\s+)?(?:aud(?:ience)?\s+)?(?:ultra[- ]?)?(?:matrix|mtx)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex MixDescription();

    [GeneratedRegex(
        @"^\s*(?:sbd|sound\s*board|foh)\s*\.?$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex BoardOnly();

    [GeneratedRegex(
        @"\b(?:fob|dfc|ots|loc|roc|foh|balcony|rail|stands?|seats?|rows?|aisle|clamped|mounted|stage lip|on[ -]stage|in (?:a |my )?hat|tapers?['’]?\s+section|dead cent(?:er|re)|(?:left|right) of cent(?:er|re))\b|\d\s*(?:ft\b|feet\b|meters?\b|['’′](?:\s*(?:high|up|back|from|off|tall|stand|away)\b|$))",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Placement();

    [GeneratedRegex(
        @"^[[( ]*(?:dfc|fob|ots|loc|roc|mics? (?:were|on|at)|on (?:a )?stand\b|stand\b(?=\W*\d)|(?:ortf|din|pas)[, ]|\d+(?:\.\d+)?\s*(?:ft|feet|['’′]))",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex StandalonePosition();

    [GeneratedRegex(
        @"\b(?:fob|dfc|ots)(?:[\s,/-]+(?:fob|dfc|ots|loc|roc))?\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Abbreviation();

    [GeneratedRegex(
        @"[\[({](?<position>[^\[({\])}]{1,130})[\])}]",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Parenthetical();
}
