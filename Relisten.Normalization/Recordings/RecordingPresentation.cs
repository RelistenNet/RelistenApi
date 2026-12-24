using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

/// The catalogue can supply a song name. Only the recording supplies its
/// transitions, performance notes and footnotes. Never rebuild a title from keys.
public sealed class RecordingPresentation(
    RecordingTitles? songs,
    IEnumerable<PrintedSong> setlist,
    string notes = ""
)
{
    private readonly ILookup<int?, PrintedSong> printed = setlist.ToLookup(s => s.Track);
    private readonly HashSet<string> definitions = SheetNotation.DefinedMarkers(notes);

    // A cached proposal may record the sheet as a correction or as a
    // competing reading. Only the linked song can supply the missing spaces.
    public string? DisplayJoinedFilename(RecordingFile file, string candidate)
    {
        var stem = Path.GetFileNameWithoutExtension(file.Name);
        if (
            file.Title != file.Name
            || printed[file.Position].Take(2).ToArray() is not [var entry]
            || entry.Title != candidate
            || entry.Evidence.Line <= 0
            || !RecordingFileNames.JoinsTrackAndSong(stem, entry, file.Position)
        )
        {
            return null;
        }

        // On first import there is no persisted song link for the importer
        // to protect. A known name must still resolve after inserting spaces.
        if (songs != null)
        {
            var original = TitleParser.Parse(file.Name, file.Position);
            if (
                songs.AllPartsKnown(original)
                && !songs.SameSongs(original, TitleParser.Parse(candidate))
            )
            {
                return null;
            }
        }

        var display = Display(file.Position, candidate);

        // A filename can carry a transition even if the printed list omits it.
        return
            stem.EndsWith('>')
            && TitleParser.Parse(display).Parts.LastOrDefault()?.SegueAfter != true
            ? display + " >"
            : display;
    }

    public string Display(int position, string title)
    {
        var label = RestoreEnding(title, printed[position]);
        if (songs?.SongNames == null)
        {
            return label;
        }

        // The matching parser reads the equals sign as part of a song.
        // Expand against the unadorned name before appending a restored arrow.
        return label.Length > title.Length && label.EndsWith("=>", StringComparison.Ordinal)
            ? ExpandNames(title, songs) + label[title.Length..]
            : ExpandNames(label, songs);
    }

    private static string ExpandNames(string label, RecordingTitles songs)
    {
        var parsed = TitleParser.Parse(label);
        StringBuilder? changes = null;
        var separators = TitleParser.Separators(label).ToArray();
        // Match literal spans from the end so a longer name cannot move another edit.
        // If parsing discarded a part, the remaining offsets may be ambiguous.
        if (
            !parsed.HasText
            || separators.Length < parsed.Parts.Count - 1
            || separators.Length > parsed.Parts.Count
        )
        {
            return label;
        }

        for (var i = parsed.Parts.Count - 1; i >= 0; i--)
        {
            var part = parsed.Parts[i];
            var at = i == 0 ? 0 : separators[i - 1].Index + separators[i - 1].Length;
            if (!label.AsSpan(at).StartsWith(part.Text, StringComparison.Ordinal))
            {
                return label;
            }
            var name = Name(part, songs);
            if (name != part.Text)
            {
                changes ??= new StringBuilder(label);
                changes.Remove(at, part.Text.Length).Insert(at, name);
            }
        }
        if (changes == null)
        {
            return label;
        }

        var result = changes.ToString();
        return PreservesPerformance(parsed, result, songs) ? result : label;
    }

    // A canonical name can itself include a qualifier or a separator.
    private static bool PreservesPerformance(
        ParsedTitle parsed,
        string result,
        RecordingTitles songs
    )
    {
        var after = TitleParser.Parse(result);
        if (!songs.SameSongs(parsed, after) || parsed.Parts.Count != after.Parts.Count)
        {
            return false;
        }
        foreach (var (before, next) in parsed.Parts.Zip(after.Parts))
        {
            if (
                before.SegueAfter != next.SegueAfter
                || !before.Notes.SequenceEqual(next.Notes)
                || !before.Qualifiers.SequenceEqual(next.Qualifiers)
            )
            {
                return false;
            }
        }
        return true;
    }

    private string RestoreEnding(string title, IEnumerable<PrintedSong> printed)
    {
        if (
            string.IsNullOrWhiteSpace(title)
            || printed.Take(2).ToArray() is not [var entry]
            || !entry.Title.Equals(title, StringComparison.OrdinalIgnoreCase)
            || SheetNotation.PrintedSuffix(entry.Evidence.Quote, title, definitions)
                is not { Length: > 0 } suffix
        )
        {
            return title;
        }

        var restored = title + suffix;
        var before = TitleParser.Parse(title).Parts;
        // The matching parser reads the equals sign as part of the song.
        // Check the equivalent transition while preserving the printed arrow.
        var after = TitleParser.Parse(title + suffix.Replace("=>", ">")).Parts;
        if (before.Count == 0 || before.Count != after.Count || before[^1].SegueAfter)
        {
            return title;
        }

        // For instance, a trailing '+' can be part of a name rather than a footnote.
        return before
            .Zip(after)
            .All(pair =>
                pair.First.Text == pair.Second.Text
                && pair.First.Qualifiers.SequenceEqual(pair.Second.Qualifiers)
                && pair.First.Notes.All(pair.Second.Notes.Contains)
            )
            ? restored
            : title;
    }

    private static string Name(TitlePart part, RecordingTitles songs)
    {
        var name = songs.CanonicalName(part);
        if (name == null || name == part.Text)
        {
            return part.Text;
        }

        if (name.Equals(part.Text, StringComparison.OrdinalIgnoreCase))
        {
            return part.Text.Any(char.IsLower) ? part.Text : name;
        }

        // "Axilla II" aliases "Axilla", but losing the version would change the
        // taper's account. Only expand literal short forms and initials.
        var canonical = TitleNormalizer.Normalize(name);
        var key = part.Key;
        if (
            key.Length < 3
            || key == canonical
            || part.Text.Any(c => !char.IsLetter(c) && c is not (' ' or '\'' or '’'))
            || name.IndexOfAny(['/', '(', '[']) >= 0
        )
        {
            return part.Text;
        }

        var initials = new string(
            canonical.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w[0]).ToArray()
        );
        var expansion =
            key == initials
            || canonical.StartsWith(key + " ", StringComparison.Ordinal)
            || (
                key.Contains(' ')
                && (" " + canonical + " ").Contains(" " + key + " ", StringComparison.Ordinal)
            );
        return expansion ? name : part.Text;
    }
}
