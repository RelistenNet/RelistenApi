# Playlist ranges: playing part of a track

Status: built in the User Service, 2026-12-05. Clients not yet built.

A playlist entry can play part of its track: the jam out of a Tweezer, not the composed section around it. Consecutive entries crossfade where they don't join seamlessly. This covers the storage and contract. The web's editor and player are in relisten-web's [`docs/playlist-ranges.md`](../../../relisten-web/docs/playlist-ranges.md).

The same two fields cover four things people do with jams, and none of them needs more data:

| What                      | Entries                                                       |
| ------------------------- | ------------------------------------------------------------- |
| A jam from a track        | Tweezer 11:30–19:05                                           |
| Chapters of one jam       | Tweezer 0:00–4:12, text, Tweezer 4:12–11:30, text, Tweezer 11:30–19:05 |
| A jam with a part skipped | Tweezer 0:00–3:00, Tweezer 12:00–19:05                        |
| A jam across a track split | Tweezer 19:05–end, Tweezer Reprise (untrimmed)               |

Chapters and skips are only neighbouring entries of the same track whose ranges meet or don't. The editor keeps a chapter's seam in step on both sides (one batch, which commits atomically); the server knows nothing about chapters.

## Storage

- Add nullable `start_ms int` and `end_ms int` to `playlist_entries`. Null is the start or end of the file.
- A check constraint: both null on a text entry; `start_ms >= 0`; when both are set, `end_ms - start_ms >= 5000`.
- The server doesn't check a range against the track's duration, as it checks a `track_id` only syntactically. Clients clamp: an `end_ms` past the file's end plays to the end.
- Add `crossfade_ms int not null default 4000` to `playlists`, accepted from 0 to 12000. 0 turns fades off for the playlist. It's the length of every join that isn't seamless; which joins those are is the client's rule (the web doc), since it depends on the play order, not the stored order.

## Contract

- `segments[].entries[]` in create requests, `insert_segment` and `insert_entries` take optional `start_ms` and `end_ms`.
- `update_entry` takes `start_ms` and `end_ms` with the same optional semantics as `description`: present sets it, `null` clears it, absent leaves it alone. The constraint is checked on the entry as it will be, so setting only `start_ms` is checked against the stored `end_ms`. A refused range is `422 invalid_playlist_operation`. Range edits advance the revision.
- Create requests and `update_metadata` take `crossfade_ms`.
- Snapshots, public snapshots and `entry_upserted` carry `start_ms` and `end_ms` (null when unset); playlist metadata carries `crossfade_ms`.
- `PlaylistHasher` adds the fields only when present, so existing receipts keep their hashes.
- Copies keep ranges and `crossfade_ms`.
- The MCP's playlist reads include ranges, so an agent describing a playlist says what plays.
- Shared vectors (`RelistenUserServiceTests/Fixtures/playlists/`) gain range cases: insert with a range, set one end, clear one end, a refused short range, a range on a text entry.

## Derived facts

- `catalog_duration_seconds` (`PlaylistCatalogIndex`) sums what each entry plays: `least(coalesce(end_ms, duration_ms), duration_ms) - coalesce(start_ms, 0)`, floored at 0. Card lengths and the OG image follow.
- Plays are unchanged: a clip played counts as the track played, with playlist credit as now. Listened time is summed from track durations, so it's overstated for clips. Accepted.

## Timestamp links

`#t=` and `#entry=…&t=` stay times in the file, not in the clip, so they match setlists, other people's notes and the untrimmed track. A link outside its entry's range renders as its label text, and a bare timestamp in a track description is linked only inside the range (today's rule is the track's duration).

## Clients that predate ranges

They ignore the new fields and play whole tracks with no fades, which is an acceptable fallback. Their edits send no range fields, so they leave ranges alone. Sonos plays whole tracks.
