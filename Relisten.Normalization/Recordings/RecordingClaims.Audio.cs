using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

internal sealed partial class RecordingClaims
{
    private void ReadAudioEvidence(RecordingMaterial material)
    {
        ReadSoundcheck(material.Tracks);
        ReadOpeningAct(material);

        var codes = material.Codes;
        string? previous = null;
        var breaks = 0;
        var lastBreak = 0;
        for (var i = 0; i < material.PerformanceTrackCount; i++)
        {
            var track = material.Tracks[i];
            if (
                track.NameFromFile != null
                && track.File.Seconds > 0
                && codes[i] is { } code
                && (code.Set != null || code.Disc != null)
            )
            {
                ReadOtherCopy(material, i, code);
            }

            var title = track.File.Title;
            if (
                i > 0
                && i + 1 < material.Tracks.Length
                && EndOfFirstSet().IsMatch(material.Tracks[i - 1].File.Title)
                && IntroLabel().IsMatch(title)
            )
            {
                var previousFile = material.Tracks[i - 1].File;
                _starts.Add(
                    new(
                        "Set 2",
                        track.Position,
                        new Support(
                            Confidence.Likely,
                            "The previous file ends Set 1 and this file is labeled as an introduction.",
                            new Evidence(previousFile.Name, 0, previousFile.Title)
                        ),
                        StartBasis.Audio
                    )
                );
            }

            var label = AudioSections.FromTag(material, i, track.NameFromFile ?? title);
            if (
                i > 0
                && i + 1 < material.Tracks.Length
                && SectionNotation.BreakTrack().IsMatch(title)
            )
            {
                if (track.Key == "set break")
                {
                    label = "Set 2";
                }
                else if (SectionNotation.EncoreBreak().IsMatch(title))
                {
                    // A break and an intro can be adjacent. Count another
                    // encore only after an intervening song.
                    if (breaks == 0 || material.Tracks[lastBreak..i].Any(t => !t.IsBreak))
                    {
                        breaks++;
                    }
                    lastBreak = i + 1;
                    label = breaks == 1 ? "Encore" : $"Encore {breaks}";
                }
                else if (track.IsBreak && title.Contains("enc", StringComparison.OrdinalIgnoreCase))
                {
                    label ??= "Encore";
                }
            }
            if (
                label != null
                && label != previous
                && (i > 0 || label.StartsWith("Set ", StringComparison.Ordinal))
            )
            {
                var evidence = new Evidence(track.File.Name, 0, title);
                _starts.Add(
                    new(
                        label,
                        track.Position,
                        new Support(
                            Confidence.Exact,
                            "The audio title marks this section.",
                            evidence
                        ),
                            // "Set 2 intro" explicitly belongs to that set.
                            // A generic "set break" only suggests a boundary.
                            track.IsBreak
                            && track.Key != "set break"
                            && label.StartsWith("Set ", StringComparison.Ordinal)
                                ? StartBasis.FileSection
                            : track.IsBreak ? StartBasis.Break
                            : StartBasis.Audio
                    )
                );
            }

            previous = label;

            ReadBoundaryAfterFile(material, i, label);
        }
    }

    [GeneratedRegex(
        @"^\s*end of (?:the )?(?:set (?:1|i|one)|first set)\s*[.!\-]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex EndOfFirstSet();

    [GeneratedRegex(
        @"^\s*intro(?:duction)?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex IntroLabel();

    private void ReadFullVersions(RecordingMaterial material)
    {
        foreach (var track in material.Tracks.Where(t => t.NeedsTitle))
        {
            if (RecordingFileNames.FullVersionStem(track.File.Name) is not { } stem)
            {
                continue;
            }

            var edits = material
                .Tracks.Where(t =>
                    t.File.Seconds > 0
                    && t.File.Seconds < track.File.Seconds
                    && System
                        .IO.Path.GetFileNameWithoutExtension(t.File.Name)
                        .Equals(stem, StringComparison.OrdinalIgnoreCase)
                )
                .ToArray();
            if (edits is not [var edit])
            {
                continue;
            }

            var titles = Names
                .Where(n => n.Track == edit.Position)
                .Select(n => n.Title)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (
                titles is [var title]
                && material.Lines.FirstOrDefault(l =>
                    EvidenceText.ContainsWords(l.Text, "full " + title)
                )
                    is { } note
            )
            {
                var support = new Support(
                    Confidence.Likely,
                    $"The notes describe the full version. File {edit.Position} has the same name without the full suffix and runs shorter.",
                    note.Evidence
                );
                _names.Add(new(track.Position, title, support, LinkBasis.Number));
            }
        }
    }

    // "Between tracks 4 and 5" is local to a disc. Use it only when
    // one such transition actually lands on a labeled introduction.
    private void ReadBreakNotes(RecordingMaterial material)
    {
        foreach (var line in material.Lines)
        {
            var marker = BetweenTracks().Match(line.Text);
            if (!marker.Success || !SheetNotation.SupportsSection(line.Text, "Encore"))
            {
                continue;
            }

            var from = int.Parse(
                marker.Groups["from"].Value,
                System.Globalization.CultureInfo.InvariantCulture
            );
            var to = int.Parse(
                marker.Groups["to"].Value,
                System.Globalization.CultureInfo.InvariantCulture
            );
            var files = material
                .Tracks.Where(t =>
                    t.Position > 1
                    && t.Code?.Number == to
                    && material.Codes[t.Position - 2]?.Number == from
                    && !t.NeedsTitle
                    && Introduction().IsMatch(t.Key)
                )
                .ToArray();
            if (files is [var intro])
            {
                var reason =
                    $"The note describes the encore between tracks {from} and {to}. Only file {intro.Position} starts with an introduction there.";
                _starts.Add(
                    new(
                        "Encore",
                        intro.Position,
                        new(Confidence.Likely, reason, line.Evidence),
                        StartBasis.Summary
                    )
                );
            }
        }
    }

    [GeneratedRegex(
        @"\bbetween tracks? (?<from>[0-9]{1,3}) (?:and|&) (?:track )?(?<to>[0-9]{1,3})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex BetweenTracks();

    [GeneratedRegex(
        @"^(?:(?:[0-9](?:st|nd|rd|th)|encore|second) )?intro(?:duction)?$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Introduction();

    private void ReadSoundcheck(RecordingTrack[] tracks)
    {
        var sheetChecks = Names
            .Where(n =>
                n.Parsed.Parts.Any(p => p.Qualifiers.Contains(TrackQualifier.Soundcheck))
                && (
                    n.Basis.PlacesFile()
                    || n.Basis is LinkBasis.CompleteList or LinkBasis.TaggedTitle
                )
            )
            .ToLookup(n => n.Track);

        bool IsSoundcheck(RecordingTrack t) =>
            t.Code?.Set == 0
            || sheetChecks.Contains(t.Position)
            || SoundcheckLabel().IsMatch(t.NameFromFile ?? t.File.Title)
            || t.Parsed.Parts.Any(p => p.Qualifiers.Contains(TrackQualifier.Soundcheck));

        var start = Array.FindIndex(tracks, IsSoundcheck);
        if (start < 0)
        {
            return;
        }

        var first = tracks[start];
        var evidence =
            sheetChecks[first.Position].FirstOrDefault()?.Support.Evidence
            ?? new Evidence(first.File.Name, 0, first.File.Title);
        _starts.Add(
            new(
                "Soundcheck",
                first.Position,
                new Support(Confidence.Exact, "This file is marked as a soundcheck.", evidence),
                StartBasis.Audio
            )
        );

        if (start == 0 && tracks.SkipWhile(IsSoundcheck).FirstOrDefault() is { } opener)
        {
            _starts.Add(
                new(
                    "Set 1",
                    opener.Position,
                    new Support(
                        Confidence.Likely,
                        "This is the first file after the soundcheck.",
                        evidence
                    ),
                    StartBasis.Audio
                )
            );
        }
    }

    // Duplicate uploads sometimes give an abbreviation in one filename
    // and a real tag on the adjacent copy. The title resolver still
    // requires the printed words or initials to match the filename.
    private void ReadOtherCopy(RecordingMaterial material, int index, TrackCode code)
    {
        var here = material.Tracks[index];
        foreach (var neighbor in new[] { index - 1, index + 1 })
        {
            if (
                neighbor < 0
                || neighbor >= material.Tracks.Length
                || material.Codes[neighbor] != code
            )
            {
                continue;
            }

            var other = material.Tracks[neighbor];
            if (
                other.NeedsTitle
                || other.NameFromFile != null
                || other.File.Seconds != here.File.Seconds
                || other.Parsed.Parts is not [var song]
            )
            {
                continue;
            }

            var support = new Support(
                Confidence.Likely,
                "The adjacent copy has the same set or disc number, track number and duration.",
                new(other.File.Name, 0, other.File.Title)
            );
            _names.Add(new(here.Position, song.Text, support, LinkBasis.TaggedTitle));
        }
    }

    [GeneratedRegex(
        @"^(?:\d{1,3}[. -]+)?[\[(]?(?:sound[ -]?check(?:ing)?|sndck)(?:\b|[0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SoundcheckLabel();

    private void ReadBoundaryAfterFile(RecordingMaterial material, int i, string? label)
    {
        var codes = material.Codes;
        var track = material.Tracks[i];
        var title = track.File.Title;
        // A trailing boundary on a titled song ends that file. An
        // encore break on its own track starts the new section instead.
        if (
            label == null
            && i + 1 < material.Tracks.Length
            && !track.IsBreak
            && !track.NeedsTitle
            && SectionNotation.EncoreAfterSong().IsMatch(title)
        )
        {
            _starts.Add(
                new(
                    "Encore",
                    track.Position + 1,
                    new Support(
                        Confidence.Likely,
                        "The previous song's tag marks the encore after the song.",
                        new Evidence(track.File.Name, 0, title)
                    ),
                    StartBasis.Audio
                )
            );
        }

        // A recording can open partway through a show. Require two
        // consecutive set codes. Disc changes alone say nothing about sets.
        if (
            i + 1 < codes.Length
            && codes[i] is { Set: int set, Number: 1 }
            && set is >= 2 and <= 4
            && (i == 0 || codes[i - 1]?.Set == set - 1)
            && codes[i + 1]?.Set == set
            && codes[i + 1]?.Number == 2
        )
        {
            var evidence = new Evidence(track.File.Name, 0, track.File.Name);
            _starts.Add(
                new(
                    $"Set {set}",
                    track.Position,
                    new Support(
                        Confidence.Exact,
                        i == 0
                            ? $"The first two filenames are tracks 1 and 2 of Set {set}."
                            : "The filenames switch sets and restart at track 1.",
                        evidence
                    ),
                    StartBasis.FileSection
                )
            );
        }
    }

    private void ReadOpeningAct(RecordingMaterial material)
    {
        if (
            material.Tracks.Length > 1
            && material.Tracks[0] is { NeedsTitle: false } opener
            && opener.Key.EndsWith(" opening set", StringComparison.Ordinal)
            && !material.Tracks[1].Key.EndsWith(" opening set", StringComparison.Ordinal)
        )
        {
            var opening = new Evidence(opener.File.Name, 0, opener.File.Title);
            _starts.Add(
                new(
                    "Opening act",
                    1,
                    new(Confidence.Exact, "The first file is labeled as the opening set.", opening),
                    StartBasis.ConfirmedHeading
                )
            );
            _starts.Add(
                new(
                    "Set 1",
                    2,
                    new(Confidence.Likely, "The opening set occupies the first file.", opening),
                    StartBasis.Audio
                )
            );
        }
    }
}
