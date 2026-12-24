using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using Relisten.Normalization.Recordings;
using Relisten.Normalization.Songs;
using Relisten.Normalization.Titles;

namespace Relisten.Import;

// Only move our own tentative gap fills. Never turn a sibling's label into
// evidence that a song was printed on this tape.
internal sealed class RecordingPlacement(
    NpgsqlConnection connection,
    PreparedRecording prepared,
    SongVocabulary vocabulary,
    ArchivePlayback[] playback,
    PublishedSongs.CurrentTrack[] current
)
{
    // A parser or model update can supply stronger evidence for unchanged
    // files. Apply the same eligibility checks as for a new placement.
    public ArchiveEdits Replay(ArchiveEdits edits, int[] positions, bool publishTitles)
    {
        if (
            prepared.Proposal is not { Complete: true } proposal
            || !publishTitles && edits.Sets.Length == 0
        )
        {
            return edits;
        }

        // Disabling titles must not withdraw the encore correction.
        var candidate = publishTitles
            ? edits
            : edits with
            {
                Titles = proposal.Edits(playback, vocabulary).Titles,
            };
        var songs = vocabulary.Index();
        if (
            Candidate(proposal, playback, candidate, songs) == null
            || Place(proposal, candidate, songs, positions) is not { } placed
        )
        {
            return edits;
        }
        return publishTitles ? placed : placed with { Titles = [] };
    }

    public async Task<ArchiveEdits> ProtectAsync(int sourceId, ArchiveEdits edits, bool unchanged)
    {
        // Validate a move across files as a unit. Applying the per-file
        // safeguard to only part of it could duplicate or drop a song.
        if (
            unchanged
            && edits.Placement == null
            && await TryMoveAsync(sourceId, edits) is { } moved
        )
        {
            return moved;
        }
        return await PublishedSongs.ProtectAsync(
            connection,
            prepared.ArtistUuid,
            vocabulary,
            edits,
            current
        );
    }

    private async Task<ArchiveEdits?> TryMoveAsync(int sourceId, ArchiveEdits edits)
    {
        if (
            prepared.Proposal is not { } proposal
            || current.Length != playback.Length
            || proposal.Setlist.Length >= playback.Length
            || edits.PreviousTitles is not { Count: > 0 }
        )
        {
            return null;
        }

        var songs = vocabulary.Index();
        var sequence = Candidate(proposal, playback, edits, songs);
        if (sequence == null)
        {
            return null;
        }
        var references = await ReferencesAsync(sourceId);
        if (
            sequence.Locate(references) is not { } positions
            || Place(proposal, edits, songs, positions) is not { } moved
        )
        {
            return null;
        }

        var links = await CatalogueState.ExistingAsync(
            connection,
            null,
            prepared.ArtistUuid,
            vocabulary.ArtistId,
            current.Select(t => t.Id).ToArray()
        );
        return PublishedSongs.PreservesSequence(vocabulary, current, links, moved, playback)
            ? moved
            : null;
    }

    private static PrintedSequence? Candidate(
        RecordingProposal proposal,
        ArchivePlayback[] playback,
        ArchiveEdits edits,
        RecordingTitles songs
    )
    {
        if (
            proposal.Review.Length != 0
            || proposal.Titles.Length == 0
            || edits.ProtectedTitles is { Count: > 0 }
            || edits.Titles.Length != proposal.Titles.Length
            || proposal.Titles.Any(t =>
                t.Action != TitleAction.FillGap
                || t.Placement != null
                || t.Support is not { Confidence: Confidence.Likely, OtherIdentifier: null }
            )
            || playback.Any(t => t.Title != t.Mp3.name)
        )
        {
            return null;
        }

        return PrintedSequence.Read(
            playback.Select(Archive.ArchiveRecording.FileFor).ToArray(),
            proposal.Setlist,
            songs
        );
    }

    private async Task<IEnumerable<RecordingFile[]>> ReferencesAsync(int sourceId)
    {
        var rows = await connection.QueryAsync<(
            int Id,
            int Position,
            string Name,
            int Seconds,
            string Title,
            string Date
        )>(
            """
            SELECT s.id, t.track_position, regexp_replace(t.mp3_url, '^.*/', ''),
                   t.duration, coalesce(t.upstream_title, t.title), s.display_date
            FROM sources target
            JOIN sources s ON s.show_id=target.show_id AND s.artist_id=target.artist_id
                          AND s.id<>target.id AND s.display_date=target.display_date
            JOIN source_tracks t ON t.source_id=s.id AND NOT t.is_orphaned
            WHERE target.id=@sourceId
              AND EXISTS (SELECT FROM links l WHERE l.source_id=s.id AND l.upstream_source_id=1)
              AND NOT EXISTS (SELECT FROM links l WHERE l.source_id=s.id AND l.upstream_source_id=3)
            ORDER BY s.id, t.track_position
            """,
            new { sourceId }
        );
        return rows.GroupBy(r => r.Id)
            .Where(g =>
                g.All(r =>
                    ArchiveOrgImporterUtils.DateInFileName(r.Name) is not { } d || d == r.Date
                )
            )
            .Select(g =>
                g.Select(r => new RecordingFile(r.Position, r.Name, r.Seconds, r.Title)).ToArray()
            );
    }

    public static ArchiveEdits? Place(
        RecordingProposal proposal,
        ArchiveEdits edits,
        RecordingTitles songs,
        int[] positions
    )
    {
        var printed = proposal.Setlist;
        if (positions.Length == 0 || positions.Length > printed.Length)
        {
            return null;
        }
        var first = printed.Length - positions.Length;
        // The previous guesses may begin before the first corroborated file,
        // for example when a crowd track was missing from the printed list.
        var count = 0;
        var parts = 0;
        while (parts < first && count < edits.Titles.Length)
        {
            parts += TitleParser.Parse(edits.Titles[count++].Title).Parts.Count;
        }
        var prefix = edits.Titles[..count];
        var remaining = edits.Titles[count..];
        // Don't divide a medley across the edge of the corroborated span.
        if (
            prefix.Any(t => t.Position >= positions[0])
            || remaining.Select(t => t.Position).SequenceEqual(positions)
            || !SameOrder(prefix, printed[..first], songs)
            || !SameOrder(remaining, printed[first..], songs)
        )
        {
            return null;
        }

        var placed = printed[first..]
            .Select((row, i) => row with { Track = positions[i] })
            .ToArray();
        var display = new RecordingPresentation(songs, placed);
        var titles = placed
            .Select(
                (s, i) => new PublishedTitle(positions[i], display.Display(positions[i], s.Title))
            )
            .ToArray();
        if (
            !PreservesNotation(remaining, titles)
            || PlaceSets(edits.Sets, printed, first, positions) is not { } sets
        )
        {
            return null;
        }
        return edits with
        {
            Titles = [.. prefix, .. titles],
            Sets = sets,
            Placement = positions,
            Printed = [.. printed[..first], .. placed],
        };
    }

    private static bool PreservesNotation(PublishedTitle[] previous, PublishedTitle[] placed)
    {
        var before = previous.SelectMany(t => TitleParser.Parse(t.Title).Parts);
        var after = placed.SelectMany(t => TitleParser.Parse(t.Title).Parts);
        return before
            .Zip(after)
            .All(pair =>
                (!pair.First.SegueAfter || pair.Second.SegueAfter)
                && pair.First.Qualifiers.SequenceEqual(pair.Second.Qualifiers)
                && pair.First.Notes.SequenceEqual(pair.Second.Notes)
            );
    }

    private static SetStart[]? PlaceSets(
        SetStart[] original,
        PrintedSong[] list,
        int first,
        int[] positions
    )
    {
        var sets = original.ToArray();
        for (var i = 1; i < sets.Length; i++)
        {
            var opening = Array.FindIndex(list, s => s.Section == sets[i].Label);
            if (opening < first)
            {
                continue;
            }

            var start = sets[i].StartTrack;
            var earliest = opening == first ? start : positions[opening - first - 1] + 1;
            var latest = positions[opening - first];
            // Keep a lead-in with the next set, but never start a set during
            // the preceding song or after its own opener.
            if (start < earliest || start > latest)
            {
                if (sets[i].HeadingMatch != HeadingMatch.Model)
                {
                    return null;
                }
                sets[i] = sets[i] with { StartTrack = start < earliest ? earliest : latest };
            }
        }
        return sets.Zip(sets.Skip(1)).All(p => p.First.StartTrack < p.Second.StartTrack)
            ? sets
            : null;
    }

    private static bool SameOrder(
        PublishedTitle[] labels,
        PrintedSong[] list,
        RecordingTitles songs
    )
    {
        var parts = labels.SelectMany(t => TitleParser.Parse(t.Title).Parts).ToArray();
        return parts.Length == list.Length
            && parts.Zip(list).All(pair => songs.SameSongs(pair.First.Text, pair.Second.Title));
    }
}
