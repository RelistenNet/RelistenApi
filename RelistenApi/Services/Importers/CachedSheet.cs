using System;
using System.Linq;
using System.Text.Json;
using Relisten.Import.Archive;
using Relisten.Normalization.Recordings;

namespace Relisten.Import;

// Keep the public text as published. Only the extraction path uses the
// contact-filtered copy. A checksum always refers to the original bytes.
internal sealed record CachedSheet(string Name, string Text, string? Md5)
{
    public static CachedSheet[]? Read(string? text) =>
        text == null ? null : JsonSerializer.Deserialize<CachedSheet[]>(text);

    // During a failed or disabled extraction, retain the public copy only
    // if the provider still lists exactly the same files and digests.
    public static CachedSheet[]? Verified(string? stored, ArchiveTextFile[]? manifest)
    {
        var sheets = Read(stored);
        return
            sheets != null
            && manifest != null
            && sheets.Length == manifest.Length
            && sheets.All(s => manifest.Any(s.Matches))
            ? sheets
            : null;
    }

    public bool Matches(ArchiveTextFile file) =>
        !string.IsNullOrWhiteSpace(file.Md5)
        && Name == file.Name
        && string.Equals(Md5, file.Md5, StringComparison.OrdinalIgnoreCase);

    public RecordingText ForExtraction() =>
        new(ArchiveRecording.Clean(Name), RecordingTextFilter.Filter(Text) ?? "");
}
