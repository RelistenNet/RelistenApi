# Aadam Jacobs and Taper’s Section in the local app

[Local results and simulator examples](../../ingestion/collections-local-proof.md) · [Garcia results](../../ingestion/garcia-local-proof.md)

Aadam and Jerry both list shows. Aadam includes a show when a playable source lists `aadamjacobs` in `sources.upstream_collections`. Jerry includes every catalog show by the bands on his list. Each show appears once and opens exactly as it does on the artist’s page.

Prove that behavior with existing local shows first. Then search Aadam and Taper’s Section together during artist refresh to bring in missing recordings. Taper’s Section stays on ordinary artist pages.

**Finish locally.** Account for every Aadam tape, including singletons. Verify existing Taper’s Section artists still refresh and play. The [Jerry Garcia family](2026-12-15-jerry-garcia-family.md) reuses the collection screens from step 2 and the importer from steps 3–4. Work on either collection can continue while the other awaits review. No deployment, production writes, scheduled runs, push, merge or OTA.

## Starting point

Use the [phase 3 local catalog](../../ingestion/intake-local-proof.md#browse-the-local-result) at `127.0.0.1:15432/relisten_db`. Keep the reviewed labels, sources and local Phish work. For implementation, branch `long-tail/collections` from the current API work including `long-tail/phase-3` and the Phish fixes (`d99c90754` at review). Use a clean mobile worktree based on `main` and the existing `relisten-admin` phase 3 review UI. Leave unrelated worktrees alone.

The December 15 comparison matched distinct Archive identifiers to local sources with an Archive link. Recount against the complete listing used for each proof.

| Archive collection | Listed | Already in the local catalog | Where to look |
| --- | ---: | ---: | --- |
| `aadamjacobs` | 3,868 | 457 | Artists → View All → Aadam Jacobs Collection → year → show |
| `taperssection` | 31,787 | 24,773 | Artist → show → recordings |

Follow the [ingestion contracts](../../ingestion/README.md) and [Archive deletion rules](../../ingestion/providers.md#archive-selection-and-independent-deletion-checks). This plan supersedes the [phase 3](2026-12-03-archive-long-tail-phase-3.md) expectation that an Aadam-only label imports nothing. Keep the existing artist visibility thresholds and moderator protections. Never include uploader information or email addresses in review data. Leave public taper credits and notes intact.

## 1. Save Archive collection names on sources and reconcile them in the existing scan

- [x] Add a nullable `upstream_collections text[]` column to `public.sources` in the next migration (33 at review). Keep it internal. Existing rows and other providers can leave it null. Apply the migration before updating the worker and API. Older versions can ignore the column on rollback.
- [x] On Archive import, read `metadata.collection` from the [item response](../../../RelistenApi/Vendor/ArchiveOrg.cs) already fetched by the [importer](../../../RelistenApi/Services/Importers/ArchiveOrgImporter.cs). Accept a name or an array, discard personal `fav-*` lists and store distinct names in stable order. Use the item’s actual collections even when the artist has a `taperssection` mapping.
- [x] In [SourceService.Save](../../../RelistenApi/Services/Data/SourceService.cs), insert the names the item supplies. On update, preserve the database’s current `aadamjacobs` and `taperssection` memberships so an old import retry cannot undo the scan. Refresh other names from complete item metadata. Leave them alone if the field is missing, malformed or known to be partial.
- [x] Backfill and reconcile `aadamjacobs` and `taperssection` in [IntakeScan](../../../RelistenApi/Services/Ingestion/Intake/IntakeScan.cs) using the two existing listings. Once both pass [pagination checks](../../../RelistenApi/Vendor/ArchiveOrg/ArchiveItemScrapeClient.cs), use the full results before filtering for review. Match by `sources.upstream_identifier` and require an Archive link. Include every duplicate, sources imported through an artist’s own collection and previously tagged sources now absent from both lists.
- [x] In the review transaction, update only changed arrays. The scan can add or remove only those two names. Preserve other names such as `Mekons` and `JGB`. A failed or incomplete scan leaves tags and queue intact. Removing a tag never deletes, moves or reimports a recording.
- [x] In `TestIntakeScan`, start with duplicate Archive sources for one ID, a non-Archive source with the same ID and a previously tagged recording. Fail a later page, retry with an addition and a removal, then repeat. Check that only the intended tags change, unrelated memberships survive and a stale source update cannot restore a removed tag.

## 2. List shows and reuse normal show navigation

- [x] Give Aadam a fixed collection UUID, slug `aadam-jacobs`, name and description in the API. In `CuratedCollectionReader`, select distinct show IDs where `'aadamjacobs' = ANY(sources.upstream_collections)`. Require an Archive link, a show and an active track on that same source. A show with only unrelated playable sources does not qualify.
- [x] Start both collections from their selected show IDs. Use that set for every count, filter and year list. Hydrate ordinary [v4 show summaries](../../../RelistenApi/Models/Api/V4/CatalogResources.cs) in batches. Keep the full show’s `source_count` even when only one recording qualifies it for Aadam.
- [x] Add `CuratedCollectionId` with prefix `collection` to Relisten.Identifiers and register it in `V4CatalogRegistration`. Use `CatalogControllerBase.Read`, ETags and one `CatalogReadSession` per request. Return 422 for malformed IDs and 404 for unknown collections.

| GET under `/api/v4/collections` | Response for either collection |
| --- | --- |
| `/` and `/{id}` | List or detail with ID, slug, name, description and show and performer counts |
| `/{id}/artists` | Performer and show count, highest count first, then name |
| `/{id}/years` | Year with show and performer counts |
| `/{id}/years/{year}?performer={artistId}&sort=date\|popularity` | One `ShowSummaryResource` per show, ordered by display date or show popularity, breaking ties by show UUID |

- [x] In `relisten-mobile`, add the ID and routes in `relisten/api/catalog/resources.ts` and `relisten/api/client.ts`. Use `useNetworkOnlyResults` in `relisten/realm/models/collection_repo.ts`. Follow the show feed in `relisten/realm/models/shows/show_with_venues_behavior.ts` to resolve performers with `keepRowsWithStoredArtists` and apply the summaries with `applyShowSummaries`. Surface lookup failures for retry.
- [x] Include the collections in **Featured Artists** and **View All**. Select featured artists before mixing in collections so the collections never take an artist’s slot. Match both by name in the **View All** search. Keep artists available if the collection request fails. On the collection page, show the description, links, counts and top five performers. Open the full artist list on its own screen. Let listeners search years and sort by date, show count or artist count. Performer links open ordinary artist pages. Support performer filtering, Date / Popular sorting and pull-to-refresh. Collection lists require a connection. If opened offline, show the offline state and allow retry without reconstructing membership from Realm.
- [x] Key each year row by show ID. Display the performer and use `ShowLink` with the artist and show UUID. Leave source selection to the existing show flow. It skips the picker for one source and respects the listener’s settings for multiple sources. Neither collection passes a source UUID or filters the show’s recordings.
- [x] In `TestV4CuratedCollectionsHttp.cs`, verify two member recordings of one show yield one row and count once. Remove the `aadamjacobs` tag from one source, then the other. The row survives the first removal and disappears after the second, while the ordinary show keeps all its recordings. Cover an unplayable member alongside a playable nonmember. In the mobile repository test, check that a failed artist lookup can be retried without losing shows.
- [x] Run the migration and local scan **before importing new tapes**. Compare the tagged sources against the complete listing, then check the year responses against the ordinary shows. The December 16 local snapshot matched 457 distinct Aadam IDs to 474 playable sources on 451 shows.

- [ ] **Alec’s simulator check.** Compare the examples below from the collection and each artist’s page.

| Local show on December 16 | What to check from Aadam’s page |
| --- | --- |
| Alejandro Escovedo, March 4, 2002 | The only source opens directly. |
| Andrew Bird, September 6, 2003 | One of two recordings qualifies the show. With the picker enabled, both are available. |
| Mekons, September 13, 2002 | Two of three recordings qualify the show. It appears once. With the picker enabled, all three are available. |

## 3. Search both collections together on artist refresh

Artist refresh searches Archive directly. With an existing approval, a targeted import can succeed while the scan is unavailable. A new playable source tagged `aadamjacobs` can qualify its show immediately. The next complete scan fills any missing tags and corrects changed memberships.

- [x] In [ArchiveOrgSearchClient](../../../RelistenApi/Vendor/ArchiveOrg/ArchiveOrgSearchClient.cs), build the intake scope from the two allowed collection constants. Keep ordinary collection lookups unchanged. Apply creator, identifier and optional year constraints to the **whole** parenthesized expression.

```text
(collection:taperssection OR collection:aadamjacobs) AND creator:("Califone")
(collection:taperssection OR collection:aadamjacobs) AND identifier:"ajc04356_aminorforest_1998-01-03"
```

- [x] Use that scope in both discovery and targeted lookup in [ArchiveOrgImporter.Ingestion.cs](../../../RelistenApi/Services/Importers/ArchiveOrgImporter.Ingestion.cs). Keep the existing `taperssection` mapping for intake artists. Issue one combined search per creator batch, retaining escaping, query-length limits, pagination, completeness checks and deduplication. A failed search fails selection before deletion checks. Preserve the exact normalized-label filter after Archive’s loose phrase match.
- [x] In `TestIntakeImport`, use a synthetic upstream where one artist has a tape in each collection, a shared ID and a near-match belonging to someone else. Verify the imported sources carry their actual tags, including both tags on the shared item and no personal favorites. Check year filtering, targeted acceptance and rejection, and zero additions on retry. Exercise the HTTP scope with a fixture that distinguishes combined and individual searches. Keep quoted-creator and cross-provider coverage.
- [x] Compare combined results with the union of separate searches for the local samples only. On December 15, Califone returned 42 candidates (2 + 40) and A Minor Forest returned 2 (0 + 2). Compare ID sets before filtering. Only approved, playable recordings should reach the catalog.

## 4. Resolve exceptions one recording at a time

- [x] Reuse the existing label decisions for both collections. Review all missing Aadam IDs against the complete scan. Review examples are capped at 25 and can omit the only Aadam tape. Include singletons, dismissed labels and prior non-performer answers. Use the billed event as the artist when that is what Aadam recorded. Escalate uncertain credits to Alec with evidence while continuing independent imports.
- [x] When a label would miscredit other tapes, assign just the Archive identifier. For example, assigning one `Various Artists` recording to The Paper Machete must leave unrelated Taper’s Section tapes alone. Support `--assign-archive-item=<id>` with `--artist=<slug>` or `--new-artist=<name>` and `--as=<moderator>`. Keep the reviewed decision and provenance in `norm`, one active answer per ID. Round-trip item decisions through the reviewed CSV with an optional `archive_identifier` column and empty label fields. Accept the existing eight-column file unchanged. Assigning the performer leaves the source’s Archive tags unchanged.
- [x] Use the same exception for a confirmed artist with its own Live Music Archive collection. Preserve its existing mapping. Merge its own listing with assigned recordings found by the combined search, counting each observed ID once. For a targeted lookup outside the artist’s own collection, require a matching item assignment. Batch assigned IDs within the combined search and URL limits.
- [x] Extend `IntakeLabelSync` to resolve item targets even when an artist has no approved label. Reuse the same artist for matching reviewed names. Give a new target the ordinary intake mapping. Never skip its refresh just because its label list is empty.
- [x] For intake items, an explicit assignment wins over a label. Use the same rule for targeted imports. Carry the item’s origin through Temporal retries so intake checks also apply to an artist with its own collection. Recheck the current decision under lock before writing, reject cross-artist ownership conflicts and skip tapes with no usable tracks. An assignment never moves a source that already exists. Report conflicts for review.
- [x] Test an assignment changed after selection, an item-only artist, a native artist receiving an extra tape, and a CSV round trip. Verify a repeat preserves source and track IDs. Keep deletion checks scoped to Archive-linked sources for intake, the five-candidate guard and direct verification. Year and targeted imports never reconcile deletions.

## 5. Account for every Aadam tape and repeat the Taper’s Section checks

Use synthetic fixtures for automated tests. Run `./test-local.sh --filter 'TestCategory=CuratedCollections|TestCategory=ArchiveIntake|FullyQualifiedName~Intake|FullyQualifiedName~ArtistLabel'` and expand to the full suite. Run `dotnet csharpier check .` and mobile’s `yarn lint`, `yarn ts:check` and `yarn test`.

For the local demonstration, follow [worker setup](../../../local-dev/README.md#run-an-ingestion-worker-manually) in the worker and command shells. Verify local database, Redis and Temporal targets. Keep at least 10 GB free.

```sh
# Step 2, before importing
dotnet run --project RelistenIngestionWorker -- --migrate
dotnet run --project RelistenIngestionWorker -- --intake

# After review, sync decisions and refresh the sample
dotnet run --project RelistenIngestionWorker -- --intake
dotnet run --project RelistenIngestionWorker -- --import=a-minor-forest --provider=archive.org
dotnet run --project RelistenIngestionWorker -- --import=califone --provider=archive.org
dotnet run --project RelistenIngestionWorker -- --import=wyrmwood --provider=archive.org
```

- [x] Verify A Minor Forest goes from zero to two recordings on the reference listing. Check Califone’s existing Taper’s Section IDs survive and its shows with Aadam recordings appear on both pages. Confirm both Wyrmwood spellings still resolve to one artist and Ani DiFranco remains browsable. Keep the separate [Phish date work](../../ingestion/phish-archive-normalization-audit.md) and Garcia reclassification out of this run.
- [x] Refresh every artist with missing Aadam tapes, including item-only and native targets. Inspect item failures and skips even on completed workflows. After cancellation, rebuild affected artists with `--rebuild-artist=<slug>` before checking the page. Retry failures. A repeat against unchanged input must add zero sources and introduce no cross-artist duplicates.
- [x] Reconcile distinct Archive IDs separately from the show count. **Listed = matched to a playable source on a show + confirmed unplayable or undated + unresolved.** Count each matched ID once, including historical duplicates. Report those duplicates separately. After a final successful scan, check both directions for missing and stale tags against the same listings. For each missing ID, record either a confirmed playback or date issue, or an unresolved review, fetch failure or ownership conflict. Completion requires zero unresolved IDs and no new duplicates. Retain the existing review cutoff for Taper’s Section-only labels.
- [x] Export reviewed decisions and record the counts, exceptions, repeat results and local browsing instructions in `docs/ingestion/collections-local-proof.md`. Run `yarn start:local` from the mobile worktree against the [local API](../../ingestion/intake-local-proof.md#browse-the-local-result). Stop at local review.
