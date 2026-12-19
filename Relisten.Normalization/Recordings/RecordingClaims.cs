using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

internal sealed record NameClaim(int Track, string Title, Support Support, LinkBasis Basis)
{
    public ParsedTitle Parsed { get; } = TitleParser.Parse(Title);
}

internal sealed record DetailClaim(string Field, string Value, Evidence Evidence)
{
    // Readers may or may not include the sentence-ending period. Keep
    // abbreviations like D.C. intact, and never change the cited text.
    public string Value { get; } =
        Field == "location" && Value is [.., not '.', _, '.'] ? Value[..^1] : Value;
}

internal sealed partial class RecordingClaims
{
    private readonly List<Conflict> _review = [];
    public IReadOnlyList<Conflict> Review => _review;
    private readonly List<ModelTitle> _proposals = [];
    public IReadOnlyList<ModelTitle> Proposals => _proposals;
    private readonly List<ModelSection> _sectionProposals = [];
    public IReadOnlyList<ModelSection> SectionProposals => _sectionProposals;
    private readonly List<NameClaim> _names = [];
    public IReadOnlyList<NameClaim> Names => _names;
    private readonly List<StartClaim> _starts = [];
    public IReadOnlyList<StartClaim> Starts => _starts;
    private readonly List<DetailClaim> _details = [];
    public IReadOnlyList<DetailClaim> Details => _details;
    private readonly List<PrintedSong> _setlist = [];
    public IReadOnlyList<PrintedSong> Setlist => _setlist;

    private readonly List<(string Label, string Key, Evidence Heading)> unplacedHeadings = [];

    public static RecordingClaims Parse(RecordingMaterial material)
    {
        var result = new RecordingClaims();
        var report = SheetFileReport
            .Read(material)
            .Concat(RetimedOriginals(material))
            .GroupBy(c => c.Track)
            .Where(g => g.Select(c => material.Titles.Key(c.Parsed)).Distinct().Count() == 1)
            .ToDictionary(g => g.Key, g => g.First());
        result._names.AddRange(report.Values);
        foreach (var (position, original, title) in material.OriginalTitles())
        {
            var support = new Support(
                Confidence.Exact,
                "archive.org links this MP3 to a named original with the same duration.",
                new(original.Name, 0, original.Title)
            );
            result._names.Add(new(position, title, support, LinkBasis.OriginalTag));
        }

        foreach (var sheet in material.Sheets)
        {
            var alignment = new SheetAlignment(material, sheet, report);
            result.AddSheet(alignment);
        }

        result.MatchUnplacedHeadings(material.Titles);
        result.ReadAudioEvidence(material);
        result.ReadBreakNotes(material);
        result.ReadFullVersions(material);

        result._details.AddRange(RecordingFacts.ReadLabels(material));
        result.CheckPrintedOrder(material);
        return result.InPlaybackOrder(material);
    }

    // An uploader can replace the originals after the MP3s were made.
    // In that case even an explicit tNN can describe a different cut.
    // Require three consecutive songs to agree on both title and duration
    // at the new positions before using those titles as a timed report.
    internal static IEnumerable<NameClaim> RetimedOriginals(RecordingMaterial material)
    {
        var tracks = material.Tracks;
        if (
            !tracks.Any(t =>
                t.File.Original is { } original
                && !RecordingTiming.SameAudio(original.Seconds, t.File.Seconds)
            )
        )
        {
            yield break;
        }

        var tagged = tracks
            .Where(t => !t.NeedsTitle && t.File.Seconds > 0 && t.Identity.Length > 0)
            .ToLookup(t => t.Identity);
        var previous = 0;
        var run = new List<NameClaim>();
        foreach (var track in tracks)
        {
            var original = track.File.Original;
            if (
                original == null
                || RecordingTiming.SameAudio(original.Seconds, track.File.Seconds)
                || tagged[material.Titles.Key(TitleParser.Parse(original.Title))]
                    .Where(t => RecordingTiming.SameAudio(t.File.Seconds, original.Seconds))
                    .Take(2)
                    .ToArray()
                    is not [var target]
            )
            {
                run.Clear();
                continue;
            }

            if (previous + 1 != target.Position)
            {
                run.Clear();
            }

            previous = target.Position;
            var support = new Support(
                Confidence.Exact,
                "Consecutive original files match the playable titles and durations at a different position.",
                new(original.Name, 0, original.Title)
            );
            run.Add(new(target.Position, original.Title, support, LinkBasis.FileReport));
            if (run.Count == 3)
            {
                yield return run[0];
                yield return run[1];
            }

            if (run.Count >= 3)
            {
                yield return run[^1];
            }
        }
    }

    // A missing tag can shift an otherwise ordered list. A different
    // problem is a set of tags shuffled across the recording. Repeated
    // reversals among unique songs make counting through a blank unsafe.
    private void CheckPrintedOrder(RecordingMaterial material)
    {
        const int minimumNamesForOrderCheck = 5;
        if (Names.Count < minimumNamesForOrderCheck || !material.Tracks.Any(t => t.NeedsTitle))
        {
            return;
        }

        var tagged = material
            .Tracks.Where(t => !t.NeedsTitle && !t.IsBreak && t.Identity.Length > 0)
            .GroupBy(t => t.Identity)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single().Position);
        var documents = Names.ToLookup(n => n.Support.Evidence.Source);
        foreach (var document in documents)
        {
            if (RepeatsTrackNumbers(document, material.Tracks))
            {
                foreach (var claim in document)
                {
                    WithholdPlacement(
                        claim,
                        "The same sequence of single words restarts at track 1 on each disc. These appear to be track numbers."
                    );
                }
                continue;
            }

            var order = document
                .OrderBy(n => n.Support.Evidence.Line)
                .GroupBy(n => material.Titles.Key(n.Parsed))
                .Where(g => g.Count() == 1 && tagged.ContainsKey(g.Key))
                .Select(g => (File: tagged[g.Key], Claimed: g.Single().Track))
                .ToArray();
            if (
                order.Length < 5
                || order.Count(p => p.File == p.Claimed) * 3 >= order.Length
                || order.Zip(order.Skip(1)).Count(p => p.First.File > p.Second.File) < 2
            )
            {
                continue;
            }

            foreach (var claim in document)
            {
                var track = material.Tracks[claim.Track - 1];
                if (track.NeedsTitle && claim.Basis != LinkBasis.Timing)
                {
                    WithholdPlacement(
                        claim,
                        "The named files and the printed list put the songs in different orders. No run of matching durations confirms this file."
                    );
                }
            }
        }
    }

    // Recognize spelled-out counters without a language dictionary. A
    // single song called "One" or an ordinary reprise is not evidence.
    private const int MinimumTracksForRepeatedNumbering = 12;

    private static bool RepeatsTrackNumbers(IEnumerable<NameClaim> names, RecordingTrack[] tracks)
    {
        if (
            tracks.Length < MinimumTracksForRepeatedNumbering
            || names.Count() != tracks.Length
            || tracks.Any(t => !t.NeedsTitle || t.Code == null)
            || names.Any(c => c.Basis == LinkBasis.RepeatedList || c.Title.Any(char.IsWhiteSpace))
        )
        {
            return false;
        }

        var numbers = names.GroupBy(n => tracks[n.Track - 1].Code!.Value.Number).ToArray();
        return numbers.Count(g => g.Count() >= 2) >= 6
            && numbers.All(g =>
                g.Select(n => n.Title).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
            )
            && numbers
                .Select(g => g.First().Title)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count() == numbers.Length;
    }

    private void WithholdPlacement(NameClaim claim, string reason)
    {
        _review.Add(new("title", claim.Track, null, claim.Title, reason, claim.Support.Evidence));
        _names.Remove(claim);

        // A heading on a shuffled sheet is still useful in print. It
        // cannot place a jump using the very row we just unlinked.
        if (
            _starts.RemoveAll(s =>
                s.Position == claim.Track
                && s.Support.Evidence.Source == claim.Support.Evidence.Source
            ) > 0
        )
        {
            var section = _sectionProposals.FindIndex(s =>
                s.Position == claim.Track && s.WithheldReason == null
            );
            if (section >= 0)
            {
                _sectionProposals[section] = SectionProposals[section] with
                {
                    WithheldReason = reason,
                };
            }
        }

        for (var i = 0; i < Setlist.Count; i++)
        {
            if (
                Setlist[i].Track == claim.Track
                && Setlist[i].Evidence.Source == claim.Support.Evidence.Source
            )
            {
                _setlist[i] = Setlist[i] with { Track = null };
            }
        }

        var proposal = _proposals.FindIndex(p => p.Position == claim.Track);
        if (proposal >= 0)
        {
            _proposals[proposal] = Proposals[proposal] with { WithheldReason = reason };
        }
    }

    // Sheet rows and model files use the same numbering. Fan out names
    // to both encodings only at this boundary. Printed songs and set
    // starts occur once even if a listener can play either copy.
    private RecordingClaims InPlaybackOrder(RecordingMaterial material)
    {
        // Even a trailing "Fire | Encore" on the last song cannot
        // point a jump at the first file in the duplicate folder.
        if (material.PerformanceTrackCount < material.Tracks.Length)
        {
            _starts.RemoveAll(s => s.Position > material.PerformanceTrackCount);
        }

        var first = material.FirstFile;
        if (first.Length == 0)
        {
            return this;
        }

        var output = new RecordingClaims();
        output._details.AddRange(Details);
        output._review.AddRange(
            Review.Select(r => r.Track is int file ? r with { Track = first[file - 1] } : r)
        );
        output._sectionProposals.AddRange(
            SectionProposals.Select(s => s with { Position = first[s.Position - 1] })
        );
        output._starts.AddRange(Starts.Select(s => s with { Position = first[s.Position - 1] }));
        output._setlist.AddRange(
            Setlist.Select(s => s.Track is int track ? s with { Track = first[track - 1] } : s)
        );

        var names = Names.ToLookup(c => c.Track);
        var proposals = Proposals.ToLookup(p => p.Position);
        foreach (var track in material.Tracks)
        {
            var start = first[track.Position - 1];
            var next =
                track.Position < first.Length
                    ? first[track.Position]
                    : material.Playback.Length + 1;
            for (var file = start; file < next; file++)
            {
                output._proposals.AddRange(
                    proposals[track.Position].Select(p => p with { Position = file })
                );
                output._names.AddRange(names[track.Position].Select(n => n with { Track = file }));
                if (next > start + 1 && material.Playback[file - 1].NeedsTitle && !track.NeedsTitle)
                {
                    var support = new Support(
                        Confidence.Exact,
                        "The adjacent MP3 has the same filename before the encoding suffix and the same duration.",
                        new(track.File.Name, 0, track.File.Title)
                    );
                    output._names.Add(
                        new(
                            file,
                            track.NameFromFile ?? track.File.Title,
                            support,
                            LinkBasis.TaggedTitle
                        )
                    );
                }
            }
        }

        return output;
    }

    public static RecordingClaims FromModel(RecordingMaterial material, Reading answer)
    {
        var aligned = ModelAlignment.Read(material, answer);
        var result = new RecordingClaims();
        result._names.AddRange(aligned.Names);
        result._starts.AddRange(aligned.Starts);
        result._setlist.AddRange(aligned.Setlist);
        result._proposals.AddRange(aligned.Proposals);
        result._sectionProposals.AddRange(aligned.SectionProposals);

        foreach (var fact in answer.Facts)
        {
            if (RecordingFacts.ReadModel(material, fact) is { } claim)
            {
                result._details.Add(claim);
            }
        }

        result.CheckPrintedOrder(material);
        return result.InPlaybackOrder(material);
    }
}
