using System;
using System.Collections.Generic;
using System.Linq;

namespace Relisten.Normalization.Recordings;

/// First locate independently identifiable rows. Only fill a span by counting if
/// both ends agree and there is no evidence of a split, gap or missing file.
internal sealed partial class SheetAlignment
{
    private readonly RecordingTrack[] tracks;
    private readonly RecordingMaterial material;
    private readonly TrackCode?[] codes;
    private readonly Dictionary<int, FileLink> links = [];
    private readonly HashSet<int> placed = [];
    private readonly List<SheetEntry> entries;

    public bool FromParagraphs { get; }
    public bool HasListHeading { get; }
    public IReadOnlyList<SheetEntry> Entries => entries;
    public IReadOnlyDictionary<int, FileLink> Links => links;

    public SheetAlignment(
        RecordingMaterial material,
        TrackSheet sheet,
        IReadOnlyDictionary<int, NameClaim> report
    )
    {
        this.material = material;
        tracks = material.Tracks;
        codes = material.Codes;
        entries = sheet.Entries;
        FromParagraphs = sheet.FromParagraphs;
        // An explicit list can establish the song order even when a
        // missing cut prevents us from placing any of its songs.
        HasListHeading =
            entries.Count >= 3
            && material.Line(entries[0].Line.Id - 1) is { } previous
            && previous.Evidence.Source == sheet.Source
            && SheetNotation.ListTitle().IsMatch(previous.Text);

        if (FromParagraphs)
        {
            MatchParagraphs();
            return;
        }

        if (MatchRepeatedList())
        {
            return;
        }

        MatchTimes();
        MatchFileReport(report);

        if (material.CassetteNumbers is { } numbers)
        {
            MatchCassetteSides(numbers);
            MatchTitles();
            return;
        }

        if (MatchNumberedSets() || MatchSoundcheckDisc() || MatchMissingOpening())
        {
            return;
        }

        MatchSkippedNumber(sheet, material.Sheets);

        // A tag that joins two songs can also be a tagging error. Check
        // for a run of shifted tags ending at a blank before trusting it.
        MatchDroppedTag();
        MatchJoinedSongs();

        MatchRevisedNumbering();
        MatchFileNumbers(material.Input.Date);
        MatchTagOmissions();
        MatchTitles();

        MatchBlocks(useSet: true);
        MatchBlocks(useSet: false);
        MatchFirstDisc();
        if (!material.Interleaved)
        {
            MatchCompleteList();
        }

        MatchGaps();
    }

    // "07. Encore:" can occupy a file of its own. A standalone heading
    // between tracks has no such implication, even beside a short file.
    public bool IsNumberedEncoreBreak(int index, FileLink link)
    {
        var entry = entries[index];
        return entry is { Title: null, Code: not null, Heading.IsEncore: true }
            && entry.Heading.Line == entry.Line
            && SheetNotation.IsStandaloneHeading(
                SheetNotation.Numbered().Replace(entry.Line.Text, "")
            )
            && link.Basis.PlacesFile()
            && ShortBreak(link.Position - 1)
            && tracks[link.Position - 1].NeedsTitle
            && links.TryGetValue(index + 1, out var next)
            && next.Position == link.Position + 1
            && entries[index + 1].Title != null;
    }

    // A heading may point into a reordered list when its opener is independently
    // identifiable. A positional guess between two known songs cannot do that.
    public bool IdentifiesOutOfOrder(int index, FileLink opener) =>
        opener.Basis is LinkBasis.FileCode or LinkBasis.Timing or LinkBasis.SoundcheckDisc
        || opener.Basis == LinkBasis.TaggedTitle
            && links.TryGetValue(index + 1, out var next)
            && next.Basis == LinkBasis.TaggedTitle
            && next.Position == opener.Position + 1
        || entries.Count == tracks.Length
            && placed.Count == tracks.Length
            && (
                opener.Basis is LinkBasis.Number or LinkBasis.NumberOrder
                || opener.Basis == LinkBasis.TaggedTitle
                    && (material.OutOfOrder(opener.Position) || codes[opener.Position - 1] == null)
            );

    // A heading can place a jump more precisely than it can place a
    // song. "Disc 2: Set 2" followed by track 1 still locates the set
    // if the sheet skips an unnamed file later on the same disc.
    public int? OpeningDiscPosition(SheetEntry row)
    {
        if (
            row is not { Heading: { } heading, Code.Number: 1 }
            || SheetNotation.OpeningDisc(heading.Line.Text) is not int disc
        )
        {
            return null;
        }

        var files = tracks.Where(t => t.Code?.Disc == disc).ToArray();
        return
            files.Length >= 2 && files.Select((t, i) => t.Code?.Number == i + 1).All(match => match)
            ? files[0].Position
            : null;
    }

    // Within one sheet the first successful match owns both the row and
    // the playback position. Only MatchJoinedSongs can assign multiple
    // rows to the same file. Competing sheets are resolved afterwards.
    private void Link(int index, int position, LinkBasis basis, Evidence? reportRow = null)
    {
        var entry = entries[index];
        if (
            links.ContainsKey(index)
            || placed.Contains(position)
            || SheetNotation.MissingCue().IsMatch(entry.Line.Text)
        )
        {
            return;
        }

        var anchored =
            basis is LinkBasis.TaggedTitle or LinkBasis.Timing or LinkBasis.TrackTags
            || entry.Seconds.HasValue && TimeAgrees(entry, position - 1);

        // Matching the counts cannot bridge a missing file. Numbered
        // placements can still leave the missing song in its proper slot.
        var counted =
            basis is LinkBasis.CompleteList or LinkBasis.BetweenSongs or LinkBasis.SectionCount;
        if (counted && !anchored && entry.Code == null && material.FollowsGap(position))
        {
            return;
        }

        // A verified numbering change explains a difference in the codes.
        // For all other matches, even a timing match, check explicit codes.
        var renumbered =
            basis
            is LinkBasis.ContinuedNumbering
                or LinkBasis.FileReport
                or LinkBasis.SkippedNumber;
        if (!renumbered)
        {
            var contradicts = anchored
                ? entry.Code?.Contradicts(codes[position - 1]) == true
                : material.ContradictsPosition(entry.Code, position);
            if (contradicts)
            {
                return;
            }
        }

        placed.Add(position);
        links.Add(index, new(position, basis, reportRow));
    }

    private bool TimeAgrees(SheetEntry entry, int fileIndex) =>
        entry.Seconds == null
        || Math.Abs((long)tracks[fileIndex].File.Seconds - entry.Seconds.Value) <= 2;

    private bool ShortBreak(int index) => tracks[index].File.Seconds is > 0 and <= 150;

    // T101, T102 ... T201 is another way to write d1t01, d1t02 ... d2t01.
    // Only use it when every number in every block fits the same pattern.
    private static (int? Disc, int? Number) DiscNumber(TrackCode? value) =>
        value switch
        {
            { Disc: null, Set: null, Number: >= 101 } code => (
                code.Number / 100,
                code.Number % 100
            ),
            { } code => (code.Disc ?? code.Set, code.Number),
            _ => (null, null),
        };

    private void MatchTimes()
    {
        var timed = entries.Select((e, i) => (e, i)).Where(v => v.e.Seconds.HasValue).ToArray();
        if (timed.Length == tracks.Length && timed.Select((v, i) => TimeAgrees(v.e, i)).All(b => b))
        {
            for (var i = 0; i < tracks.Length; i++)
            {
                Link(timed[i].i, i + 1, LinkBasis.Timing);
            }
            return;
        }

        MatchTimesInFileNumberOrder();

        // A missing value can shift the times column without moving the
        // songs. When the numbering agrees throughout and most times fit,
        // an isolated run of durations must not pull a song one file early.
        if (
            entries.Count == tracks.Length
            && MatchesTimedBlock(Enumerable.Range(0, entries.Count).ToArray(), tracks)
        )
        {
            for (var i = 0; i < entries.Count; i++)
            {
                var timedMatch = entries[i].Seconds.HasValue && TimeAgrees(entries[i], i);
                Link(i, i + 1, timedMatch ? LinkBasis.Timing : LinkBasis.AlignedNumber);
            }
            return;
        }

        // One similar duration alone cannot place a song. Require a unique run.
        for (var i = 0; i + 2 < timed.Length; i++)
        {
            var matches = tracks
                .Where(t =>
                    t.Position + 2 <= tracks.Length
                    && TimeAgrees(timed[i].e, t.Position - 1)
                    && TimeAgrees(timed[i + 1].e, t.Position)
                    && TimeAgrees(timed[i + 2].e, t.Position + 1)
                )
                .Take(2)
                .ToArray();
            if (matches.Length == 1)
            {
                for (var j = 0; j < 3; j++)
                {
                    Link(timed[i + j].i, matches[0].Position + j, LinkBasis.Timing);
                }
            }
        }
    }

    // Archive can play t1, t10, t2 while the taper lists t1, t2, ... t10.
    // Require a complete disc and matching times throughout. Keep the playback
    // order intact and point each printed row at its actual file.
    private void MatchTimesInFileNumberOrder()
    {
        var discs = tracks.Where(t => t.Code?.Disc != null).ToLookup(t => t.Code!.Value.Disc);
        foreach (
            var disc in entries
                .Select((entry, index) => (entry, index))
                .GroupBy(row => row.entry.Disc)
        )
        {
            if (disc.Key == null || disc.Count() < 3 || disc.Any(r => r.entry.Seconds == null))
            {
                continue;
            }

            var files = discs[disc.Key].OrderBy(t => t.Code!.Value.Number).ToArray();
            var rows = disc.ToArray();
            if (
                files.Length != rows.Length
                || files
                    .Where(
                        (file, i) =>
                            file.Code!.Value.Number != i + 1
                            || rows[i].entry.Code is { } code && code.Number != i + 1
                            || !TimeAgrees(rows[i].entry, file.Position - 1)
                    )
                    .Any()
            )
            {
                continue;
            }

            for (var i = 0; i < files.Length; i++)
            {
                Link(rows[i].index, files[i].Position, LinkBasis.Timing);
            }
        }
    }

    // A typed list and the tags made from it can both skip a song. Require
    // two consecutive names in the timed report to override a printed code.
    private void MatchFileReport(IReadOnlyDictionary<int, NameClaim> report)
    {
        if (report.Count < 2)
        {
            return;
        }

        var names = report.ToDictionary(p => p.Key, p => material.Titles.Key(p.Value.Parsed));
        var pairs = names
            .Keys.Where(p => names.ContainsKey(p + 1))
            .ToLookup(p => (names[p], names[p + 1]));
        for (var i = 0; i + 1 < entries.Count; i++)
        {
            var first = entries[i].Key;
            var next = entries[i + 1].Key;
            if (
                entries[i].Code == null
                || entries[i + 1].Code == null
                || first.Length == 0
                || next.Length == 0
                || first == next
                || pairs[(first, next)].ToArray() is not [var position]
                || !CanPlace(i, position)
                || !CanPlace(i + 1, position + 1)
            )
            {
                continue;
            }

            Link(i, position, LinkBasis.FileReport, report[position].Support.Evidence);
            Link(i + 1, position + 1, LinkBasis.FileReport, report[position + 1].Support.Evidence);
        }

        bool CanPlace(int index, int position) =>
            TimeAgrees(entries[index], position - 1)
            && !SheetNotation.MissingCue().IsMatch(entries[index].Line.Text)
            && (
                links.TryGetValue(index, out var link)
                    ? link.Position == position
                    : !placed.Contains(position)
            );
    }
}
