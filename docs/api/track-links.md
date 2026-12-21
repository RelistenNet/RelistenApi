# Sharing a Relisten track

A plain song link follows the best available recording. A link with a track ID
pins one file, even if the title, set, track number or source ranking changes.
Web and mobile should read both ID formats before either starts sharing them.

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

Within a source, each new slug identifies just one track across all sets.
Existing slugs take priority, followed by upstream names, then normalized names.
If two other files already use `tweezer` and `tweezer-2`, a third file gets
`tweezer-3`. Even a duplicated legacy slug stays reserved. Another source can
use the same spelling for a different take. Use the ID to pin the exact file.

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
   26-character suffix, a UUID or a legacy integer. Match the requested slug
   against `slug`, `upstream_slug` and `normalized_slug` on that source. Count
   distinct matching tracks, since one file can have three identical names.
3. **With neither ID nor source**, use the highest-ranked source containing
   a unique match. Use the same ordering as the recording picker.
4. **If the track stays unresolved**, open the requested source if known,
   otherwise the show. Do not autoplay the first file or seek to `?t=`.
   A missing show can still return 404. Apply timestamps only to a resolved track.

Use the same resolution for the page, audio, embed and share preview. To share
a chosen tape, write `normalized_slug~short_id` even if the tape ranks first.
If the ID is unavailable, keep the old `slug?source=…` format.

[Handling previously cached shows on mobile](mobile-sync.md#opening-track-links-from-an-older-cache)
