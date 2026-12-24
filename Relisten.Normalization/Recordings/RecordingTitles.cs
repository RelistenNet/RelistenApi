using System;
using System.Collections.Generic;
using System.Linq;
using Relisten.Normalization.Songs;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

public static class RecordingVocabulary
{
    public static RecordingTitles Index(this SongVocabulary artist) =>
        new(
            new SongLookup(artist.Songs, artist.Aliases, artist.ExactOnlyAliases),
            artist.Slug == "phish"
        )
        {
            SongNames = artist.Songs.ToDictionary(s => s.Id, s => s.Name),
        };
}

/// The same artist vocabulary can be supplied for a whole batch. It contains no
/// show or setlist information. Without it, only the parsed words identify songs.
public sealed class RecordingTitles(SongLookup? catalogue = null, bool phishArchive = false)
{
    public static RecordingTitles TextOnly { get; } = new();

    /// Require the whole ordered sequence. A shared first song does not make
    /// two medleys equivalent. Keep unresolved words in the comparison.
    public bool SameSongs(string left, string right)
    {
        return SameSongs(TitleParser.Parse(left), TitleParser.Parse(right));
    }

    public bool SameSongs(ParsedTitle left, ParsedTitle right) =>
        left.HasText && Key(left) == Key(right);

    /// A possible spelling variant is worth reviewing separately from a
    /// different song. Keep distinct catalog matches and part numbers separate.
    public bool PossibleSpelling(ParsedTitle left, ParsedTitle right)
    {
        if (left.Parts.Count != right.Parts.Count)
        {
            // "China-Rider" and "China > Rider" have the same printed
            // words. Keep the possible song split visible to the reviewer.
            return left.HasText
                && right.HasText
                && TitleNormalizer.Normalize(left.Raw) == TitleNormalizer.Normalize(right.Raw);
        }

        if (!left.HasText)
        {
            return false;
        }

        var near = false;
        foreach (var (a, b) in left.Parts.Zip(right.Parts))
        {
            if (a.Key == b.Key)
            {
                continue;
            }

            var x = Resolve(a);
            var y = Resolve(b);
            if (x != null && y != null && x.Songs.Count > 0 && x.Songs.SequenceEqual(y.Songs))
            {
                continue;
            }

            // The catalogue grouper also recognizes spelling variants
            // for bands with no curated song IDs. A numbered part is
            // meaningful even when two titles differ by one character.
            if (!a.Key.Where(char.IsDigit).SequenceEqual(b.Key.Where(char.IsDigit)))
            {
                return false;
            }

            if (x == null && y == null && TitleGrouper.Similar(a.Key, b.Key))
            {
                near = true;
                continue;
            }

            if (
                catalogue == null
                || (x == null) == (y == null)
                || (x ?? y)!.Songs is not [var expected]
                || catalogue.Suggest(x == null ? a.Key : b.Key)?.Songs is not [var guess]
                || expected != guess
            )
            {
                return false;
            }

            near = true;
        }

        return near;
    }

    internal string Key(ParsedTitle title) => string.Join('|', title.Parts.Select(PartKey));

    private string PartKey(TitlePart part)
    {
        if (Resolve(part)?.Songs is [var song])
        {
            return song.Value;
        }

        // TitleParser classifies standalone "Encore" as the break.
        // Compare it that way without changing the tag or a known song.
        return part is { Hint: PartHint.Noise, Key: "encore" } ? "encore break" : part.Key;
    }

    /// First audible song for comparing section openings across different
    /// file splits. A leading crowd or tuning track can precede the song.
    public string? OpeningSong(string title, int? position = null)
    {
        // Removing the prefix first turns "Encore Break" into "Break",
        // which can be the title of a real song.
        var original = TitleParser.Parse(title, position);
        if (
            RecordingTrack.IsLeadIn(
                RecordingTrack.TitleKey(original),
                original.Parts.All(p => p.Hint == PartHint.Noise)
            )
        )
        {
            return null;
        }

        var label = SectionNotation.FileMarker().Replace(title, "");
        var parsed = TitleParser.Parse(label, position);
        if (
            RecordingTrack.IsLeadIn(
                RecordingTrack.TitleKey(parsed),
                parsed.Parts.All(p => p.Hint == PartHint.Noise)
            )
        )
        {
            return null;
        }

        return Parts(parsed).FirstOrDefault()?.Title;
    }

    /// An inferred jump can agree with a printed opener even when the sheet
    /// omits the preceding soundcheck. Confirm the chosen file, never move it.
    public SetStart ConfirmHeading(
        SetStart start,
        IReadOnlyList<PrintedSong> list,
        string originalTitle
    )
    {
        if (
            start.StartTrack <= 1
            || start.HeadingMatch != null
            || start.Support is not { OtherIdentifier: null } support
        )
        {
            return start;
        }

        // Only the first printed entry can confirm an opener. A later song
        // may have a file link even when the real opener has none.
        var opener = list.FirstOrDefault(song => song.Section == start.Label);
        if (opener?.Track != start.StartTrack || opener.Evidence.Line <= 0)
        {
            return start;
        }

        var heading = SheetNotation.OpenerHeading(opener, start.Label, support.Evidence);
        if (
            heading == null
            || OpeningSong(opener.Title) == null
            || !SameSongs(
                TitleParser.Parse(opener.Title),
                TitleParser.Parse(originalTitle, start.StartTrack)
            )
        )
        {
            return start;
        }

        var link = new FileLink(start.StartTrack, LinkBasis.TaggedTitle);
        return start with
        {
            HeadingMatch = link.Basis.OpeningFileMatch(),
            Support = link.Explain(heading),
        };
    }

    // Two sheets can agree on a file's timing but disagree on its name.
    // Keep both the printed order and the final decision to leave a gap.
    internal IReadOnlyList<PrintedSong> AttachKnownFiles(
        IReadOnlyList<PrintedSong> list,
        PlayableTrack[] tracks
    )
    {
        if (list.All(s => s.Track is int position && tracks[position - 1].Title != null))
        {
            return list;
        }

        var used = list.Select(s => s.Track).OfType<int>().ToHashSet();
        var files = tracks
            .Where(t => t.Title != null && t.Parts.Count > 0 && !used.Contains(t.Position))
            .ToLookup(t => Key(TitleParser.Parse(t.Title!, t.Support == null ? t.Position : null)));
        var rows = list.Select(s => Key(TitleParser.Parse(s.Title))).ToArray();
        var counts = rows.ToLookup(key => key);
        return list.Select(
                (song, i) =>
                {
                    if (song.Track is int position && tracks[position - 1].Title == null)
                    {
                        return song with { Track = null };
                    }

                    var key = rows[i];
                    if (
                        song.Track != null
                        || key.Length == 0
                        || counts[key].Count() != 1
                        || files[key].Count() != 1
                        || SheetNotation.MissingCue().IsMatch(song.Evidence.Quote)
                        || SheetNotation.TentativeTitle().IsMatch(song.Title)
                    )
                    {
                        return song;
                    }

                    var file = files[key].First();
                    var locator = SheetNotation.ExplicitLocator(song.Evidence.Quote);
                    return locator?.Contradicts(TrackCode.FromFile(file.File)) == true
                        ? song
                        : song with
                        {
                            Track = file.Position,
                        };
                }
            )
            .ToArray();
    }

    internal SongPart[] Parts(ParsedTitle? title)
    {
        if (title == null)
        {
            return [];
        }

        var parts = new List<SongPart>();
        foreach (var part in title.Parts)
        {
            var decision = Resolve(part);
            if (decision?.Songs.Count == 0 || (decision == null && part.Hint == PartHint.Noise))
            {
                continue;
            }

            var qualifiers = part.Qualifiers;
            if (decision?.Qualifier is { } qualifier && !qualifiers.Contains(qualifier))
            {
                qualifiers = [.. qualifiers, qualifier];
            }

            parts.Add(
                new(
                    part.Text,
                    part.SegueAfter,
                    qualifiers,
                    decision?.Songs[0],
                    part.Notes.Count > 0 ? part.Notes : null
                )
            );
        }

        return parts.ToArray();
    }

    internal IReadOnlyDictionary<SongId, string>? SongNames { get; init; }

    // Only a literal catalogue key can authorize replacing printed words.
    // A typo suggestion, dropped qualifier or folded track number cannot.
    internal string? CanonicalName(TitlePart part)
    {
        if (Resolve(part) is not { Songs: [var id], MatchedKey: var key } || key != part.Key)
        {
            return null;
        }

        return SongNames?.GetValueOrDefault(id);
    }

    internal bool StartsWithSong(string title) => catalogue?.StartsWithSong(title) == true;

    internal bool AllPartsKnown(ParsedTitle title) =>
        title.HasText
        && title.Parts.All(p =>
            Resolve(p) is { Songs.Count: > 0, Confidence: >= TrackMatcher.Exact }
        );

    private PartDecision? Resolve(TitlePart part) => catalogue?.Resolve(part, phishArchive);
}
