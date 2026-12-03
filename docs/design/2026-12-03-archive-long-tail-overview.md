# Bringing the Archive long tail into Relisten

**Draft for discussion · December 3, 2026**

Relisten will import every recording in archive.org's Taper's Section, the Aadam Jacobs Collection, and the small Live Music Archive collections it skips today. Each recording becomes an ordinary source under an ordinary artist. Playback, show pages, popularity and search therefore work without new read paths. Most new artists can only be found by search, so the curated lists stay as good as they are now.

Four rules keep this additive:

1. **Installed apps see no change.** Every artist list an installed app reads today, in v2, v3 and v4, keeps its membership rule. It never loses an artist it already returns, and it gains artists the way it does today, plus newly listed ones.
2. **Visibility is a field on the artist.** Each artist is featured, listed or search only. The featured list stays as it is. A new v4 browse list returns featured and listed artists only.
3. **Proposed: only the Live Music Archive creates artists on its own.** A Taper's Section or Aadam label becomes an artist only after someone accepts it. A first label pass covers today's labels in bulk. After that, unknown labels wait in the admin review queue.
4. **The app catches up later.** The next app version reads the browse list, fetches a missing artist on its own, and stops treating a list as the set of artists that exist. Until then, search doesn't show the app any artist outside the complete list.

The [Archive collections design](2026-12-03-archive-collections.md) describes capture mechanics in more detail. Where it conflicts with this page, this page wins.

## Decisions

| Decision | Source |
|---|---|
| Import every recording from Taper's Section, the Aadam Jacobs Collection and the Live Music Archive, including Live Music Archive collections with fewer than 5 items. | Alec |
| The featured list stays as it is. | Alec |
| The v2 and v3 APIs keep their current behavior. v4 may change, including no longer returning every artist. Builds 6058 and later already read the v4 artist list as complete, so the shorter list is a new v4 view and the existing call keeps its behavior. | Alec; the v4 detail is recommended here |
| App changes come after the server work. | Alec |
| An existing artist stays in the All Artists list with at least 100 plays in the last year. A manual pass promotes well-known artists below that line. | Alec |
| A new artist enters the All Artists list at 20 or more shows, or by promotion once it has at least 5 shows. | Alec |
| Non-performer labels, such as "Various Artists", blogs and uploader credits, never become artists. A moderator can override this. | Alec |
| Taper's Section Phish tapes go into the existing Phish artist. | Alec |
| The Aadam Jacobs Collection gets its own page. Taper's Section does not. | Alec |
| A few artists get a family page. The Jerry Garcia page covers JGB, Legion of Mary and his other projects, in one show list with each show labeled by performer. | Alec |
| Artists with fewer than about 20–30 shows get a compact page: shows grouped by year on one screen instead of a year list. | Alec |
| Live Music Archive collections create artists automatically. Taper's Section and Aadam labels need an accepted decision first. | Proposed by Alec, recommended here; not yet decided |

## The artist's visibility

| Level | Where it appears | After the listing pass |
|---|---|---|
| **Featured** | The app's main Artists tab | The same 230 artists as today |
| **Listed** | The All Artists screen | About 1,127 artists: existing artists with at least 100 plays, new artists with 20+ shows, and promotions |
| **Search only** | Search, direct links, the Aadam page and family pages | About 16,000 artists, nearly all of them new |

The counts come from running these rules over the production catalog and the October capture of both collections, including the small Live Music Archive collections. The *listing pass* is the one-time run of these rules over existing artists; it sets each existing artist's starting level.

**Fields.** Two fields carry this. They are separate because installed apps and the next app version read different lists.

- `visibility` holds featured, listed or search only. It drives the browse list and search ranking. The featured level mirrors today's flags: an artist without `AutoCreated` is featured.
- `in_complete_list` marks the artists that installed apps treat as the complete catalog. It is true for every artist that exists when the migration runs. It also becomes true when an artist is first listed or featured, and when the indexer creates a Live Music Archive artist from a collection with 5 or more items, as it does today. It never becomes false, except when a merge removes the artist. Every existing `include_autocreated=true` list, in v2, v3 and v4, returns artists where it is true.

Existing artists below 100 plays therefore drop out of the browse list but stay in the complete list. JGB is an example of an artist that is already more visible than its flag suggests. It came from the Live Music Archive's `JGB` collection, created by the Archive artist indexer, so it has the `AutoCreated` flag and is absent from the main tab. It is still in the complete list, the All Artists screen and every API response. It has 377 shows and 2,503 plays in the last year, so it stays listed.

So the complete list grows exactly as it does today, plus newly listed artists. Live Music Archive collections under 5 items, and artists created from Taper's Section and Aadam labels, reach it only once they're listed.

**Becoming listed.** After the listing pass, a search-only artist is listed when it reaches 20 shows or is promoted by hand. **Proposal:** it is also listed when it reaches 100 plays in a year, so an artist people find through search can earn its place. Promotion happens in two places:

- **Before import.** Earlier work on this page produced promotion lists for existing artists below 100 plays (`2026-12-03-artist-promotion-sheet.md`) and for Taper's Section and Aadam performer labels. Tyler Childers and Mt. Joy are in this group. The first label pass records these as decisions, so the artist is listed when it's created.
- **Ongoing.** An admin page ranks search-only artists by plays and shows, and a moderator promotes from it.

**Proposal: promotion is automatic, demotion is manual.** A delisted artist gets fewer plays because listeners stop seeing it while browsing. An automatic yearly cutoff would push an artist down for good once it slipped. Demotion happens only in an occasional pass you review, and it affects the browse list only.

## The APIs

Installed apps read two artist lists. Older builds call the v3 `/artists?include_autocreated=true`. Builds 6058 and later call the v4 `/api/v4/artists?include_autocreated=true` (`relisten-mobile/relisten/api/client.ts:86`). Both apply the list as the complete set of artists and mark any artist missing from it as deleted (`relisten-mobile/relisten/realm/catalog_apply.ts:805`). Both lists therefore keep their membership. The shorter list is a new view.

| Endpoint | Who calls it | Behavior |
|---|---|---|
| v2 and v3 artist list, search, artist, shows, sources | Older installed builds | Unchanged. The list returns the complete list. v3 search leaves out artists outside it. Single-artist and show reads work for every artist. |
| `GET /api/v4/artists?include_autocreated=true` | Builds 6058 and later | Unchanged membership: the complete list. |
| `GET /api/v4/artists?view=browse` | The next app version | New. Featured and listed artists, each with its `visibility`. This is what to show, not what exists. |
| `GET /api/v4/artists/{artistId}` | The next app version | Exists today and returns any artist whatever its visibility. Gains the `visibility` field. |
| `POST /api/v4/catalog/resolve` with kind `artist` | The next app version | Exists today and already answers `available`, `redirected` or `retired`. The merge workflow records artist redirects so it can answer for merged artists. |
| `GET /v1/search` | Builds that use the search service | Leaves out artists outside the complete list. Returns them with `include_search_only=true`. |

**What the next app version changes.**

- **Opening an unknown artist.** Today `ensureCatalogArtist` refetches the whole list and throws when the artist isn't in it (`relisten-mobile/relisten/realm/models/artist_repo.ts:74`). It should fetch `GET /api/v4/artists/{artistId}` instead. Search, links, the Aadam page and family pages all go through it.
- **Applying the browse list.** The app upserts each artist and records its visibility. It never marks an artist deleted because the browse list left it out, because search-only, favorited and downloaded artists are absent by design.
- **Learning about merges.** Without list diffs, the app needs another way to find a merged artist. When a single-artist fetch returns 404, or when it checks stored artists outside the browse list (favorites and downloads), it calls resolve. A `redirected` answer moves the stored artist to its survivor. `retired` marks it deleted and keeps downloads playable, as deleted artists behave today.
- **Search.** The app sends `include_search_only=true` once the above ships.

Recordings added to existing artists need no gate. A Taper's Section tape on a Phish show is a new source on a show the app already knows, and v3 returns it as it returns any source. Before phase 4, check which tape a Phish show opens by default once it has an Archive source.

## How a recording gets its artist

Taking one Taper's Section item as an example, a 2023 Tyler Childers tape:

1. **Capture.** A scan of the collection records the item's identifier, metadata and file list in intake tables, outside the public catalog.
2. **Resolve.** The resolver looks for an accepted decision that covers the item: one recorded for this Archive item, or one for its performer label. Labels are compared after normalizing case, punctuation and a leading "The". Aliases and decisions live in the `norm` schema next to song and venue aliases.
3. **Publish or wait.** With a decision, the ingestion worker writes the source, sets and tracks under that artist, then runs the per-artist rebuild and search reindex. Without one, the item waits and its label joins the review queue.
4. **Surface.** "Tyler Childers" was accepted in the first label pass, so the tape publishes at once and appears on the Tyler Childers page and in search. It was also promoted, so the artist is in All Artists. A tape labeled "Tyler Childers & The Food Stamps" doesn't match that label. It waits until a reviewer accepts the model's proposal, most likely an alias to Tyler Childers.

Each source handles step 2 differently:

- **Live Music Archive.** The artist's collection is its identity. Archive creates one only for a band that gave permission, so the name is the band's own. The indexer creates the artist directly, as it does today, with the floor lowered from 5 items to 1. A new collection whose name matches an existing artist goes to review instead, so the two don't split.
- **Taper's Section and Aadam.** The performer label is free text typed by uploaders, full of misspellings, combined bills and non-performers. A label becomes an artist only through an accepted decision: an alias to an existing artist, a new artist, or "not a performer".

**Recommendation: review labels before creating artists.** Artists are chosen when a recording is published, and shows, sources, years and venues all store the artist ID. Fixing a wrong guess after publication means a merge: moving sources, combining same-date shows and redirecting IDs. Fixing it before publication means editing one review decision. The cost is a delay for recordings with a new label. After the first pass, that queue grows only with new labels, a small share of the roughly 1,300 items Taper's Section gained since the October capture. That share hasn't been measured. Each queued label arrives with a model proposal, so most reviews are one click.

**The first label pass.** About 8,200 Taper's Section labels and 1,800 Aadam labels have no exact match today. Labels that normalize to the same text form one group. A model proposes a decision for each group: an existing artist, a new artist with a clean name, or not a performer. The `norm` schema already records model proposals with confidence and provenance, as the song and venue matchers do. You review low-confidence proposals, groups the model can't place, and the promotions, and accept the rest in bulk.

## Fixing a wrong artist

Two admin-started worker workflows fix a reviewed label that was wrong or a Live Music Archive collection that duplicates an existing artist. Each previews how many shows and sources it touches, and how many listener references (downloads, playlist entries, play history) point at them.

- **Move recordings.** Selected sources move to another artist, keeping their IDs, so downloads, playlists and play history keep working. The decision is recorded on the item, so the next scan doesn't undo it. Example: a tape labeled "Jerry Garcia" that belongs to Legion of Mary.
- **Merge artist A into B.** All of A's shows and sources move to B with their IDs. When both have a show on the same date, the shows combine: the surviving show keeps its ID, and the absorbed show's ID resolves to it. A's ID and slug resolve to B through the existing reference resolver, the way merged songs and venues do today. A's label becomes an alias of B.

A merge is the only way an artist leaves the complete list. When that artist was visible to installed apps, the app marks it deleted and keeps its downloaded shows playable, as it does for deleted artists today.

## Collections

**Proposal: one collection resource, in two kinds.**

- **A recording collection** lists chosen recordings. Aadam Jacobs is the first. Its page lists his recordings, opens the exact tape he made even when the show has other sources, filters by performer and sorts by date or popularity. Artists that appear only in his collection are search only, and his page is where people browse them. Until the app ships that page, they're reachable only through search in the next app version, which is acceptable for a short gap.
- **An artist family** lists member artists. Jerry Garcia is the first, with JGB, Legion of Mary, Reconstruction and Garcia/Grisman. An artist can belong to more than one family, so Garcia/Grisman can also join a David Grisman family. That's why this isn't a parent pointer on the artist. The family page reads its members' shows as one year and show list and labels each show with its performer. Search can return the family for "Jerry Garcia".

v4 browse responses gain a collection entry type, so a list can show artists and collections side by side.

## How we get there

1. **Groundwork.** Add `visibility` and `in_complete_list`, the v4 browse view, `visibility` on the single-artist response, the search gate, and a v4 response for the compact page (shows grouped by year). Run the listing pass, which changes only the browse view.
2. **Aadam with existing recordings.** Create the Aadam collection from the 446 recordings already in the catalog. This creates no artists, so it tests the collection page and exact-tape playback on their own.
3. **Intake and label review.** Build capture, the resolver, the label review queue in the admin, and the move workflow. Run the first label pass.
4. **Taper's Section publication.** Publish Phish tapes and accepted labels in batches, watching failures and search quality between batches.
5. **Aadam's remaining recordings.**
6. **Small Live Music Archive collections.** Lower the discovery floor (`ArchiveOrgArtistIndexer.cs:120`) from 5 items to 1, routing names that match existing artists to review.
7. **Merge workflow.** Needed once duplicates turn up. Review-first makes it rarer, so it can follow publication.
8. **The next app version.** Single-artist fetch, the browse view without tombstoning, merge handling through resolve, search-only artists in search, and the compact page. Later versions add the Aadam page and family pages, starting with Jerry Garcia.

## Scale

| Source | Items | Labels without an exact match | Listed at creation |
|---|---|---|---|
| Taper's Section, excluding Phish | About 20,700 | About 8,200 | 58 with 20+ shows, plus promotions |
| Phish tapes in Taper's Section | About 10,900 | None | Phish is featured |
| Aadam Jacobs | 3,807 (3,570 captured in October) | About 1,800 | Promotions only |
| Live Music Archive collections under 5 items | About 5,000 collections | None; each collection is its artist | None by show count; promotion needs 5 shows |

Taper's Section had 31,607 items when checked today, against 30,341 in the October capture. Capture has to keep running after the first import.

## Still open

- **Permission.** Archive creates a Live Music Archive collection only for an artist who gave permission. Taper's Section is the general collection, and Archive states no artist-permission policy for it. Publishing it means streaming artists who never opted in. This needs your decision before phase 4.
- **Nightly job cost.** The popularity refresh loops over every artist and makes several queries for each (`PopularityRefresh.cs:96`). The catalog grows from about 4,400 artists to about 17,500, so the loop makes about four times as many round trips. Today 3,598 artists have any plays in the last year. Selecting the artists to refresh in one query, those with plays in the last year, stored popularity that isn't yet zero, or catalog changes since the last run, keeps the loop near its current size, since most new artists will have no plays. Running the remaining artists with bounded concurrency would shorten it further, at the cost of more simultaneous load on Postgres. The job logs its elapsed time. Compare that log line before and after phase 4.
- **Search ranking by level.** Search-only artists should rank below listed artists and surface mainly for specific queries. That needs a ranking change and a check against real queries before phase 4.
- **The model's confidence bar.** It's unsettled how many label groups can be accepted without a person looking. Running the model over the October corpus and comparing it with a reviewed sample would measure this.
