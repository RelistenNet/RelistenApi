using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Relisten.Api.Models;

namespace Relisten.Import;

/// Compare against the actual catalog, including edits made since publication.
internal sealed class ArchivePlaybackState
{
    private sealed record Row(
        int Position,
        string Title,
        string? UpstreamTitle,
        int? Seconds,
        string Url,
        string? Md5,
        string? Flac,
        string? FlacMd5,
        int? SetIndex,
        string? SetName,
        bool? Encore
    );

    private readonly Row[] rows;

    private ArchivePlaybackState(Row[] rows) => this.rows = rows;

    public static Task<ArchivePlaybackState> ReadAsync(DbService db, int id) =>
        db.WithWriteConnection(async c => new ArchivePlaybackState(
            (
                await c.QueryAsync<Row>(
                    """
                    SELECT t.track_position AS Position,t.title,t.upstream_title AS UpstreamTitle,
                           t.duration AS Seconds,t.mp3_url AS Url,t.mp3_md5 AS Md5,
                           t.flac_url AS Flac,t.flac_md5 AS FlacMd5,s.index AS SetIndex,s.name AS SetName,s.is_encore AS Encore
                    FROM source_tracks t LEFT JOIN source_sets s ON s.id=t.source_set_id
                    WHERE t.source_id=@id AND NOT t.is_orphaned ORDER BY t.track_position
                    """,
                    new { id }
                )
            ).ToArray()
        ));

    private bool SameAudio(ArchivePlayback track) =>
        track.Position <= rows.Length
        && rows[track.Position - 1] is { } row
        && row.Position == track.Position
        && SameAudio(track, row);

    private static bool SameAudio(ArchivePlayback track, Row row) =>
        row.Seconds == track.Seconds
        && row.Url.EndsWith("/" + track.Mp3.name, StringComparison.Ordinal)
        && row.Md5 == track.Mp3.md5
        && (
            track.Flac == null
                ? row.Flac == null
                : row.Flac?.EndsWith("/" + track.Flac.name, StringComparison.Ordinal) == true
                    && row.FlacMd5 == track.Flac.md5
        );

    public Dictionary<int, string> ResolveTitles(
        string identifier,
        ArchivePlayback[] playback,
        ArchiveEdits edits
    )
    {
        var titles = edits.Titles.ToDictionary(t => t.Position, t => t.Title);
        // A file can move when archive.org adds an earlier track. The upsert
        // preserves its identity by MP3 URL, so edits must follow that URL too.
        var byUrl = rows.ToDictionary(r => r.Url);
        foreach (var track in playback)
        {
            if (!byUrl.TryGetValue(track.Url(identifier), out var row))
            {
                continue;
            }
            var current = row.Title;
            if (edits.PreserveExisting || edits.ProtectedTitles?.Contains(track.Position) == true)
            {
                titles[track.Position] = current;
                continue;
            }
            if (!SameAudio(track, row))
            {
                continue;
            }
            var prior = edits.PreviousTitles?.GetValueOrDefault(row.Position);
            // A manual correction after publication survives an ordinary reimport.
            if (
                current != track.Title
                && (prior == null || prior != RecordingIngestor.Stamp(current))
                && (
                    prior != null
                    || titles.ContainsKey(track.Position)
                    || track.Title == track.Mp3.name
                )
            )
            {
                titles[track.Position] = current;
            }
        }
        return titles;
    }

    public bool Matches(
        ArchivePlayback[] playback,
        SourceSet[] sets,
        ArchiveEdits edits,
        Dictionary<int, string> titles
    )
    {
        if (rows.Length != playback.Length || !playback.All(SameAudio))
        {
            return false;
        }
        if (edits.PreserveExisting)
        {
            return true;
        }
        return playback.All(track =>
        {
            var row = rows[track.Position - 1];
            var index = Math.Max(
                0,
                Array.FindLastIndex(edits.Sets, s => s.StartTrack <= track.Position)
            );
            var display = titles.GetValueOrDefault(track.Position, track.Title);
            return row.Title == display
                && (row.UpstreamTitle ?? row.Title) == track.Title
                && row.SetIndex == index
                && row.SetName == sets[index].name
                && row.Encore == sets[index].is_encore;
        });
    }
}
