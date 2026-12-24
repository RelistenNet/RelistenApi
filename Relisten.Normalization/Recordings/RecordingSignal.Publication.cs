using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Relisten.Normalization.Recordings;

internal static partial class RecordingSignal
{
    // A proposal retains the signal path and contradictory readings even
    // without a winner. Apply the same priorities to new and cached results.
    internal static string? PublishedKind(
        RecordingDetails recording,
        string? kind,
        IReadOnlyList<Conflict> review,
        string? taperNotes,
        bool soundboardTag
    )
    {
        var source = recording.Source ?? "";
        var notes = CaptureSetup.PrimaryNotes(taperNotes);
        if (IsBroadcastMix(source) || notes.Any(line => MixHeading().IsMatch(line)))
        {
            return "Matrix";
        }

        if (kind == "FM")
        {
            return kind;
        }
        var broadcast = BroadcastCapture(source);
        if (kind == "SBD")
        {
            return broadcast ?? kind;
        }

        var conflicts = review.Where(c => c.Field == "kind").ToArray();
        var sets = conflicts
            .SelectMany(c => new[] { c.CurrentEvidence?.Quote, c.Evidence.Quote })
            .OfType<string>()
            .Prepend(source)
            .Concat(notes)
            .Distinct()
            .SelectMany(SetInputs)
            .ToArray();
        if (
            kind == null
            && SurroundMix(recording, conflicts)
            && !conflicts.Any(MissingSetCitation)
            && CompatibleSets(sets)
        )
        {
            return "Matrix";
        }

        // A verified board set qualifies even if another set was taped
        // from the audience. An audience rig still beats an unconfirmed tag.
        var boardSet = sets.Select(set => BoardInput(set.Input))
            .FirstOrDefault(feed => feed != null);
        if (boardSet != null)
        {
            return boardSet;
        }

        if (kind == "AUD")
        {
            return soundboardTag ? DirectFeed(notes) ?? kind : kind;
        }

        var recovered = Recover(recording, broadcast, conflicts, notes);
        // Only an explicit provider tag can supply a missing badge.
        return recovered ?? (soundboardTag ? "SBD" : null);
    }

    // A single set citation on an old two-feed proposal cannot establish
    // whether the missing line described the same set.
    internal static bool MissingSetCitation(Conflict conflict) =>
        conflict.Field == "kind"
        && conflict.CurrentEvidence == null
        && SectionSource().Count(conflict.Evidence.Quote) == 1;

    // A surround mix can list a separate master for each input. Require
    // both feeds and a cited mix. Channel count alone doesn't establish either.
    internal static bool SurroundMix(
        RecordingDetails recording,
        IReadOnlyList<Conflict> conflicts
    ) =>
        recording.Mix is { } mix
        && recording.Evidence.TryGetValue("mix", out var citation)
        && Surround().IsMatch(mix)
        && mix.Contains("mix", StringComparison.OrdinalIgnoreCase)
        && !Unreliable(citation.Quote)
        && !IsRepair(citation.Quote)
        && !recording.Issues.Any(issue => issue.Kind == "patch")
        && conflicts.Any(c =>
            c.Field == "kind"
            && (c.Current, c.Proposed) is ("SBD", "AUD") or ("AUD", "SBD")
            && !IsRepair(c.Evidence.Quote)
            && !OtherVersion().IsMatch(c.Evidence.Quote)
        );

    [GeneratedRegex(@"\b(?:[57]\.1|surround sound)\b", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex Surround();

    private static string? Recover(
        RecordingDetails recording,
        string? broadcast,
        Conflict[] conflicts,
        string[] notes
    )
    {
        var source = recording.Source ?? "";
        if (Unreliable(source))
        {
            return null;
        }

        if (conflicts.Length > 0)
        {
            return ResolveDispute(source, broadcast, conflicts, notes);
        }

        if (source.Length == 0)
        {
            return notes
                .Where(line => line.Contains('>'))
                .Select(BroadcastCapture)
                .FirstOrDefault(feed => feed != null);
        }

        // An interface alone tells us nothing about its input. Require
        // both identified microphones before the recorder and a mic position.
        var end = source.IndexOf('>');
        return
            end > 0
            && (recording.Position != null || BoardLocation().IsMatch(source))
            && CaptureHardware.HasMicrophones(source[..end])
            && Kind(source) == "AUD"
            ? "AUD"
            : broadcast;
    }

    private static string? ResolveDispute(
        string source,
        string? broadcast,
        Conflict[] conflicts,
        string[] notes
    )
    {
        if (ShowShare().IsMatch(source))
        {
            var main = broadcast ?? Kind(source);
            return main == "Matrix" ? null : main;
        }

        if (conflicts.All(c => (c.Current, c.Proposed) is ("FM", "SBD") or ("SBD", "FM")))
        {
            // An FM interview or a later broadcast mentioned in the notes
            // doesn't change a board master. Prefer the actual capture path.
            if (notes.Any(line => line.Contains("filler", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }
            return broadcast ?? (Kind(source) == "FM" ? "FM" : "SBD");
        }

        // The sheet can append a separate recording after the main encore.
        return broadcast != null && HasSupplement(notes, source) ? broadcast : null;
    }

    // Phish.in may tag the whole show as soundboard while the cited
    // audience rig covers only one set. Require a capture path on this sheet.
    private static string? DirectFeed(string[] notes)
    {
        foreach (var line in notes)
        {
            if (!line.Contains('>') || IsRepair(line))
            {
                continue;
            }

            if (RadioBroadcast().IsMatch(line) && !Unreliable(line))
            {
                return "FM";
            }
            if (BoardInput(line) is { } direct)
            {
                return direct;
            }
        }
        return null;
    }

    // A mix may list two masters of the same set. Only rule out overlap
    // when both feeds have set labels and none of those labels coincide.
    private static bool CompatibleSets((string Label, string Input)[] sets)
    {
        var labels = sets.ToLookup(set => Kind(set.Input), set => set.Label);
        return !labels.Contains("SBD")
            || !labels.Contains("AUD")
            || labels["SBD"].Intersect(labels["AUD"]).Any();
    }

    private static IEnumerable<(string Label, string Input)> SetInputs(string path)
    {
        if (
            !path.Contains("set", StringComparison.OrdinalIgnoreCase)
            || OtherVersion().IsMatch(path)
        )
        {
            yield break;
        }
        var set = SectionNotation.SectionInLine().Match(path);
        while (set.Success)
        {
            var next = set.NextMatch();
            if (
                set.Groups["set"].Success
                && set.Value.Contains("set", StringComparison.OrdinalIgnoreCase)
            )
            {
                var end = next.Success ? next.Index : path.Length;
                var input = path[(set.Index + set.Length)..end];
                // "Set 2 is SBD" can be a heading. Keep qualifiers in prose
                // such as "I doubt the second set is SBD" attached to the claim.
                var prefix = path.AsSpan(0, set.Index).TrimEnd();
                if (
                    input.StartsWith("is ", StringComparison.OrdinalIgnoreCase)
                    && (prefix.IsEmpty || !char.IsLetterOrDigit(prefix[^1]))
                )
                {
                    input = input[3..].TrimStart();
                }

                yield return (SectionNotation.Label(set), input);
            }

            set = next;
        }
    }

    private static string? BoardInput(string path)
    {
        // Uncertainty about a downstream generation ("SBD > possible DAT")
        // says nothing about the feed. A patch, however, is not a set.
        var feed = Primary(path);
        var input = feed.Split('>', 2)[0];
        if (
            !SetInput().IsMatch(input)
            || Unreliable(input)
            || IsRepair(path)
            || ScopedFeed().IsMatch(path)
            || ShortExcerpt().IsMatch(path)
            || Blend().IsMatch(input)
        )
        {
            return null;
        }
        var kind = BroadcastCapture(feed) ?? Kind(input);
        return kind is "FM" or "SBD" ? kind : null;
    }

    [GeneratedRegex(
        @"\b(?:first|last|only|for)\s+(?:the\s+)?(?:(?:few|\d+)\s+(?:sec(?:ond)?s?|min(?:ute)?s?)\b|\d+:\d{2}\b)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex ShortExcerpt();

    [GeneratedRegex(
        @"^(?:\+E\s*)?(?:(?:source\s*:\s*)+|[^():]{0,35}\):\s*)?"
            + @"(?:(?:cass|dat)\d?\s+|\d(?:st|nd|rd|th)\s+gen\s+|in.house\s+)?"
            + @"(?:\(?"
            + BoardName
            + @"|foh (?:mix|feed)|(?:pre[ -]?)?fm)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SetInput();

    [GeneratedRegex(
        @"^source:\s+.{0,40}\bradio broadcast\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex RadioBroadcast();

    private static bool HasSupplement(string[] notes, string source)
    {
        var main = Array.FindIndex(
            notes,
            line => line.Contains(source, StringComparison.OrdinalIgnoreCase)
        );
        if (main < 0)
        {
            return false;
        }

        var encore = Array.FindIndex(
            notes,
            main + 1,
            line => SectionNotation.SectionInLine().Match(line).Groups["enc"].Success
        );
        return encore >= 0
            && notes
                .Skip(encore + 1)
                .Any(line => line.StartsWith("source:", StringComparison.OrdinalIgnoreCase));
    }

    private static string? BroadcastCapture(string source)
    {
        if (Unreliable(source) || IsRepair(source) || HasMicFeed(source) || Blend().IsMatch(source))
        {
            return null;
        }

        if (PreBroadcast().IsMatch(source))
        {
            return Radio().IsMatch(PreBroadcast().Replace(source, "")) ? null : "SBD";
        }

        return BoardAndRadio().IsMatch(source) ? "FM" : null;
    }

    internal static bool IsBroadcastMix(string text)
    {
        var feed = Primary(text);
        return Blend().IsMatch(feed)
            && (Radio().IsMatch(feed) || PreBroadcast().IsMatch(feed))
            && !IsRepair(text)
            && !Unreliable(feed);
    }

    private static bool Unreliable(string source) =>
        Uncertain().IsMatch(source)
        || OtherVersion().IsMatch(source)
        || NegatedMix().IsMatch(source)
        || NonRecording().IsMatch(source)
        || AmbiguousPath().IsMatch(source);

    // Adjacent stages only. "SBD > DAT; interviews from FM" isn't an air check.
    [GeneratedRegex(
        @"\b(?:"
            + BoardName
            + @"(?:[\s(/>\-]+|\s*>\s*[a-z]{2,5}\s+)(?:\d{2,3}\.\d\s+)?fm|fm[\s(/>\-]+"
            + BoardName
            + @")\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex BoardAndRadio();

    [GeneratedRegex(
        @"^(?:\d+[- ]source\s+)?(?:fm\s*[/+&-]\s*(?:d?aud|audience)|(?:d?aud|audience)\s*[/+&-]\s*fm)\s+(?:matrix|mtx)$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex MixHeading();

    [GeneratedRegex(
        @"\b(?:or|streams?|unknown|portions?|another|alternative|except|instead|likely|maybe)\b|\b(?:pre[ -]?)?fm\s*\?|\b(?:sbd|fm) source\s*:",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex AmbiguousPath();

    [GeneratedRegex(
        @"\b9\d\s*%\s+of\s+(?:the\s+)?show\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex ShowShare();
}
