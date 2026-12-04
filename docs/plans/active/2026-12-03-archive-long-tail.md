# Archive long tail: implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Give every artist a visibility level and keep App Store builds unchanged, so the Archive long tail can be imported without degrading curated lists. Ship the v4 app changes as one OTA before the v4 TestFlight build reaches the App Store.

**Architecture:** One new artist column, `listed`, puts an `AutoCreated` artist in the v4 artist list. A second, `predates_long_tail`, is set once by the migration for every artist that already exists and never changes. Those artists stay in v2 and v3 whatever their level, and the 20-show rule doesn't apply to them. The `visibility` field in v4 JSON is computed from the existing `featured` flags and `listed`. The app stops treating the artist list as the catalog and fetches unknown artists in batches through the existing resolve endpoint.

**Tech Stack:** ASP.NET Core, Dapper, PostgreSQL, SimpleMigrations, Temporal .NET SDK, NUnit with FluentAssertions; React Native with Realm and Vitest in `../relisten-mobile`.

**Spec:** [docs/design/2026-12-03-archive-long-tail-overview.md](../../design/2026-12-03-archive-long-tail-overview.md)

## Scope

The design spans several subsystems that ship separately. This plan details **Part A, the groundwork**: the server and app work that must land before the v4 TestFlight build is released and before any long-tail import. Part B lists the later phases. Each gets its own detailed plan when it starts.

## Global Constraints

- v2 and v3 keep their response contracts. Every artist list and global endpoint returns only artists that predate the long tail or aren't search only.
- v4 and account sync are TestFlight-only. v4 may change; testers update through one OTA.
- An existing artist is listed with at least 100 plays in the last year (`artist_popularity.plays_1y >= 100`), or by promotion.
- A new artist is listed at 20 or more shows, or by promotion once it has at least 5 shows.
- The featured list is unchanged. The app's main tab today admits every artist whose flags are not exactly `AutoCreated` (`featured != 2`, `relisten-mobile/relisten/realm/models/artist_repo.ts:115`), which includes `Featured | AutoCreated`.
- Format with `dotnet csharpier format .` and pass `dotnet csharpier check .` before every commit. Mobile: `eslint --fix` through `xargs` on changed files; never `npx prettier`.
- API tests run through `./test-local.sh --filter <name>`; mobile tests through `yarn test <path>` (Vitest). Do not import real provider catalogs or start production schedules.
- Follow `AGENTS.md`'s readability rules: braces on control flow, orchestration at one level of detail, comments for durable state and policy.

## Decisions this plan makes

1. **D1 · Visibility is derived.** `featured` when `featured != 2`; otherwise `listed` when `artists.listed`; otherwise `search_only`. `featured != 2` matches the app's main tab, so explicitly featured artists that also carry `AutoCreated` stay featured. No stored visibility column, which would duplicate the flags.
2. **D2 · The 20-show rule applies only to artists created after the migration.** Most existing artists have 20 or more shows, so applying it to them would undo the 100-plays line. An existing artist crossing 20 shows later stays where the listing pass put it. The rule checks `NOT predates_long_tail`.
3. **D3 · v2 and v3 return an artist when it predates the long tail or isn't search only.** The predicate is `a.predates_long_tail OR a.featured <> 2 OR a.listed`, in one constant. A new artist the Archive indexer creates reaches App Store builds once it's listed, at 20 shows, instead of at once as today. App Store builds are about to be replaced by the v4 release, so this is accepted.
4. **D4 · No server switch.** The v4 list changes when Task 2 deploys. Testers on an older bundle lose artists from All Artists until they take the OTA; that's accepted for the beta.
5. **D5 · The compact page needs no new endpoint.** `GET /api/v4/artists/{artistId}/shows` already returns every show. The app uses the compact page when `show_count < 25`.
6. **D6 · The 100-plays rule for new artists stays unimplemented** until you accept that proposal.

## Review Focus

1. **A promoted existing artist with fewer than 100 plays.** It must be listed after the listing pass. Task 3 pins this.
2. **An artist with no shows and no sources.** The v2 and v3 `include_autocreated=true` lists exclude it today and must keep doing so. Task 4 pins this.
3. **More than 500 unknown artists in one response,** such as a large anniversary date. The app must split the resolve request. Task 9 pins this.
4. **A favorited artist that leaves the browse list.** It stays in favorites and stays playable. Task 10 pins this.
5. **A busy new artist on a legacy global endpoint.** Its activity must not displace or count toward legacy results, at the endpoint's limit. Task 5 pins this.

---

## Part A · Server

### Task 1: Artist listing columns

**Files:**
- Create: `RelistenApi/Migrations/30_ArtistListing.cs`, `RelistenApi/Migrations/Sql/030_artist_listing.sql`
- Modify: `RelistenApi/Services/Catalog/CatalogBrowseModels.cs:8` (`CatalogArtist`), the SQL that fills `CatalogArtist` in `CatalogBrowseReader.cs`
- Test: `RelistenApiTests/Services/TestArtistListingMigration.cs`

**Interfaces:**
- Produces: columns `artists.listed boolean NOT NULL DEFAULT false` and `artists.predates_long_tail boolean NOT NULL DEFAULT false`. `CatalogArtist.listed` (bool). The legacy `Artist` model and its v2/v3 serialization do not gain these fields.

- [ ] **Step 1: Write the failing test** `ExistingArtistsPredateTheLongTail`. Use `MigrationTestDatabase.CreateBeforeAsync<ArtistListing>()`, seed two artists, migrate, and assert both have `predates_long_tail = true` and `listed = false`. Insert a third artist through `ArtistService.Save` and assert `predates_long_tail = false`. Register migration 30 as a no-op first so the test fails on behavior, not on a missing type.
- [ ] **Step 2: Run** `./test-local.sh --filter TestArtistListingMigration` and expect FAIL.
- [ ] **Step 3: Implement** migration 30 (`[Migration(30, "Artist listing levels")]`, a `SqlFileMigration`). The SQL adds the columns, then `UPDATE artists SET predates_long_tail = true`. Add `listed` to `CatalogArtist` and its select. (D2, D3)
- [ ] **Step 4: Run** and expect PASS.
- [ ] **Step 5: Commit** `Add artist listing columns`.

### Task 2: Visibility on v4 artists and the browse list mode

**Files:**
- Create: `RelistenApi/Services/Catalog/ArtistVisibility.cs`
- Modify: `RelistenApi/Services/Catalog/CatalogBrowseReader.cs:17-31`, `RelistenApi/Services/Catalog/CatalogCollectionReader.cs:370` (GraphQL artist candidates), `RelistenApi/Models/Api/V4/CatalogBrowseResources.cs:13`, `CatalogBrowseProjection`, the enum serialization alongside `CatalogEnums.cs`
- Test: `RelistenApiTests/V4/TestV4ArtistContractsHttp.cs` (part of the `TestV4CatalogHttp` fixture), `RelistenApiTests/V4/TestV4GraphQLHttp.cs:543`

**Interfaces:**
- Consumes: `CatalogArtist.listed`.
- Produces: `enum ArtistVisibility { Featured, Listed, SearchOnly }` with wire values `featured`, `listed`, `search_only`, following `CatalogEnums.cs`. `static ArtistVisibility ArtistVisibilityRules.For(int featuredFlags, bool listed)`. `const string ArtistVisibilityRules.BrowseSqlPredicate = "(a.featured <> 2 OR a.listed)"`. `ArtistResource.Visibility`.

- [ ] **Step 1: Write the failing tests.** Seed artists with flags 0, 1, 3, 2 with `listed = true`, and 2 with `listed = false`, each with a show.
  - `ArtistVisibilityFollowsFlagsAndListing`: the five map to `featured`, `featured`, `featured`, `listed`, `search_only`.
  - `ArtistListReturnsFeaturedAndListedArtists`: `GET /api/v4/artists` returns the first four, with or without `include_autocreated=true`.
  - `SearchOnlyArtistStillResolves`: single artist, resolve and search return the fifth with `visibility = "search_only"`.
  - Extend the GraphQL parity test so GraphQL browse matches REST.
- [ ] **Step 2: Run** `./test-local.sh --filter TestV4CatalogHttp` and the GraphQL test, and expect FAIL.
- [ ] **Step 3: Implement.** Both REST `ReadArtists` and GraphQL browse candidates use `BrowseSqlPredicate`; the GraphQL `search` branch in the same SQL (`CatalogCollectionReader.cs:373`) stays unfiltered. `include_autocreated` is still accepted and has no effect. Search, single-artist and resolve reads stay unfiltered. Add `Visibility` to the projection. (D1, D4)
- [ ] **Step 4: Run** and expect PASS. Run `TestSwaggerGeneration`.
- [ ] **Step 5: Commit** `Return featured and listed artists from the v4 list`.
- [ ] **Step 6: After deploy, rebuild the search generation.** Search responses return the display JSON stored in Typesense (`CatalogSearchDisplay.cs:24`), so artist results lack `visibility` until a new generation is built and the alias cut over. Run that after Task 3, then check that v4 search returns `visibility` for a featured, a listed and a search-only artist.

### Task 3: The listing pass

**Files:**
- Create: `RelistenApi/Migrations/31_ArtistListingPass.cs`, `RelistenApi/Migrations/Sql/031_artist_listing_pass.sql`
- Test: `RelistenApiTests/Services/TestArtistListingMigration.cs`

**Interfaces:**
- Consumes: Task 1's columns; `artist_popularity.plays_1y` (added in `RelistenApi/Migrations/Sql/021_yearly_popularity.sql:103`; build the test database before migration 31, which includes 21).

- [ ] **Step 0: Get the promotion list approved.** Alec reviews the "Promote" and "Check" rows for existing artists in `docs/design/2026-12-03-artist-promotion-sheet.md`. The approved slugs go into the SQL file as a literal array. Check that `artist_popularity` was refreshed within the last day before deploying. This step blocks the rest of the task.
- [ ] **Step 1: Write the failing test** `ListingPassListsPopularAndPromotedArtists`. Use `CreateBeforeAsync<ArtistListingPass>()`. Seed artists with flags 2 and `plays_1y` of 150, 99, 40 (promoted by slug), and one with no popularity row; one artist with flags 2 created after migration 30 (`predates_long_tail = false`) with 150 plays. After migration 31, `listed` is `true`, `false`, `true`, `false`, `false`.
- [ ] **Step 2: Run** and expect FAIL.
- [ ] **Step 3: Implement** migration 31: `UPDATE artists a SET listed = true WHERE a.predates_long_tail AND a.featured = 2 AND (EXISTS (SELECT 1 FROM artist_popularity p WHERE p.uuid = a.uuid AND p.plays_1y >= 100) OR a.slug = ANY(<approved slugs>))`. Log the number of rows changed.
- [ ] **Step 4: Run** and expect PASS. On the production replica, run the same predicate as `SELECT count(*)` and compare it with the design's estimate of about 941 plus promotions.
- [ ] **Step 5: Commit** `Run the one-time artist listing pass` on a branch, and merge it only for release step 2. The API and the ingestion worker both migrate to the latest version at startup (`Startup.cs:227`, `RelistenIngestionWorker/Program.cs:244`), so any image built with migration 31 runs the listing pass when it starts.

### Task 4: v2 and v3 artist lists leave out new search-only artists

**Files:**
- Create: `RelistenApi/Services/Data/LegacyArtistScope.cs`
- Modify: `RelistenApi/Services/Data/ArtistService.cs:47-65`
- Test: `RelistenApiTests/Controllers/TestArtistsController.cs` (create)

**Interfaces:**
- Produces: `static class LegacyArtistScope { public const string Predicate = "(a.predates_long_tail OR a.featured <> 2 OR a.listed)"; }` for SQL that aliases artists as `a`.

- [ ] **Step 1: Write the failing test** `ArtistListsLeaveOutNewSearchOnlyArtists`. Seed artist A (flags 2, a show, predates, not listed), B (flags 2, a show, new, not listed), C (flags 2, predates, no shows or sources), D (flags 2, a show, new, listed). `GET /api/v3/artists?include_autocreated=true` and `/api/v2/artists?include_autocreated=true` return A and D. `GET /api/v3/artists` returns the same non-`AutoCreated` set as before. `GET /api/v3/artists/{B.slug}` still returns B.
- [ ] **Step 2: Run** `./test-local.sh --filter TestArtistsController` and expect FAIL.
- [ ] **Step 3: Implement.** Add `AND <LegacyArtistScope.Predicate>` to the `include_autocreated=true` branch in `AllWithCounts`, keeping the existing count predicate. The ID/slug branch stays unfiltered.
- [ ] **Step 4: Run** and expect PASS.
- [ ] **Step 5: Commit** `Limit v2 and v3 artist lists to legacy artists`.

### Task 5: v2 and v3 global endpoints leave out new search-only artists

**Files:**
- Modify: `RelistenApi/Services/Data/ShowService.cs:142` and its global callers in `ShowsController.cs:33-90` (today, on-date, recently performed, recently updated) and `RecentController.cs:67` and `:86` (both recently-added routes); `SourceTrackPlayService.cs:98` and `:188` with `LiveController.cs:105` and `LiveSummaryService.cs:43`; `SearchService.cs:13`; the queries behind `PopularityService` popular and trending artists, shows and years, and the `v3/shows/popular-trending` and `v3/shows/momentum` handlers; the Redis keys in `PopularityService.cs:350` and `PopularityCacheService.cs:69`
- Test: `RelistenApiTests/Controllers/TestLegacyGlobalEndpoints.cs` (create)

**Interfaces:**
- Consumes: `LegacyArtistScope.Predicate` (Task 4).
- Produces: `ShowsForCriteriaWithArtists(string where, object? parms, int? limit = null, string? orderBy = null, bool legacyArtistsOnly = false)`. `PlayedTracksSince(..., bool legacyArtistsOnly = false)`. A `legacyArtistsOnly` parameter on the live summary aggregation.

Fixtures must make the non-legacy result the one that would win: seed legacy artist L and non-legacy artist N so that N ranks first on every endpoint, and call each with its real limit parameter: `limit=1` where the route takes one, `shows=1` for recently performed and updated (`ShowsController.cs:66`). Momentum and multi-artist popularity return nothing without `artistUuids`; pass both artists explicitly, and keep that empty-input behavior. Legacy search caps each result kind at 20 (`SearchService.cs:27`), so seed 20 matching N hits that outrank L's, which fails a filter applied after the cap.

- [ ] **Step 1: Write the failing tests.**
  - `DateRoutesLeaveOutNonLegacyArtists`: shows today and on a date, with the derived source-information rows the queries join, return L's show only.
  - `RecentRoutesLeaveOutNonLegacyArtists`: both recently-added URLs, recently performed and recently updated return L only.
  - `RecentlyPlayedFiltersBeforeItsLimit`: 25 plays of N after 1 play of L; `/api/v2/live/history` returns L's play.
  - `LiveSummaryIgnoresNonLegacyActivity`: heavy N activity changes neither the ranked shows and artists nor the totals of `/api/v3/live/summary`.
  - `SearchLeavesOutNonLegacyResultsOfEveryKind`: N's artist, show, source, song, tour and venue results all match the query and outrank L's; none appear.
  - `PopularityListsLeaveOutNonLegacyArtists`: each popular and trending route, called with a cold cache and again warm, returns no entry for N.
  - `ArtistScopedRoutesStillServeNonLegacyArtists`: `/api/v2/artists/{N.slug}/shows/today` and artist-scoped search still work.
- [ ] **Step 2: Run** `./test-local.sh --filter TestLegacyGlobalEndpoints` and expect FAIL.
- [ ] **Step 3: Implement.** Pass `legacyArtistsOnly: true` from each global v2/v3 route and apply the predicate before aggregation and `LIMIT`. Version the Redis key prefixes of the legacy popularity and live-summary caches so readers and refresh jobs share the new keys, and give the new keys a TTL. v4 reads and the v4 live cursor keep their current population.
- [ ] **Step 4: Run** and expect PASS. Run the `Search`, `Live` and `Popularity` test folders.
- [ ] **Step 5: Commit** `Limit v2 and v3 global endpoints to legacy artists`.

### Task 6: Automatic listing at 20 shows

**Files:**
- Create: `RelistenApi/Services/Data/ArtistListing.cs`
- Modify: the per-artist rebuild transaction in `RelistenApi/Services/Data/CatalogRebuildService.cs` (commits at `:598`)
- Test: `RelistenApiTests/Services/TestArtistListing.cs`

**Interfaces:**
- Produces: `Task<bool> ArtistListing.ApplyAutomaticListing(IDbConnection connection, IDbTransaction transaction, int artistId, int showCountBefore)`. It counts the artist's shows in `shows` and sets `listed = true` when `NOT predates_long_tail AND NOT listed AND featured = 2 AND showCountBefore < ArtistListing.ShowsToList AND show_count >= ArtistListing.ShowsToList`. `const int ShowsToList = 20`. Returns whether it changed the artist. Firing on the crossing keeps an artist a moderator unlisted (Task 13) unlisted.

- [ ] **Step 1: Write the failing tests.** Seed shows with playable sources, because the rebuild deletes shows without them.
  - `NewArtistIsListedAtTwentyShows`: a new artist stays unlisted after a rebuild at 19 shows and is listed after a rebuild at 20.
  - `ExistingArtistIsNeverListedByShowCount`: an artist that predates the long tail with 300 shows stays unlisted. (D2)
  - `UnlistedArtistStaysUnlistedAboveTwenty`: a new artist at 25 shows with `listed = false` stays unlisted after a rebuild that adds a show.
  - `ListingSurvivesARetryAfterCommit`: a rebuild that commits the 20th show and then fails, retried, leaves the artist listed. A retry after a moderator unlisted the artist leaves it unlisted.
- [ ] **Step 2: Run** `./test-local.sh --filter TestArtistListing` and expect FAIL.
- [ ] **Step 3: Implement.** Read the show count before the rebuild and apply the crossing in the same transaction that writes the shows, after locking the artist row with `SELECT ... FROM artists WHERE id = @id FOR UPDATE`, the lock the Listing page also takes. Applying it after commit would miss the crossing on a Temporal retry, because the retry starts at 20 (`CatalogRebuildService.cs:598`, `CatalogSteps.cs:25`). An artist that falls below 20 and comes back crosses again and is listed again; shows rarely disappear, so that's accepted.
- [ ] **Step 4: Run** and expect PASS.
- [ ] **Step 5: Commit** `List new artists at twenty shows`.

### Task 7: Phish.net enriches phish.in sources only

**Files:**
- Modify: `RelistenApi/Services/Data/SourceService.cs` (near `:272` and `:293`), `PhishNetImporter.cs:63`, `PhishNetImporter.Ingestion.cs:28`, `RelistenApiTests/Ingestion/ProviderFixtures.cs:46`, `RelistenApiTests/Ingestion/TestIngestionPersistence.cs:1132`
- Test: `RelistenApiTests/Ingestion/TestIngestionPersistence.cs`

**Interfaces:**
- Produces: `SourceService.AllForArtistWithLinkFrom(Artist artist, string providerName)` and `AllForArtistWithLinkFromPrimary(Artist artist, string providerName)`, selecting the artist's sources with a link whose `upstream_sources.name` equals the provider name. Phish.net calls them with `"phish.in"`. Selecting by name matters because the test fixtures number providers differently from production, where phish.in is 3.

- [ ] **Step 1: Write the failing test** `PhishNetLeavesArchiveSourcesUntouched`, run through both the Temporal path and the legacy `ImportDataForArtist`. Phish has a phish.in source and an Archive source with only an archive.org link on the same date; the Archive source has `avg_rating = 4.2`, 3 review rows and a description. After a full Phish.net refresh with synthetic responses, the phish.in source has the Phish.net rating and reviews, and the Archive source's columns and review rows are identical to before.
- [ ] **Step 2: Run** `./test-local.sh --filter PhishNetLeavesArchiveSourcesUntouched` and expect FAIL.
- [ ] **Step 3: Implement** both methods and use them in both Phish.net paths. Retag the existing positive enrichment fixtures, which enrich an Archive recording, with a phish.in link.
- [ ] **Step 4: Run** and expect PASS, then the rest of `TestIngestionPersistence` and `TestIngestionHttp`.
- [ ] **Step 5: Commit** `Scope Phish.net enrichment to phish.in sources`.

Before the first Phish tape publishes in phase 4, let any open Phish.net workflow finish, because its recorded selection predates this change.

## Part A · App OTA (`../relisten-mobile`)

Tasks 8–12 ship together as one OTA. Every one works against the server as it is today.

### Task 8: Phish.in first

**Files:**
- Modify: `relisten/realm/models/show_repo.ts:35` (initial source ordering)
- Test: `relisten/realm/models/show_repo.test.ts` (create)

**Interfaces:**
- Consumes: `links[].provider` on v4 sources (`RelistenApi/Models/Api/V4/CatalogResources.cs:140`), stored on Realm sources by `catalog_apply.ts:771`.

- [ ] **Step 1: Write the failing tests** through the resource-to-Realm mapping. A Phish show with a higher-rated Archive source and a phish.in source sorts the phish.in source first. A favorited or downloaded Archive source still wins, matching the existing priority.
- [ ] **Step 2: Run** `yarn test relisten/realm/models/show_repo.test.ts` and expect FAIL.
- [ ] **Step 3: Implement:** after favorites and downloads, a source with a link whose `provider === 'phish.in'` ranks first.
- [ ] **Step 4: Run** and expect PASS. On the simulator, open a multi-source Phish show through the initial-source route.

Phish has `features.multiple_sources = false` in production (Trey has `true`), so the app opens the first source and never shows the picker (`push_show.tsx:106`). Phase 4 turns the flag on for Phish when its Archive tapes publish; until then this sort only decides which tape plays.
- [ ] **Step 5: Commit** `Sort the phish.in source first`.

### Task 9: Fetch unknown artists in batches

**Files:**
- Modify: `relisten/realm/models/artist_repo.ts:74` (`ensureCatalogArtist`) and `:192` (UUID `useArtist`), `relisten/realm/models/shows/show_with_venues_behavior.ts:26`, `relisten/realm/models/shows/venue_shows_repo.ts:129`, `relisten/pages/explore/use_live_listeners.ts:129`, `relisten/realm/resolver_artists.ts:28`, and the single-ID callers in `song_repo.ts`, `tour_repo.ts`, `venue_repo.ts`, `year_repo.ts`, `show_repo.ts`, `song_shows_repo.ts`, `tour_shows_repo.ts`, `relisten/search/use_open_search_result.ts`
- Test: `relisten/realm/models/artist_repo.test.ts` (create)

**Interfaces:**
- Produces:
  ```ts
  type ArtistFetchOutcome = 'stored' | 'fetched' | 'unavailable' | 'failed';
  function ensureCatalogArtists(
    realm: Realm, api: RelistenApiClient, artistUuids: Iterable<string>,
    options?: { refetch?: boolean }
  ): Promise<Map<string, ArtistFetchOutcome>>;
  ```
  It deduplicates, skips stored active artists unless `refetch`, splits requests at 500 references and under 128 KiB, posts each to `/catalog/resolve`, and applies `entities.artists` through the existing resolution validation. An `unavailable` answer marks the artist deleted. A transport or parse failure marks the batch's IDs `failed`, changes nothing and stays retryable. Resolver callers that hydrate parents apply only branches whose artist came back `stored` or `fetched`, and in the same Realm write record the dropped branches' reference outcomes as `unavailable` only when the server said so; a `failed` parent leaves those references unresolved, never `available` without a stored entity (`catalog_resolution.ts:42`, `catalog_apply.ts:860`). `ensureCatalogArtist(realm, api, uuid)` throws unless the outcome is `stored` or `fetched`.

- [ ] **Step 1: Write the failing tests.**
  - `fetches only missing artists in one request`.
  - `splits 1,201 artists into three requests`.
  - `marks unavailable artists deleted and reports them`.
  - `a transport failure deletes nothing`.
  - `a resolve batch with one unavailable parent stores the rest and reports that branch unavailable`.
  - `a show feed keeps its other shows when one owner is unavailable`: a Today in History response with shows by artists X and Y, where Y is unavailable, stores X's show and drops Y's.
- [ ] **Step 2: Run** `yarn test relisten/realm/models/artist_repo.test.ts` and expect FAIL.
- [ ] **Step 3: Implement.** Feed callers pass every artist in the response at once and apply only the shows whose artist came back `stored` or `fetched`. Venue pages, Live listeners and resolver parent hydration do the same. Single-entity callers keep `ensureCatalogArtist`.
- [ ] **Step 4: Run** the file and the existing `catalog_resolution`, `favorite_metadata_hydrator` and `catalog_apply` tests. Expect PASS.
- [ ] **Step 5: Commit** `Fetch unknown artists in batches through resolve`.

### Task 10: Browse membership replaces list-based deletion

**Files:**
- Create: Realm object `ArtistBrowseMembership { artistUuid: string; position: number }` in `relisten/realm/models/artist_browse_membership.ts`, registered with a schema migration in `relisten/realm/schema.ts:93`
- Modify: `relisten/realm/catalog_apply.ts:805`, `relisten/realm/models/artist_repo.ts`, `relisten/carplay/artists.ts:43` and `:577`, `relisten/pages/explore/random_show_menu.tsx:31`, `relisten/pages/legacy_migration.tsx:345`
- Test: `relisten/realm/catalog_apply.test.ts`

**Interfaces:**
- Produces: `applyArtistList(realm, resources)` upserts artists and replaces the membership rows; it never sets `deletedAt` on artists. `browseArtists(realm): Realm.Results<Artist>` returns members in order, and falls back to today's query (non-deleted artists) until a list has been applied, so an upgraded device shows All Artists before its first list fetch. A persisted `ArtistBrowseState { listAppliedAt: Date | null }` records that, so an empty successful list doesn't trigger the fallback. Screens observe the membership objects, not a snapshot of their IDs.

- [ ] **Step 1: Write the failing tests.**
  - `artist missing from the list is not deleted`.
  - `favorited artist leaves browse but stays in favorites`.
  - `upgraded device with no membership shows its stored artists`.
  - `CarPlay browse shows a listed AutoCreated artist`.
  - `CarPlay keeps a delisted favorite`: the favorites section, Random by Favorite and favorite On This Day read stored favorited artists, not the browse list (`carplay/artists.ts:107`).
  - `an empty applied list does not fall back to stored artists`.
- [ ] **Step 2: Run** `yarn test relisten/realm/catalog_apply.test.ts` and expect FAIL.
- [ ] **Step 3: Implement.** Stop reconciling artist membership by deletion. All Artists, CarPlay browse (dropping its second `AutoCreated` filter for listed artists) and Random by Any Artist read `browseArtists`. Random by Favorite keeps reading favorites from stored artists. The legacy favorites migration looks artists up by ID through `ensureCatalogArtists`.
- [ ] **Step 4: Run** the catalog tests and expect PASS.
- [ ] **Step 5: Commit** `Keep artists that leave the browse list`.

### Task 11: Slug links

**Files:**
- Modify: `relisten/api/catalog/resolve.ts:21-28` request and response types, `relisten/realm/catalog_resolution.ts:95` (validator), `relisten/realm/models/artist_repo.ts:246` (`useArtistBySlug`), `app/web/[artistSlug]/[year]/[month]/[day]/[trackSlug]/index.tsx:21`
- Test: `relisten/realm/catalog_resolution.test.ts`

**Interfaces:**
- Consumes: `ensureCatalogArtists` (Task 9).
- Produces: `ensureCatalogArtistBySlug(realm, api, slug): Promise<Artist | null>`.

- [ ] **Step 1: Write the failing test** `resolves an artist by legacy slug`: the request carries `scheme: 'legacy_slug'`, the response's echoed scheme matches, and the artist is stored.
- [ ] **Step 2: Run** `yarn test relisten/realm/catalog_resolution.test.ts` and expect FAIL.
- [ ] **Step 3: Implement.** Widen the request and response types and the validator. Use the slug path in `useArtistBySlug` and the web track route.
- [ ] **Step 4: Run** and expect PASS. Open a cold slug link on the simulator against the production server, which already supports it.
- [ ] **Step 5: Commit** `Open artist links by slug`.

### Task 12: The compact artist page

**Files:**
- Create: `relisten/pages/artist/compact_artist_page.tsx`, a client method `artistShows(artistId)` in `relisten/api/client.ts:84` with its Realm apply path
- Modify: the artist page route that chooses between the year list and the compact page
- Test: `relisten/pages/artist/compact_artist_page.test.tsx`

**Interfaces:**
- Consumes: `GET /api/v4/artists/{artistId}/shows`.
- Produces: `COMPACT_ARTIST_PAGE_MAX_SHOWS = 25`. (D5)

- [ ] **Step 1: Write the failing tests:** an artist with 24 shows opens the compact page with shows grouped by year; one with 25 opens the year list.
- [ ] **Step 2: Run** and expect FAIL.
- [ ] **Step 3: Implement** the client method, its Realm apply path and the page.
- [ ] **Step 4: Run** and expect PASS. On the simulator, open a small artist cold and play a show.
- [ ] **Step 5: Commit** `Add the compact artist page`.

## Part A · Admin (`../relisten-admin`)

Follow that repository's `AGENTS.md` and README write contract (`writeAs`, `needsConfirm`, typed search params, server-rendered pages that work without JavaScript).

### Task 13: The Listing page

**Files:**
- Create: `src/app/(admin)/artists/listing/page.tsx`, `src/app/(admin)/artists/listing/queries.ts`, `src/app/(admin)/artists/listing/actions.ts`
- Modify: `sql/relisten_admin_roles.sql` (grant), the type-generation table allowlist in `package.json` (add `artist_popularity`) and `src/lib/db/types.ts` (regenerate for `listed`, `predates_long_tail`), `scripts/test-db.mjs` (build test databases at migration 30 or later), the `/artists` page's nav link
- Test: `tests/unit/norm-writes.test.ts` (database writes); a case in `tests/e2e/venues-artists.spec.ts` for the page

**Interfaces:**
- Consumes: Task 1's columns; `artist_popularity.plays_1y`.
- Produces: `setListed({ artist: number, value: 'on' | 'off', back, confirmed })`, an `adminAction` like `toggleFlag` in `src/app/(admin)/artists/actions.ts`. Inside one `writeAs` run it locks the artist row on the primary (`SELECT ... FOR UPDATE`, the lock Task 6 also takes), rechecks the rules there rather than on the replica read the confirm page used, and refuses `on` for an artist that doesn't predate the long tail and has fewer than 5 shows, and any featured artist. When `listed` already has the requested value it commits nothing and says so. Otherwise it updates the row, and the run's note records the artist id, slug, and old and new value.

- [ ] **Step 1: Write the failing tests.**
  - `listsAPromotedArtist`: an artist with flags 2 and 6 shows becomes listed; `norm.runs` has one row with the moderator's login and the note.
  - `refusesANewArtistBelowFiveShows`: a new artist with 4 shows stays unlisted and the action returns `REFUSED`.
  - `unlistsWithoutTouchingFeatured`: unlisting leaves `featured` unchanged.
  - `rechecksShowCountOnPrimary`: a confirm with a stale 5-show count is refused when the primary has 4.
  - `noOpWritesNoRun`: listing an already-listed artist leaves `norm.runs` unchanged.
- [ ] **Step 2: Run** `pnpm test tests/unit/norm-writes.test.ts` and expect FAIL.
- [ ] **Step 3: Implement** the grant `GRANT UPDATE (listed) ON public.artists TO relisten_admin;`, the action, and the page. The page has two tables behind a typed `?view=` param: search-only artists ordered by `plays_1y DESC, show_count DESC`, and listed non-featured artists with `plays_1y < 100`, each with a List or Unlist button. Show `show_count`, `plays_1y`, whether the artist predates the long tail, and its Archive collection if any.
- [ ] **Step 4: Run** and expect PASS. Rerun the role script on production after Task 3 deploys; its `GRANT SELECT ON ALL TABLES` covers only tables that exist when it runs, so it is rerun after every API migration the admin reads.
- [ ] **Step 5: Commit** in `../relisten-admin`: `Add the artist Listing page`.

## Part A · Release order

1. **Server: Tasks 1, 4, 5, 6, 7,** with API and worker images built from the same commit, which excludes migration 31. Every existing artist predates the long tail, so neither App Store builds nor testers see a change.
2. **Server: Task 3,** once its promotion list is approved. Check the listed count on the replica. Then rerun the admin role script and deploy **Admin: Task 13**; before Task 3, a moderator's unlist could be undone by the listing pass.
3. **App: Tasks 8–12** as one OTA to TestFlight. Before publishing, confirm the channel and runtime version the distributed TestFlight binary reports (the checkout pins `testflight` and `6.2.0+ios.6063`; `build_releases.sh:403` hard-codes `6052` for another channel), then check that a device boots the new bundle and opens a cold search-only artist. Each works against the server before and after step 4.
4. **Server: Task 2,** then the search generation rebuild in its Step 6. The v4 list narrows. Testers still on the old bundle lose artists from All Artists until they take the OTA.
5. **App Store:** submit the v4 build containing the OTA's bundle.

## Part B · Later phases

Each phase gets its own plan when it starts.

| Phase | Builds | Blocked on |
|---|---|---|
| 2. Aadam collection from existing recordings | The collection resource and its v4 read; the collection with the 437 uniquely matched recordings; the admin's `/collections` pages and grants, used to place the 16 ambiguous recordings and to build the Jerry Garcia family | Part A |
| 3. Intake and label review | The collection scan; an Archive item import under a chosen artist; the resolver; artist-assignment review items in `norm` with evidence scope; the admin queue at `/review?subject=artist` (answers, date-range narrowing, single-item decisions, bulk accept of model proposals) writing `norm.artist_label_decisions`; the move and merge preview and worker command on the admin's artist page; the first label pass; the move and merge workflow; publication receipts and pending rebuild and reindex records; the one-publication-per-Archive-item check; the rule that intake never publishes to an artist with an Archive collection link; manual promotion requiring 5 shows | Part A; a design pass on the `norm` subject type |
| 4. Taper's Section publication | Batched publication with rebuilds and reindexes coalesced per artist | Your permission decision; search ranking by level, tested against `/v1/search`; Task 7 and a drained Phish.net run; the popularity refresh's skip rule |
| 5. Aadam's remaining recordings | Publication through phase 3's path | Phase 4 |
| 6. Small Live Music Archive collections | Floor from 5 to 1, bounded discovery pages, new collections created search only | Phase 4's job timings |
| 7. App pages | The Aadam page and family pages | Phases 2 and 5 |
