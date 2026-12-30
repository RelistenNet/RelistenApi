using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Relisten.Api.Models;
using Relisten.Data;
using Relisten.Normalization.Recordings;

namespace Relisten.Import;

/// <summary>Writes ordered Archive audio and its set boundaries in the caller's recording transaction.</summary>
public sealed class ArchivePlaybackWriter(
    DbService db,
    SourceSetService sets,
    SourceTrackService tracks
)
{
    // A compilation can supply many sources. Individual tracks can also come
    // from a different Archive upload of the same show.
    internal async Task<int> SaveAsync(
        Source source,
        string item,
        ArchivePlayback[] playback,
        ArchiveEdits edits
    )
    {
        SetStart[] starts = edits.Sets.Length == 0 ? [new("Set", 1, null)] : edits.Sets;
        var rows = starts
            .Select(
                (start, index) =>
                    new SourceSet
                    {
                        source_id = source.id,
                        index = index,
                        name = start.Label,
                        is_encore = start.Label.Contains(
                            "encore",
                            StringComparison.OrdinalIgnoreCase
                        ),
                        updated_at = source.updated_at,
                    }
            )
            .ToArray();

        var current = await ArchivePlaybackState.ReadAsync(db, source.id);
        var titles = current.ResolveTitles(item, playback, edits);
        if (current.Matches(item, playback, rows, edits, titles))
        {
            return 0;
        }

        var saved = (await sets.UpdateAll(source, rows, SourceSetUuidVersion.V1)).ToDictionary(
            set => set.index
        );
        var slugs = new TrackSlugs();
        var audio = playback.Select(track =>
        {
            var index = edits.SetIndex(track.Position);
            var display = titles.GetValueOrDefault(track.Position, track.Title);
            return new SourceTrack
            {
                title = display,
                upstream_title = display == track.Title ? null : track.Title,
                track_position = track.Position,
                source_set_id = saved[index].id,
                source_id = source.id,
                duration = track.Seconds,
                slug = slugs.Next(SlugUtils.Slugify(display)),
                mp3_url = track.Url(item),
                mp3_md5 = track.Mp3.md5,
                flac_url =
                    track.Flac == null
                        ? null
                        : $"https://archive.org/download/{track.Item ?? item}/{track.Flac.name}",
                flac_md5 = track.Flac?.md5,
                updated_at = source.updated_at,
                artist_id = source.artist_id,
            };
        });

        var inserted = await tracks.InsertAll(source, audio);
        return saved.Count + inserted.Count();
    }
}
