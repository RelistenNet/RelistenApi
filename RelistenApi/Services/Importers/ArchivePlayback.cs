using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Relisten.Vendor.ArchiveOrg.Metadata;

namespace Relisten.Import;

/// The position in Relisten is the ordered MP3 position, even when the sheet numbers
/// tracks per disc or a FLAC has a different track tag. Import and preview must agree.
internal sealed record ArchivePlayback(
    int Position,
    File Mp3,
    File? Flac,
    string Title,
    int Seconds,
    string? Item = null
)
{
    public string Url(string identifier) =>
        $"https://archive.org/download/{Item ?? identifier}/{Mp3.name}";

    public static bool IsPlayable(File? file) =>
        file is { format: "VBR MP3", name: not null, length: not null };

    public static IEnumerable<ArchivePlayback> InOrder(IEnumerable<File> files)
    {
        var originals = files.GroupBy(f => f.name).ToDictionary(g => g.Key, g => g.First());
        var lossless = files
            .Where(f => f.format is "Flac" or "24bit Flac")
            .GroupBy(f => f.name)
            .ToDictionary(g => g.Key, g => g.First());

        var position = 0;
        foreach (var mp3 in files.Where(IsPlayable).OrderBy(file => file.name))
        {
            var original = string.IsNullOrEmpty(mp3.original)
                ? null
                : originals.GetValueOrDefault(mp3.original);
            var flac = mp3.original == null ? null : lossless.GetValueOrDefault(mp3.original);
            var title = mp3.title;
            if (string.IsNullOrEmpty(title))
            {
                title = string.IsNullOrWhiteSpace(original?.title) ? mp3.name : original.title;
            }

            var seconds =
                Duration(mp3.length)
                ?? throw new System.IO.InvalidDataException(
                    "Invalid duration on an Archive audio file."
                );
            yield return new ArchivePlayback(++position, mp3, flac, title, seconds);
        }
    }

    // Archive supplies fractional seconds, mm:ss or hh:mm:ss.
    internal static int? Duration(string? length)
    {
        if (string.IsNullOrWhiteSpace(length))
        {
            return null;
        }

        var seconds = 0d;
        foreach (var part in length.Split(':'))
        {
            if (
                !double.TryParse(
                    part,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var value
                )
                || !double.IsFinite(value)
                || value < 0
                || seconds * 60 + value > int.MaxValue
            )
            {
                return null;
            }

            seconds = seconds * 60 + value;
        }

        return checked((int)Math.Round(seconds));
    }
}
