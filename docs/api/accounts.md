# Account ownership and catalog references

Read this when adding account-owned data or connecting a client to the library.
[Account contracts](../../Relisten.Accounts.Contracts/) and
[controllers](../../RelistenUserService/Controllers/) define payloads and validation.
The distinction here is between personal membership and the catalog metadata used
to display it.

## Browser routes

Native clients call `/v1/…` on the accounts host. On the website, use
`/api/user/v1/…` for resources approved in
[BrowserRouteBoundary](../../RelistenUserService/Authentication/Browser/BrowserRouteBoundary.cs).
For example, the web app can upload plays at `/api/user/v1/history/plays:batch`,
but history reads are native-only. Sign-in stays under `/auth/session/` and
the CSRF token endpoint is `/api/user/v1/csrf`.

The gateway forwards the entire `/api/user/` prefix. When adding a browser
resource, review its endpoint policy and include its service path in
`IsSharedResourcePath` if an existing family doesn't already cover it.

## Membership survives unavailable catalog data

The User Service owns `identity` and `user_data`; the catalog API owns music
metadata. Favorite writes validate target identity and exact membership without
querying the catalog. This lets account writes continue when catalog metadata is
unavailable and preserves favorites for removed or temporarily unresolved targets.
Clients resolve display data separately. A resolver failure is not an unfavorite.

Favorites are exact targets. After a canonical merge, an alias favorite and a
survivor favorite may coexist. Each removal addresses its own stored target;
new favorites use the currently displayed target. A global venue favorite covers
the physical venue across artists and never implicitly favorites its shows.

Collection favorites use the collection ID from the v4 catalog, for example
`{"kind":"collection","id":"collection_6p2jj574kf9ctskscveyefwd3n"}`. Saving a
collection leaves its artists and shows untouched. The v1 mutation batch,
snapshot and changes feed all use the same target.

Playlist favorites use `{"kind":"playlist","id":"playlist_01h455vb4pex5vsknk084sn04j"}`
as the target in the existing favorites batch, snapshot, and changes. The ID is a
playlist UUIDv7. A private bookmark stores only that ID. It can sync before an
offline-created playlist reaches the server and can be removed while the
playlist is unavailable. Playlist reads enforce access separately. Following
and publishing use their own routes.

Store unfamiliar favorite kinds with their IDs. Apply additions and removals
in the same transaction that advances the cursor.
Keep them out of display and catalog lookups until the client supports them.
Keep the cursor on upgrade. If an older build skipped a favorite, it can
remain missing on that device until the next full snapshot or a new change
for that target.

A snapshot establishes account membership; changes apply explicit ordered events
and advance the protected cursor atomically. Invalid/expired cursors require a
new snapshot. Retrying a mutation with the same identity and payload replays its
receipt; changing the payload under that identity is a conflict. These guarantees
belong to account persistence and do not depend on catalog ETags or availability.

Deploy collection support on every User Service instance before enabling
collection saves. Older instances reject these mutations. Mobile marks them
for manual retry, even after the service finishes rolling out.

Leave the enum-check migration applied when rolling back the User Service.
Reinstating the old target checks fails while a favorite, library change, or
mutation receipt still contains a `playlist` or `collection` target. Unfavoriting
preserves the existing changes and receipts.

## Play history sync

`GET /v1/history/plays` on the accounts host returns the signed-in account's
saved plays from all devices, including Sonos. It requires library read access.
Clients resolve `track_id` against the catalog separately.

- Omit `after` for the first page. On each successful response, save
  `next_cursor` after applying the page. Send it as `after` on the next request,
  even after an empty page. Keep pulling while `has_more` is true.
- `limit` accepts an integer from 1 to 1,000 and defaults to 1,000. An invalid
  limit or an unknown or repeated query parameter returns `422 invalid_request`.
- The response always includes `contract_version` (1), `plays`, `next_cursor`,
  and `has_more`. Every play field is present. `playlist_id`, `playlist_entry_id`,
  and `catalog_duration_ms` are `null` when unset. `qualified_at` and `started_at`
  are UTC RFC 3339 strings with six fractional digits.
- `app_type` is 0 for unknown, 1 for iOS, 2 for web, 3 for Sonos, or 4 for Android.
  `origin` is `live` or `anonymous_import`.
- A cursor that fails verification, belongs to a different account, or predates
  a generation rotation returns `410 sync_cursor_expired`. Discard it and start
  again without `after`. Mobile keeps its local rows and device clear cutoff,
  then applies replayed plays without duplicating existing ones. Cursors have no
  time-based expiration.

Play history is ordered by `(history_revision, play_id, qualified_at)`. Existing
plays start at revision zero. The writers serialize commits for each account so
a play uploaded late still appears after the client's cursor. Keep the cursor
opaque and use `started_at` when ordering listening history for display.

See the [response types](../../Relisten.Accounts.Contracts/History/PlayHistoryContracts.cs)
and [JSON fixture](../../Relisten.Accounts.Contracts/History/play-history-page.v1.json).

## Application identity and authentication

Application user/session/favorite/operation IDs are canonical typed strings in
storage and public contracts. Token `sub`/`sid`, profile and client account scope
must agree. OpenIddict framework keys and external provider issuer/subject retain
their own formats. A favorite's membership ID, operation ID and catalog target ID
identify different things. See [account identity types](../../Relisten.Accounts.Contracts/Identifiers/AccountIds.cs).

Native authentication uses the system browser, authorization code with S256 PKCE
and rotating refresh tokens. Browser clients receive opaque server-side sessions;
JavaScript does not receive bearer or refresh tokens. Keep browser origin/CSRF
checks and account ownership at the service boundary when adding routes. The
catalog remains anonymous, so account outages do not prevent browsing or playback.

Use [local setup](../../local-dev/README.md#run-the-net-services) for dummy or real
Google sign-in and the existing [smoke commands](../../RelistenUserService/SmokeTests/)
for session checks. Private playlists for v4 clients are implemented in the User
Service; see the [frozen contracts](../plans/active/2026-11-16-v4-playlist-contracts.md)
and [operations/recovery guide](private-playlists.md). Mobile integration and
deployment remain separate qualification steps. Public playlists, collaboration,
and Sonos proposals describe later work.
