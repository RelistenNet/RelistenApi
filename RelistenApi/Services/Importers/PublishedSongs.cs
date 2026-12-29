using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using Relisten.Normalization;
using Relisten.Normalization.Songs;

namespace Relisten.Import;

// A spelling can look equivalent and still invalidate a position-specific ruling.
// Reparse against the locked source's current matches, even on a proposal cache hit.
internal static class PublishedSongs
{
    internal sealed record CurrentTrack(
        Guid Id,
        int Position,
        int PreviousPosition,
        string Title,
        bool Curated
    );

    // Never claim a local correction simply because we would publish the
    // same spelling. Even a notes-only edit can change the provider key.
    public static ArchiveEdits KeepLocalTitles(
        ArchiveEdits edits,
        CurrentTrack[] tracks,
        ArchivePlayback[] playback,
        bool unchanged
    )
    {
        var titles = edits.Titles.ToDictionary(t => t.Position);
        var keep = new HashSet<int>();
        foreach (var track in tracks)
        {
            var position = track.Position;
            var agrees = titles.GetValueOrDefault(position)?.Title == track.Title;
            if (
                track.Curated
                || (
                    (unchanged || agrees)
                    && track.Title != playback[position - 1].Title
                    && edits.PreviousTitles?.GetValueOrDefault(track.PreviousPosition)
                        != RecordingIngestor.Stamp(track.Title)
                )
            )
            {
                keep.Add(position);
            }
        }

        return edits with
        {
            Titles = edits.Titles.Where(t => !keep.Contains(t.Position)).ToArray(),
            ProtectedTitles = keep,
        };
    }

    // Follow the same MP3 URL as the playback upsert when a file moves.
    public static async Task<CurrentTrack[]> ReadAsync(
        NpgsqlConnection connection,
        int sourceId,
        string[] urls
    ) =>
        (
            await connection.QueryAsync<CurrentTrack>(
                """
                SELECT t.uuid AS Id, array_position(@urls,t.mp3_url::text) AS Position,
                       t.track_position AS PreviousPosition, t.title,
                       EXISTS (SELECT FROM norm.track_songs ts WHERE ts.track_uuid=t.uuid
                               AND ts.author_type IN (@userType,@moderator)) AS Curated
                FROM source_tracks t
                WHERE t.source_id=@sourceId AND t.mp3_url=ANY(@urls)
                """,
                new
                {
                    sourceId,
                    urls,
                    userType = AuthorTypes.User,
                    moderator = AuthorTypes.Moderator,
                }
            )
        ).ToArray();

    public static async Task<ArchiveEdits> ProtectAsync(
        NpgsqlConnection connection,
        Guid artistUuid,
        SongVocabulary vocabulary,
        ArchiveEdits edits,
        CurrentTrack[] tracks
    )
    {
        var titles = edits.Titles.ToDictionary(t => t.Position);
        var rows = tracks
            .Where(r => titles.TryGetValue(r.Position, out var edit) && r.Title != edit.Title)
            .ToArray();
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
        var lookup = new SongLookup(
            vocabulary.Songs,
            vocabulary.Aliases,
            vocabulary.ExactOnlyAliases
        );
        var changes = rows.Where(r => existing[r.Id].Any(e => e.SongId != null))
            .Select(r => new CatalogueTrack(
                r.Id,
                null,
                lookup.ParseTrack(titles[r.Position].Title, r.Position, vocabulary.Slug == "phish")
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

        var cleanups = rows.Where(r => titles[r.Position].Cleanup).Select(r => r.Id).ToHashSet();
        var blocked = UnsafeChanges(vocabulary, changes, cleanups);
        foreach (var row in rows.Where(r => blocked.Contains(r.Id)))
        {
            titles.Remove(row.Position);
        }
        return edits with { Titles = titles.Values.OrderBy(t => t.Position).ToArray() };
    }

    internal static HashSet<Guid> UnsafeChanges(
        SongVocabulary vocabulary,
        CatalogueTrack[] changes,
        HashSet<Guid>? cleanups = null
    )
    {
        var match = Match(vocabulary, changes);
        var after = match.Records.ToLookup(r => r.TrackUuid);
        var blocked = match.Cleared.ToHashSet();
        foreach (var track in changes)
        {
            var original = track.Existing.Select(e => e.SongId).OfType<SongId>().ToArray();
            // A medley may add a new song, but cannot drop, reorder or repeat an old one.
            var songs = after[track.Uuid]
                .OrderBy(r => r.Part)
                .Select(r => r.SongId)
                .OfType<SongId>();
            // A cosmetic edit must preserve the entire ordered list, even for a partially linked medley.
            var kept =
                cleanups?.Contains(track.Uuid) == true ? songs : songs.Where(original.Contains);
            if (!original.SequenceEqual(kept))
            {
                blocked.Add(track.Uuid);
            }
        }
        return blocked;
    }

    // A placement moves a sequence together. Check even the files that
    // become unnamed again. A ruling belongs to its file and can never move.
    internal static bool PreservesSequence(
        SongVocabulary vocabulary,
        CurrentTrack[] current,
        ILookup<Guid, ExistingPart> links,
        ArchiveEdits edits,
        ArchivePlayback[] playback
    )
    {
        var labels = edits.Titles.ToDictionary(t => t.Position, t => t.Title);
        var lookup = new SongLookup(
            vocabulary.Songs,
            vocabulary.Aliases,
            vocabulary.ExactOnlyAliases
        );
        var ordered = current.OrderBy(t => t.Position).ToArray();
        var tracks = ordered
            .Select(t => new CatalogueTrack(
                t.Id,
                null,
                lookup.ParseTrack(
                    labels.GetValueOrDefault(t.Position, playback[t.Position - 1].Title),
                    t.Position,
                    vocabulary.Slug == "phish"
                )
            )
            {
                Existing = links[t.Id].ToArray(),
                IsPhishArchiveRecording = vocabulary.Slug == "phish",
            })
            .ToArray();
        if (tracks.Any(t => t.Locked || t.Existing.Any(p => p.Basis == TrackBasis.Ruling)))
        {
            return false;
        }

        var before = tracks.SelectMany(t => t.Existing).Select(p => p.SongId).OfType<SongId>();
        var matched = Match(vocabulary, tracks).Records.ToLookup(p => p.TrackUuid);
        var after = tracks
            .SelectMany(t => matched[t.Uuid].OrderBy(p => p.Part))
            .Select(p => p.SongId)
            .OfType<SongId>();
        return before.SequenceEqual(after);
    }

    private static MatchResult Match(SongVocabulary vocabulary, CatalogueTrack[] changes) =>
        TrackMatcher.Match(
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
}
