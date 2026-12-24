using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Relisten.Normalization.Songs;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

/// Read-only extraction for one recording. CompareAsync makes one model request
/// and uses that same response for both the model and combined results.
public static partial class RecordingExtractor
{
    public const string Version = "recording/5";

    public static RecordingResult Parse(RecordingInput input, RecordingTitles? titles = null)
    {
        var material = new RecordingMaterial(input, titles);
        return Resolve(material, RecordingClaims.Parse(material), null);
    }

    public static async Task<RecordingComparison> CompareAsync(
        RecordingInput input,
        ICatalogueModel model,
        RecordingTitles? titles = null,
        CancellationToken cancellation = default
    )
    {
        var material = new RecordingMaterial(input, titles);
        var answer = await RecordingModel.ReadAsync(material, model, cancellation);
        var parser = RecordingClaims.Parse(material);
        var luna = RecordingClaims.FromModel(material, answer);
        return new(
            Resolve(material, parser, null),
            Resolve(material, luna, null),
            Resolve(material, parser, luna),
            luna.Proposals,
            luna.SectionProposals
        )
        {
            Readings = new(
                RecordingFacts.CompareFields(input, parser.Details),
                RecordingFacts.CompareFields(input, luna.Details)
            )
            {
                SourceKind = material.SourceKind,
            },
        };
    }

    private static RecordingResult Resolve(
        RecordingMaterial material,
        RecordingClaims primary,
        RecordingClaims? extra
    )
    {
        List<Conflict> review = [.. primary.Review, .. extra?.Review ?? []];
        var input = material.Input;
        if (input.ConflictingDate != null)
        {
            review.Add(
                new(
                    "date",
                    null,
                    input.Date,
                    input.ConflictingDate,
                    "The title and identifier give a different date. Check the show before comparing recordings.",
                    new Evidence("metadata.title", 0, input.Heading ?? input.Identifier)
                )
            );
        }

        // A compilation can contain files recorded on different dates. Keep
        // it available on its own, but never let it resolve another show.
        if (
            input.Date != null
            && input.Files.FirstOrDefault(f =>
                f.FilenameDate != null && f.FilenameDate != input.Date
            )
                is { } other
        )
        {
            review.Add(
                new(
                    "date",
                    other.Position,
                    input.Date,
                    other.FilenameDate!,
                    "An audio filename gives a different date. This recording is excluded from show comparisons.",
                    new Evidence(other.Name, 0, other.Name)
                )
            );
        }

        var list = primary.Setlist.Count == 0 && extra != null ? extra.Setlist : primary.Setlist;
        var names = NameCandidates(primary, extra).ToLookup(c => c.Track);
        var tracks = material
            .Playback.Select(t => ResolveTitle(material, t, names[t.Position], list, review))
            .ToArray();
        FillRepeatedAudio(tracks, material.Titles, review);

        var printed = material.Titles.AttachKnownFiles(list, tracks);
        var starts = primary
            .Starts.Concat(extra?.Starts ?? [])
            .Select(s => LocateHeading(s, primary.Names, material.Titles));
        var sets = new SetPlacement(tracks, review)
            .Resolve(starts)
            .Select(start =>
                material.Titles.ConfirmHeading(
                    start,
                    printed,
                    tracks[start.StartTrack - 1].OriginalTitle
                )
            )
            .ToArray();
        var (venue, location, details) = RecordingFacts.Resolve(
            material,
            [.. primary.Details, .. extra?.Details ?? []],
            review
        );

        return new(
            input.Identifier,
            input.Artist,
            input.Date,
            venue,
            location,
            details,
            sets,
            tracks,
            printed,
            review.DistinctBy(r => (r.Field, r.Track, r.Proposed)).ToArray()
        )
        {
            ExtractorVersion = Version,
        };
    }

    // Some items put a second microphone mix after the first. A complete,
    // repeated sequence of distinct durations can identify the counterpart
    // of a blank file. Neither the printed list nor the show repeats.
    private static void FillRepeatedAudio(
        PlayableTrack[] tracks,
        RecordingTitles titles,
        List<Conflict> review
    )
    {
        var half = tracks.Length / 2;
        if (half < 4 || tracks.Length % 2 != 0 || !tracks.Any(t => t.Title == null))
        {
            return;
        }

        var times = new HashSet<int>();
        for (var i = 0; i < half; i++)
        {
            var first = tracks[i];
            var second = tracks[half + i];
            if (
                first.Seconds == 0
                || first.Seconds != second.Seconds
                || first.Title != null
                    && second.Title != null
                    && !titles.SameSongs(first.Title, second.Title)
            )
            {
                return;
            }

            times.Add(first.Seconds);
        }

        if (times.Count < 4)
        {
            return;
        }

        for (var i = 0; i < tracks.Length; i++)
        {
            var blank = tracks[i];
            var copy = tracks[(i + half) % tracks.Length];
            if (
                blank.Title != null
                || copy.Title == null
                || review.Any(r =>
                    r.Field == "title" && (r.Track == blank.Position || r.Track == copy.Position)
                )
            )
            {
                continue;
            }

            tracks[i] = blank with
            {
                Action = TitleAction.FillGap,
                Title = copy.Title,
                CopiedFrom = copy.Position,
                Parts = copy.Parts,
                Support = new Support(
                    Confidence.Likely,
                    $"The same {half} durations repeat in order. File {copy.Position} is the labeled counterpart.",
                    copy.Support?.Evidence ?? new Evidence(copy.File, 0, copy.OriginalTitle)
                ),
            };
        }
    }

    // "(Part II)" can be part of a title. Accept a shorter model
    // reading only where the sheet has a repeated credit convention
    // and the model quoted the rest of the title on those same lines.
    private static IEnumerable<NameClaim> NameCandidates(
        RecordingClaims parser,
        RecordingClaims? model
    )
    {
        if (model == null)
        {
            return parser.Names;
        }

        var shorter = model.Names.ToLookup(n => n.Track);
        var credits = new Dictionary<NameClaim, string>();
        foreach (var list in parser.Names.GroupBy(n => n.Support.Evidence.Source))
        {
            var candidates = new List<(NameClaim Row, string Title, string Credit)>();
            foreach (var row in list)
            {
                var match = PossibleCredit().Match(row.Title);
                if (!match.Success || row.Parsed.Parts.Any(p => p.Qualifiers.Count > 0))
                {
                    continue;
                }

                var title = row.Title[..match.Index];
                if (
                    shorter[row.Track]
                        .Any(n => n.Title.Equals(title, StringComparison.OrdinalIgnoreCase))
                )
                {
                    candidates.Add((row, title, match.Groups["name"].Value));
                }
            }

            if (candidates.Select(c => c.Credit).Distinct().Count() >= 3)
            {
                foreach (var (row, title, _) in candidates)
                {
                    credits[row] = title;
                }
            }
        }

        return parser
            .Names.Select(n =>
                credits.TryGetValue(n, out var title)
                    ? new NameClaim(
                        n.Track,
                        title,
                        n.Support with
                        {
                            Reason =
                                n.Support.Reason
                                + " The list regularly credits an artist in parentheses. The printed list retains that credit.",
                        },
                        n.Basis
                    )
                    : n
            )
            .Concat(model.Names);
    }

    [GeneratedRegex(
        @"\s+\((?<name>(?!Part |Pt\.? )\p{Lu}\p{Ll}[\p{L}.'’\-]*(?: \p{Lu}\p{Ll}[\p{L}.'’\-]*){0,2})\)$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex PossibleCredit();

    // "Untitled #12" on track 17 can be the actual name of a composition.
    // Keep it when the sheet independently repeats the designation. A
    // counter generated from the track number is still a gap.
    private static bool HasPrintedName(RecordingTrack track, IReadOnlyList<RecordingLine> lines)
    {
        // A tag like “Suite II - Track 1” can distinguish several cuts
        // of the same work. The generic suffix alone looks unnamed after
        // title parsing. Preserve the work when both sources identify it.
        if (NumberedWork().Match(track.File.Title) is { Success: true } match)
        {
            var work = match.Groups["name"].Value;
            return RecordingFileNames
                    .Compact(track.File.Name)
                    .StartsWith(RecordingFileNames.Compact(work), StringComparison.Ordinal)
                && lines.Any(line => EvidenceText.ContainsWords(line.Text, work));
        }

        const string prefix = "untitled ";
        return track.Key.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(track.Key.AsSpan(prefix.Length), out var number)
            && number != track.Position
            && number != track.Code?.Number
            && lines.Any(line => EvidenceText.ContainsWords(line.Text, track.Key));
    }

    [GeneratedRegex(
        @"^(?<name>(?!(?:dis[ck]|cd|set|vol(?:ume)?|track)\b)\p{L}.{0,80} (?:[0-9]+|[IVX]+))\s+-\s+track\s+\d+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex NumberedWork();

    // Distinct names decide ties. Keep every citation so that an original
    // audio tag can corroborate a name already supplied by a stronger source.
    private static (NameClaim Best, bool Disputed) ChooseName(
        IReadOnlyList<NameClaim> choices,
        IReadOnlyList<NameClaim> candidates,
        RecordingTitles titles,
        bool unnamed
    )
    {
        var best = choices[0];
        var tied = choices.TakeWhile(c => c.Basis == best.Basis).ToArray();
        // Choices already group whole songs and aliases. A possible
        // typo isn't enough to pick "Fire" over "Five" in a tie.
        var disputed = tied.Length > 1;
        if (
            disputed
            && tied.Where(c => c.Parsed.Parts.Count > 1).ToArray() is [var chain]
            && tied.All(c =>
                TitleNormalizer.Normalize(c.Title) == TitleNormalizer.Normalize(chain.Title)
            )
        )
        {
            // A plain-text list can lose the segue delimiter. The
            // other list names the same words and shows the split.
            best = chain;
            disputed = false;
        }

        if (
            disputed
            && unnamed
            && candidates.FirstOrDefault(c => c.Basis == LinkBasis.OriginalTag) is { } original
            && tied.Any(c => titles.SameSongs(c.Parsed, original.Parsed))
        )
        {
            // Two different lists can both fit the files. An independently
            // named original can distinguish them for this track alone.
            best = original with
            {
                Support = original.Support with
                {
                    Reason =
                        "The lists disagree. The linked original has the same duration and confirms this name on one list.",
                },
            };
            disputed = false;
        }

        return (best, disputed);
    }

    private static PlayableTrack ResolveTitle(
        RecordingMaterial material,
        RecordingTrack track,
        IEnumerable<NameClaim> proposals,
        IReadOnlyList<PrintedSong> printed,
        List<Conflict> review
    )
    {
        var file = track.File;
        var titles = material.Titles;
        var title =
            track.NeedsTitle && !HasPrintedName(track, material.Lines)
                ? null
                : track.NameFromFile ?? file.Title;
        var action =
            title == null ? TitleAction.LeaveUnnamed
            : track.NameFromFile != null ? TitleAction.ReadFilename
            : TitleAction.Keep;
        Support? support =
            action == TitleAction.ReadFilename
                ? new(
                    Confidence.Exact,
                    "The filename gives the song after its track number.",
                    new(file.Name, 0, file.Title)
                )
                : null;
        HeadingMatch? placement = null;
        var candidates = proposals
            .Where(c => !track.IsSeriesCaption || titles.Key(c.Parsed) != track.Identity)
            .Where(c => !track.RepeatsFilename(c.Title))
            .OrderByDescending(c => c.Basis)
            .ToList();
        var choices = candidates.DistinctBy(c => titles.Key(c.Parsed)).ToList();
        if (choices.Count > 0)
        {
            var (best, disputed) = ChooseName(choices, candidates, titles, title == null);
            var expansion =
                track.Parsed.Parts.Count == 1
                && track.Key.Contains("medley", StringComparison.Ordinal)
                && best.Parsed.Parts.Count > 1;
            var fromName =
                track.NameFromFile != null
                && (
                    track.Identity == titles.Key(best.Parsed) || track.FileAbbreviation(best.Parsed)
                );

            var shifted =
                !disputed
                && title != null
                && !fromName
                && !expansion
                && choices.Count == 1
                && track.Identity != titles.Key(best.Parsed)
                && best.Basis is LinkBasis.Timing or LinkBasis.FileCode
                && RecordingTitlePolicy.IsShift(
                    track.Parsed,
                    track.Position,
                    material.Playback.Length,
                    best.Basis.OpeningFileMatch(),
                    printed,
                    titles
                );

            if (!disputed && (title == null || expansion || fromName || shifted))
            {
                action =
                    shifted ? TitleAction.CorrectShift
                    : expansion ? TitleAction.ExpandMedley
                    : fromName ? TitleAction.ReadFilename
                    : TitleAction.FillGap;
                title = best.Title;
                support = best.Support;
                placement = best.Basis.OpeningFileMatch();
            }

            var selected =
                disputed && title == null ? null
                : support == best.Support ? titles.Key(best.Parsed)
                : track.Identity;
            foreach (var other in choices.Where(c => titles.Key(c.Parsed) != selected))
            {
                review.Add(
                    new(
                        "title",
                        track.Position,
                        title,
                        other.Title,
                        disputed && title == null
                            ? "Two lists place different names here with the same support. The file stays unnamed."
                            : "The sources give different names for this file.",
                        other.Support.Evidence
                    )
                );
            }
        }

        if (track.SeriesTitle is { } suffix && (choices.Count == 0 || action == TitleAction.Keep))
        {
            title = suffix;
            action = TitleAction.ReadFilename;
            support = new Support(
                Confidence.Likely,
                "The filename includes this title after its track number.",
                new Evidence(file.Name, 0, file.Name)
            );
        }

        return new(
            track.Position,
            file.Name,
            file.Seconds,
            title,
            file.Title,
            action,
            titles.Parts(
                title == null ? null
                : support == null ? track.Parsed
                : TitleParser.Parse(title)
            ),
            support
        )
        {
            Placement = placement,
        };
    }

    // A summary can identify the opening song but find its name on
    // a stale tag. Prefer an independently aligned track sheet that
    // places that song and names a different song at the tagged file.
    private static StartClaim LocateHeading(
        StartClaim start,
        IReadOnlyList<NameClaim> names,
        RecordingTitles titles
    )
    {
        if (start.OpeningSong == null)
        {
            return start;
        }

        var aligned = names.Where(n => n.Basis.PlacesFile()).ToArray();
        var placements = aligned
            .Where(n => titles.Key(n.Parsed) == start.OpeningSong)
            .DistinctBy(n => n.Track)
            .ToArray();
        if (
            placements is not [var opener]
            || opener.Track == start.Position
            || !aligned.Any(n =>
                n.Track == start.Position
                && n.Support.Evidence.Source == opener.Support.Evidence.Source
            )
        )
        {
            // A tag and the sheet it came from can agree on the wrong
            // opener. If a timed original file contradicts that tag,
            // prefer another explicit heading when there is one.
            if (
                start.Explicit
                && aligned.Any(n =>
                    n.Track == start.Position
                    && n.Basis == LinkBasis.FileReport
                    && titles.Key(n.Parsed) != start.OpeningSong
                )
            )
            {
                return start with { Basis = StartBasis.DisputedHeading };
            }
            return start;
        }

        // The same sheet can locate a lead-in when the tag on that
        // file already names the opening song.
        var lead = aligned.FirstOrDefault(n =>
            n.Track == opener.Track - 1
            && n.Support.Evidence.Source == opener.Support.Evidence.Source
            && RecordingTrack.IsLeadIn(
                RecordingTrack.TitleKey(n.Parsed),
                n.Parsed.Parts.All(p => p.Hint == PartHint.Noise)
            )
        );
        if (lead != null && !start.Label.StartsWith("Encore", StringComparison.Ordinal))
        {
            return new StartClaim(
                start.Label,
                lead.Track,
                lead.Support with
                {
                    Reason =
                        $"The numbered list places {lead.Title} immediately before {opener.Title}. The tags are offset.",
                },
                StartBasis.LocatedHeading,
                HeadingMatch: opener.Basis.OpeningFileMatch() ?? start.HeadingMatch
            );
        }

        return new StartClaim(
            start.Label,
            opener.Track,
            opener.Support with
            {
                Reason =
                    $"The heading names {opener.Title}. A separate list places it here and gives file {start.Position} a different name.",
            },
            StartBasis.Summary
        );
    }
}
