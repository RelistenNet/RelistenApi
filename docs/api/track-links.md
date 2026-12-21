# Sharing a Relisten track

A plain song link follows the best matching recording. Its destination can
drift as recordings or song matches change. Mobile shares an exact link with
the six-character track ID. Web can use either format. Both clients should
read both ID spellings before either starts sharing them.

| Listener intent | Example path |
| --- | --- |
| Hear the song on the highest-ranked matching tape | `/phish/2026/10/12/mikes-song` |
| Hear this taper’s recording | `/phish/2026/10/12/mikes-song~dqpx31` |
| Same file, alternative spelling | `/phish/2026/10/12/mikes-song?tid=dqpx31` |
| Follow a link shared before the title changed | `/phish/2026/10/12/02-mike-s-songmp3?source=0hn2d0n6bfed8jcymzpp3j5x2x` |

## What the API returns

Fetch `GET /api/v4/artists/{artistId}/shows/by-date/{YYYY-MM-DD}` and inspect
`sources[].sets[].tracks[]`. Full v4 track resources also appear on show, source
and individual track reads. GraphQL exposes the same fields on `SourceTrack` in
camel case. This example uses an illustrative short ID.

```json
{
  "id": "track_391bkkmxynf5t50eav8h6jj13f",
  "source_id": "source_0hn2d0n6bfed8jcymzpp3j5x2x",
  "title": "Mike's Song >",
  "slug": "mikes-song",
  "upstream_slug": "02-mike-s-songmp3",
  "normalized_slug": "mikes-song",
  "short_id": "dqpx31"
}
```

| Field | How to use it |
| --- | --- |
| `id` | Keep this typed track ID for API calls, playlists and playback. |
| `short_id` | Exact file across the catalog. Treat it as a string matching `^[0123456789abcdefghjkmnpqrstvwxyz]{6}$`. Keep leading zeroes. It can be missing or null before backfill. |
| `slug` | Existing display-title slug. Continue accepting it. |
| `upstream_slug` | Alias for the provider title before enrichment. Older archive.org recordings can fall back to the MP3 filename or existing slug. Some earlier spellings are unrecoverable. |
| `normalized_slug` | Preferred readable name. Uses canonical song names in order when all parts match, otherwise the recording title. |

## Counting repeats within a source

Each column counts repeats separately in playback order across all sets.
These two files have different provider titles and the same song match.

| File | `slug` | `upstream_slug` | `normalized_slug` |
| --- | --- | --- | --- |
| 1 | `01-tweezermp3` | `01-tweezermp3` | `tweezer` |
| 2 | `tweezer` | `tweezer` | `tweezer-2` |

On this tape, plain `/tweezer` opens file 1. An older `/tweezer?source=…`
link opens file 2. An ID always picks its own file, regardless of the text.
Both new columns are unique within each source. Old `slug` values stay intact,
including any historical duplicates.

## Resolving links on web and mobile

Resolve against the requested show. The tilde and `tid` are client URL syntax.
The API’s individual track route still takes a full `track_…` ID. Older payloads
and compact song previews can omit the new fields.

1. **An explicit track ID wins over the text.** Parse a final `~xxxxxx` or
   `tid=xxxxxx`. Find that `short_id` across the show's sources and select the
   matching track and its source. If both forms appear they must agree.
   An invalid, conflicting or missing target must never select another song by
   text. If an explicit source contradicts the ID, stop at the requested source.
2. **Without an ID, honor an explicit source.** Accept a full v4 ID, its
   26-character suffix, a UUID or a legacy integer. On that source only,
   check `slug` first, then `upstream_slug`, then `normalized_slug`.
3. **With neither ID nor source**, try tapes in recording picker order.
   On each tape check `normalized_slug`, then `slug`, then `upstream_slug`.
   For either text lookup, search the whole tape one column at a time.
   Take the first match in playback order in the first matching column.
4. **If the track stays unresolved**, open the requested source if known,
   otherwise the show. Do not autoplay the first file or seek to `?t=`.
   A missing show can still return 404. Apply timestamps only to a resolved track.

Use the same resolution for the page, audio, embed and share preview.
Write `normalized_slug~short_id` for an exact link. If the ID is missing,
refresh the show once when online. A legacy `slug?source=…` link can still
identify the recording, but it cannot guarantee the exact file.

[Handling previously cached shows on mobile](mobile-sync.md#opening-track-links-from-an-older-cache)
