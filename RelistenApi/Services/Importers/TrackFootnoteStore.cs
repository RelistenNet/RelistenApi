using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Extensions.Logging;
using Relisten.Api.Models;
using Relisten.Normalization.Recordings;

namespace Relisten.Import;

internal static class TrackFootnoteStore
{
    // Both providers hold the source lock. Read after the playback upsert
    // so a local title edit wins even when a reimport changes file order.
    // Notes can change without any audio, title or set changes.
    public static Task<bool> RefreshAsync(
        DbService db,
        Source source,
        IEnumerable<PrintedSong> printed,
        ILogger logger,
        bool includeDescription = true,
        IReadOnlyList<RecordingText>? sheets = null
    ) =>
        db.WithWriteConnection(async connection =>
        {
            await connection.ExecuteAsync("SAVEPOINT track_footnotes");
            try
            {
                var tracks = (
                    await connection.QueryAsync<(int Id, int Position, string Title)>(
                        """
                        SELECT id, track_position, title FROM source_tracks
                        WHERE source_id=@id AND NOT is_orphaned
                        """,
                        new { source.id }
                    )
                ).ToArray();
                var reader = new TrackFootnotes(
                    includeDescription ? source.description : null,
                    source.taper_notes,
                    printed,
                    sheets
                );
                var notes = reader.Read(tracks.Select(t => (t.Position, t.Title)).ToArray());
                var count = await connection.ExecuteAsync(
                    """
                    UPDATE source_tracks t SET footnotes=v.notes, updated_at=now()
                    FROM unnest(@ids::int[],@titles::text[],@notes::text[]::jsonb[]) AS v(id, title, notes)
                    WHERE t.id=v.id AND t.title=v.title AND t.footnotes IS DISTINCT FROM v.notes
                    """,
                    new
                    {
                        ids = tracks.Select(t => t.Id).ToArray(),
                        titles = tracks.Select(t => t.Title).ToArray(),
                        notes = notes.Select(Serialize).ToArray(),
                    }
                );
                await connection.ExecuteAsync("RELEASE SAVEPOINT track_footnotes");
                return count > 0;
            }
            catch (Exception e)
                when (e is not OperationCanceledException and not OutOfMemoryException)
            {
                await connection.ExecuteAsync(
                    "ROLLBACK TO SAVEPOINT track_footnotes; RELEASE SAVEPOINT track_footnotes"
                );
                logger.LogWarning(e, "Could not refresh track footnotes for {Source}", source.uuid);
                return false;
            }
        });

    private static string? Serialize(TrackFootnote[] notes) =>
        notes.Length == 0 ? null : JsonSerializer.Serialize(notes, JsonSerializerOptions.Web);
}
