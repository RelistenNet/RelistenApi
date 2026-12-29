using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;

namespace Relisten.Import;

// Persist the evidence and proposed edits, without making another copy of every native track.
internal sealed record RecordingProposal(
    RecordingDetails Recording,
    string? Venue,
    string? Location,
    PlayableTrack[] Titles,
    SetStart[] Sets,
    PrintedSong[] Setlist,
    Conflict[] Review,
    string? Model,
    bool Complete,
    bool RetryModel = false,
    // Receipts compare the decoded input even when the cache uses archive.org checksums.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SheetRevision =
        null,
    // Only present when some attachments were excluded, e.g. a different show.
    [property: JsonIgnore(
        Condition = JsonIgnoreCondition.WhenWritingNull
    )] string[]? EligibleSheets = null
)
{
    public static RecordingProposal From(
        RecordingResult result,
        string? model,
        bool complete,
        RecordingInput input,
        RecordingTitles titles
    ) =>
        new RecordingProposal(
            result.Recording,
            result.Venue,
            result.Location,
            result
                .Tracks.Where(t =>
                    t.Action
                        is TitleAction.FillGap
                            or TitleAction.ReadFilename
                            or TitleAction.CorrectShift
                            or TitleAction.ExpandMedley
                )
                .ToArray(),
            result.Sets.ToArray(),
            result.Setlist.ToArray(),
            result.Review.ToArray(),
            model,
            complete
        ).ProtectTitles(input, titles);

    // Save refused edits with the evidence so a cache hit cannot publish one
    // that was rejected during extraction.
    private RecordingProposal ProtectTitles(RecordingInput input, RecordingTitles titles)
    {
        if (Titles.Length == 0)
        {
            return this;
        }

        var policy = new RecordingTitlePolicy(input, titles);
        var blocked = Titles
            .Where(t =>
                t.Title != null
                && policy.Decide(t.Position, t.Title, t.Placement, Setlist) == TitleDecision.Review
            )
            .Select(t => t.Position)
            .ToHashSet();
        if (blocked.Count == 0)
        {
            return this;
        }

        // A repeated encoding must not inherit a rejected name through the copy.
        var refused = Titles
            .Where(t =>
                blocked.Contains(t.Position)
                || t.CopiedFrom is int origin && blocked.Contains(origin)
            )
            .ToArray();
        var conflicts = refused
            .Where(t => t.Support != null)
            .Select(t => new Conflict(
                "title",
                t.Position,
                t.OriginalTitle,
                t.Title!,
                "The existing name or the source of this copied title needs review.",
                t.Support!.Evidence
            ));
        return this with
        {
            Titles = Titles.Except(refused).ToArray(),
            Review = [.. Review, .. conflicts],
        };
    }

    public RecordingFields Fields()
    {
        string? Credit(string role)
        {
            var names = Recording
                .Credits.Where(c => c.Role == role && c.Evidence != null)
                .ToArray();
            return names.Length == 1 && !Review.Any(c => c.Field == role) ? names[0].Name : null;
        }
        string? Path(string key, string? value)
        {
            if (
                value == null
                || !Recording.Evidence.TryGetValue(key, out var citation)
                || !citation.Quote.Contains(value, StringComparison.OrdinalIgnoreCase)
                || Review.Any(c => c.Field == key)
                || Regex.IsMatch(
                    citation.Quote,
                    @"\b(?:reportedly|reported to be|believed to be|no source info|from the way it sounds|(?:band|set [ivx0-9]+) source|possibly|probably|unknown)\b",
                    RegexOptions.IgnoreCase,
                    TimeSpan.FromMilliseconds(250)
                )
            )
            {
                return null;
            }
            if (key == "lineage" && !value.Contains('>') && !value.Contains('→'))
            {
                return null;
            }
            return value;
        }
        return new(
            Credit("taper"),
            Credit("transfer"),
            Path("source", Recording.Source),
            Path("lineage", Recording.Lineage)
        );
    }

    public ArchiveEdits Edits(
        ArchivePlayback[] playback,
        SongVocabulary? vocabulary = null,
        string notes = "",
        bool publishTitles = true
    )
    {
        if (!Complete)
        {
            return ArchiveEdits.None;
        }

        var index = vocabulary is { Songs.Count: > 0 } ? vocabulary.Index() : null;
        return new(
            publishTitles ? PublishTitles(playback, index, notes).ToArray() : [],
            PublishSets(playback, index ?? RecordingTitles.TextOnly),
            Printed: Setlist
        );
    }

    private SetStart[] PublishSets(ArchivePlayback[] playback, RecordingTitles titles)
    {
        if (Sets.Length < 2 || Sets[0].StartTrack != 1)
        {
            return [];
        }

        // Older proposals kept the printed order separately from the inferred
        // jump. Check the upstream title before applying any title edits.
        var sets = Sets.ToArray();
        for (var i = 1; i < sets.Length; i++)
        {
            var position = sets[i].StartTrack;
            if (position <= sets[i - 1].StartTrack || position > playback.Length)
            {
                return [];
            }

            sets[i] = titles.ConfirmHeading(sets[i], Setlist, playback[position - 1].Title);
            if (
                sets[i].Support is not { OtherIdentifier: null }
                || sets[i].HeadingMatch
                    is not (
                        HeadingMatch.Duration
                        or HeadingMatch.FileCode
                        or HeadingMatch.NumberedSequence
                        or HeadingMatch.ExistingTitle
                        or HeadingMatch.Model
                    )
            )
            {
                return [];
            }
        }

        return sets;
    }

    private IEnumerable<PublishedTitle> PublishTitles(
        ArchivePlayback[] playback,
        RecordingTitles? index,
        string notes
    )
    {
        var reviews = Review.ToLookup(c => c.Track);
        var confirmed = Titles
            .Where(t =>
                t.Position >= 1
                && t.Position <= playback.Length
                && t.Support is { OtherIdentifier: null }
                && !string.IsNullOrWhiteSpace(t.Title)
                && (!reviews.Contains(t.Position) || IndependentOfSection(t, reviews[t.Position]))
                && Matches(t, playback[t.Position - 1])
            )
            .Concat(ConfirmedSpellings(playback, reviews, index))
            .DistinctBy(t => t.Position)
            .ToDictionary(t => t.Position, t => t.Title!);
        var labels = RecordingLabels
            .Clean(playback.Select(t => (t.Position, t.Title)), index ?? RecordingTitles.TextOnly)
            .ToDictionary(t => t.Position, t => t.Title);
        var presentation = new RecordingPresentation(index, Setlist, notes);

        foreach (var file in playback)
        {
            // A supported correction resolves its own review entry. With a
            // competing title we can still remove verified file numbering.
            var position = file.Position;
            var correction = confirmed.GetValueOrDefault(position);
            var label = correction ?? labels.GetValueOrDefault(position, file.Title);
            var display = DisplayTitle(file, label, correction, reviews[position], presentation);

            if (correction != null || display != file.Title)
            {
                yield return new PublishedTitle(position, display, Cleanup: correction == null);
            }
        }
    }

    private static string DisplayTitle(
        ArchivePlayback file,
        string label,
        string? correction,
        IEnumerable<Conflict> reviews,
        RecordingPresentation presentation
    )
    {
        var disputed = correction == null && reviews.Any(c => c.Field == "title");
        var candidate = correction;
        if (
            disputed
            && reviews.ToArray() is [{ Field: "title", OtherIdentifier: null } claim]
            && claim.Current == file.Title
        )
        {
            candidate = claim.Proposed;
        }

        if (
            candidate != null
            && file.Title == file.Mp3.name
            && presentation.DisplayJoinedFilename(Archive.ArchiveRecording.FileFor(file), candidate)
                is { } joined
        )
        {
            return joined;
        }

        return disputed ? label : presentation.Display(file.Position, label);
    }

    // A disputed jump can put a sheet title on the wrong file. It cannot
    // change a name read directly from that file, such as "Second Set Intro".
    private static bool IndependentOfSection(PlayableTrack track, IEnumerable<Conflict> reviews) =>
        track.Action == TitleAction.ReadFilename
        && track.Support is { Confidence: Confidence.Exact, Evidence.Line: 0 } support
        && support.Evidence.Source == track.File
        && reviews.All(c => c.Field == "section");

    // Cached proposals can contain either a refused edit or a filename with
    // a competing sheet title. Recheck the evidence without rewriting the cache.
    private static IEnumerable<PlayableTrack> ConfirmedSpellings(
        ArchivePlayback[] playback,
        ILookup<int?, Conflict> reviews,
        RecordingTitles? titles
    )
    {
        if (titles == null)
        {
            yield break;
        }

        foreach (var group in reviews)
        {
            if (
                group.Key is not int position
                || position < 1
                || position > playback.Length
                || group.ToArray() is not [var claim]
            )
            {
                continue;
            }

            var input = Archive.ArchiveRecording.FileFor(playback[position - 1]);
            if (RecordingTitlePolicy.ConfirmSpelling(input, claim, titles) is { } correction)
            {
                yield return correction;
            }
        }
    }

    private static bool Matches(PlayableTrack track, ArchivePlayback file) =>
        track.File == Archive.ArchiveRecording.Clean(file.Mp3.name)
        && track.Seconds == file.Seconds
        && track.OriginalTitle == Archive.ArchiveRecording.Clean(file.Title);
}

internal sealed record PublishedTitle(int Position, string Title, bool Cleanup = false);

internal sealed record ArchiveEdits(
    PublishedTitle[] Titles,
    SetStart[] Sets,
    Dictionary<int, string>? PreviousTitles = null,
    bool PreserveExisting = false,
    HashSet<int>? ProtectedTitles = null,
    int[]? Placement = null,
    PrintedSong[]? Printed = null,
    IReadOnlyList<RecordingText>? Sheets = null
)
{
    public static readonly ArchiveEdits None = new([], []);

    // Audio before the first printed heading belongs to the opening set.
    public int SetIndex(int position) =>
        Math.Max(0, Array.FindLastIndex(Sets, s => s.StartTrack <= position));
}

internal sealed record RecordingFields(
    string? Taper = null,
    string? Transfer = null,
    string? Source = null,
    string? Lineage = null
)
{
    public static RecordingFields For(Relisten.Api.Models.Source source) =>
        new(source.taper, source.transferrer, source.source, source.lineage);

    // Phish.in has no structured credits. Withdraw a prior fill only while it still matches.
    public RecordingFields Without(RecordingFields previous) =>
        new(
            Taper == previous.Taper ? null : Taper,
            Transfer == previous.Transfer ? null : Transfer,
            Source == previous.Source ? null : Source,
            Lineage == previous.Lineage ? null : Lineage
        );

    public RecordingFields Fill(RecordingFields additions) =>
        new(
            string.IsNullOrWhiteSpace(Taper) ? additions.Taper ?? Taper : Taper,
            string.IsNullOrWhiteSpace(Transfer) ? additions.Transfer ?? Transfer : Transfer,
            string.IsNullOrWhiteSpace(Source) ? additions.Source ?? Source : Source,
            string.IsNullOrWhiteSpace(Lineage) ? additions.Lineage ?? Lineage : Lineage
        );
}
