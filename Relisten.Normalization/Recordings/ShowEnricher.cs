using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Titles;
using Relisten.Normalization.Venues;

namespace Relisten.Normalization.Recordings;

/// Relisten's artist and show IDs delimit the search. The item result must be
/// the first pass on an archive.org recording. Never feed native sets into this pass.
public sealed record ArchiveTake(
    int ArtistId,
    int ShowId,
    RecordingResult Item,
    RecordingTitles? Titles = null
);

/// Produces a separate result in input order. Every comparison uses the original
/// item results so corroboration cannot spread transitively through a third tape.
public static partial class ShowEnricher
{
    public static RecordingResult[] Enrich(IReadOnlyList<ArchiveTake> recordings)
    {
        var groups = recordings.ToLookup(r => (r.ArtistId, r.ShowId));
        return recordings
            .Select(target =>
            {
                if (target.ArtistId <= 0 || target.ShowId <= 0)
                {
                    throw new ArgumentException(
                        "Expected a Relisten artist and show for each recording."
                    );
                }

                var peers = groups[(target.ArtistId, target.ShowId)]
                    .Select(r => r.Item)
                    .Where(peer => CanCompare(target.Item, peer))
                    .OrderBy(peer => peer.Identifier, StringComparer.Ordinal);
                return Fill(target.Item, peers, target.Titles ?? RecordingTitles.TextOnly);
            })
            .ToArray();
    }

    /// A date mismatch can link a transfer to a different concert. A
    /// compilation can have a perfectly valid date for the radio broadcast.
    public static string? ComparisonIssue(RecordingResult item)
    {
        if (
            item.Review.Any(r => r.Field == "date")
            || !DateOnly.TryParseExact(
                item.Date,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out _
            )
        )
        {
            return "The performance date is missing or disputed.";
        }

        return
            Compilation().IsMatch(item.Identifier)
            || item.Sets.Any(s => s.Label.Equals("Filler", StringComparison.OrdinalIgnoreCase))
            ? "The item may contain several shows."
            : null;
    }

    [GeneratedRegex(
        @"(?:compilation|from[._ -]*the[._ -]*archives|(?:^|[._ -])fta(?:$|[._ -]))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Compilation();

    private static bool CanCompare(RecordingResult target, RecordingResult peer)
    {
        if (
            target.Identifier == peer.Identifier
            || target.Date != peer.Date
            || ComparisonIssue(target) != null
            || ComparisonIssue(peer) != null
        )
        {
            return false;
        }

        // Two shows can share a calendar day. Conflicting performance
        // labels or states rule the pair out before comparing any music.
        var here = VenueNormalizer.ParseLocation(target.Location);
        var there = VenueNormalizer.ParseLocation(peer.Location);
        if (
            here is { Trusted: true }
            && there is { Trusted: true }
            && (
                here.Country != there.Country
                || here.Region != null && there.Region != null && here.Region != there.Region
            )
        )
        {
            return false;
        }

        // A nearby town or an alternate room name alone is common.
        // Different cities and different venues together can mean two shows.
        if (
            here is { Trusted: true }
            && there is { Trusted: true }
            && here.Key != there.Key
            && target.Venue != null
            && peer.Venue != null
            && !ConcertHeader.Agrees("venue", target.Venue, peer.Venue)
        )
        {
            return false;
        }

        return Performance(target).SetEquals(Performance(peer));
    }

    private static HashSet<string> Performance(RecordingResult recording) =>
        ShowLabel()
            .Matches(recording.Identifier)
            .Select(m => m.Groups[1].Value)
            .Concat(
                recording
                    .Sets.Where(s => s.Label is "Early Show" or "Late Show")
                    .Select(s => s.Label.Split(' ')[0])
            )
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(
        @"(?:^|[._ -])(early|late)(?:show)?(?=$|[._ -])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex ShowLabel();

    private sealed record Candidate(
        int Index,
        SongPart[] Parts,
        bool FromTags,
        string Key,
        Support Support,
        bool StartsEncore
    )
    {
        public string Title =>
            string.Concat(
                Parts.Select(
                    (part, i) =>
                        (
                            i == 0 ? ""
                            : Parts[i - 1].SegueAfter ? " > "
                            : " / "
                        ) + part.Title
                )
            );
    }

    private sealed record Placement(int Here, int There, string Reason, int Count = 1);

    private static RecordingResult Fill(
        RecordingResult target,
        IEnumerable<RecordingResult> peers,
        RecordingTitles titles
    )
    {
        var (names, starts) = CompareRecordings(target, peers, titles);
        if (names.Count == 0 && starts.Count == 0)
        {
            return target;
        }

        var review = target.Review.ToList();
        var tracks = target.Tracks.ToArray();
        var selected = ApplyAgreedNames(tracks, names, review);
        CheckPrintedOrder(target, tracks, titles, review);

        var item = selected.FirstOrDefault(c => c.StartsEncore) is { } encore
            ? MoveEncore(target, encore, titles, review)
            : target;
        return item with
        {
            Tracks = tracks,
            Review = review,
            Setlist = titles.AttachKnownFiles(item.Setlist, tracks),
            Sets = ReconcileStarts(item.Sets, starts, review),
        };
    }

    private static (List<Candidate>, List<SetStart>) CompareRecordings(
        RecordingResult target,
        IEnumerable<RecordingResult> peers,
        RecordingTitles titles
    )
    {
        var names = new List<Candidate>();
        var starts = new List<SetStart>();
        foreach (var peer in peers)
        {
            var links = Align(target.Tracks, peer.Tracks);
            MatchLastLine(target, peer, links, titles);
            var ending = LastEncore(target, peer);
            if (ending != null)
            {
                links.Add(ending);
            }

            foreach (var link in links)
            {
                if (
                    target.Tracks[link.Here].Title == null
                    && BorrowName(peer, link, link == ending, titles) is { } name
                )
                {
                    names.Add(name);
                }
            }

            starts.AddRange(OtherStarts(target, peer, links, titles));
        }

        return (names, starts);
    }

    private static Candidate? BorrowName(
        RecordingResult peer,
        Placement link,
        bool encore,
        RecordingTitles titles
    )
    {
        var sources = peer.Tracks.Skip(link.There).Take(link.Count).ToArray();
        if (sources.Any(t => SongKey(t) == null || Disputed(peer, t, titles)))
        {
            return null;
        }

        var donor = sources[0];
        var evidence = donor.Support?.Evidence ?? new Evidence(donor.File, 0, donor.OriginalTitle);
        var support = new Support(
            Confidence.Likely,
            link.Reason,
            evidence,
            peer.Identifier,
            sources.Select(s => s.Position).ToArray()
        );
        var key = string.Join("|", sources.Select(SongKey));
        return new(
            link.Here,
            sources.SelectMany(s => s.Parts).ToArray(),
            sources.All(t => t.Support == null),
            key,
            support,
            encore
        );
    }

    // Matching lengths identify the cut. They cannot decide between
    // different songs on the tag and the donor's own sheet. Spelling
    // differences and a longer credit can still describe the same song.
    private static bool Disputed(RecordingResult peer, PlayableTrack track, RecordingTitles titles)
    {
        foreach (
            var conflict in peer.Review.Where(c => c.Field == "title" && c.Track == track.Position)
        )
        {
            var tag = TitleParser.Parse(
                track.Title!,
                track.Support == null ? track.Position : null
            );
            var alternative = TitleParser.Parse(conflict.Proposed);
            if (titles.SameSongs(tag, alternative) || titles.PossibleSpelling(tag, alternative))
            {
                continue;
            }

            if (!CompatibleNames(track.Parts, titles.Parts(alternative)))
            {
                return true;
            }
        }
        return false;
    }

    private static List<Candidate> ApplyAgreedNames(
        PlayableTrack[] tracks,
        List<Candidate> names,
        List<Conflict> review
    )
    {
        var accepted = new List<Candidate>();
        foreach (var group in names.GroupBy(n => n.Index))
        {
            var choices = group.DistinctBy(c => c.Key).ToArray();
            // An explicitly disputed placement is stronger evidence than
            // an empty tag. A transfer can repeat one of the disputed lists.
            var disputedHere = review.Any(c => c.Field == "title" && c.Track == group.Key + 1);
            if (choices.Length > 1 || disputedHere)
            {
                foreach (var choice in choices)
                {
                    review.Add(
                        new(
                            "title",
                            group.Key + 1,
                            null,
                            choice.Title,
                            disputedHere
                                ? "This tape already has conflicting names here. The other recording is a suggestion only."
                                : "The other recordings disagree.",
                            choice.Support.Evidence,
                            choice.Support.OtherIdentifier
                        )
                    );
                }
                continue;
            }

            var selected = group
                .OrderByDescending(c => c.StartsEncore)
                .ThenByDescending(c => c.FromTags)
                .First();
            tracks[group.Key] = tracks[group.Key] with
            {
                Title = selected.Title,
                Action = TitleAction.FillGap,
                Parts = selected.Parts,
                Support = selected.Support,
            };
            accepted.Add(selected);
        }

        return accepted;
    }

    // Move the jump and printed link together. Leave the existing audio
    // tag in place so the reviewer can see the original disagreement.
    private static RecordingResult MoveEncore(
        RecordingResult item,
        Candidate encore,
        RecordingTitles titles,
        List<Conflict> review
    )
    {
        var sets = item.Sets.ToArray();
        var previous = sets[^1].StartTrack;
        var position = encore.Index + 1;
        sets[^1] = new SetStart("Encore", position, encore.Support);
        var list = item
            .Setlist.Select(song =>
                song.Track == previous
                && song.Section == "Encore"
                && titles.SameSongs(song.Title, encore.Title)
                    ? song with
                    {
                        Track = position,
                    }
                    : song
            )
            .ToArray();

        review.Add(
            new(
                "section",
                previous,
                $"File {previous}",
                $"File {position}",
                $"The encore tag appears early. This version keeps the tag and moves the jump to file {position}.",
                encore.Support.Evidence,
                encore.Support.OtherIdentifier
            )
        );
        return item with { Sets = sets, Setlist = list };
    }

    private static SetStart[] ReconcileStarts(
        IReadOnlyList<SetStart> original,
        List<SetStart> starts,
        List<Conflict> review
    )
    {
        var sets = original.ToList();
        foreach (
            var start in starts.DistinctBy(s => (s.Label, s.StartTrack, s.Support?.OtherIdentifier))
        )
        {
            var existing = original.FirstOrDefault(s => s.StartTrack == start.StartTrack);
            if (
                existing != null
                || starts.Any(other =>
                    other.Label == start.Label && other.StartTrack != start.StartTrack
                    || other.StartTrack == start.StartTrack && other.Label != start.Label
                )
            )
            {
                review.Add(
                    new(
                        "section",
                        start.StartTrack,
                        existing?.Label,
                        start.Label,
                        "The recordings disagree about the jump.",
                        start.Support!.Evidence,
                        start.Support.OtherIdentifier
                    )
                );
                continue;
            }

            if (sets.All(s => s.StartTrack != start.StartTrack))
            {
                sets.Add(start);
            }
        }

        if (sets.Count > 0 && sets.All(s => s.StartTrack != 1))
        {
            sets.Add(new SetStart("Set 1", 1, null));
        }

        return sets.OrderBy(s => s.StartTrack).ToArray();
    }

    // Timing can establish which file corresponds to the other recording
    // without establishing which title is right. When two named neighbors
    // isolate one disputed song, keep both readings for review.
    private static void CheckPrintedOrder(
        RecordingResult original,
        PlayableTrack[] tracks,
        RecordingTitles titles,
        List<Conflict> review
    )
    {
        var list = original.Setlist;
        if (list.Count < 3 || tracks.All(t => t.Support?.OtherIdentifier == null))
        {
            return;
        }

        var linked = titles.AttachKnownFiles(list, tracks);
        for (var i = 1; i + 1 < list.Count; i++)
        {
            var printed = list[i];
            if (
                linked[i].Track != null
                || list[i - 1].Section != printed.Section
                || list[i + 1].Section != printed.Section
                || linked[i + 1].Track is not int right
                || right < 3
            )
            {
                continue;
            }

            var before = tracks[right - 3];
            var proposed = tracks[right - 2];
            if (
                proposed.Support?.OtherIdentifier == null
                || proposed.Parts.Count != 1
                || before.Title == null
                || !OverlappingTitle(before.Title, list[i - 1].Title)
                || OverlappingTitle(proposed.Title!, printed.Title)
                || printed.Title.Contains('>')
            )
            {
                continue;
            }

            var why =
                $"Between the same two songs this tape lists “{printed.Title}” and the other recording lists “{proposed.Title}”.";
            review.Add(new("title", proposed.Position, null, printed.Title, why, printed.Evidence));
            review.Add(
                new(
                    "title",
                    proposed.Position,
                    null,
                    proposed.Title!,
                    "The printed list on this tape disagrees.",
                    proposed.Support.Evidence,
                    proposed.Support.OtherIdentifier
                )
            );
            tracks[right - 2] = original.Tracks[right - 2];
        }
    }

    // The best heading on one tape can still be disputed. A second tape
    // supplies no independent evidence about which of those headings won.
    private static bool DisputedSection(RecordingResult tape, string label, int position) =>
        tape.Review.Any(c =>
            c.Field == "section"
            && (c.Track == position || c.Proposed == label || c.Current == label)
        );

    private static IEnumerable<SetStart> OtherStarts(
        RecordingResult target,
        RecordingResult peer,
        List<Placement> links,
        RecordingTitles titles
    )
    {
        foreach (var start in peer.Sets)
        {
            if (
                start.StartTrack <= 1
                || start.Support == null
                || start.Support.OtherIdentifier != null
                || target.Sets.Any(s => s.Label == start.Label)
                || DisputedSection(peer, start.Label, start.StartTrack)
            )
            {
                continue;
            }

            var opener = start.StartTrack - 1;
            while (opener < peer.Tracks.Count && peer.Tracks[opener].IsLeadIn)
            {
                opener++;
            }

            var link = links.FirstOrDefault(l => l.There == opener);
            if (
                link == null
                || SongKey(peer.Tracks[opener]) is not { } song
                || Disputed(peer, peer.Tracks[opener], titles)
                || SongKey(target.Tracks[link.Here]) is { } existing && song != existing
            )
            {
                continue;
            }

            var here = link.Here;
            while (here > 0 && target.Tracks[here - 1].IsLeadIn)
            {
                here--;
            }

            if (here > 0 && !DisputedSection(target, start.Label, here + 1))
            {
                yield return new(
                    start.Label,
                    here + 1,
                    new(
                        Confidence.Likely,
                        link.Reason,
                        start.Support.Evidence,
                        peer.Identifier,
                        [start.StartTrack]
                    )
                );
            }
        }
    }

    // Applause is often cut at different points on the last file. Allow
    // a looser time match only if the printed ending agrees independently
    // and the two preceding files are already aligned.
    private static void MatchLastLine(
        RecordingResult target,
        RecordingResult peer,
        List<Placement> links,
        RecordingTitles titles
    )
    {
        var here = target.Tracks;
        var there = peer.Tracks;
        if (
            here.Count < 3
            || there.Count < 3
            || here[^1].Title != null
            || here[^1].Seconds < 60
            || there[^1].Title is not { } title
            || target.Setlist.LastOrDefault() is not { Track: null } last
            || !titles.SameSongs(last.Title, title)
            || Math.Abs(here[^1].Seconds - there[^1].Seconds) > here[^1].Seconds / 10
            || links.Any(p => p.Here == here.Count - 1 || p.There + p.Count == there.Count)
            || !links.Any(p => p.Here == here.Count - 2 && p.There == there.Count - 2)
            || !links.Any(p => p.Here == here.Count - 3 && p.There == there.Count - 3)
        )
        {
            return;
        }

        links.Add(
            new(
                here.Count - 1,
                there.Count - 1,
                $"The last printed song matches the other tape’s closer ({here[^1].Seconds}s here, {there[^1].Seconds}s there). Both preceding files line up."
            )
        );
    }

    // Some tags follow a list that skips part of the performance. The
    // tagged encore then lands on an earlier song or a fragment of it.
    // Require the final song on both tapes and independent timing evidence.
    private static Placement? LastEncore(RecordingResult target, RecordingResult peer)
    {
        var here = target.Tracks;
        var there = peer.Tracks;
        if (
            here.Count < 5
            || there.Count < 4
            || here[^1].Title != null
            || here[^1].Seconds < 90
            || target.Sets.LastOrDefault() is not { Label: "Encore" } start
            || peer.Sets.LastOrDefault() is not { Label: "Encore" } other
            || DisputedSection(peer, other.Label, other.StartTrack)
            || DisputedSection(target, start.Label, start.StartTrack)
            || other.StartTrack < there.Count - 1
            || other.StartTrack == there.Count - 1 && !there[^2].IsLeadIn
            || SongKey(there[^1]) == null
        )
        {
            return null;
        }

        var gap = here.Count - start.StartTrack;
        var tagged = start.StartTrack - 1;
        if (
            gap is < 1 or > 2
            || tagged < 3
            || SongKey(here[tagged]) == null
            || !Compatible(here[tagged], there[^1])
            || here.Skip(start.StartTrack).Any(t => t.Title != null)
            || Math.Abs(here[^1].Seconds - there[^1].Seconds)
                > Math.Max(here[^1].Seconds, there[^1].Seconds) / 5
        )
        {
            return null;
        }

        var anchors = SharedSongs(here, there)
            .Where(p =>
                p.Here >= here.Count - 7
                && p.Here < tagged
                && p.There >= there.Count - 7
                && p.There < there.Count - 1
            )
            .TakeLast(3)
            .ToArray();
        if (
            anchors.Length != 3
            || anchors[^1].Here != tagged - 1
            || anchors[0].There >= anchors[1].There
            || anchors[1].There >= anchors[2].There
        )
        {
            return null;
        }

        var prior = there[anchors[^1].There];
        string reason;
        if (
            gap == 1
            && SongKey(here[^2]) == SongKey(there[^1])
            && Close((long)here[^3].Seconds + here[^2].Seconds, prior.Seconds)
            && anchors.Take(2).All(p => Close(here[p.Here].Seconds, there[p.There].Seconds))
        )
        {
            reason =
                $"The two preceding files together last {here[^3].Seconds + (long)here[^2].Seconds}s, matching {prior.Title} ({prior.Seconds}s) on the other recording.";
        }
        else if (gap == 1 && BetterAfterShift(here, there, anchors))
        {
            reason =
                "The three preceding songs match the other recording's times one file later than their tags.";
        }
        else if (gap == 2 && SameEnding(here, there, anchors))
        {
            reason =
                "The same songs end both tapes. Four of the last five file lengths match when the encore moves two files later.";
        }
        else
        {
            return null;
        }

        return new(
            here.Count - 1,
            there.Count - 1,
            $"{reason} The last file lasts {here[^1].Seconds}s and the other encore lasts {there[^1].Seconds}s."
        );
    }

    private static bool BetterAfterShift(
        IReadOnlyList<PlayableTrack> here,
        IReadOnlyList<PlayableTrack> there,
        (int Here, int There)[] anchors
    )
    {
        var before = 0L;
        var after = 0L;
        foreach (var (current, donor) in anchors)
        {
            var expected = there[donor].Seconds;
            var difference = Math.Abs(here[current + 1].Seconds - expected);
            if (expected < 60 || difference > expected * 0.12)
            {
                return false;
            }

            before += Math.Abs(here[current].Seconds - expected);
            after += difference;
        }

        return before >= after * 2 + 60;
    }

    // With two trailing blanks the tags may skip different songs. Require
    // the same closing sequence on the other tape, including the untagged
    // files, with a little room for applause before the encore.
    private static bool SameEnding(
        IReadOnlyList<PlayableTrack> here,
        IReadOnlyList<PlayableTrack> there,
        (int Here, int There)[] anchors
    )
    {
        if (
            there.Count < 5
            || here[^3].Parts is not [{ SongId: not null }]
            || SongKey(here[^3]) != SongKey(there[^1])
            || anchors[0].There != there.Count - 5
            || anchors[^1].There != there.Count - 2
            || anchors.Any(p => p.Here >= here.Count - (there.Count - p.There))
        )
        {
            return false;
        }

        for (var i = 1; i <= 5; i++)
        {
            var seconds = there[^i].Seconds;
            var tolerance = i == 2 ? 0.2 : 0.05;
            if (seconds < 60 || Math.Abs(here[^i].Seconds - seconds) > seconds * tolerance)
            {
                return false;
            }
        }

        return anchors.Count(p =>
                Math.Abs(here[p.Here].Seconds - there[p.There].Seconds)
                > there[p.There].Seconds * 0.15
            ) >= 2;
    }

    // A name or a timestamp can recur. Keep only unique windows. Match
    // locally so that a different track split doesn't shift the entire show.
    private static List<Placement> Align(
        IReadOnlyList<PlayableTrack> here,
        IReadOnlyList<PlayableTrack> there
    )
    {
        var anchors = SharedSongs(here, there);
        var links = new List<Placement>();
        for (var i = 1; i < anchors.Length; i++)
        {
            var left = anchors[i - 1];
            var right = anchors[i];
            var distance = right.Here - left.Here;
            if (distance != right.There - left.There || distance > 10)
            {
                continue;
            }

            // Two performances can share an opener and a closer. A different
            // song inside the interval invalidates that interval as a guide.
            if (
                Enumerable
                    .Range(1, distance - 1)
                    .Any(step =>
                        SongKey(here[left.Here + step]) is { } a
                        && SongKey(there[left.There + step]) is { } b
                        && a != b
                    )
            )
            {
                continue;
            }

            var reason =
                $"Both recordings have {here[left.Here].Title} and {here[right.Here].Title} in the same order.";
            links.Add(new(left.Here, left.There, reason));
            links.Add(new(right.Here, right.There, reason));
            for (var step = 1; step < distance; step++)
            {
                var a = here[left.Here + step];
                var b = there[left.There + step];
                if (
                    a.Seconds > 0
                    && b.Seconds > 0
                    && Math.Abs(a.Seconds - b.Seconds) <= Math.Max(12, b.Seconds * 0.1)
                )
                {
                    links.Add(
                        new(
                            left.Here + step,
                            left.There + step,
                            $"{reason} The files between them line up here ({a.Seconds}s and {b.Seconds}s)."
                        )
                    );
                }
            }
        }

        var otherRuns = Runs(there).ToArray();
        foreach (var left in Runs(here))
        {
            foreach (var right in otherRuns)
            {
                if (!SameRun(left, right))
                {
                    continue;
                }

                var reason =
                    $"The lengths of {Describe(left)} match {Describe(right)} on the other recording.";
                for (var k = 0; k < 3; k++)
                {
                    links.Add(new(left[k].Position - 1, right[k].Position - 1, reason));
                }
            }
        }

        var unique = links
            .DistinctBy(l => (l.Here, l.There))
            .GroupBy(l => l.Here)
            .Where(g => g.Count() == 1)
            .Select(g => g.Single())
            .GroupBy(l => l.There)
            .Where(g => g.Count() == 1)
            .Select(g => g.Single())
            .OrderBy(link => link.Here)
            .ToList();
        return [.. unique, .. MatchSplits(here, there, unique)];
    }

    // Between reliable matches, the same music may have different file
    // boundaries. Accept only a complete fit. A 1:many match can name
    // the whole file. A many:1 match cannot name individual fragments.
    private static IEnumerable<Placement> MatchSplits(
        IReadOnlyList<PlayableTrack> here,
        IReadOnlyList<PlayableTrack> there,
        List<Placement> anchors
    )
    {
        for (var i = 1; i < anchors.Count; i++)
        {
            var left = anchors[i];
            var prior = anchors[i - 1];
            if (
                left.Here != prior.Here + 1
                || left.There != prior.There + 1
                || !Close(here[left.Here].Seconds, there[left.There].Seconds)
                || !Close(here[prior.Here].Seconds, there[prior.There].Seconds)
            )
            {
                continue;
            }

            var end = i + 1 == anchors.Count;
            var right = end ? new Placement(here.Count, there.Count, "") : anchors[i + 1];
            int count = right.Here - left.Here - 1;
            int others = right.There - left.There - 1;
            if (
                count < 1
                || others < 1
                || count == others
                || Math.Max(count, others) > (end ? 4 : 12)
                || anchors.Any(a => a.There > left.There && a.There < right.There)
            )
            {
                continue;
            }

            var target = here.Skip(left.Here + 1).Take(count).ToArray();
            var source = there.Skip(left.There + 1).Take(others).ToArray();
            var groups = count < others ? Partition(target, source) : Partition(source, target);
            if (groups == null)
            {
                continue;
            }

            foreach (var (one, many) in groups)
            {
                if (count > others && many.Length > 1)
                {
                    continue;
                }

                var a = count < others ? one : many[0];
                var b = count < others ? many : [one];
                if (a.Title == null)
                {
                    var reason =
                        $"The file boundaries line up after file {left.Here + 1}. File {a.Position} lasts {a.Seconds}s. "
                        + $"The other recording has {Describe(b)} here.";
                    yield return new(a.Position - 1, b[0].Position - 1, reason, b.Length);
                }
            }
        }
    }

    private static List<(PlayableTrack One, PlayableTrack[] Many)>? Partition(
        PlayableTrack[] fewer,
        PlayableTrack[] more
    )
    {
        var result = new List<(PlayableTrack, PlayableTrack[])>();
        var start = 0;
        foreach (var single in fewer)
        {
            var stop = -1;
            var seconds = 0L;
            for (var i = start; i < more.Length && i < start + 4; i++)
            {
                seconds += more[i].Seconds;
                if (Close(single.Seconds, seconds))
                {
                    if (stop >= 0)
                    {
                        return null;
                    }

                    stop = i + 1;
                }
            }

            if (
                stop < 0
                || stop == start + 1
                    && SongKey(single) is { } a
                    && SongKey(more[start]) is { } b
                    && a != b
            )
            {
                return null;
            }

            result.Add((single, more[start..stop]));
            start = stop;
        }

        return start == more.Length ? result : null;
    }

    private static bool Close(long a, long b) =>
        Math.Min(a, b) >= 30 && Math.Abs(a - b) <= Math.Clamp(Math.Max(a, b) * 0.03, 3, 40);

    private static string Describe(PlayableTrack[] files) =>
        string.Join(", ", files.Select(f => $"#{f.Position} ({f.Seconds}s)"));

    // One taper can split out an encore break where another leaves it in
    // the applause. Only skip identified lead-ins, never an unnamed file.
    private static IEnumerable<PlayableTrack[]> Runs(IReadOnlyList<PlayableTrack> files)
    {
        var music = files.Where(f => !f.IsLeadIn).ToArray();
        for (var i = 0; i + 2 < music.Length; i++)
        {
            yield return music[i..(i + 3)];
        }
    }

    private static bool SameRun(PlayableTrack[] a, PlayableTrack[] b)
    {
        var error = 0.0;
        for (var k = 0; k < 3; k++)
        {
            var left = a[k];
            var right = b[k];
            var duration = Math.Max(left.Seconds, right.Seconds);
            var difference = Math.Abs(left.Seconds - right.Seconds);
            if (
                left.Seconds < 25
                || right.Seconds < 25
                || difference > Math.Max(3, duration * 0.08)
                || !Compatible(left, right)
            )
            {
                return false;
            }
            error += (double)difference / duration;
        }

        // Three similar long songs can line up despite different endings.
        // Require a distinctive shape for looser matches.
        var longest = a.Max(t => t.Seconds);
        var shortest = a.Min(t => t.Seconds);
        return longest > shortest
            && (error < 0.05 || error <= 0.12 && longest >= 300 && longest >= shortest * 1.3);
    }

    // Abbreviated tags can support a run of matching times. They cannot
    // establish identity on their own, or override two known song IDs.
    private static bool Compatible(PlayableTrack left, PlayableTrack right)
    {
        if (SongKey(left) is not { } x || SongKey(right) is not { } y || x == y)
        {
            return true;
        }

        return CompatibleNames(left.Parts, right.Parts);
    }

    private static bool CompatibleNames(
        IReadOnlyList<SongPart> left,
        IReadOnlyList<SongPart> right
    ) =>
        left is [var a]
        && right is [var b]
        && (a.SongId == null || b.SongId == null)
        && OverlappingTitle(a.Title, b.Title);

    private static bool OverlappingTitle(string a, string b)
    {
        var x = TitleNormalizer.Normalize(a);
        var y = TitleNormalizer.Normalize(b);
        var compact = x.Replace(" ", "");
        var other = y.Replace(" ", "");
        return compact == other
            || Math.Min(compact.Length, other.Length) >= 14
                && TitleGrouper.BoundedLevenshtein(compact, other, 1) <= 1
            || x.Contains(' ')
                && y.Contains(' ')
                && (EvidenceText.ContainsWords(x, y) || EvidenceText.ContainsWords(y, x));
    }

    private static (int Here, int There)[] SharedSongs(
        IReadOnlyList<PlayableTrack> here,
        IReadOnlyList<PlayableTrack> there
    )
    {
        var left = here.ToLookup(SongKey);
        var right = there.ToLookup(SongKey);
        return left.Where(g => g.Key != null && g.Count() == 1 && right[g.Key].Count() == 1)
            .Select(g => (Here: g.Single().Position - 1, There: right[g.Key].Single().Position - 1))
            .OrderBy(a => a.Here)
            .ToArray();
    }

    private static string? SongKey(PlayableTrack track)
    {
        if (track.Parts.Count == 0 || track.Support?.OtherIdentifier != null)
        {
            return null;
        }

        var key = string.Join(
            "|",
            track.Parts.Select(p => p.SongId?.Value ?? TitleNormalizer.Normalize(p.Title))
        );
        return key is "jam" or "intro" or "introduction" or "outro" or "unknown" or "" ? null : key;
    }
}
