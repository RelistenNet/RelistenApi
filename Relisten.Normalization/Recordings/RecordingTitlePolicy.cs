using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

public enum ExistingTitle
{
    Placeholder,
    BareFilename,
    NamedFilename,
    NamedTag,
}

public enum TitleDecision
{
    Fill,
    SameSong,
    Medley,
    ShiftedTag,
    Review,
}

/// Compare a proposed edit with the title on the actual audio file. A filename
/// can carry as much song information as a tag, even without a catalog vocabulary.
public sealed class RecordingTitlePolicy
{
    private readonly RecordingTitles titles;
    private readonly RecordingTrack[] tracks;

    public RecordingTitlePolicy(RecordingInput input, RecordingTitles titles)
    {
        this.titles = titles;
        tracks = new RecordingMaterial(input, titles).Playback;
    }

    public ExistingTitle Classify(int position)
    {
        var track = tracks[position - 1];
        var file = track.File;
        var filename = IsFilename(file);
        if (!filename && IsPlaceholder(track))
        {
            return ExistingTitle.Placeholder;
        }

        if (Words(track) != null)
        {
            return filename ? ExistingTitle.NamedFilename : ExistingTitle.NamedTag;
        }

        return filename ? ExistingTitle.BareFilename : ExistingTitle.Placeholder;
    }

    private static bool IsPlaceholder(RecordingTrack track) =>
        track.NeedsTitle || track.Key == "tmp";

    private static bool IsFilename(RecordingFile file) =>
        file.Title == file.Name || Path.GetFileName(file.Title) == Path.GetFileName(file.Name);

    private static string? Words(RecordingTrack track)
    {
        var file = track.File;
        var name = Path.GetFileName(file.Name);
        if (
            IsPlaceholder(track)
            || IsFilename(file)
            || file.Title == Path.GetFileNameWithoutExtension(name)
        )
        {
            var song =
                RecordingFileNames.FileTitle(name, track.Code)
                ?? track.NameFromFile
                ?? track.SeriesTitle;
            if (song != null && !TitlePlaceholder.IsGap(song))
            {
                return song;
            }
        }

        return IsPlaceholder(track) ? null : file.Title;
    }

    // A typo suggestion can corroborate a printed spelling, never place a
    // song. Both numbers must independently identify this playback position.
    public static PlayableTrack? ConfirmSpelling(
        RecordingFile file,
        Conflict claim,
        RecordingTitles titles
    )
    {
        if (
            file.Title != file.Name
            || claim.Track != file.Position
            || claim is not { Field: "title", OtherIdentifier: null, Evidence.Line: > 0 }
            || !NumberedSpelling(file, claim)
        )
        {
            return null;
        }

        var original = TitleParser.Parse(file.Name, file.Position);
        var proposed = TitleParser.Parse(claim.Proposed);
        // A refused edit records the original filename. A competing reading
        // records the song text that the extractor read from that filename.
        if (
            original.Parts is not [{ Notes.Count: 0, Qualifiers.Count: 0, SegueAfter: false } part]
            || (claim.Current != file.Name && claim.Current != part.Text)
            || proposed.Parts.Count != 1
            || titles.Parts(proposed)
                is not [
                    { SongId: not null, Notes: null, Qualifiers.Count: 0, SegueAfter: false },
                ] parts
            || !titles.PossibleSpelling(original, proposed)
        )
        {
            return null;
        }

        return new(
            file.Position,
            file.Name,
            file.Seconds,
            claim.Proposed,
            file.Title,
            TitleAction.ReadFilename,
            parts,
            new Support(
                Confidence.Likely,
                "The numbered notes name the song matched by the filename.",
                claim.Evidence
            )
        )
        {
            Placement = HeadingMatch.NumberedSequence,
        };
    }

    private static bool NumberedSpelling(RecordingFile file, Conflict claim)
    {
        var position = new TrackCode(null, null, file.Position);
        var quote = claim.Evidence.Quote;
        var marker = SheetNotation.Numbered().Match(quote);
        return marker.Success
            && TrackCode.Read(marker) == position
            && SheetNotation.ExplicitLocator(file.Name) == position
            && quote[marker.Length..]
                .TrimEnd(' ', '>')
                .Equals(claim.Proposed, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsShift(
        ParsedTitle current,
        int position,
        int count,
        HeadingMatch? placement,
        IReadOnlyList<PrintedSong> list,
        RecordingTitles titles
    ) =>
        placement is HeadingMatch.Duration or HeadingMatch.FileCode
        && list.Where(s => titles.SameSongs(current, TitleParser.Parse(s.Title))).Take(2).ToArray()
            is [{ Track: int other }]
        && other != position
        && other > 0
        && other <= count;

    // Learning an alias for the printed spelling ("Oh Kee Pah") must not
    // invalidate a match to "OhKeePah". Require a single linked reading
    // and no extra performance information in the filename.
    private static bool ConfirmsPrintedSpelling(
        TitlePart original,
        int position,
        string proposed,
        IReadOnlyList<PrintedSong> list
    ) =>
        original is { Notes.Count: 0, Qualifiers.Count: 0, SegueAfter: false }
        && list.Where(s => s.Track == position).Take(2).ToArray() is [var printed]
        && printed.Title == proposed;

    public TitleDecision Decide(
        int position,
        string proposed,
        HeadingMatch? placement,
        IReadOnlyList<PrintedSong> list
    )
    {
        var track = tracks[position - 1];
        var words = Words(track);
        if (words == null)
        {
            return TitleDecision.Fill;
        }

        var current = TitleParser.Parse(words, words == track.File.Title ? position : null);
        var next = TitleParser.Parse(proposed);
        if (titles.SameSongs(current, next))
        {
            return TitleDecision.SameSong;
        }

        // Never discard a known file identity just because the letters match.
        if (
            IsFilename(track.File)
            && current.Parts.Count == 1
            && next.Parts.Count == 1
            && titles.Parts(current).All(p => p.SongId == null)
            && RecordingFileNames.Compact(words) == RecordingFileNames.Compact(proposed)
            && (
                titles.Parts(next).All(p => p.SongId == null)
                || ConfirmsPrintedSpelling(current.Parts[0], position, proposed, list)
            )
        )
        {
            return TitleDecision.SameSong;
        }

        if (next.Parts.Count > current.Parts.Count && current.HasText)
        {
            var chain = titles.Key(next).Split('|');
            var original = titles.Key(current).Split('|');
            if (chain.Distinct().Count() == 1)
            {
                return TitleDecision.Review;
            }

            for (var i = 0; i <= chain.Length - original.Length; i++)
            {
                if (chain.AsSpan(i, original.Length).SequenceEqual(original))
                {
                    return TitleDecision.Medley;
                }
            }
        }

        // Another occurrence of a repeated song is not evidence of a shift.
        if (IsShift(current, position, tracks.Length, placement, list, titles))
        {
            return TitleDecision.ShiftedTag;
        }

        return TitleDecision.Review;
    }
}
