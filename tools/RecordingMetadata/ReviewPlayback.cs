using Relisten.Import.Archive;

namespace Relisten.RecordingMetadata;

internal sealed record ImportedSet(int StartTrack, string? Label);

// The review can show production titles by position only after the same
// identity and edit checks as preview. A held tape is still useful for
// inspecting the item's evidence, but cannot show a catalog delta.
internal sealed record ReviewPlayback(string? Hold, string[] Titles, ImportedSet[] Sets)
{
    public static ReviewPlayback? Compare(ReviewCase item, Snapshot snapshot)
    {
        if (item.Catalog?.Playback is not { } source)
        {
            return null;
        }

        source.Validate();
        if (
            source.ArtistId != item.ArtistId
            || source.ShowId != item.ShowId
            || source.Identifier != item.Identifier
        )
        {
            throw new InvalidDataException("The catalog export belongs to a different recording.");
        }

        var problem = source.CurationHold ?? source.Mismatch(snapshot.Input);
        if (problem != null)
        {
            return new(problem, [], []);
        }

        var sets = new List<ImportedSet>();
        Guid? previous = null;
        for (var index = 0; index < source.Tracks.Length; index++)
        {
            var id = source.Tracks[index].SetUuid;
            if (previous == id)
            {
                continue;
            }

            var name = item.Catalog.SetNames?.GetValueOrDefault(id);
            sets.Add(new(index + 1, name == null ? null : ArchiveRecording.Clean(name)));
            previous = id;
        }

        return new(
            null,
            source.Tracks.Select(t => ArchiveRecording.Clean(t.Title)).ToArray(),
            sets.ToArray()
        );
    }
}
