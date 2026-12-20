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

        // Only join word boundaries on an unrecognized filename. An artist
        // alias or a canonical spelling must survive the change intact.
        if (
            IsFilename(track.File)
            && current.Parts.Count == 1
            && next.Parts.Count == 1
            && titles.Parts(current).All(p => p.SongId == null)
            && titles.Parts(next).All(p => p.SongId == null)
            && RecordingFileNames.Compact(words) == RecordingFileNames.Compact(proposed)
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
