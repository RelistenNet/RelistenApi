# Archive long tail: implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Give every artist a visibility level and keep App Store builds unchanged, so the Archive long tail can be imported without degrading curated lists. Ship the v4 app changes as one OTA before the v4 TestFlight build reaches the App Store.

**Architecture:** Two new artist columns carry the design's two lists: `listed` drives the v4 artist list, and `in_legacy_list` limits what v2 and v3 return across artists. Visibility is derived, not stored: featured comes from the existing `AutoCreated` bit, then `listed`. The app stops treating the artist list as the catalog and fetches unknown artists in batches through the existing resolve endpoint.

**Tech Stack:** ASP.NET Core, Dapper, PostgreSQL, SimpleMigrations, Temporal .NET SDK, NUnit with FluentAssertions; React Native with Realm and Jest in `../relisten-mobile`.

**Spec:** [docs/design/2026-12-03-archive-long-tail-overview.md](../../design/2026-12-03-archive-long-tail-overview.md)

## Scope

The design spans several subsystems that ship separately. This plan details **Part A, the groundwork**: the server and app work that must land before the v4 TestFlight build is released and before any long-tail import. Part B lists the later phases. Each gets its own detailed plan when it starts, because each depends on what Part A and the phase before it teach.

## Global Constraints

- v2 and v3 keep their response contracts. Every artist list and global endpoint returns no artist without `in_legacy_list`.
- v4 and account sync are TestFlight-only. v4 may change; testers update through one OTA.
- An existing artist is listed with at least 100 plays in the last year (`artist_popularity.plays_1y >= 100`), or by promotion.
- A new artist is listed at 20 or more shows, or by promotion once it has at least 5 shows.
- The featured list is unchanged: featured means `(artists.featured & 2) = 0`.
- Format with `dotnet csharpier format .` and pass `dotnet csharpier check .` before every commit. Mobile: `eslint --fix` through `xargs` on changed files; never `npx prettier`.
- Run API tests through `./test-local.sh` with a filter. Do not import real provider catalogs or start production schedules.
- Follow the repository's readability rules in `AGENTS.md`: braces on control flow, orchestration at one level of detail, comments for durable state and policy.

## Decisions this plan makes

Review these first. Each is marked where it's used.

1. **D1 · Visibility is derived.** No `visibility` column. `featured` when `(featured & 2) = 0`, else `listed` when `artists.listed`, else `search_only`. Storing it would duplicate the `AutoCreated` bit.
2. **D2 · The 20-show rule applies only to artists created after the migration.** Most existing artists have 20 or more shows, so applying it to them would undo the 100-plays line. A column `auto_listing` is `false` for existing artists and `true` for new ones.
3. **D3 · The app OTA ships before the v4 list change.** The OTA works against today's server and tomorrow's. The server's v4 list change deploys once testers have the OTA, so no tester's app marks thousands of artists deleted.
4. **D4 · The compact page needs no server work.** `GET /api/v4/artists/{artistId}/shows` already returns every show. The app uses the compact page when `show_count < 25`.
5. **D5 · The 100-plays rule for new artists stays unimplemented** until you accept the proposal.

## Review Focus

1. **A promoted existing artist with fewer than 100 plays.** It must be listed after the listing pass, not dropped by the plays rule. Task 4's test pins this.
2. **An artist with no shows and no sources.** The v2 and v3 `include_autocreated=true` lists exclude it today and must keep doing so. Task 3's test pins this.
3. **More than 500 unknown artists in one response,** such as a large anniversary date. The app must split the resolve request rather than fail. Task 8's test pins this.
4. **A favorited artist that leaves the browse list.** It must stay in favorites and stay playable, not disappear. Task 9's test pins this.
5. **Twenty recent plays of new artists.** The v2 Recently Played feed must still return plays of legacy artists. Task 5's test pins this.

---

## Part A · Server

### Task 1: Artist listing columns

**Files:**
- Create: `RelistenApi/Migrations/30_ArtistListing.cs`, `RelistenApi/Migrations/Sql/030_artist_listing.sql`
- Modify: `RelistenApi/Models/Artist.cs` (add properties), `local-dev/seed` (regenerate if the seed loader checks columns)
- Test: `RelistenApiTests/Services/TestArtistListingMigration.cs`

**Interfaces:**
- Produces: columns `artists.listed boolean NOT NULL DEFAULT false`, `artists.in_legacy_list boolean NOT NULL DEFAULT false`, `artists.auto_listing boolean NOT NULL DEFAULT true`; `Artist.listed`, `Artist.in_legacy_list`, `Artist.auto_listing` (bool).

- [ ] **Step 1: Write the failing test** `ExistingArtistsJoinTheLegacyListAndOptOutOfAutomaticListing`: seed two artists on a migrated test database before migration 30, run it, then assert both have `in_legacy_list = true`, `auto_listing = false`, `listed = false`. Insert a third artist after migration and assert `in_legacy_list = false`, `auto_listing = true`.
- [ ] **Step 2: Run** `./test-local.sh --filter TestArtistListingMigration` and expect a failure on the missing column.
- [ ] **Step 3: Implement** migration 30 (`[Migration(30, "Artist listing levels")]`, a `SqlFileMigration`). The SQL adds the three columns with their defaults, then `UPDATE artists SET in_legacy_list = true, auto_listing = false`. (D2)
- [ ] **Step 4: Run** the test and expect PASS.
- [ ] **Step 5: Commit** `Add artist listing columns`.

### Task 2: v4 artist list returns featured and listed artists

**Files:**
- Create: `RelistenApi/Models/ArtistVisibility.cs`
- Modify: `RelistenApi/Services/Catalog/CatalogBrowseReader.cs:17-31`, `RelistenApi/Models/Api/V4/CatalogBrowseResources.cs:13`, `RelistenApi/Controllers/V4/CatalogBrowseController.cs:27`, the projection in `CatalogBrowseProjection`
- Test: `RelistenApiTests/V4/TestV4ArtistContractsHttp.cs`

**Interfaces:**
- Consumes: Task 1's columns.
- Produces: `enum ArtistVisibility { Featured, Listed, SearchOnly }`, serialized as `featured`, `listed`, `search_only`; `static ArtistVisibility ArtistVisibilityRules.For(int featuredFlags, bool listed)`; `ArtistResource.Visibility`.

- [ ] **Step 1: Write the failing tests.**
  - `ArtistListReturnsFeaturedAndListedArtists`: seed a non-`AutoCreated` artist, an `AutoCreated` artist with `listed = true`, and an `AutoCreated` artist with `listed = false`. `GET /api/v4/artists` returns the first two, with `visibility` `featured` and `listed`. The result is the same with `include_autocreated=true`.
  - `SingleArtistReturnsSearchOnlyArtist`: `GET /api/v4/artists/{id}` for the third returns 200 with `visibility = "search_only"`.
  - `ResolveReturnsSearchOnlyArtistWithVisibility`: `POST /api/v4/catalog/resolve` with that artist's ID returns it in `entities.artists` with `visibility = "search_only"`.
- [ ] **Step 2: Run** `./test-local.sh --filter TestV4ArtistContractsHttp` and expect FAIL.
- [ ] **Step 3: Implement.** `ReadArtists` filters `(a.featured & 2) = 0 OR a.listed`; `include_autocreated` stays accepted and has no effect. Keep the current ordering. Add `Visibility` to `ArtistResource` and set it in the projection from `ArtistVisibilityRules.For`. (D1)
- [ ] **Step 4: Run** the tests and expect PASS. Run `TestSwaggerGeneration` too, since the resource changes.
- [ ] **Step 5: Commit** `Return featured and listed artists from the v4 list`.

Deploy only after the app OTA (Task 8–11) is out. (D3)

### Task 3: v2 and v3 artist lists respect the legacy list

**Files:**
- Modify: `RelistenApi/Services/Data/ArtistService.cs:47-65`
- Test: `RelistenApiTests/Controllers/TestArtistsController.cs` (create)

**Interfaces:**
- Consumes: `artists.in_legacy_list`.

- [ ] **Step 1: Write the failing test** `IncludeAutoCreatedListLeavesOutArtistsOutsideTheLegacyList`. Seed artist A with a show and `in_legacy_list = true`, artist B with a show and `in_legacy_list = false`, and artist C with `in_legacy_list = true` but no shows or sources. `GET /api/v3/artists?include_autocreated=true` returns A only. `GET /api/v3/artists` (default) returns the same set as before the change for non-`AutoCreated` artists. `GET /api/v3/artists/{B.slug}` still returns B.
- [ ] **Step 2: Run** `./test-local.sh --filter TestArtistsController` and expect FAIL.
- [ ] **Step 3: Implement.** Add `AND a.in_legacy_list` to both list branches in `AllWithCounts` and keep the existing count predicate. The ID/slug branch stays unfiltered.
- [ ] **Step 4: Run** and expect PASS.
- [ ] **Step 5: Commit** `Limit v2 and v3 artist lists to legacy artists`.

### Task 4: The listing pass

**Files:**
- Create: `RelistenApi/Migrations/31_ArtistListingPass.cs`, `RelistenApi/Migrations/Sql/031_artist_listing_pass.sql`
- Test: `RelistenApiTests/Services/TestArtistListingMigration.cs`

**Interfaces:**
- Consumes: Task 1's columns, `artist_popularity.plays_1y`.

- [ ] **Step 0: Get the promotion list approved.** Alec reviews the "Promote" and "Check" rows for existing artists in `docs/design/2026-12-03-artist-promotion-sheet.md`. The approved slugs go into the SQL file as a literal array. This step blocks the rest of the task.
- [ ] **Step 1: Write the failing test** `ListingPassListsPopularAndPromotedArtists`. Seed `AutoCreated` artists with `plays_1y` of 150, 99 and 40, the last one promoted by slug. After migration 31, `listed` is `true`, `false`, `true` respectively. A non-`AutoCreated` artist with 0 plays keeps `listed = false` and is still featured.
- [ ] **Step 2: Run** and expect FAIL.
- [ ] **Step 3: Implement** migration 31: `UPDATE artists a SET listed = true WHERE (a.featured & 2) <> 0 AND (EXISTS (SELECT 1 FROM artist_popularity p WHERE p.uuid = a.uuid AND p.plays_1y >= 100) OR a.slug = ANY(<approved slugs>))`. Record the before and after counts in the migration log.
- [ ] **Step 4: Run** and expect PASS. On the production replica, run the same predicate as a `SELECT count(*)` and compare it with the design's estimate of about 941 existing artists plus promotions.
- [ ] **Step 5: Commit** `Run the one-time artist listing pass`.

### Task 5: v2 and v3 global endpoints respect the legacy list

**Files:**
- Modify: `RelistenApi/Services/Data/ShowService.cs:142` (`ShowsForCriteriaWithArtists`), its callers in `RelistenApi/Controllers/ShowsController.cs:33-90` and `RelistenApi/Controllers/RecentController.cs:67-110`; `RelistenApi/Services/Data/SourceTrackPlayService.cs:98` and `RelistenApi/Controllers/LiveController.cs:105`; `RelistenApi/Services/Data/SearchService.cs:13`; the SQL behind `PopularityService.GetPopularArtists`, `GetTrendingArtists`, `GetPopularShows`, `GetTrendingShows`, `GetPopularYears`, `GetTrendingYears` and the `v3/shows/popular-trending` and `v3/shows/momentum` handlers in `RelistenApi/Controllers/PopularityController.cs`
- Test: `RelistenApiTests/Controllers/TestLegacyGlobalEndpoints.cs` (create)

**Interfaces:**
- Produces: `static class LegacyArtistScope { public const string Predicate = "a.in_legacy_list"; }` in `RelistenApi/Services/Data/LegacyArtistScope.cs`, for SQL that aliases artists as `a`. `ShowsForCriteriaWithArtists(string where, object? parms, int? limit = null, string? orderBy = null, bool legacyArtistsOnly = false)`. `PlayedTracksSince(..., bool legacyArtistsOnly = false)`.

- [ ] **Step 1: Write the failing tests.** Seed legacy artist L and non-legacy artist N, each with a show today, a recent source, plays and a searchable name.
  - `TodayAndOnDateLeaveOutNonLegacyArtists`: `/api/v2/shows/today` and `/api/v2/shows/on-date` return L's show only.
  - `RecentEndpointsLeaveOutNonLegacyArtists`: the recently performed, updated and added routes return L only.
  - `RecentlyPlayedFiltersBeforeItsLimit`: record 25 plays of N's tracks after 1 play of L's. `/api/v2/live/history` returns L's play.
  - `SearchLeavesOutNonLegacyArtistsAndTheirChildren`: `/api/v3/search?q=<shared term>` returns no artist, show, source or venue result belonging only to N.
  - `PopularityListsLeaveOutNonLegacyArtists`: each popular and trending route returns no entry for N.
  - `ArtistScopedRoutesStillServeNonLegacyArtists`: `/api/v2/artists/{N.slug}/shows/today` still works.
- [ ] **Step 2: Run** `./test-local.sh --filter TestLegacyGlobalEndpoints` and expect FAIL.
- [ ] **Step 3: Implement.** Pass `legacyArtistsOnly: true` from each global route. Apply the predicate in the SQL `WHERE`, before `LIMIT`. For popularity lists cached in Redis, apply it in the query that builds the list and change the cache key prefix so old entries expire.
- [ ] **Step 4: Run** and expect PASS. Run the existing `Search`, `Live` and `Popularity` test folders to catch regressions.
- [ ] **Step 5: Commit** `Limit v2 and v3 global endpoints to legacy artists`.

### Task 6: Automatic listing and legacy admission for new artists

**Files:**
- Create: `RelistenApi/Services/Data/ArtistListing.cs`
- Modify: the per-artist rebuild in `RelistenApi/Services/Data/CatalogRebuildService.cs`; `RelistenApi/Services/Indexing/ArchiveOrgArtistIndexer.cs` (artist creation)
- Test: `RelistenApiTests/Services/TestArtistListing.cs`

**Interfaces:**
- Produces: `Task ArtistListing.ApplyAutomaticListing(IDbConnection connection, int artistId, IDbTransaction? transaction = null)`. Sets `listed = true, in_legacy_list = true` when `auto_listing AND NOT listed AND (featured & 2) <> 0 AND show_count >= 20`. Constant `ArtistListing.ShowsToList = 20`.

- [ ] **Step 1: Write the failing tests.**
  - `NewArtistIsListedAtTwentyShows`: an artist with `auto_listing = true` and 19 shows stays unlisted after rebuild; at 20 shows it becomes listed and joins the legacy list.
  - `ExistingArtistIsNeverListedByShowCount`: an artist with `auto_listing = false` and 300 shows stays unlisted. (D2)
  - `IndexerAdmitsNewArchiveArtistsToTheLegacyList`: an artist the Archive indexer creates from a collection with 5 items has `in_legacy_list = true`.
- [ ] **Step 2: Run** `./test-local.sh --filter TestArtistListing` and expect FAIL.
- [ ] **Step 3: Implement.** Call `ApplyAutomaticListing` at the end of the per-artist rebuild, inside its transaction. The indexer sets `in_legacy_list = true` when it creates an artist, because its floor is still 5 items. Phase 6 changes this to a per-run check of the collection's item count.
- [ ] **Step 4: Run** and expect PASS.
- [ ] **Step 5: Commit** `List new artists at twenty shows`.

### Task 7: Phish.net enriches phish.in sources only

**Files:**
- Modify: `RelistenApi/Services/Data/SourceService.cs` (add two methods near `:272` and `:293`), `RelistenApi/Services/Importers/PhishNetImporter.cs:63`, `RelistenApi/Services/Importers/PhishNetImporter.Ingestion.cs:28`
- Test: `RelistenApiTests/Ingestion/TestIngestionPersistence.cs`

**Interfaces:**
- Produces: `Task<IEnumerable<Source>> SourceService.AllForArtistWithLink(Artist artist, int upstreamSourceId)` and `AllForArtistWithLinkFromPrimary(Artist artist, int upstreamSourceId)`. Both select the artist's sources with `EXISTS (SELECT 1 FROM links l WHERE l.source_id = s.id AND l.upstream_source_id = @upstreamSourceId)`. A constant `UpstreamSourceIds.PhishIn = 3`, if no constant exists already.

- [ ] **Step 1: Write the failing test** `PhishNetLeavesArchiveSourcesUntouched`. Give Phish a phish.in source and an Archive source with only an archive.org link (`upstream_source_id = 1`) on the same date. The Archive source has `avg_rating = 4.2`, 3 reviews and a description. Run a full Phish.net refresh through the Temporal path with synthetic Phish.net responses. The Archive source's rating, review count, reviews and description are unchanged, and the phish.in source has the Phish.net rating. Add a second case for the legacy `ImportDataForArtist` path.
- [ ] **Step 2: Run** `./test-local.sh --filter PhishNetLeavesArchiveSourcesUntouched` and expect FAIL: today's code overwrites the Archive source.
- [ ] **Step 3: Implement** the two methods and use them with `UpstreamSourceIds.PhishIn` in both Phish.net paths.
- [ ] **Step 4: Run** and expect PASS. Run the other Phish.net tests in `TestIngestionPersistence` and `TestIngestionHttp`.
- [ ] **Step 5: Commit** `Scope Phish.net enrichment to phish.in sources`.

## Part A · App OTA (`../relisten-mobile`)

These tasks ship together as one OTA, before Task 2 deploys. They work against the current server as well.

### Task 8: Batch unknown artists through resolve

**Files:**
- Modify: `relisten/realm/models/artist_repo.ts:74` (`ensureCatalogArtist`), `relisten/realm/models/shows/show_with_venues_behavior.ts:26`, `relisten/realm/models/shows/venue_shows_repo.ts:129`, `relisten/pages/explore/use_live_listeners.ts:129`, `relisten/realm/resolver_artists.ts:28`, `relisten/realm/models/artist_repo.ts:192` (UUID `useArtist`), and the single-ID callers in `song_repo.ts`, `tour_repo.ts`, `venue_repo.ts`, `year_repo.ts`, `show_repo.ts`, `song_shows_repo.ts`, `tour_shows_repo.ts`, `relisten/search/use_open_search_result.ts`
- Test: `relisten/realm/models/artist_repo.test.ts` (create)

**Interfaces:**
- Produces: `ensureCatalogArtists(realm: Realm, api: RelistenApiClient, artistUuids: Iterable<string>): Promise<void>`. It skips stored, non-deleted artists, deduplicates, splits into requests of at most 500 references and under 128 KiB, posts each to `/catalog/resolve` with `kind: 'artist'`, and applies the returned `entities.artists`. It marks an artist answered `unavailable` as deleted. `ensureCatalogArtist(realm, api, uuid)` becomes a one-element call of it and throws only when the artist is still missing afterwards.

- [ ] **Step 1: Write the failing tests.**
  - `fetches only missing artists in one request`: three UUIDs, one stored. One resolve request carries the other two.
  - `splits more than 500 artists`: 1,201 UUIDs produce 3 requests, none over 500 references.
  - `marks unavailable artists deleted`: a resolve answer of `unavailable` sets `deletedAt`.
  - `does not refetch the artist list`: no call to the artist list endpoint.
- [ ] **Step 2: Run** `yarn jest relisten/realm/models/artist_repo.test.ts` and expect FAIL.
- [ ] **Step 3: Implement** `ensureCatalogArtists`. Replace the per-artist `Promise.all` in `show_with_venues_behavior.ts` with one call carrying every artist ID in the response. Do the same in venue pages, Live listeners and resolver parent hydration. Single-ID callers keep `ensureCatalogArtist`.
- [ ] **Step 4: Run** the test file and the existing `catalog_resolution`, `favorite_metadata_hydrator` and `catalog_apply` tests. Expect PASS.
- [ ] **Step 5: Commit** `Fetch unknown artists in batches through resolve`.

### Task 9: Browse membership replaces list-based deletion

**Files:**
- Modify: `relisten/realm/catalog_apply.ts:805` (`applyArtistList`, `reconcileExactMembership` use for artists), `relisten/realm/models/artist_repo.ts`, `relisten/carplay/artists.ts:43`, the random-show pool, `relisten/pages/legacy_migration.tsx:345`
- Create: a Realm object `ArtistBrowseMembership { artistUuid: string; position: number }` in `relisten/realm/models/artist_browse_membership.ts`, registered in the schema
- Test: `relisten/realm/catalog_apply.test.ts`

**Interfaces:**
- Produces: `applyArtistList(realm, resources)` upserts artists and replaces `ArtistBrowseMembership` rows; it never sets `deletedAt` on artists. `browseArtists(realm): Realm.Results<Artist>` for All Artists, CarPlay and the random-show pool.

- [ ] **Step 1: Write the failing tests.**
  - `artist missing from the list is not deleted`: store artists A and B, apply a list with A only. B has `deletedAt == null` and is absent from `browseArtists`.
  - `favorited artist leaves browse but stays in favorites`: B is a favorite. After the list without B, the favorites query still returns B.
  - `artist returning to the list rejoins browse`.
- [ ] **Step 2: Run** `yarn jest relisten/realm/catalog_apply.test.ts` and expect FAIL.
- [ ] **Step 3: Implement.** Stop calling `reconcileExactMembership` for artists. Point All Artists, CarPlay browse and the random-show pool at `browseArtists`. The legacy favorites migration looks artists up by ID, fetching missing ones through `ensureCatalogArtists`.
- [ ] **Step 4: Run** the catalog tests and expect PASS.
- [ ] **Step 5: Commit** `Keep artists that leave the browse list`.

### Task 10: Slug links and stored-artist revalidation

**Files:**
- Modify: `relisten/api/catalog/resolve.ts:21-28` (allow `scheme: 'legacy_slug'` for `kind: 'artist'`) and its validator; `relisten/realm/models/artist_repo.ts:246` (`useArtistBySlug`); `app/web/[artistSlug]/[year]/[month]/[day]/[trackSlug]/index.tsx:21`; the artist-list refresh schedule
- Test: `relisten/api/catalog/resolve.test.ts`, `relisten/realm/models/artist_repo.test.ts`

**Interfaces:**
- Consumes: `ensureCatalogArtists` (Task 8).
- Produces: `ensureCatalogArtistBySlug(realm, api, slug): Promise<Artist | null>`; `revalidateStoredArtists(realm, api): Promise<void>`, which sends every stored, non-deleted artist outside `browseArtists` through `ensureCatalogArtists` with a refetch flag.

- [ ] **Step 1: Write the failing tests.**
  - `resolves an artist by legacy slug`: the request carries `scheme: 'legacy_slug'`, and the returned artist is stored.
  - `revalidation deletes a merged-away favorite`: a stored favorite outside browse comes back `unavailable` and gets `deletedAt`; its downloaded tracks stay playable.
- [ ] **Step 2: Run** the two test files and expect FAIL.
- [ ] **Step 3: Implement.** Widen the resolve request type and validator. Use the slug path in `useArtistBySlug` and the web track route. Run `revalidateStoredArtists` after each successful artist-list refresh.
- [ ] **Step 4: Run** and expect PASS.
- [ ] **Step 5: Commit** `Open artist links by slug and revalidate stored artists`.

### Task 11: phish.in first, and the compact artist page

**Files:**
- Modify: `relisten/realm/models/show_repo.ts:35` (initial source ordering); the artist page route that chooses between the year list and the compact page
- Create: `relisten/pages/artist/compact_artist_page.tsx`
- Test: `relisten/realm/models/show_repo.test.ts`

**Interfaces:**
- Consumes: `SourceResource.links[].upstreamSourceId` from v4 (`RelistenApi/Models/Api/V4/CatalogResources.cs:78`); `GET /api/v4/artists/{artistId}/shows`.
- Produces: `COMPACT_ARTIST_PAGE_MAX_SHOWS = 25`. (D4)

- [ ] **Step 1: Write the failing test** `phish.in source sorts first`: a Phish show with an Archive source rated higher and a phish.in source. The phish.in source sorts first. A favorited Archive source still wins, matching the existing favorite rule.
- [ ] **Step 2: Run** `yarn jest relisten/realm/models/show_repo.test.ts` and expect FAIL.
- [ ] **Step 3: Implement** the ordering rule: a source with a phish.in link (`upstreamSourceId === 3`) ranks before other sources after favorites. Build the compact page as one screen of shows grouped by year, used when the artist's `showCount < COMPACT_ARTIST_PAGE_MAX_SHOWS`.
- [ ] **Step 4: Run** and expect PASS. Check the compact page on the simulator with an artist under 25 shows.
- [ ] **Step 5: Commit** `Put phish.in first and add the compact artist page`.

## Part A · Release order

1. Tasks 1, 3, 5, 6 and 7 deploy as soon as they pass. They change nothing for App Store builds, because every existing artist is in the legacy list.
2. Tasks 8–11 ship as one OTA to TestFlight.
3. Task 2 deploys once testers have the OTA. Then Task 4 runs.
4. The v4 TestFlight build can go to the App Store after step 3.

## Part B · Later phases

Each phase gets its own plan when it starts.

| Phase | Builds | Blocked on |
|---|---|---|
| 2. Aadam collection from existing recordings | The collection resource and its v4 read; the collection with the 437 uniquely matched recordings | Part A |
| 3. Intake and label review | Capture, resolver, artist-assignment review items in `norm`, the admin review queue, the first label pass, the move and merge workflow, publication receipts, the one-publication-per-Archive-item check, the rule that intake never publishes to an artist with an Archive collection link | Part A; a design pass on the `norm` subject type and evidence scope |
| 4. Taper's Section publication | Batched publication with rebuilds coalesced per artist | Your permission decision; search ranking by level; Task 7; the popularity refresh's skip rule |
| 5. Aadam's remaining recordings | Publication through phase 3's path | Phase 4 |
| 6. Small Live Music Archive collections | Floor from 5 to 1, bounded discovery pages, per-run legacy admission at 5 items | Phase 4's job timings |
| 7. App pages | The Aadam page and family pages | Phases 2 and 5 |
