using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using Relisten.Normalization;
using Relisten.Normalization.Songs;
using Relisten.Normalization.Titles;

namespace Relisten.Import;

// A spelling can look equivalent and still invalidate a position-specific ruling.
// Reparse against the locked source's current matches, even on a proposal cache hit.
internal static class PublishedSongs
{
    public static async Task<ArchiveEdits> ProtectAsync(
        NpgsqlConnection connection,
        int sourceId,
        Guid artistUuid,
        SongVocabulary vocabulary,
        ArchiveEdits edits,
        string[] urls
    )
    {
        var titles = edits.Titles.ToDictionary(t => t.Position);
        var rows = (
            await connection.QueryAsync<(Guid Id, int Position, string Title)>(
                """
                SELECT uuid,array_position(@urls,mp3_url::text),title FROM source_tracks
                WHERE source_id=@sourceId AND mp3_url=ANY(@changed)
                """,
                new
                {
                    sourceId,
                    urls,
                    changed = titles.Keys.Select(i => urls[i - 1]).ToArray(),
                }
            )
        ).Where(r => r.Title != titles[r.Position].Title).ToArray();
        if (rows.Length == 0)
        {
            return edits;
        }

        var existing = await CatalogueState.ExistingAsync(
            connection,
            null,
            artistUuid,
            vocabulary.ArtistId,
            rows.Select(r => r.Id).ToArray()
        );
        var changes = rows.Where(r => existing[r.Id].Any(e => e.SongId != null))
            .Select(r => new CatalogueTrack(
                r.Id,
                null,
                TitleParser.Parse(titles[r.Position].Title!, r.Position)
            )
            {
                Existing = existing[r.Id].ToArray(),
                IsPhishArchiveRecording = vocabulary.Slug == "phish",
            })
            .ToArray();
        if (changes.Length == 0)
        {
            return edits;
        }

        var blocked = UnsafeChanges(vocabulary, changes);
        foreach (var row in rows.Where(r => blocked.Contains(r.Id)))
        {
            titles.Remove(row.Position);
        }
        return edits with { Titles = titles.Values.OrderBy(t => t.Position).ToArray() };
    }

    internal static HashSet<Guid> UnsafeChanges(SongVocabulary vocabulary, CatalogueTrack[] changes)
    {
        var match = TrackMatcher.Match(
            new CatalogueState
            {
                ArtistName = vocabulary.Name,
                ArtistUuid = Guid.Empty,
                Tracks = changes,
                Songs = vocabulary.Songs,
                Aliases = vocabulary.Aliases,
                ExactOnlyAliases = vocabulary.ExactOnlyAliases ?? [],
                UnmappedSetlistSongs = [],
            }
        );
        var after = match.Records.ToLookup(r => r.TrackUuid);
        var blocked = match.Cleared.ToHashSet();
        foreach (var track in changes)
        {
            var original = track.Existing.Select(e => e.SongId).OfType<SongId>().ToArray();
            // A medley may add a new song, but cannot drop, reorder or repeat an old one.
            var kept = after[track.Uuid]
                .OrderBy(r => r.Part)
                .Select(r => r.SongId)
                .OfType<SongId>()
                .Where(original.Contains);
            if (!original.SequenceEqual(kept))
            {
                blocked.Add(track.Uuid);
            }
        }
        return blocked;
    }
}
