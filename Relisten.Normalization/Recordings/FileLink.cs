namespace Relisten.Normalization.Recordings;

// Competing claims are ranked from weakest to strongest. The ordering
// resolves conflicts, independently of the confidence shown to a reader.
internal enum LinkBasis
{
    BetweenSongs,
    Model,
    SectionCount,
    CompleteList,
    Paragraph,
    NumberOrder,
    Performer,
    RepeatedList,
    UnlistedEdge,
    OmittedFragment,
    OmittedIntro,
    OmittedBreak,
    DatedDisc,
    ContinuedNumbering,
    Block,
    DiscRestart,
    SoundcheckDisc,
    MistypedNumber,
    MissingOpening,
    SkippedNumber,
    AlignedNumber,

    // A tag on the original can fill a gap. A numbered sheet for this
    // cut can give the full song chain where the tag gives only one part.
    OriginalTag,
    Number,
    OmittedTag,
    CassetteSide,
    SheetOrder,
    TrackTags,
    FileCode,
    Timing,
    TaggedTitle,
    JoinedSongs,
    FileReport,
}

internal static class LinkEvidence
{
    public static Confidence ConfidenceLevel(this LinkBasis basis) =>
        basis
            is LinkBasis.FileCode
                or LinkBasis.Timing
                or LinkBasis.TaggedTitle
                or LinkBasis.JoinedSongs
                or LinkBasis.FileReport
            ? Confidence.Exact
            : Confidence.Likely;

    // A song tag can be correct but attached to the wrong file. Only an
    // independent position in the document can resolve that disagreement.
    public static bool PlacesFile(this LinkBasis basis) =>
        basis
            is LinkBasis.FileReport
                or LinkBasis.OriginalTag
                or LinkBasis.FileCode
                or LinkBasis.TrackTags
                or LinkBasis.Timing
                or LinkBasis.SheetOrder
                or LinkBasis.CassetteSide
                or LinkBasis.Block
                or LinkBasis.Number
                or LinkBasis.DiscRestart
                or LinkBasis.SoundcheckDisc
                or LinkBasis.OmittedTag
                or LinkBasis.DatedDisc
                or LinkBasis.MistypedNumber
                or LinkBasis.MissingOpening
                or LinkBasis.SkippedNumber
                or LinkBasis.UnlistedEdge
                or LinkBasis.OmittedFragment
                or LinkBasis.OmittedIntro
                or LinkBasis.OmittedBreak;

    public static HeadingMatch? OpeningFileMatch(this LinkBasis basis) =>
        basis switch
        {
            LinkBasis.Number or LinkBasis.Block => HeadingMatch.NumberedSequence,
            LinkBasis.FileCode => HeadingMatch.FileCode,
            LinkBasis.Timing or LinkBasis.FileReport => HeadingMatch.Duration,
            LinkBasis.TaggedTitle or LinkBasis.JoinedSongs => HeadingMatch.ExistingTitle,
            _ => null,
        };
}

internal sealed record FileLink(int Position, LinkBasis Basis, Evidence? ReportRow = null)
{
    public Support Explain(Evidence evidence) =>
        new(
            Basis.ConfidenceLevel(),
            Basis switch
            {
                LinkBasis.FileReport when ReportRow is { Line: 0 } =>
                    $"The original files and MP3s use different track numbers. Consecutive titles and durations agree here, including {ReportRow.Source}.",
                LinkBasis.FileReport =>
                    $"The original filenames and times place consecutive songs here. See {ReportRow!.Source}, line {ReportRow.Line}.",
                LinkBasis.JoinedSongs =>
                    "Consecutive printed songs share one named file. The songs on either side match the adjacent files.",
                LinkBasis.TaggedTitle => "The printed song matches the existing title.",
                LinkBasis.Timing => "The printed times match a sequence of audio files.",
                LinkBasis.TrackTags =>
                    "The filenames skip a number. The archive.org tags and the printed list both account for every file in order.",
                LinkBasis.FileCode => "The printed file code matches the playable file.",
                LinkBasis.Model => "The model placed the printed song here.",
                LinkBasis.OmittedTag =>
                    "The sheet has one row per file. Several tags are one song early and end in a blank or a repeated title. Conflicting tags stay available for review.",
                LinkBasis.CassetteSide =>
                    "The printed order fits the track numbers on sides A and B, including any gaps.",
                LinkBasis.SheetOrder =>
                    "The sheet accounts for each file. Existing tags skip numbered blanks, introductions or crowd tracks.",
                LinkBasis.OmittedFragment =>
                    "The tags put a song on a short fragment and leave the last file blank. Skipping that fragment aligns the remaining list.",
                LinkBasis.UnlistedEdge =>
                    "One short file at the edge of this disc or set has no entry. The other files fit the printed list in order.",
                LinkBasis.SkippedNumber =>
                    $"The sheet skips a number. The files run consecutively. A second list confirms the song order here ({ReportRow!.Source}, line {ReportRow.Line}).",
                LinkBasis.MistypedNumber =>
                    "One printed number is out of sequence. Every other number agrees and the list has one row per file.",
                LinkBasis.MissingOpening =>
                    "The first file starts partway through the numbered list. The extra opening rows account for the missing files and the remaining file numbers run in order.",
                LinkBasis.OmittedIntro =>
                    "The tags follow the list but leave the last file blank. A short unlisted opening shifts the songs by one file.",
                LinkBasis.OmittedBreak =>
                    "The tags follow the printed order but put the encore on a short break. The last file is long enough for the song.",
                LinkBasis.DatedDisc =>
                    "The files for this date cover the whole disc in order. A file dated for another performance is outside that list.",
                LinkBasis.ContinuedNumbering =>
                    "The files advance to a new disc without restarting the track numbers. The entire numbered list still lines up.",
                LinkBasis.SoundcheckDisc =>
                    "The sheet counts the soundcheck as disc 1. It plays separately. Every disc matches the number and order of the remaining files.",
                LinkBasis.DiscRestart =>
                    "The sheet and the files both restart at 1. Counting from that boundary matches this section, including any missing files at the end of an earlier disc.",
                LinkBasis.Block =>
                    "This set or disc has the same numbered files in the same order.",
                LinkBasis.SectionCount =>
                    "The number of songs in this section matches the number of files. The list gives their order.",
                LinkBasis.AlignedNumber =>
                    "All numbers on this disc line up. Most times agree but this one differs.",
                LinkBasis.Number => "The local numbering and file sequence agree.",
                LinkBasis.Paragraph =>
                    "Each set has its own paragraph. This set has one line per file up to the first possible split.",
                LinkBasis.NumberOrder =>
                    "The filenames and track tags give the same order, but playback is out of order. This song follows the track number.",
                LinkBasis.Performer =>
                    "The filenames name this artist and start a separate count at 1. The printed list fits that run exactly.",
                LinkBasis.RepeatedList =>
                    "Two folders repeat the same numbered filenames and durations. The sheet numbers this song at the same position in both.",
                LinkBasis.CompleteList => "The complete list fits the files in order.",
                _ => "The same number of entries and files fall between the matching songs.",
            },
            evidence
        );
}
