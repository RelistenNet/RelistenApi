using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

/// Remove file numbering from a supplied title without replacing the taper's wording.
/// The matching parser can discard more than a listener should lose.
public static partial class RecordingLabels
{
    private sealed record Series(string Prefix, int? Offset, string Separator);

    private sealed record Candidate(int Position, ParsedTitle Title, Series? Numbering);

    public static IEnumerable<(int Position, string Title)> Clean(
        IEnumerable<(int Position, string Title)> tracks,
        RecordingTitles songs
    )
    {
        var candidates = tracks.Select(t => Read(t.Position, t.Title, songs)).OfType<Candidate>();
        foreach (var group in candidates.GroupBy(c => c.Numbering))
        {
            // Three tracks with the same numbering format and offset corroborate
            // a sequence even when it restarts at a set or skips an untagged file.
            // Explicit set/track codes can be out of playback order. Their
            // numbers describe the tags, never an instruction to move files.
            var numbered = group.Key != null;
            if (numbered && group.Count() < 3)
            {
                continue;
            }

            foreach (var candidate in group)
            {
                var parts = candidate.Title.Parts;
                if (
                    group.Key is { Offset: null } && candidate.Title.HasText
                    || songs.SongNames != null && numbered && parts is [{ Hint: PartHint.Noise }]
                    || songs.AllPartsKnown(candidate.Title)
                )
                {
                    yield return (candidate.Position, candidate.Title.Raw);
                }
            }
        }
    }

    private static Candidate? Read(int position, string title, RecordingTitles songs)
    {
        var ext = TitleParser.FileExtension().Match(title);
        var stem = ext.Success ? title[..ext.Index] : title;
        var body = TitleParser.StripIdentifier(stem);
        var text = TitleParser.StripTrackNumber(body, position, ext.Success).Trim();
        if (body.Length > text.Length && text.StartsWith('_'))
        {
            text = text[1..];
        }
        if (
            text.Length == 0
            || text[0] is '_' or '.'
            || text[^1] == '_'
            || title == text
            || !stem.EndsWith(text, StringComparison.Ordinal)
        )
        {
            return null;
        }

        var prefix = stem[..^text.Length];
        Series? series = null;
        if (prefix.Length > 0)
        {
            // "gd19790902.02.jack straw" parses as "straw". Even a matching
            // alias cannot make "jack" safe to delete. Only cut after a number.
            var match = FinalNumber().Match(prefix);
            if (
                !match.Success
                || prefix.Contains(':')
                || (body != text && songs.StartsWithSong(body))
            )
            {
                return null;
            }

            var number = match.Groups[1];
            var offset =
                int.Parse(number.Value, System.Globalization.CultureInfo.InvariantCulture)
                - position;
            var stemPrefix = prefix[..number.Index];
            var separator = prefix[(number.Index + number.Length)..];
            var explicitCode =
                separator == "_" && SetTrackPrefix().IsMatch(stemPrefix) && !text.Contains('_');
            series = new(stemPrefix, explicitCode ? null : offset, separator);
        }

        // The second parse must not expose a new number or change the
        // interpretation of a filename, a segue or a qualifier.
        var original = TitleParser.Parse(title, position);
        var cleaned = TitleParser.Parse(text, position);
        if (
            original.Parts.Count != cleaned.Parts.Count
            || !original.Parts.Zip(cleaned.Parts).All(pair => SamePart(pair.First, pair.Second))
        )
        {
            return null;
        }

        return new(position, cleaned, series);
    }

    private static bool SamePart(TitlePart a, TitlePart b) =>
        a.Text == b.Text
        && a.SegueAfter == b.SegueAfter
        && a.Hint == b.Hint
        && a.Qualifiers.SequenceEqual(b.Qualifiers)
        && a.Notes.SequenceEqual(b.Notes);

    [GeneratedRegex(
        @"(?:^|[ _.-])[sd]\d{1,2}t$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex SetTrackPrefix();

    [GeneratedRegex(
        @"(?<!\d)([0-9]{1,3})[ ._,)\]-]*$",
        RegexOptions.None,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex FinalNumber();
}
