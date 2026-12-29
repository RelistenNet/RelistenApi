# Integrating the catalog API

Read this when adding a catalog screen or changing how catalog data reaches a
client. [Swagger](http://localhost:3823/api-docs/index.html) defines the routes,
parameters and response fields. This guide explains how the music entities relate
and which data a client may treat as authoritative.

Web clients can also use the read-only [V4 GraphQL catalog](graphql/README.md) at
`/api/v4/graphql`. It shares catalog readers and public mappings with REST and adds
selected graph traversal, bounded connections, and operation budgets. REST retains
its complete collections, validators, and sync-oriented contract.

## Get a free v4 client key

[Email team@relisten.net](mailto:team@relisten.net?subject=Relisten%20API%20key) with your app’s name, what you’re building and how to reach you. Include a rough traffic estimate if you have one. Please credit Relisten and the original providers.

Send the full value once in the `X-Relisten-Client-Key` header on every v4 catalog request. In Swagger, choose **Authorize** and paste the value. Keep keys out of URLs and source control. The key identifies the integration and grants no account or admin access.

```sh
curl -H "X-Relisten-Client-Key: $RELISTEN_CLIENT_KEY" https://api.relisten.net/api/v4/artists
```

If you receive `401 invalid_client_key`, check the header and contact us before retrying. For `503 client_keys_unavailable`, wait for the interval in `Retry-After`.

## Artist capabilities and providers

V4 artist resources expose `features` as a decimal string encoding an unsigned
64-bit mask, for example `"8388608"` (normalization only). OpenAPI declares it as
a `string`. A set bit means true, an unset bit means false; `"0"` means no capabilities. Bit positions never change or get reused. Clients must
ignore unknown bits. The separate `featured` field keeps its existing meaning.

- Bit 0 (`1`): `descriptions`.
- Bit 1 (`2`): `eras`.
- Bit 2 (`4`): `multiple_sources`.
- Bit 3 (`8`): `reviews`.
- Bit 4 (`16`): `ratings`.
- Bit 5 (`32`): `tours`.
- Bit 6 (`64`): `taper_notes`.
- Bit 7 (`128`): `source_information`.
- Bit 8 (`256`): `sets`.
- Bit 9 (`512`): `per_show_venues`.
- Bit 10 (`1024`): `per_source_venues`.
- Bit 11 (`2048`): `venue_coords`.
- Bit 12 (`4096`): `songs`.
- Bit 13 (`8192`): `years`.
- Bit 14 (`16384`): `track_md5s`.
- Bit 15 (`32768`): `review_titles`.
- Bit 16 (`65536`): `jam_charts`.
- Bit 17 (`131072`): `setlist_data_incomplete`.
- Bit 18 (`262144`): `track_names`.
- Bit 19 (`524288`): `venue_past_names`.
- Bit 20 (`1048576`): `reviews_have_ratings`.
- Bit 21 (`2097152`): `track_durations`.
- Bit 22 (`4194304`): `can_have_flac`.
- Bit 23 (`8388608`): `normalization`.

JavaScript numbers represent integers exactly only through `2^53 - 1`, and
number bitwise operators coerce to 32 bits. The decimal string preserves the full
unsigned 64-bit range (`0` through `18446744073709551615`). Decode and test flags
with the generated TypeScript helper; keep the string when saving JSON:

```ts
import { ArtistFeature, hasArtistFeature } from "./artist-features";

if (hasArtistFeature(artist, ArtistFeature.Normalization)) {
  // Normalized metadata is enabled for this artist.
}
```

Copy or import [the generated module](../../clients/typescript/artist-features.ts)
into a TypeScript client. It exports named decimal-string constants and the
`hasArtistFeature` helper, so callers never copy bit positions or expand the mask.
The helper uses `BigInt` internally and requires runtime support for it. It uses
no bigint literals, so it can compile with an ES2017 target and ES2020 (or newer)
library definitions.

OpenAPI publishes all flag names and decimal-string values under
`components.schemas.ArtistResource.properties.features.x-feature-flags`, and on
`RankedArtistResource` as well. An excerpt:

```json
{
  "x-feature-flags": {
    "Descriptions": "1",
    "Normalization": "8388608"
  }
}
```

The map and human-readable description both come from `ArtistFeatures.cs`. The
TypeScript generation tool builds the real V4 Swagger document and reads that
map; it starts no API server and connects to no database. From the repository root:

```sh
dotnet run --project tools/generate-artist-features
dotnet run --project tools/generate-artist-features -- --check
node --test clients/typescript/artist-features.test.mjs
```

Regenerate the module when adding a feature. `--check` fails if the checked-in
module differs from the current schema; an optional output path after `--` lets
clients generate the same module directly into their own source tree. The Node
tests require Node 22.18 or newer for TypeScript loading. Other OpenAPI generators
must explicitly consume `x-feature-flags` to produce equivalent named constants.

`upstream_sources` contains only `{ provider, upstream_identifier }` assignments.
`provider` uses the shared `UpstreamProvider` string enum (`archive.org`, `phish.in`,
`phish.net`, `setlist.fm`, `phantasytour.com`, `jerrygarcia.com`, `panicstream.com`,
`local`). An unrecognized stored provider is returned as `null` without failing
artist reads; its upstream identifier is retained. Multiple assignments remain
separate. Provider URLs, descriptions and credit lines are no longer repeated
on each artist. List, detail, search, ranking and resolver artist resources share
this representation.

This is a breaking V4 response change. Clients must update feature decoding and
provider handling together, then refresh persisted artist and song/venue browse
responses. Existing V2/V3 resources and database records are unchanged; no schema
migration or backfill is required.

## Shows group recordings; tracks identify playable files

One show can have several recordings, each represented by a source. A source
contains sets and playable tracks. A track identifies a file, so a medley can
contain several songs without becoming several playable tracks. Normalized parts
provide song matches, qualifiers and transitions; they do not provide seek offsets.
Normalization adds metadata to a file while preserving its imported title,
playback URL and ordering. See [sharing a track](track-links.md) for the URL
contract and how older links resolve.

Start with artist → years → selected year → show. Fetch sources, song file matches
and other collections when the listener opens them. Full show detail includes the
recording hierarchy; a show summary does not. Retain that distinction when applying
responses to a local database: a summary's omitted children say nothing about the
children already stored. See [local persistence](mobile-sync.md).

## Find shows by song or duration

Use `POST /api/v4/artists/{artistId}/shows/search` for artists with `norm_catalogue`.
MCP exposes the same [query](examples/show-finder/request.json) as `search_shows(artist, query)`.
The [response](examples/show-finder/response.json) includes show summaries, matching
songs and at most one recommended recording per show. Repeat the query with
`cursor` set to `next_cursor` for another page. The API defaults to 25 shows and
MCP to five.

To rank shows by plays in the past year, use `"sort":{"by":"plays_1y"}`.
To count only plays of Tweezer at each show, give its song rule the key `tw`
and use `"sort":{"by":"song_plays_1y","key":"tw"}`. For the past 30 days,
use `plays_30d` or `song_plays_30d` with the same key rules.

For a 20-minute Tweezer, set `duration.measure` to `longest` and `min_seconds` to
1200. Finder compares the median across tapes. Use `total` to count time across
returns. The existing `/performances` filter accepts a single qualifying file,
including a medley, so it can give a different answer.

A match can have no recommendation when no single recording meets every bound
or the files are unavailable. Show the concert anyway. For playlists, use
`selected_by_default` and deduplicate track IDs in performance order. A shared
file plays in full. See the [filter and playback rules](../plans/active/2026-12-24-show-finder.md).

## Imported observations and canonical entities serve different purposes

An imported venue or song belongs to an artist's upstream catalog. A canonical
venue identifies a shared physical place; a canonical song is still artist-owned.
Changing an imported ID's prefix cannot convert one into the other. Their link
requires accepted normalization evidence. A show's venue assignment can differ
from its source's imported venue observation.

Normalization is optional and can be incomplete. Artist venue/song browse lists
return only canonical entries when normalization is enabled, even if coverage is
incomplete or the canonical list is empty. Otherwise they return imported entries.
Follow each entry's kind; a client does not need a feature-flag decision to select
a browsing route. The normalization bit permits normalized reads but does not
promise coverage.
The imported inventory and detail routes, and imported references in the resolver,
remain available for either kind of artist. Embedded imported venues and track titles
continue to describe the original observations.

For a normalized show, use the complete local concert date to select a name
from `artist_venue.venue.name_periods`. Each period includes `name`, an inclusive
`valid_from` and an exclusive `valid_to` (YYYY-MM-DD, null for an open end).
Periods are sorted and never overlap. For a partial date, gap or empty array,
use the canonical venue's `name`. Use that same name for the venue page title.
The `names` list supports discovery and includes undated aliases. Boundaries
can be approximate. Performance results already resolve the venue string.
Keep imported track titles and use the imported venue when no canonical venue exists.

`GET /api/v4/venues` lists canonical venues across all artists as a `VenueResource[]`,
ordered by name (ordinal) and then ID. Each surviving venue appears once, including
venues with no shows or no artists approved for normalization. Merged IDs are
excluded; their aliases remain on the surviving venue. The list uses the same
metadata and approved-artist `global_show_count` as global venue detail, without
embedding `shows` or artist-specific wrappers. It is a complete, unpaginated
canonical inventory; imported venues remain in artist-scoped inventories.

A show's `artist_venue` represents the artist/place pair, with that artist's show
count. Its nested venue's global count spans approved artists. An imported venue's
count covers its entire imported group. During partial normalization, an imported
group can overlap canonical groups, so combining imported inventory counts with
canonical group counts can double-count shows. Canonical song counts/shows require exact recording matches; imported song
counts/shows use setlist evidence and cannot identify a playable file. See
[count maintenance](../normalization-counts.md) before changing these definitions.

Imported song resources always include `normalized_song_id`: the surviving `song_…`
ID from approved mapping evidence, or `null` if no usable mapping is available.
The link follows song merges. It does not replace the imported ID, metadata, or
setlist-backed show collection. Inventory, detail and resolver responses expose
the same link. Approved browse lists contain only canonical songs; search selects
canonical targets where mapped and otherwise retains imported results.

Canonical song detail's `shows` entries contain `{ show, timings }`.
Each timing bucket takes the longest positive, known matching file per source,
then reports `source_count`, `min`, `max`, `avg` and `median` across those maxima.
A short reprise therefore does not dilute a recording's timing sample. Durations
are whole-file seconds; they do not measure a song's segment within a medley.
`single_song` requires fully resolved parts with only that canonical song; resolved
non-song parts are ignored. `multi_song` requires at least two known canonical songs.
One-song files with unresolved parts contribute to neither timing bucket.

Average and median values are rounded to two decimals. An empty timing bucket is
null; missing durations or incomplete interpretations never remove a matched show.

Add `?include_tracks=top` or `?include_tracks=all` to include a `tracks` array in
each song-show entry. `top` lists the matching files of one source per show: the first source
containing the song in the clients' default order (soundboard, then Charlie Miller
or Peter Costello transfers, then the higher etree ID, then the higher weighted
rating). See [source ranking](../../RelistenApi/Services/Catalog/CatalogSourceRanking.cs).
`all` lists every matching file, with each show's sources in that order. Each file
appears once with only `id`, `source_id`, `show_id`, `title`, `slug`, `duration`
and `mp3_url`, including files without usable timing samples. The key is omitted
by default and with `include_tracks=none`; omission does not clear any files already stored
by a client. Timings always summarize every source. Use the song's `/tracks` route
for full track resources, including FLAC URLs, checksums and normalization.

Imported song details still return plain show summaries because setlists cannot
identify the file to time.

## Identity and saved references

UUID-backed public IDs losslessly encode the existing catalog UUID. Canonical
venue/song and artist-venue IDs are native short strings. Clients generally keep
all IDs opaque; mobile decodes UUID-backed catalog IDs at its storage adapter to
preserve existing download filenames and playback references.

Canonical merges return a survivor ID. Deleted canonical IDs are reserved against
reuse so a saved reference cannot silently point to a different place or song.
Saved references may therefore resolve as redirected, retired or unavailable.
Unavailable metadata does not imply that a listener removed a favorite. The
resolver returns entity patches, without ownership of unreturned child collections.

Use `collections[].slug` from search to build a collection URL. If a bookmark
only gives you the slug `jerry-garcia-family`, fetch
`GET /api/v4/collections/by-slug/jerry-garcia-family`. It returns the same
summary as `GET /api/v4/collections/{id}`. Use the returned `collection_…` ID
for the artists, years and shows routes. Unknown slugs and collections with no
available shows return 404.

To sort collections alongside artists, use `popularity` from `GET /api/v4/collections`
or either detail route. Popular uses `windows["1y"].plays` and Trending uses
`momentum_score`. A missing or null score sorts as zero. Search results omit
these scores.

NYCTaper and Aadam Jacobs count plays of their own eligible recordings, even
when a show also offers other tapes. Jerry Garcia counts all recordings by the
artists in the family. Scores refresh nightly, so new shows can appear before
their plays count.

For an all-years table, fetch these two lists in parallel and join on `artist_id`.

- `GET /api/v4/collections/{id}/shows` returns all show summaries, earliest first.
  Pass `?performer={artist_id}` to limit the list to one artist within the collection.
  A valid artist ID with no matches returns `[]`.
- `GET /api/v4/collections/{id}/artists` returns each performer's `artist_id`,
  `name`, `slug` and `show_count` within this collection. Use this list for
  names and links. The main artist directory omits search-only performers.

`artists/{artistId}/songs/by-slug/{slug}` returns the same song detail as
`songs/{songId}`, including `include_tracks`, for that artist's canonical song slug. A merged
song's slug returns the survivor, so a client redirects when the returned `slug`
differs from its URL. Imported song slugs are not accepted here; resolve them with
the reference resolver.

Canonical venue slugs support readable URLs through the explicit global and
artist-scoped `venues/by-slug/{slug}` routes. They return the same resource as an
ID lookup, including the survivor's current ID and slug after a merge. Imported
artist-specific slugs can identify different show collections; resolve saved
imported URLs with the reference resolver's `legacy_slug` scheme and imported kind.

The [catalog types and codec](../../Relisten.Identifiers/),
[normalization IDs](../../Relisten.Normalization/NormIds.cs) and
[reference lookup](../../RelistenApi/Services/Catalog/CatalogReferenceLookup.cs)
define supported identities and lookup schemes. Swagger publishes their wire forms.

## Ranking scores have a comparison population

Ordinary show/year resources carry artist-local popularity. Artist resources and
global popular/trending views use global comparisons; momentum is a separate
discovery score. The same show can legitimately have different scores in different
views. Treat ranking views as online results rather than writing their contextual
scores into the ordinary offline catalog. Opening a ranked item loads its ordinary
detail before catalog persistence. [Stored popularity](../popularity/README.md)
explains refresh ownership and failure recovery.

## Where changes belong

V4 [catalog reads](../../RelistenApi/Services/Catalog/), including
`POST /catalog/resolve`, prefer the replica. A recent import or correction can
take time to appear. If the replica connection is unavailable, the session can
open on the primary. Once a read-only, repeatable-read snapshot starts, a
query failure ends the read without replaying it on the primary. Play reports
write to the primary.

[Resource projections](../../RelistenApi/Models/Api/V4/)
produce the public representation. Normalization owns canonical links and vocabulary;
imports own original recording metadata. Keep batch hydration shared across routes.
Existing v2/v3 readers remain independent for older clients.

A client transport returns API responses; its repositories own local mapping and
collection membership. The [User Service](accounts.md) owns account membership
independently of catalog availability. Public play activity represents anonymous
track starts, not an authenticated listener's history or measured listening time.
Live history selects events separately from catalog hydration and is a best-effort
activity view.
