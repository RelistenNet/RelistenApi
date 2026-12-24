using System;
using System.Collections.Generic;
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
    public static CachedSheet[]? Verified(
        CachedSheet[]? sheets,
        IReadOnlyList<ArchiveTextFile>? manifest,
        string[]? eligible = null
    )
    {
        // Only a matching proposal fingerprint can attest to exclusions.
        if (eligible != null && manifest != null)
        {
            manifest = manifest.Where(file => eligible.Contains(file.Name)).ToArray();
        }

        if (sheets == null || manifest == null || sheets.Length != manifest.Count)
        {
            return null;
        }
        var ordered = new CachedSheet[manifest.Count];
        for (var i = 0; i < manifest.Count; i++)
        {
            if (sheets.FirstOrDefault(s => s.Matches(manifest[i])) is not { } match)
            {
                return null;
            }
            ordered[i] = match;
        }
        return ordered;
    }

    public bool Matches(ArchiveTextFile file) =>
        !string.IsNullOrWhiteSpace(file.Md5)
        && Name == file.Name
        && string.Equals(Md5, file.Md5, StringComparison.OrdinalIgnoreCase);

    public RecordingText ForExtraction() =>
        new(ArchiveRecording.Clean(Name), RecordingTextFilter.Filter(Text) ?? "");
}
