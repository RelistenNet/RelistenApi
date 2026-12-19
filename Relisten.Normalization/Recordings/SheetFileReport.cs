using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using static Relisten.Normalization.Recordings.SheetNotation;
using static Relisten.Normalization.SectionNotation;

namespace Relisten.Normalization.Recordings;

internal static partial class SheetFileReport
{
    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // shntool rows report original filenames and playback times. Prefer an
    // unchanged stem. Some uploads lost the title suffix on every MP3.
    [GeneratedRegex(
        @"^(?<m>\d{1,3}):(?<s>[0-5]\d)\.\d+\s+\d{5,}\s+B\s+\S+\s+\S+\s+\S+\s+(?:flac|shn|wav)\s+\d+\.\d+\s+(?<file>[^/\\]+\.(?:flac|shn|wav))$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex FileReport();

    internal static IEnumerable<NameClaim> Read(RecordingMaterial material)
    {
        var files = material.Tracks.ToLookup(
            t => System.IO.Path.GetFileNameWithoutExtension(t.File.Name),
            StringComparer.OrdinalIgnoreCase
        );
        foreach (var line in material.Lines)
        {
            var match = FileReport().Match(line.Text);
            if (!match.Success)
            {
                continue;
            }

            var original = match.Groups["file"].Value;
            var stem = System.IO.Path.GetFileNameWithoutExtension(original);
            var unchanged = files.Contains(stem);
            var key = unchanged ? stem : RecordingFileNames.BeforeFileTitle(stem);
            if (
                files[key].ToArray() is not [var track]
                // "GSET.mp3" and "GSET.flac" are one source for the name.
                // Repeating it must not outrank a sheet with the full title.
                || unchanged && (track.NameFromFile != null || track.SeriesTitle != null)
                || track.File.Seconds == 0
                || Math.Abs(track.File.Seconds - ReadSeconds(match)) > 1
                || TrackCode.FromFile(original) == null
                || RecordingFileNames.FileTitle(original) is not { } suffix
                || PrintedTitle(suffix) is not { } title
                || TentativeTitle().IsMatch(title)
            )
            {
                continue;
            }

            yield return new NameClaim(
                track.Position,
                title,
                new Support(
                    Confidence.Exact,
                    "The original filename and duration in the file report match this file.",
                    line.Evidence
                ),
                LinkBasis.FileReport
            );
        }
    }
}
