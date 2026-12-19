using System.Text.Json.Serialization;
using Relisten.Import.Archive;
using Relisten.Normalization;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Titles;
using Relisten.Normalization.Venues;

namespace Relisten.RecordingMetadata;

/// Reference answers are consumed only after extraction. An absent answer
/// means unknown. A complete set reference can explicitly contain no starts.
internal sealed record NativeSection(string Label, string[] Tracks);

internal sealed record Reference(
    string Sample,
    Dictionary<int, string>? Titles = null,
    int[]? Starts = null,
    bool CompleteSets = false,
    string? Venue = null,
    string? Location = null,
    bool HideTitles = false,
    string? Note = null,
    NativeSection[]? Native = null,
    int[]? FilenameTitles = null,
    int[]? KeepUnnamed = null,
    string? Taper = null
);

internal sealed record Methods(
    RecordingResult Parser,
    RecordingResult Luna,
    RecordingResult Combined,
    RecordingResult? Enriched,
    [property: JsonIgnore] IReadOnlyList<ModelTitle> Proposals,
    [property: JsonIgnore] IReadOnlyList<ModelSection> SectionProposals
)
{
    public IEnumerable<(string Name, RecordingResult Result)> All()
    {
        yield return ("parser", Parser);
        yield return ("luna", Luna);
        yield return ("combined", Combined);
        yield return ("enriched", Enriched ?? Combined);
    }
}

internal sealed record Check(
    string Feature,
    int? Position,
    string? Expected,
    string? Actual,
    string Outcome,
    string? MatchingProposal = null,
    string? WithheldReason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        bool Filename = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? OriginalTitle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        TitleAction? Action = null
);

internal static class Benchmark
{
    public static Dictionary<string, Check[]> Score(
        Reference test,
        RecordingInput input,
        Methods original,
        Methods? masked,
        RecordingTitles titles
    )
    {
        // A medley may expand only with a sheet. The original tags, their
        // eligibility and their classification must be identical in both runs.
        var tags =
            masked == null
                ? null
                : RecordingExtractor.Parse(input with { Documents = [] }, titles).Tracks;
        var hidden = masked?.All().ToDictionary(m => m.Name, m => m.Result);
        return original
            .All()
            .ToDictionary(
                m => m.Name,
                m =>
                    CheckRecording(
                            test,
                            original,
                            m.Name,
                            m.Result,
                            tags,
                            masked,
                            hidden?.GetValueOrDefault(m.Name),
                            titles
                        )
                        .ToArray()
            );
    }

    // The hidden trial changes only the recovery test. A recording that also
    // has set or venue references needs its original tags for those checks.
    private static IEnumerable<Check> CheckRecording(
        Reference test,
        Methods original,
        string method,
        RecordingResult result,
        IReadOnlyList<PlayableTrack>? tags,
        Methods? masked,
        RecordingResult? hidden,
        RecordingTitles titles
    )
    {
        if (hidden != null && tags != null)
        {
            foreach (var tag in tags)
            {
                var actual = hidden.Tracks[tag.Position - 1].Title;
                if (tag.Action != TitleAction.Keep)
                {
                    yield return new("hidden", tag.Position, null, actual, "excluded");
                    continue;
                }
                yield return CheckSong(
                    titles,
                    method,
                    masked!.Proposals,
                    tag.Position,
                    tag.Parts.Count == 0 ? "interlude" : "hidden",
                    tag.OriginalTitle,
                    actual
                );
            }
        }

        if (test.Titles != null || test.KeepUnnamed != null)
        {
            foreach (var track in result.Tracks)
            {
                var actual = track.Support == null ? null : track.Title;
                if (test.KeepUnnamed?.Contains(track.Position) == true)
                {
                    // This key only establishes what can be learned from this item.
                    // A different recording supplies evidence the reviewer never saw.
                    yield return track.Support?.OtherIdentifier != null
                        ? new("abstain", track.Position, null, actual, "unreviewed")
                        : new(
                            "abstain",
                            track.Position,
                            "Leave unchanged",
                            actual,
                            actual == null ? "matched" : "different"
                        );
                }
                else if (
                    test.Titles != null
                    && test.Titles.TryGetValue(track.Position, out var expected)
                )
                {
                    var check = CheckSong(
                        titles,
                        method,
                        original.Proposals,
                        track.Position,
                        "title",
                        expected,
                        actual
                    );
                    yield return check with
                    {
                        Filename = test.FilenameTitles?.Contains(track.Position) == true,
                        OriginalTitle = track.OriginalTitle,
                        Action = track.Action,
                    };
                }
                else if (actual != null)
                {
                    // The answer key classifies the checked files. For other proposals,
                    // distinguish a real gap from a name already present in the path.
                    yield return new(
                        "title",
                        track.Position,
                        null,
                        actual,
                        "unreviewed",
                        Filename: track.Action == TitleAction.ReadFilename,
                        OriginalTitle: track.OriginalTitle,
                        Action: track.Action
                    );
                }
            }
        }

        if (test.Starts != null)
        {
            foreach (var start in CheckStarts(test.Starts, test.CompleteSets, result))
            {
                // The reference establishes the file. It need not establish
                // which label the taper used for that section.
                var proposed = original.SectionProposals.FirstOrDefault(p =>
                    p.Position == start.Position
                );
                if (method == "parser" || start.Expected == null || proposed == null)
                {
                    yield return start;
                    continue;
                }

                yield return start with
                {
                    MatchingProposal = $"{proposed.Label} at file {proposed.Position}",
                    WithheldReason =
                        start.Outcome == "matched"
                            ? null
                            : proposed.WithheldReason
                                ?? "Another section placement took precedence.",
                };
            }
        }

        if (test.Native != null)
        {
            foreach (var opening in CheckOpenings(test.Native, result, titles))
            {
                yield return opening;
            }
        }

        if (test.Taper != null)
        {
            var names = result
                .Recording.Credits.Where(c => c.Role == "taper")
                .Select(c => c.Name)
                .ToArray();
            var actual = names.Length == 0 ? null : string.Join(" / ", names);
            var expected = TitleNormalizer.Normalize(test.Taper, tokens: false);
            var match = names.Any(name =>
                TitleNormalizer.Normalize(name, tokens: false) == expected
            );
            yield return new("taper", null, test.Taper, actual, Outcome(actual, match));
        }

        if (test.Venue != null)
        {
            var match =
                VenueNormalizer.Key(test.Venue) is { } expected
                && VenueNormalizer.Key(result.Venue) is { } actual
                && VenueNormalizer.SameName(expected, actual);
            yield return new("venue", null, test.Venue, result.Venue, Outcome(result.Venue, match));
        }

        if (test.Location != null)
        {
            var match =
                VenueNormalizer.ParseLocation(test.Location) is { } expected
                && VenueNormalizer.ParseLocation(result.Location)?.Key == expected.Key;
            yield return new(
                "location",
                null,
                test.Location,
                result.Location,
                Outcome(result.Location, match)
            );
        }
    }

    // Keep exact playback positions as the headline. Pair a miss and an extra
    // only when the two jumps differ solely by a dedicated intro or break.
    private static IEnumerable<Check> CheckStarts(
        int[] expected,
        bool complete,
        RecordingResult result
    )
    {
        var actual = result.Sets.Where(s => s.StartTrack > 1).ToDictionary(s => s.StartTrack);
        var extras = actual.Keys.Except(expected).ToHashSet();
        var missing = expected.Except(actual.Keys).ToArray();
        var alternatives = (
            from reference in missing
            from position in extras
            where OnlyLeadIn(result.Tracks, reference, position)
            select (reference, position)
        ).ToArray();

        foreach (var reference in expected.Distinct().Order())
        {
            if (actual.TryGetValue(reference, out var match))
            {
                yield return new("start", reference, $"File {reference}", match.Label, "matched");
            }
            else if (
                alternatives.Where(p => p.reference == reference).ToArray() is [var pair]
                && alternatives.Count(p => p.position == pair.position) == 1
            )
            {
                extras.Remove(pair.position);
                yield return new(
                    "start",
                    reference,
                    $"File {reference}",
                    $"{actual[pair.position].Label} at file {pair.position}",
                    "leadIn"
                );
            }
            else
            {
                yield return new("start", reference, $"File {reference}", null, "missing");
            }
        }

        foreach (var position in extras.Order())
        {
            yield return new(
                "start",
                position,
                null,
                actual[position].Label,
                complete ? "extra" : "unreviewed"
            );
        }
    }

    private static bool OnlyLeadIn(
        IReadOnlyList<PlayableTrack> tracks,
        int reference,
        int candidate
    )
    {
        for (var i = Math.Min(reference, candidate); i < Math.Max(reference, candidate); i++)
        {
            if (!tracks[i - 1].IsLeadIn)
            {
                return false;
            }
        }

        return true;
    }

    // Phish.in supplies an independent answer after both Archive passes.
    // Compare music at the jump, since these recordings can be split
    // differently. A missing name on the first file cannot be skipped.
    private static IEnumerable<Check> CheckOpenings(
        NativeSection[] native,
        RecordingResult result,
        RecordingTitles titles
    )
    {
        if (ShowEnricher.ComparisonIssue(result) is { } reason)
        {
            foreach (var section in native)
            {
                yield return new("opener", null, null, $"{section.Label} · {reason}", "excluded");
            }
            yield break;
        }

        foreach (var section in native)
        {
            var expected = section
                .Tracks.Select(t => titles.OpeningSong(t))
                .FirstOrDefault(t => t != null);
            if (expected == null)
            {
                continue;
            }

            var start = result.Sets.FirstOrDefault(s =>
                s.Label.Equals(section.Label, StringComparison.OrdinalIgnoreCase)
            );
            var actual = start == null ? null : OpenerAt(result, start, titles);
            var outcome =
                actual == null && start != null
                    ? "unnamed"
                    : SongOutcome(titles, TitleParser.Parse(expected), actual);
            yield return new(
                "opener",
                start?.StartTrack,
                $"{section.Label} · {expected}",
                actual,
                outcome
            );
        }

        foreach (
            var start in result.Sets.Where(s =>
                s.StartTrack > 1
                && (
                    s.Label.StartsWith("Encore", StringComparison.Ordinal)
                    || s.Label is "Set 2" or "Set 3" or "Set 4"
                )
            )
        )
        {
            if (native.All(n => !n.Label.Equals(start.Label, StringComparison.OrdinalIgnoreCase)))
            {
                yield return new("opener", start.StartTrack, null, start.Label, "extra");
            }
        }
    }

    private static string? OpenerAt(RecordingResult result, SetStart start, RecordingTitles titles)
    {
        var end =
            result.Sets.FirstOrDefault(s => s.StartTrack > start.StartTrack)?.StartTrack
            ?? result.Tracks.Count + 1;
        for (var position = start.StartTrack; position < end; position++)
        {
            var track = result.Tracks[position - 1];
            if (track.Title == null)
            {
                break;
            }

            if (
                titles.OpeningSong(track.Title, track.Support == null ? position : null) is { } song
            )
            {
                return song;
            }
        }

        return null;
    }

    private static Check CheckSong(
        RecordingTitles titles,
        string method,
        IReadOnlyList<ModelTitle> proposals,
        int position,
        string feature,
        string expected,
        string? actual
    )
    {
        var reference = TitleParser.Parse(expected, position);
        var outcome = SongOutcome(titles, reference, actual);
        var proposed = proposals.FirstOrDefault(p => p.Position == position);
        var modelMatch =
            proposed != null
            && proposed.Title.Length <= 480
            && titles.SameSongs(reference, TitleParser.Parse(proposed.Title));
        var reason =
            method != "parser" && modelMatch && outcome != "matched"
                ? proposed!.WithheldReason
                    ?? "The existing title or a stronger placement took precedence."
                : null;
        return new(
            feature,
            position,
            expected,
            actual,
            outcome,
            modelMatch && method != "parser" ? ArchiveRecording.Clean(proposed!.Title) : null,
            reason
        );
    }

    private static string SongOutcome(RecordingTitles titles, ParsedTitle expected, string? title)
    {
        if (title == null)
        {
            return "missing";
        }

        var actual = TitleParser.Parse(title);
        if (titles.SameSongs(expected, actual))
        {
            return "matched";
        }

        return titles.PossibleSpelling(expected, actual) ? "spelling" : "different";
    }

    private static string Outcome(string? actual, bool match) =>
        actual == null ? "missing"
        : match ? "matched"
        : "different";
}
