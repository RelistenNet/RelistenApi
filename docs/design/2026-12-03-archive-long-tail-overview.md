# Bringing the Archive long tail into Relisten

**Draft for discussion · December 3, 2026**

Relisten will import every recording in archive.org's Taper's Section, the Aadam Jacobs Collection, and the small Live Music Archive collections it skips today. Each recording becomes an ordinary source under an ordinary artist, so playback, show pages, popularity and search need no new read paths. Most new artists can only be found by search, so the curated lists stay as good as they are now.

Four rules keep this additive:

1. **App Store builds see no change.** They read the v2 and v3 APIs. Every artist list and global endpoint those APIs serve keeps returning the artists it returns today, plus newly listed ones, and never an artist those builds can't open.
2. **v4 changes with this project.** v4 and account sync exist only in TestFlight builds. The server and app changes ship before that version reaches the App Store, through one OTA update for testers. A tester on an older beta is asked to update.
3. **Visibility is a field on the artist.** Each artist is featured, listed or search only. The featured list stays as it is. The v4 artist list returns featured and listed artists.
4. **Artists are approved before recordings publish.** Live Music Archive collections create artists on their own. A Taper's Section or Aadam label becomes an artist only after someone accepts it. A first label pass covers today's labels in bulk, and later unknown labels wait in an admin review queue.

The [Archive collections design](2026-12-03-archive-collections.md) describes ownership mechanics in more detail; its separate observation store is replaced here by scanning Archive directly. Where it conflicts with this page, this page wins.

## Decisions

| Decision | Source |
|---|---|
| Import every eligible recording from Taper's Section, the Aadam Jacobs Collection and the Live Music Archive, including Live Music Archive collections with fewer than 5 items. Items without a usable date or playable files are held, as the Archive importer holds them today. | Alec |
| The featured list stays as it is. | Alec |
| The v2 and v3 APIs keep their current behavior. v4 and account sync are TestFlight-only, so they change freely; testers update through one OTA. | Alec |
| An existing artist stays in the All Artists list with at least 100 plays in the last year. A manual pass promotes well-known artists below that line. | Alec |
| A new artist enters the All Artists list at 20 or more shows, or by promotion once it has at least 5 shows. | Alec |
| Non-performer labels, such as "Various Artists", blogs and uploader credits, never become artists. A moderator can override this. | Alec |
| Live Music Archive collections create artists automatically. Taper's Section and Aadam labels need an accepted decision first. | Alec |
| Fixing an artist after publication may give the moved sources new IDs. These are long-tail recordings, so broken downloads or playlist entries for them are acceptable. | Alec |
| Taper's Section Phish tapes go into the existing Phish artist. Phish shows offer every tape, with the phish.in recording first in the updated app. App Store builds see the new tapes too. | Alec |
| The Aadam Jacobs Collection gets its own page. Taper's Section does not. | Alec |
| A few artists get a family page. The Jerry Garcia page covers JGB, Legion of Mary and his other projects, in one show list with each show labeled by performer. | Alec |
| Artists with fewer than about 20–30 shows get a compact page: shows grouped by year on one screen instead of a year list. | Alec |

## The artist's visibility

| Level | Where it appears | After the listing pass |
|---|---|---|
| **Featured** | Eligible for the app's main Artists tab | The same 230 artists as today. The tab's own selection, favorites plus the 50 most-played eligible artists and the separate `Featured` bit, doesn't change. |
| **Listed** | The All Artists screen | About 1,127 artists: existing artists with at least 100 plays, new artists with 20+ shows, and promotions |
| **Search only** | Search, direct links, the Aadam page and family pages | About 16,000 artists, nearly all of them new |

The counts come from running these rules over the production catalog and the October capture of both collections, including the small Live Music Archive collections. They are planning estimates from the analysis behind this page. Phase 1 recomputes them from the database. The *listing pass* is the one-time run of these rules over existing artists; it sets each existing artist's starting level.

**Fields.** The artist keeps its existing `featured` flags and gains two columns.

| Field | Meaning | Changes when |
|---|---|---|
| `featured` (existing) | The `Featured` and `AutoCreated` bits, unchanged. An artist whose flags aren't exactly `AutoCreated` is featured, which is how the app's main tab already reads it. | Never by this project |
| `listed` (new) | An `AutoCreated` artist is in All Artists. A column rather than a third `featured` bit, because `featured` is serialized in v2, v3 and v4 and installed apps compare it with `!= 2` to build the main tab, so a new bit would put every listed artist there. | The listing pass, the 20-show rule, promotion and demotion by hand |
| `predates_long_tail` (new) | The artist existed before this project. v2 and v3 keep returning it, and the 20-show rule doesn't apply to it | Set once by the migration; never changes |
| `visibility` (v4 JSON only) | `featured`, `listed` or `search_only`, computed from the two above | — |

v2 and v3 return an artist that predates the long tail or isn't search only. Existing artists below 100 plays therefore leave the v4 list but stay in v2 and v3. A new artist reaches App Store builds once it's listed. That includes a new Live Music Archive artist with 5 or more items, which today appears in v3 at once; App Store builds are about to be replaced by the v4 release, so the delay is accepted.

JGB shows how visible an `AutoCreated` artist already is. It came from the Live Music Archive's `JGB` collection through the Archive artist indexer, so it is absent from the main tab. It is still on the All Artists screen and in every API response. It has 377 shows and 2,503 plays in the last year, so it stays listed.

**Becoming listed.** After the listing pass, an artist created by this project or later is listed when a rebuild takes it from under 20 shows to 20 or more, and any artist can be promoted by hand. Existing artists aren't listed by show count, because most of them have 20 or more shows and the rule would undo the 100-plays line. **Proposal:** it is also listed when it reaches 100 plays in a year, so an artist people find through search can earn its place. Promotion happens in two places:

- **Before import.** Earlier work produced promotion lists for existing artists below 100 plays and for Taper's Section and Aadam performer labels (`2026-12-03-artist-promotion-sheet.md`). Tyler Childers and Mt. Joy are in this group. The first label pass records these as decisions, so the artist is listed when it's created, provided it has at least 5 shows.
- **Ongoing.** The admin's Listing page ranks search-only artists by plays and shows, and a moderator promotes from it (see "The admin").

The rule fires on the crossing, not on the count, so an artist a moderator unlists at 25 shows stays unlisted. Checking the count alone would list it again at the next rebuild, and remembering the moderator's choice would need another column.

**Proposal: promotion is automatic, demotion is manual.** A delisted artist gets fewer plays because listeners stop seeing it while browsing. An automatic yearly cutoff would push an artist down for good once it slipped. Demotion happens only in an occasional pass you review.

## The APIs

**v2 and v3.** App Store builds treat the artist list as the complete catalog and can't open an artist outside it. Every endpoint that returns artists or shows across artists therefore leaves out new search-only artists:

- the artist lists;
- search, including shows, sources and venues nested in results;
- shows on a date and Today in History;
- recently added and recently performed;
- popular and trending artists and shows;
- the Recently Played feed (`/v2/live/history`).

The filter applies before each endpoint's limit. The Recently Played feed returns the latest 20 plays, so filtering afterwards would let 20 plays of new artists blank it.

**App Store builds see the new tapes on existing artists.** Only Phish, about 10,900 tapes, and Trey Anastasio, 117, receive intake tapes. v2 and v3 show responses include them like any other source. App Store builds sort a show's sources on the device, so some Phish shows may open an Archive tape by default for listeners who haven't updated. That's accepted.

Endpoints scoped to one artist, show or source stay unfiltered. They can't reach a new artist without its ID.

**v4 and the search service.** Only TestFlight builds call these, and the OTA updates every one of them.

| Endpoint | Change |
|---|---|
| `GET /api/v4/artists` | Returns featured and listed artists, each with its `visibility`. This is what to show, not what exists. |
| `POST /api/v4/catalog/resolve` with kind `artist` | Already returns the full artist record for each artist reference, up to 500 per request. The app fetches every unknown artist in a response with one call. Artist records gain `visibility`. |
| `GET /api/v4/artists/{artistId}` | Already returns any artist whatever its visibility. Gains `visibility`. |
| Artist by slug | Needed for cold links such as `/web/{artistSlug}/…`. The resolver already has a `legacy_slug` scheme; confirm it covers artists, or add `GET /api/v4/artists/by-slug/{slug}`. |
| `/v1/search` | Returns search-only artists, ranked below listed ones. |
| Shows on a date, live, rankings | Return every artist. The app fetches artists it doesn't have. |

## App changes, in one OTA

1. **Fetch missing artists in batches.** `ensureCatalogArtist` refetches the whole list and throws when the artist isn't in it (`relisten-mobile/relisten/realm/models/artist_repo.ts:74`). It should take a set of artist IDs, skip the ones already stored, and fetch the rest with one `POST /api/v4/catalog/resolve`. Show lists such as Today in History pass every artist in the response at once; they currently call `ensureCatalogArtist` per artist inside a `Promise.all` (`show_with_venues_behavior.ts:26`), so one new artist fails the whole refresh. Search, links and the Aadam page pass a single ID through the same function. Requests are deduplicated and split at resolve's limits of 500 references and 128 KB. The same batching serves venue pages that span artists, the Live screen (which drops listeners whose artist isn't stored, `use_live_listeners.ts:129`), the UUID `useArtist` hook, and resolver hydration for favorites, playlists, history, Sonos and Rewind; resolve returns shows and tracks without their parent artists, so the client fetches the missing parents before applying them.
2. **Stop treating the artist list as the catalog.** `applyArtistList` marks every artist missing from the response as deleted (`relisten-mobile/relisten/realm/catalog_apply.ts:805`). It should upsert the returned artists and replace a separate browse membership from each successful response. All Artists, CarPlay's artist browse and the random-show pool read that membership; favorites and downloads read stored artists. The legacy favorites migration looks artists up by ID, so a delisted favorite isn't reported missing.
3. **Open slug links without the list.** `useArtistBySlug` and the web track route look the slug up in the artist list. The server's resolver already accepts artist references by `legacy_slug`, but the app's resolve request type and validator accept only `v4` IDs; widen both.
4. **Treat an unavailable artist as deleted.** When resolve answers `unavailable` for an artist the app opens, the app marks it deleted and keeps its downloads playable, as it does for deleted artists today. Merges are rare because labels are approved first, so the app learns of one when someone opens the merged-away artist; it doesn't poll.
5. **Put the phish.in tape first.** Initial source ordering looks at favorites, downloads, soundboard status and rating (`relisten-mobile/relisten/realm/models/show_repo.ts:35`). For Phish it should rank the phish.in source first. Phish shows then offer the source picker like any multi-source show.
6. **The compact artist page** for artists under about 20–30 shows.

The Aadam page and family pages come in later app versions.

## How a recording gets its artist

Taking one Taper's Section item as an example, a 2023 Tyler Childers tape:

1. **Scan.** A scheduled workflow lists the collection through Archive's search API: identifier, creator, date and last update for every item, in four requests for Taper's Section. Items already in the catalog as a source are skipped unless Archive updated them since, the same check the native importer makes.
2. **Resolve.** The resolver looks for an accepted decision that covers the item: one recorded for this Archive item, or one for its performer label.
3. **Publish or wait.** With a decision, the worker imports the item under that artist. The existing targeted Archive import can't be called as is: it requires the artist's Archive collection mapping and searches for the item inside it (`ProviderActivityRunner.cs:107`), and intake's artists deliberately have none. Intake gets its own activity that takes the collection, the item and the destination artist and reuses the metadata validation and recording persistence underneath. It writes the source, sets and tracks, and runs the per-artist rebuild and search reindex. Before writing, it builds the playable track list and holds the item if that list is empty; today an all-filtered refresh writes an empty track set and orphans the existing tracks (`ArchiveOrgImporter.cs:648`, `SourceTrackService.cs:212`). Without a decision, nothing is written; the label joins the review queue, and the next scan picks the item up once the label is decided.

   Every writer of an Archive item, the native importer, intake and the move workflow, takes one lock keyed by the Archive identifier and rereads on the primary, under it, the item's existing source anywhere in the catalog, the active decision and the destination's Archive mapping. Writers of Archive mappings take the destination artist's lock too, so a mapping can't be added over intake-owned recordings. Without this, two transactions can each see no source and publish the same tape under two artists, because source lookup is scoped to an artist (`SourceService.cs:461`).
4. **Surface.** "Tyler Childers" was accepted in the first label pass, so the tape publishes at once and appears on the Tyler Childers page and in search. It was also promoted, so the artist is in All Artists. A tape labeled "Tyler Childers & The Food Stamps" doesn't match that label. It waits until a reviewer accepts the model's proposal, most likely an alias to Tyler Childers.

Each source handles step 2 differently:

- **Live Music Archive.** The artist's collection is its identity. Archive creates one only for a band that gave permission, so the name is the band's own. The indexer creates the artist directly, as it does today, with the floor lowered from 5 items to 1.
- **Taper's Section and Aadam.** The performer label is free text typed by uploaders, full of misspellings, combined bills and non-performers. A label becomes an artist only through an accepted decision: an alias to an existing artist, a new artist, or "not a performer".

**What a label decision covers.** Labels are grouped after normalizing case, punctuation and a leading "The". A decision for one Archive item overrides any label decision. Two decisions for the same label may not overlap in date range, which the table enforces. A `new_artist` decision is bound to one artist UUID the first time it publishes, under the same slug-allocation lock as Archive artist discovery, so a retry reuses it. Reopening a review item ends its decision; dismissing one leaves no decision. A decision records the label and the evidence it was accepted on, such as the collection and date range. A later item that matches the label but falls outside that evidence, like a same-name act decades later, goes back to review instead of inheriting the decision. Decisions live in the `norm` schema next to song and venue aliases. That schema's review items accept only songs and venues today, so artist assignment is a new subject type.

**Why approve first.** Source IDs are derived from the artist (`md5(artist_id || '::source::' || upstream_identifier)`, `SourceService.cs:461`), and show and year IDs also include it. Fixing a wrong artist after publication therefore changes IDs. Fixing it before publication means editing one decision. The cost is a delay for recordings with a new label. After the first pass, the queue grows with new labels and with known labels on items outside their accepted evidence, a small share of the roughly 1,300 items Taper's Section gained since the October capture. Each arrives with a model proposal, so most reviews are one click.

**Storage.** There is no staging area. The catalog says what has been published: a source's `upstream_identifier` is the Archive identifier, so "already imported" and "published twice" are catalog queries across all artists. Archive's search API says what exists and what changed. Because intake never publishes to an artist with an Archive collection link, an Archive source under an artist without one came from intake; the scan uses that to find published items that Archive has since removed and runs the existing deletion verification on them. The only new state is the decisions:

- `norm.artist_label_decisions`, one row per accepted decision:
  - `normalized_label` and `label` as first seen, or an `archive_identifier` for a decision about one item, such as a single tape moved to another artist;
  - the evidence it covers: `collection` and a `date_from`–`date_to` range;
  - `action`: `artist` with an `artist_uuid`, `new_artist` with a `name`, or `not_a_performer`;
  - `promote`, for the promotion lists;
  - the provenance columns every `norm` table carries: `author_type`, `author_ref`, `confidence`, `run_uuid`.

  Two decisions may share a label when their date ranges differ, which is how namesakes stay apart.
- `norm.review_items` gains the subject `artist`. Its `key` is the normalized label, `proposal` holds the model's answer, `refs` holds a few example identifiers and `shows` the number of items waiting, and a moderator's `answer` (`{"action": "artist", "artist": uuid}`, `{"action": "new_artist", "name": "..."}` or `{"action": "not_a_performer"}`) is written with its decision row in the same admin run. The admin's existing review screens and `norm.changes` audit log cover it without a new mechanism.

**The first label pass.** About 8,200 Taper's Section labels and 1,800 Aadam labels have no exact match today. A model proposes a decision for each group: an existing artist, a new artist with a clean name, or not a performer. The `norm` schema already records model proposals with confidence and provenance, as the song and venue matchers do. You review low-confidence proposals, groups the model can't place, and the promotions, and accept the rest in bulk.

**Taper's Section tapes for Live Music Archive artists.** Only 397 Taper's Section items, about 1%, carry the exact name of an artist that has a Live Music Archive collection, spread over 240 artists. Most are a handful of tapes per artist from uploaders who used the general collection. Some are a different act with the same name, such as "The Kings" or "Loop". Grateful Dead has three, and two of them aren't Grateful Dead shows: a 2015 item and a 2025 radio tribute. Adding these to the artist would need ownership rules, because the Archive refresh treats every source under an artist as part of its collection (`ArchiveOrgImporter.Ingestion.cs:74`). The tapes would look missing from the collection, and six of them would trip the deletion limit of 5.

**Proposal: intake never publishes to an artist with a Live Music Archive collection in the first release.** The rule follows the resolved artist, not the label, so aliases, Aadam items and admin moves obey it too. The publish step rechecks the artist's Archive link when it commits. These items stay in intake, marked as matching a Live Music Archive artist; ownership rules come later if they prove worth adding. Separately, an Archive item publishes once across all of Archive: intake skips an item that is already a source anywhere, and the native refresh skips one intake already published. Source lookup and IDs are scoped to an artist, so without this check the same tape could appear under two artists. Phish's phish.in sources are keyed by numeric show ID (`PhishinImporter.cs:155`) and Trey Anastasio's by date (`LocalImporter.cs:517`). Before publishing to either, intake checks at commit that an Archive identifier can't collide with an existing source key for the artist, and a test refreshes each provider after an Archive tape lands to show neither replaces the other.

**Phish.** Phish has no Archive collection link, and the native Archive refresh requires one. Phish tapes publish through the intake path like any other approved item, never by adding an Archive link to Phish. Phish has `features.multiple_sources = false`, so the app opens one source and never offers the picker; phase 4 turns it on when the tapes publish. The Phish.net importer enriches every Phish source with ratings, reviews and descriptions (`PhishNetImporter.Ingestion.cs:28`). Before Phish tapes publish, both its paths must be limited to phish.in sources, or a full refresh will overwrite Archive metadata on about 10,900 tapes. Every Phish source today carries a phish.in link (`links.upstream_source_id = 3`) and a Phish.net link (`4`); an Archive tape published by intake carries only an archive.org link (`1`). A `SourceService` query that selects an artist's sources with a link from a given provider replaces `AllForArtist` in the legacy path (`PhishNetImporter.cs:63`) and `AllForArtistFromPrimary` in the Temporal selection (`PhishNetImporter.Ingestion.cs:28`). The selection runs in an activity, so workflow histories are unaffected.

## Fixing a wrong artist

Approval makes this rare. When it happens, a worker workflow reassigns the recordings. The admin previews it and gives the command to start it, as it does for other worker jobs today:

- **Move recordings.** Selected sources are written under the correct artist and get new IDs. The old source IDs stop resolving, so downloads and playlist entries for those tapes break. The decision is recorded on the item, so the next scan doesn't undo it. Example: a tape labeled "Jerry Garcia" that belongs to Legion of Mary.
- **Merge artist A into B.** All of A's recordings move to B as above. A is deleted, and its label becomes an alias of B. The app learns of the deletion when resolve answers `unavailable` for A.

The first version moves only intake-owned recordings: it refuses, at preview and again when it runs, an artist with provider mappings or sources from another provider. Deleting an artist cascades through its mappings, sources and tracks, and play events point at track UUIDs (`SourceTrackPlayService.cs:22`), so the move keeps the old tracks' play history attributed by recording the old-to-new track mapping before it removes them. Replacement sources, decisions, collection links and removal of the old sources commit together. The workflow previews how many shows and sources it touches and how many playlist entries and plays point at them. It deletes A's search documents explicitly, because the search reindex skips an artist that no longer exists (`ArtistSearchIndexer.cs:49`), and recomputes the venue documents A shared with other artists. Merging an artist in the legacy list removes it from App Store builds, which mark it deleted and keep its downloads playable. Avoid merging those without a reason.

## Collections

**Proposal: one collection resource, in two kinds.**

- **A recording collection** lists chosen recordings. Aadam Jacobs is the first. Its page lists his recordings, opens the exact tape he made even when the show has other sources, filters by performer and sorts by date or popularity. Artists that appear only in his collection are search only, and his page is where people browse them. Until the app ships that page, they're reachable through search.
- **An artist family** lists member artists. Jerry Garcia is the first, with JGB, Legion of Mary, Reconstruction and Garcia/Grisman. An artist can belong to more than one family, so Garcia/Grisman can also join a David Grisman family. That's why this isn't a parent pointer on the artist. The family page reads its members' shows as one year and show list and labels each show with its performer. Search can return the family for "Jerry Garcia".

**Storage.** New tables use UUID keys and UUID foreign keys.

- `collections`: `uuid` primary key, `slug` unique, `name`, `kind` (`recordings` or `artists`), `description`, timestamps.
- `collection_sources`: `collection_uuid`, `source_uuid`, primary key on the pair. Used by recording collections. Aadam membership is written for every verified Aadam item, whether intake publishes it or finds it already published as a source by another path; ambiguous matches go to review. Phase 2 backfills the 437 matched recordings. The foreign key to `sources` cascades on delete, so an Archive withdrawal isn't blocked by membership. A source that gets a new ID in a move is re-pointed by the move workflow.
- `collection_artists`: `collection_uuid`, `artist_uuid`, primary key on the pair. Used by artist families and edited by hand in the admin.

The code already uses "collection" for paged lists (`CatalogCollection`, `CatalogCollectionReader`), so the C# types are named `CuratedCollection`.

**The pages.** A collection page has the shape of an artist page, minus the parts that don't carry across artists:

- **Header:** name, description, and show and artist counts.
- **Artists:** the members of a family, or the performers in a recording collection with a recording count each. Tapping one opens that artist's page.
- **Years:** the same year list an artist page has. A year opens its shows, each labeled with its performer. In the Aadam collection a show opens his exact tape.

Venues, songs, tours and eras stay off collection pages. Songs and eras belong to one artist, and a venue list across Aadam's 3,800 recordings is mostly the same few Chicago clubs. Collections appear in their own row on the Artists tab, in search, and as a "Part of Jerry Garcia" link on each member's artist page.

**v4 reads.** These mirror the artist routes, so the app reuses its year and show components.

- `GET /api/v4/collections`: every collection, with `id`, `slug`, `name`, `kind`, `description`, `artist_count` and `show_count`.
- `GET /api/v4/collections/{collectionId}`: one collection with the same fields.
- `GET /api/v4/collections/{collectionId}/artists`: member artists, or performers with `recording_count`.
- `GET /api/v4/collections/{collectionId}/years`: the year resource the artist route returns, counted over the collection.
- `GET /api/v4/collections/{collectionId}/years/{year}`: the year's show summaries. Each carries `artist_id`, which labels the performer; the app fetches unknown artists in one batch. In a recording collection each row is a recording, identified by its `source_id`, so two Aadam tapes of one show are two rows; the app's show apply rejects duplicate show IDs (`catalog_apply.ts:984`), so it stores these rows by source. The route takes `performer` (artist ID) and `sort` (`date` or `popularity`).
- `GET /api/v4/artists/{artistId}` gains `collections`, the IDs and names of the collections the artist belongs to, for the "Part of" link.

Search indexes collections as their own result type, so "Jerry Garcia" and "Aadam Jacobs" return the collection.

## The admin

`../relisten-admin` gains three pages. They follow its existing write contract: every write is one transaction with a `norm.runs` row naming the moderator's Tailscale login, and `norm.changes` logs each `norm` row. The admin records decisions and edits curation; RelistenApi stays the only writer of artists, sources and shows, because it owns their IDs, slugs, rebuilds and search documents. The admin's database role gains only the grants below, plus `SELECT` on each new table for both admin roles. Its role script's `GRANT SELECT ON ALL TABLES` covers only tables that exist when it runs, so it is rerun after each migration the admin reads. `norm.artist_label_decisions` gets the `norm.changes` log and guard triggers the other `norm` tables have.

| Page | What a moderator does | What it writes | Grant | Phase |
|---|---|---|---|---|
| `/artists/listing` | Sees search-only artists ranked by plays in the last year and shows, and listed artists below the lines. Lists or unlists one. Listing a new artist needs at least 5 shows. | `artists.listed`; the run's note records who changed it, as for the feature switches today | `UPDATE (listed) ON artists` | 1 |
| `/review?subject=artist`, `/review/<uuid>` | Artist questions get their own rendering, validation and lock (shared with intake) rather than the venue defaults. Sees a label's waiting items (identifier, date, venue, title, collection; never uploader emails), the model's proposal, and candidate artists with show counts. An artist with an Archive collection is marked, since intake won't publish to it. Answers `artist`, `new_artist` (name, and whether to promote), `not_a_performer` or `dismiss`, narrows the date range, or decides a single item. Accepts the model's proposals in bulk over a filter; the confirm lists the exact proposals, and the action aborts, naming the rows, if any changed since or targets an artist with an Archive collection. | The answer on `norm.review_items` and a `norm.artist_label_decisions` row | `INSERT, UPDATE ON norm.artist_label_decisions` | 3 |
| `/collections`, `/collections/<slug>` | Edits a collection's name and description, adds and removes family members, and places Aadam recordings that match more than one source. | `collections`, `collection_artists`, `collection_sources`; the run's note records the before and after values or membership changes, since these tables have no change log. The action checks the collection's kind and the candidate source on the primary. | `UPDATE (name, description) ON collections`; `INSERT, DELETE ON collection_artists, collection_sources` | 2 |

Decisions take effect at the next intake scan, which creates a `new_artist` artist when its first item publishes. The admin doesn't start workflows, so a page that changes something a workflow must act on shows the worker command, as `/artists` does today. That covers moves and merges: an artist page shows the preview (shows, sources, playlist entries and plays touched) and the command.

A listing change reaches clients within about 30 minutes: v2, v3 and v4 responses are served with `max-age=1800` (`RelistenBaseController.cs:155`, `CatalogJsonResult.cs:44`), and the v2 full-artist response is cached in Redis for 24 hours by artist but isn't filtered by listing. In that window a legacy feed can name an artist that a fresher legacy list omits, or the reverse. Whether an App Store build can open a feed item whose artist is missing from its stored list is unverified; check it on a current App Store build before the first unlisting.

## Data model

| Change | Where | Phase |
|---|---|---|
| `artists.listed boolean NOT NULL DEFAULT false`: an `AutoCreated` artist is in the v4 artist list | Database | 1 |
| `artists.predates_long_tail boolean NOT NULL DEFAULT false`: set true once for every existing artist; v2 and v3 keep returning them and the 20-show rule skips them | Database | 1 |
| `visibility`: `featured`, `listed` or `search_only`, derived from `featured` and `listed` | v4 artist JSON, wherever an artist appears | 1 |
| v4 artist list returns featured and listed artists only | `GET /api/v4/artists` | 1 |
| No change | v2 and v3 JSON | — |
| `collections`, `collection_sources`, `collection_artists` | Database | 2 |
| Collection routes; `collections` on the v4 artist | v4 JSON, search | 2 |
| `norm.artist_label_decisions` and the `artist` subject in `norm.review_items`. No staging tables. | Database, `norm` schema | 3 |
| Admin grants: `UPDATE (listed)` on `artists` (phase 1); collection edits (phase 2); `norm.artist_label_decisions` (phase 3) | `relisten_admin` role | 1–3 |

## How we get there

1. **Groundwork, server and app together.** Add `listed` and `predates_long_tail`, filter the v2 and v3 global endpoints, change the v4 list, add the slug lookup, and add a v4 response for the compact page. Ship the app OTA in the same window. Run the listing pass. This lands before the v4 TestFlight build is released to the App Store.
2. **Aadam with existing recordings.** Create the Aadam collection from the recordings already in the catalog that match exactly one source: 437 items. The 16 items that match several sources need a person to choose. This creates no artists, so it tests the collection data and exact-tape playback through the API and admin before any app page exists.
3. **Intake and label review.** Build the scan, the resolver, the label review queue in the admin, and the move and merge workflow. Run the first label pass.
4. **Taper's Section publication.** Publish Phish tapes and accepted labels in batches, watching failures, search quality and the nightly jobs between batches.
5. **Aadam's remaining recordings.**
6. **Small Live Music Archive collections.** Lower the discovery floor (`ArchiveOrgArtistIndexer.cs:120`) from 5 items to 1.
7. **Later app versions.** The Aadam page, then family pages, starting with Jerry Garcia.

New workflow behavior follows the repository's Temporal rules: network and database work stays in activities, and changed workflows use versioning or drain open histories before deploy. Publication keeps the earlier design's durable receipt and pending-rebuild record, so a retry after commit resumes instead of writing twice. Rebuilds and reindexes are coalesced per artist, so a batch of 500 Phish tapes rebuilds Phish once. Phase 6 commits discovery in bounded database batches inside the production Temporal activity (`IngestionBatchActivities.cs:36`), which today writes a whole 10,000-collection page in one transaction, and checks identifiers are unique and the cursor complete. A Live Music Archive artist created after the long tail starts follows the same rule as any new artist: it reaches v2 and v3 when it is listed, at 20 shows or by promotion, not at 5 items.

## Scale

| Source | Items | Labels without an exact match | Listed at creation |
|---|---|---|---|
| Taper's Section, excluding Phish | About 20,700, of which 397 are held because they match a Live Music Archive artist | About 8,200 | 58 with 20+ shows, plus promotions |
| Phish tapes in Taper's Section | About 10,900 | None | Phish is featured |
| Aadam Jacobs | 3,807 (3,570 captured in October) | About 1,800 | Promotions only |
| Live Music Archive collections under 5 items | About 5,000 collections | None; each collection is its artist | None by show count; promotion needs 5 shows |

Taper's Section had 31,607 items when checked today, against 30,341 in the October capture. The scan has to keep running after the first import.

## Still open

- **Permission.** Archive creates a Live Music Archive collection only for an artist who gave permission. Taper's Section is the general collection, and Archive states no artist-permission policy for it. Publishing it means streaming artists who never opted in. This needs your decision before phase 4.
- **Nightly job cost.** The popularity refresh loops over every artist and makes several queries for each (`PopularityRefresh.cs:96`). The catalog grows from about 4,400 artists to about 17,500, so the loop makes about four times as many round trips. Today 3,598 artists have any plays in the last year. Selecting the artists to refresh in one query keeps the loop near its current size, since most new artists will have no plays. The selection has to respect how the store decides freshness: it writes zero rows and reads their generation time (`PopularityStore.cs:187`), so a skipped artist must still count as fresh. The scheduled full import and the search index build also cover every artist. Compare each job's duration before and after phase 4.
- **Search ranking by level.** Search-only artists should rank below listed artists and surface mainly for specific queries. That needs a ranking change and a check against real queries before phase 4.
- **The model's confidence bar.** It's unsettled how many label groups can be accepted without a person looking. Running the model over the October corpus and comparing it with a reviewed sample would measure this.
