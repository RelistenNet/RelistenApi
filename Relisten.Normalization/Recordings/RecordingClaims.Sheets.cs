using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

internal sealed partial class RecordingClaims
{
    private void AddSheet(SheetAlignment sheet)
    {
        var list = new List<PrintedSong>();
        var ordered = sheet.Links.OrderBy(p => p.Key).Select(p => p.Value.Position).ToList();
        bool inOrder = ordered.SequenceEqual(ordered.Order());
        string? section = null;
        int encores = 0;
        for (var i = 0; i < sheet.Entries.Count; i++)
        {
            var entry = sheet.Entries[i];
            sheet.Links.TryGetValue(i, out var link);
            if (sheet.FromParagraphs)
            {
                section = $"Set {entry.Set}";
            }

            if (entry.Heading is { } heading)
            {
                section = heading.Label;
                if (section == "Encore" && ++encores > 1)
                {
                    section = $"Encore {encores}";
                }
                ReadHeading(sheet, i, section, heading, link, inOrder);
            }

            if (entry.Title == null)
            {
                if (link != null && sheet.IsNumberedEncoreBreak(i, link))
                {
                    _names.Add(
                        new(
                            link.Position,
                            "Encore break",
                            new(
                                Confidence.Likely,
                                "The sheet numbers the encore marker as a separate short file before the next named track.",
                                entry.Line.Evidence
                            ),
                            link.Basis
                        )
                    );
                }

                continue;
            }

            if (
                SheetNotation.TentativeTitle().IsMatch(entry.Title)
                || SheetNotation.UntitledOriginal().IsMatch(entry.Line.Text)
            )
            {
                link = null;
            }

            var evidence = entry.Line.Evidence;
            // Individual parts of a named medley belong in the printed
            // list. None is an alternative title for the whole file.
            if (link != null && link.Basis != LinkBasis.JoinedSongs)
            {
                var name = new NameClaim(
                    link.Position,
                    entry.Title,
                    link.Explain(evidence),
                    link.Basis
                );
                _names.Add(name);
                if (link.Basis == LinkBasis.RepeatedList)
                {
                    // Both files play the song. The printed list and jumps
                    // describe the performance once, at its first copy.
                    _names.Add(name with { Track = link.Position + sheet.Entries.Count });
                }

                if (
                    inOrder
                    && link.Position > 1
                    && (
                        SectionNotation.BreakTrack().IsMatch(entry.Title)
                        || SectionNotation
                            .FileLabel(entry.Title)
                            ?.StartsWith("Encore", StringComparison.Ordinal) == true
                    )
                )
                {
                    var label =
                        SectionNotation.FileLabel(entry.Title)
                        ?? (
                            entry.Title.Contains("enc", StringComparison.OrdinalIgnoreCase)
                                ? "Encore"
                                : "Set 2"
                        );
                    _starts.Add(
                        new(
                            label,
                            link.Position,
                            link.Explain(evidence),
                            StartBasis.Break,
                            HeadingMatch: link.Basis.OpeningFileMatch()
                        )
                    );
                }
            }

            if (
                link != null
                || entry.Code.HasValue
                || entry.Seconds.HasValue
                || entry.Disc.HasValue
                || section != null
                || sheet.HasListHeading
            )
            {
                list.Add(
                    new(entry.Title, link?.Position, section, evidence)
                    {
                        Heading = entry.Heading?.Line.Evidence,
                    }
                );
            }
        }

        // One printed order, never a concatenation of alternative accounts.
        if (
            list.Count >= 2
            && (
                sheet.Links.Count >= 2
                || sheet.HasListHeading
                || list.Count(e => e.Section != null) >= 2
                || sheet.Entries.Count(e => e.Code.HasValue) >= 3
                || sheet.Entries.Count(e => e.Code?.Set != null || e.Code?.Disc != null) >= 2
            )
            && Quality(list) > Quality(Setlist)
        )
        {
            _setlist.Clear();
            _setlist.AddRange(list);
        }
    }

    private void ReadHeading(
        SheetAlignment sheet,
        int index,
        string section,
        Heading heading,
        FileLink? link,
        bool inOrder
    )
    {
        var entry = sheet.Entries[index];
        if (
            section == "Set 1"
            && !sheet.Entries.Take(index).Any(e => e.Heading?.PrecedesMainShow == true)
        )
        {
            return;
        }

        if (
            link == null
            && entry.Code == null
            && entry.Seconds == null
            && sheet.Links.TryGetValue(index - 1, out var before)
            && before.Basis == LinkBasis.Timing
            && sheet.Links.TryGetValue(index + 1, out var after)
            && after.Basis == LinkBasis.Timing
            && after.Position == before.Position + 1
        )
        {
            // An unrecorded row can separate the heading from the first
            // playable song. The two timed files leave no room for it.
            var timedSupport = new Support(
                Confidence.Likely,
                "The files on either side of this heading match consecutive recording times. The intervening row has no separate file.",
                heading.Line.Evidence
            );
            _starts.Add(new(section, after.Position, timedSupport, StartBasis.LocatedHeading));
            return;
        }

        if (link == null)
        {
            if (sheet.OpeningDiscPosition(entry) is int positionOnDisc)
            {
                var discSupport = new Support(
                    Confidence.Likely,
                    "The heading starts both this disc and this set. The audio files start a new sequence here.",
                    heading.Line.Evidence
                );
                _starts.Add(
                    new(
                        section,
                        positionOnDisc,
                        discSupport,
                        StartBasis.LocatedHeading,
                        HeadingMatch: HeadingMatch.FileCode
                    )
                );
                return;
            }

            if (
                entry.Title != null
                && entry.Code == null
                && entry.Seconds == null
                // A numbered reprise of the summary can locate this song.
                // Two occurrences in the summary leave the opener ambiguous.
                && sheet.Entries.Count(e =>
                    e.Key == entry.Key && e.Code == null && e.Seconds == null
                ) == 1
                && !SheetNotation.MissingCue().IsMatch(entry.Line.Text)
                && !SheetNotation.TentativeTitle().IsMatch(entry.Title)
            )
            {
                unplacedHeadings.Add((section, entry.Key, heading.Line.Evidence));
            }
            return;
        }

        if (
            !inOrder && !sheet.IdentifiesOutOfOrder(index, link)
            || heading.IsEncore && link.Position == 1
        )
        {
            return;
        }

        sheet.Links.TryGetValue(index - 1, out var previous);
        var followsPrevious = previous?.Position == link.Position - 1;
        var explicitEncore =
            heading.IsEncore
            && heading.Line == entry.Line
            && link.Basis == LinkBasis.TaggedTitle
            && SectionNotation.HeadingLabel(heading.Line.Text) != null;
        // "… Truckin' > … E: Touch of Grey" identifies the opening song,
        // but cannot tell us which side of an unlisted break to play.
        // A second list can have exactly the right count by accident.
        // Prefer the heading whose opener and the following joined songs
        // agree independently with the audio tags.
        var beforeMedley =
            link.Basis == LinkBasis.TaggedTitle
            && sheet.Links.TryGetValue(index + 1, out var medley)
            && medley.Basis == LinkBasis.JoinedSongs
            && medley.Position == link.Position + 1;
        // A comma-separated summary can name the music accurately while
        // omitting crowd or tuning. It cannot place those files on a side
        // of the break the way a heading on its own line can.
        var summary =
            heading.Line == entry.Line
            && entry.Code == null
            && (
                index > 0 && sheet.Entries[index - 1].Line == entry.Line
                || index + 1 < sheet.Entries.Count && sheet.Entries[index + 1].Line == entry.Line
            );
        var basis =
            beforeMedley ? StartBasis.ConfirmedHeading
            : summary ? StartBasis.Summary
            : link.Basis.PlacesFile() ? StartBasis.LocatedHeading
            : followsPrevious || explicitEncore ? StartBasis.ExplicitHeading
            : heading.Line != entry.Line || SectionNotation.HeadingLabel(heading.Line.Text) != null
                ? StartBasis.Heading
            : StartBasis.Summary;
        var unlistedIntro =
            link.Basis == LinkBasis.OmittedIntro
            && link.Position > 1
            && !heading.IsEncore
            && (
                index == 0
                || sheet.Entries[index - 1].Disc != entry.Disc
                || previous?.Position == link.Position - 2
            );
        var position = unlistedIntro ? link.Position - 1 : link.Position;
        var support = link.Explain(heading.Line.Evidence);
        var reason =
            !inOrder
                ? $"The files play out of order. This heading opens with {entry.Title ?? "the indicated file"}. {support.Reason}"
            : unlistedIntro
                ? $"This section opens with a short file before {entry.Title}. Include it at the start of the set."
            : beforeMedley
                ? $"The heading precedes {entry.Title}. The next file combines consecutive songs from the list."
            : $"The heading precedes {entry.Title ?? "this file"}. {support.Reason}";
        _starts.Add(
            new(
                section,
                position,
                support with
                {
                    Reason = reason,
                },
                basis,
                link.Basis == LinkBasis.TaggedTitle && !beforeMedley ? entry.Key : null,
                link.Basis.OpeningFileMatch()
            )
        );
    }

    // A summary can say "E: The Weight" even if duplicate tags leave
    // its file unclear. A separate numbered list can locate the opener.
    private void MatchUnplacedHeadings(RecordingTitles titles)
    {
        if (unplacedHeadings.Count == 0)
        {
            return;
        }

        var located = Names.Where(n => n.Basis.PlacesFile()).ToLookup(n => titles.Key(n.Parsed));
        foreach (var (label, key, heading) in unplacedHeadings)
        {
            var choices = located[key]
                .Where(n => n.Support.Evidence != heading)
                .DistinctBy(n => n.Track)
                .ToArray();
            if (
                choices is not [var opener]
                || opener.Track <= 1
                || Starts.Any(s => s.Explicit && s.Label == label)
            )
            {
                continue;
            }

            var place = opener.Support.Evidence;
            var reason =
                $"The heading names {opener.Title}. Line {place.Line} in {place.Source} places the song here.";
            _starts.Add(
                new(
                    label,
                    opener.Track,
                    new Support(Confidence.Likely, reason, heading),
                    SectionNotation.HeadingLabel(heading.Quote) == label
                        ? StartBasis.ExplicitHeading
                        : StartBasis.Summary
                )
            );
        }
    }

    private static int Quality(IReadOnlyList<PrintedSong> songs) =>
        songs.Count(s => s.Track.HasValue) * 4
        + songs.Count(s => s.Section != null)
        + songs.Count(s => SheetNotation.HasLocator(s.Evidence.Quote)) * 2
        + Math.Min(2, songs.Count);
}
