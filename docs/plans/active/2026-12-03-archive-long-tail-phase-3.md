# Archive long tail, phase 3: intake and label review

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let a moderator approve a Taper's Section performer label once, and have every tape with that label import under the right artist through the existing nightly Archive refresh.

**Architecture:** The daily Archive discovery workflow gains two steps. A scan lists Taper's Section and Aadam Jacobs, groups tapes by normalized performer label, and opens a `norm.review_items` row (subject `artist`) for each label nobody has decided. A moderator answers in the admin, which writes a `norm.artist_label_decisions` row. A sync step then turns each active decision into an artist with an Archive mapping to `taperssection` and a row in `intake_labels`. From there the ordinary Archive refresh imports the artist's tapes. It lists `collection:taperssection` narrowed to the artist's labels instead of a whole collection, and everything after the listing is the existing importer: dedupe, track building, deletion checks, rebuilds and the search reindex. An approved label's tapes appear after the next nightly refresh.

**Tech Stack:** ASP.NET Core, Dapper, PostgreSQL (SimpleMigrations), Temporal .NET SDK, NUnit with FluentAssertions; timber.js, Kysely, zod, Vitest and Playwright in `../relisten-admin`.

**Spec:** [docs/design/2026-12-03-archive-long-tail-overview.md](../../design/2026-12-03-archive-long-tail-overview.md), sections "How a recording gets its artist" and "The admin". Part A: [2026-12-03-archive-long-tail.md](2026-12-03-archive-long-tail.md). Alec's decisions of December 3–4, 2026, recorded under "Decisions" below, override the design where they differ.

## Scope

Phase 3 builds label review, the first model label pass, and the import of approved Taper's Section labels. Everything approved imports; there's no publish limit. Search ranking by level and the nightly job changes stay in phase 4 but don't gate importing. Aadam Jacobs labels are scanned and reviewed, and their decisions cover Aadam tapes, but Aadam tapes import in phase 5 with their collection membership. Moving and merging recordings between artists is a later phase; until then a wrong tape is fixed by hand.

## Global Constraints

- The scan never requests or stores Archive's `uploader` field or any other email-bearing field. The admin never shows one.
- Archive collections: Taper's Section is `taperssection`; Aadam Jacobs is `aadamjacobs`. The scan accepts no other collection.
- Labels are grouped after normalizing case, punctuation and a leading "The".
- A label decision can't name an artist whose Archive mapping is its own collection (any `upstream_source_id = 1` mapping other than `taperssection`). The existing unique index on `artists_upstream_sources (upstream_source_id, artist_id)` keeps an artist from holding both kinds.
- An intake refresh skips an identifier that is already a source under any other artist.
- RelistenApi is the only writer of artists, sources and shows. The admin writes only `norm` rows and `artists.listed`.
- Workflow code stays deterministic. Network calls and database writes belong in activities. The changed discovery workflow uses `Workflow.Patched`.
- Tests use synthetic Archive responses through `FixtureRedirectHandler`. Do not call archive.org or a model provider, and do not start production schedules.
- API tests run through `./test-local.sh --filter <name>`. Admin: `pnpm test`, `pnpm test:e2e`, `pnpm check`, `pnpm lint`.
- Format with `dotnet csharpier format .` and pass `dotnet csharpier check .` before every commit. Admin: `pnpm format:check`.
- Follow `AGENTS.md`'s readability rules in both repos.

## Decisions

1. **D1 · Label decisions only, with no scope.** A decision covers every tape with its normalized label, in every collection, forever. There are no per-tape decisions and no date ranges. Alec judged same-name acts not worth separating. A partial unique index allows one active decision per label.
2. **D2 · An approval becomes a mapping.** The sync step owns `intake_labels(normalized_label primary key, artist_id, decision_uuid, creators text[])`. For each active `artist` or `new_artist` decision it makes sure the artist exists, has the Archive mapping `taperssection`, and has the label's row. A `new_artist` decision creates an `AutoCreated` artist with `listed = false`, `ArchiveOrgArtistDefaults` features and a slug from the discovery slug allocation. The `intake_labels` row records which artist the decision produced, so a rerun reuses it. Spelling variants are separate labels, such as `allman brothers band` and `allman brother band`. `new_artist` decisions whose names normalize the same share one artist: the sync reuses an artist another label's `new_artist` decision already produced under that normalized name. So two labels answered "The Allman Brothers Band" give one artist with two labels. A label whose decision ended or changed loses or repoints its row. The artist keeps the tapes it already has: they still exist on Archive, so the refresh's deletion check (`ArchiveOrgImporter.cs:275-320`, Deleted or Dark only) never removes them.
3. **D3 · The importer narrows the listing by label.** When an artist's Archive mapping is `taperssection`, the refresh queries `collection:taperssection AND creator:("<variant>" OR …)` over the raw creator strings in its `intake_labels.creators`, then keeps only results whose normalized label is one of the artist's labels. Phrase matching is loose, so the exact filter decides. An artist with no labels lists nothing and skips the deletion check. For a `taperssection` mapping, deletion candidates are only the artist's Archive-linked sources, so an artist with another provider (Phish's 1,893 phish.in sources) doesn't trip the limit of 5 every night; the limit itself is unchanged. A targeted import of one identifier for a `taperssection` artist passes the same checks as the refresh: the tape's label must be one of the artist's labels, and the identifier must not be a source under another artist.
4. **D4 · The scan only fills the review queue.** It runs at the end of the daily discovery workflow, followed by the sync. Each listed tape is classified in order:
   1. Its identifier is already a source under any artist: skip.
   2. Its label exactly matches the name of an artist with its own Archive collection: skip. That artist's own collection is its source of tapes.
   3. Its label has an active decision: skip, and add the tape's raw creator string to that label's `intake_labels.creators` if it isn't there.
   4. Otherwise it waits under its label.
5. **D5 · One review item per label, ever.** `key` is the normalized label, unique among `artist` items. `refs` is `{"label", "creators": [...], "items": [{collection, identifier, date, title, venue, coverage}]}`, up to 25 items, earliest first; `shows` is the number waiting. A dismissed label stays dismissed. A label with no waiting tapes is resolved `superseded` by the scan, and the scan reopens its own superseded item if tapes wait again.
6. **D6 · Machine writes never undo a person's answer.** The scan and the label pass change an item only while it is open and machine-owned, apart from reopening the scan's own superseded items. A moderator-reopened item is moderator-owned, so `guard_people` would refuse; both skip and count it. The label pass writes a proposal only if the item's `uuid` and `updated_at` still match what it read, checked under `SELECT … FOR UPDATE`.
7. **D7 · Promote means "list at 5 shows".** Any `artist` or `new_artist` decision can carry `promote = true`. A promoted artist is listed when a rebuild takes it to 5 shows instead of 20. When a moderator promotes an existing artist that already has 5 shows, the admin lists it in the same run.
8. **D8 · Models propose; people accept.** The first label pass writes exact-name matches as `algorithm` proposals with confidence 1, and the rest as `llm` proposals. The 1,309 Taper's Section and Aadam Jacobs labels Alec approved on the promotion sheet (`docs/design/2026-12-03-artist-promotion-sheet.md`) get `promote = true` on their proposals, and its "Not a performer" rows propose `not_a_performer`. Nothing becomes a decision without a moderator's answer or bulk accept.
9. **D9 · Labels are reviewed locally first and carried to production as proposals.** The first review happens against a local database loaded from real Archive listings (Task 9). The resulting decisions are exported to a checked-in file. In production the label pass reads that file and writes each row as an `algorithm` proposal with confidence 1, and Alec bulk accepts them, so production decisions still come from a moderator.

## Accepted risks

- **A tape in two collections can import twice.** The intake refresh skips identifiers already under another artist, but a native collection refresh doesn't check intake artists, and two refreshes running at once can both import. That takes an item in both `taperssection` and an artist's own collection. The fix is deleting the duplicate by hand.
- **A label that moves to a new artist leaves its old tapes behind.** The old artist keeps them, and its refresh logs them as deletion candidates that the limit of 5 refuses. New tapes go to the new artist.
- **Wrong tapes under a correct label stay** until the move phase.
- **A misspelled label for an artist with its own Archive collection can't be imported.** It can only be dismissed, because that artist can't take a label mapping. Its tapes are usually in the artist's collection too.

## Review Focus

1. **Odd `creator` values:** an array of creators, a missing creator, diacritics, `&` against "and". Each lands in one stable label, and the importer's query still finds the tape. Tasks 2 and 4 pin this.
2. **A label's tapes beyond the first page** of the narrowed query, and a query with many creator variants. Task 4 pins this.
3. **A label whose decision ends after import:** its tapes stay, and nothing new imports. Task 4 pins this.
4. **A model reply that arrives after a moderator answered.** The answer stands. Task 6 pins this.
5. **Spelling variants of an act that has no artist yet,** such as "The Allman Brother Band" and "Allman Brothers Band". They end up as one artist. Tasks 4 and 6 pin this.
6. **A dismissed label whose tape count grows.** It stays dismissed. Task 3 pins this.

---

## Part 1 · Server (RelistenApi)

### Task 1: Decisions, intake labels and the artist review subject

**Files:**
- Create: `RelistenApi/Migrations/32_ArchiveIntake.cs`, `Relisten.Normalization/Sql/032_artist_labels.sql`, `RelistenApi/Migrations/Sql/032_archive_intake.sql`
- Test: `RelistenApiTests/Normalization/TestArtistLabelSchema.cs`

**Interfaces:**
- Produces, in `norm`:
  - `artist_label_decisions`: `uuid` primary key, `review_item_uuid` referencing `review_items`, `normalized_label text NOT NULL`, `label text NOT NULL`, `action text CHECK (action IN ('artist','new_artist','not_a_performer'))`, `artist_uuid uuid` (required exactly when the action is `artist`), `new_artist_name text` (required exactly for `new_artist`), `promote boolean NOT NULL DEFAULT false` (not with `not_a_performer`), `created_at`, `ended_at`, and `author_type, author_ref, confidence, run_uuid` with the same composite foreign key to `norm.runs` as the other `norm` tables. Partial unique index on `normalized_label WHERE ended_at IS NULL`. `_guard` and `_log` triggers like the other `norm` tables.
  - `review_items`: the subject check widened to `song`, `venue`, `artist`; a check that an `artist` item's `key` is not null; unique index `review_items_artist_key (key) WHERE subject = 'artist'`.
- Produces, in `public`: `intake_labels` (D2), with `artist_id` referencing `artists ON DELETE CASCADE`.

- [ ] **Step 1: Write the failing tests.**
  - `OneActiveDecisionPerLabel`: a second active decision for `tyler childers` fails with a unique violation; after the first gets `ended_at`, the second succeeds.
  - `OneArtistReviewItemPerKey`: a second `artist` item with the same key fails, open or resolved.
  - `MachineCannotChangeAModeratorDecision`: under an `importer` run, updating a moderator's decision raises the guard error.
- [ ] **Step 2: Run** `./test-local.sh --filter TestArtistLabelSchema` and expect FAIL.
- [ ] **Step 3: Implement** migration 32 (`[Migration(32, "Archive intake")]`). It runs the `norm` file through `NormalizationSql.Read`, then the public file.
- [ ] **Step 4: Run** and expect PASS. Run `TestSwaggerGeneration` and the normalization fixtures.
- [ ] **Step 5: Commit** `Add artist label decisions and intake labels`.

### Task 2: Label normalization

**Files:**
- Create: `RelistenApi/Services/Ingestion/Intake/ArtistLabel.cs`
- Test: `RelistenApiTests/Ingestion/Intake/TestArtistLabel.cs`

**Interfaces:**
- Produces: `static string ArtistLabel.Normalize(IReadOnlyList<string> creators)`; `static string ArtistLabel.Display(IReadOnlyList<string> creators)`; `static string ArtistLabel.RawCreator(IReadOnlyList<string> creators)`, the creators joined with `; ` as Archive returned them, which `intake_labels.creators` stores.

- [ ] **Step 1: Write the failing tests.**
  - `NormalizeGroupsCaseAndPunctuationAndLeadingThe`: `["The Grateful Dead"]`, `["grateful dead."]` and `["Grateful  Dead"]` all give `grateful dead`. `["Tyler Childers & The Food Stamps"]` gives `tyler childers and the food stamps`. `["Björk"]` gives `bjork`.
  - `MultipleCreatorsFormOneLabel`: `["Jerry Garcia", "David Grisman"]` gives `jerry garcia; david grisman`; the reverse order gives the same.
  - `MissingCreatorHasItsOwnLabel`: `[]` gives `(no performer)`.
- [ ] **Step 2: Run** and expect FAIL.
- [ ] **Step 3: Implement.** Unicode NFKD with combining marks removed, invariant lowercase, `&` becomes ` and `, characters other than letters, digits and spaces removed, whitespace collapsed, a leading `the ` removed. Creators are normalized one by one, then sorted ordinally and joined with `; `.
- [ ] **Step 4: Run** and expect PASS.
- [ ] **Step 5: Commit** `Normalize Archive performer labels`.

### Task 3: The scan

**Files:**
- Create: `RelistenApi/Vendor/ArchiveOrg/ArchiveItemScrapeClient.cs`, `RelistenApi/Services/Ingestion/Intake/IntakeScan.cs`, `RelistenApi/Services/Ingestion/Intake/IntakeActivities.cs`
- Modify: the HTTP client registration next to `CollectionIndexClient`; `Relisten.Normalization/NormStore.cs` (`ReviewSubjects`, `ReviewQuestions`, the conflict target in `WriteReviewItemsAsync` at `:690-720`); `ArchiveArtistDiscoveryWorkflow.cs` (run the scan after the last page, under `Workflow.Patched("intake-scan")`); worker activity registration; `docs/ingestion/operations.md`, `docs/ingestion/README.md`
- Test: `RelistenApiTests/Ingestion/TestIngestionHttp.cs`, `RelistenApiTests/Ingestion/Intake/TestIntakeScan.cs`, `TestIngestionWorkflows.cs`

**Interfaces:**
- Consumes: Tasks 1, 2.
- Produces:
  - `const string ArchiveItemScrapeClient.Fields = "identifier,creator,date,title,venue,coverage"`; `Task<ArchiveItemPage> ListAsync(string collection, string? cursor, CancellationToken)`; `record ArchiveItemPage(IReadOnlyList<IntakeItem> Items, string? Cursor, int Total)`; `record IntakeItem(string Collection, string Identifier, IReadOnlyList<string> Creators, DateOnly? Date, string? Title, string? Venue, string? Coverage)`. It requests `/services/search/v1/scrape?q=collection:<collection>&fields=<Fields>&count=10000`. `creator` may arrive as a string or an array.
  - `record IntakeScanResult(int Listed, int Waiting, int Labels, int SkippedModeratorOwned)`; activity `Intake.Scan() -> IntakeScanResult` on the `ingest-archive` queue. It lists both collections, classifies each tape (D4), and writes review items (D5, D6) under one `algorithm` run. The listing stays inside the activity, which heartbeats during each page fetch and database write.

- [ ] **Step 1: Write the failing tests** with a synthetic two-page listing.
  - `ItemScrapeFollowsTheCursorAndRequestsNoUploader`: both pages return, and every request's `fields` equals `Fields`.
  - `ItemScrapeRejectsAShortListing`: a final page whose running count is below `total` throws, as `FetchCollectionPage` does (`IngestionBatchActivities.cs:36-86`).
  - `UndecidedLabelsBecomeOneReviewItemEach`: five tapes over two labels give two open items with `shows` 3 and 2; `refs.items` holds no `uploader` key.
  - `DecidedLabelOpensNothingAndRecordsItsCreator`: a tape under a decided label opens no item and adds its raw creator to `intake_labels.creators`.
  - `LabelDecisionCoversTheOtherCollection`: a decision made while reviewing Taper's Section covers an `aadamjacobs` tape with the same label.
  - `ArchiveArtistLabelIsSkipped` and `ImportedTapeIsSkipped`.
  - `DismissedLabelStaysDismissed`: dismiss a `shows = 2` item; a scan with five tapes under it leaves it dismissed.
  - `ModeratorReopenedItemIsLeftAlone`: its evidence is unchanged and `SkippedModeratorOwned` is 1.
  - `DiscoveryRunsTheScanAfterTheLastPage`, in `TestIngestionWorkflows`.
- [ ] **Step 2: Run** and expect FAIL.
- [ ] **Step 3: Implement.** Parse dates with the same repair as `FixDisplayDate`; an unrepairable date becomes `null`. The source lookup across artists uses `idx_sources_flac_upstream` (leading `upstream_identifier`). Extend the review upsert to target `review_items_artist_key` for the artist subject, repeating the index's predicate in `ON CONFLICT`.
- [ ] **Step 4: Run** and expect PASS.
- [ ] **Step 5: Commit** `Scan Archive collections into artist review items`.

### Task 4: Sync decisions and import by label

**Files:**
- Create: `RelistenApi/Services/Ingestion/Intake/IntakeLabelSync.cs`
- Modify: `ArchiveArtistDiscoveryWorkflow.cs` (run the sync after the scan, under the same patch); `RelistenApi/Vendor/ArchiveOrg/ArchiveOrgSearchClient.cs` (`FetchByCreatorsAsync`); `ArchiveOrgImporter.Ingestion.cs:76-216` (label listing, the cross-artist skip, Archive-only deletion candidates and the targeted-import checks for `taperssection` mappings); `ArchiveOrgArtistIndexer.cs:237-269` (reuse slug allocation); `docs/ingestion/operations.md`
- Test: `RelistenApiTests/Ingestion/Intake/TestIntakeLabelSync.cs`, `TestIntakeImport.cs`

**Interfaces:**
- Consumes: Tasks 1–3.
- Produces:
  - `record IntakeSyncResult(int ArtistsCreated, int LabelsAdded, int LabelsRemoved)`; activity `Intake.SyncLabels() -> IntakeSyncResult` on `ingest-db`. It reconciles `intake_labels` with active `artist` and `new_artist` decisions (D2), seeding `creators` from the decision's review item `refs.creators`. Operator command `--intake` runs the scan and then the sync without the rest of discovery.
  - `Task<IList<SearchDoc>> ArchiveOrgSearchClient.FetchByCreatorsAsync(string collection, IReadOnlyList<string> creators)`. It quotes each creator as `FetchItemAsync` does and checks completeness as `FetchAllAsync` does. Batch the creators so each query stays under 2,000 characters.

- [ ] **Step 1: Write the failing tests.**
  - `NewArtistDecisionCreatesOneArtistAcrossReruns`: two syncs give one unlisted `AutoCreated` artist with the `taperssection` mapping and one `intake_labels` row.
  - `NewArtistDecisionsWithOneNameShareAnArtist`: `new_artist` decisions for `allman brothers band` and `allman brother band`, named "The Allman Brothers Band" and "Allman Brothers Band", give one artist holding both labels.
  - `AliasDecisionMapsTheExistingArtist`: an `artist` decision for a search-only artist with no mapping gives it the mapping and the label.
  - `EndedDecisionRemovesTheLabelButKeepsTheTapes`: import two tapes, end the decision, sync and refresh; both sources remain and nothing new imports.
  - `RefreshImportsOnlyTheArtistsLabels`: the synthetic query returns tapes for `Tyler Childers` and for `Tyler Childers & The Food Stamps`; an artist holding only the first label gets only its tapes.
  - `RefreshSkipsATapeUnderAnotherArtist`.
  - `DeletionCheckIgnoresOtherProvidersSources`: an artist with six phish.in sources and a `taperssection` mapping deletes a withdrawn Archive tape; the phish.in sources are never candidates.
  - `TapeWithNoPlayableTracksIsSkipped`: a Taper's Section tape whose MP3 files all lack a name or duration writes no source. The guard is scoped to `taperssection`; a refresh that filters every file already leaves existing tracks alone (`SourceTrackService.cs:76-79`).
  - `TargetedImportRequiresTheArtistsLabel`: a targeted import of a Taper's Section tape whose label isn't the artist's is refused, and so is one already under another artist.
  - `RefreshFollowsEveryCreatorVariant`: two raw spellings of one label both import.
  - `NativeRefreshIsUnchanged`: the existing `TestIngestionPersistence` cases stay green.
- [ ] **Step 2: Run** and expect FAIL.
- [ ] **Step 3: Implement.** Keep the native collection path identical; branch only on a `taperssection` mapping.
- [ ] **Step 4: Run** this fixture, then `TestIngestionPersistence` and `TestIngestionWorkflows`.
- [ ] **Step 5: Commit** `Import approved Taper's Section labels`.

### Task 5: Promotion at 5 shows

**Files:**
- Modify: `RelistenApi/Services/Data/ArtistListing.cs`, its caller in `CatalogRebuildService.cs`
- Test: `RelistenApiTests/Services/TestArtistListing.cs`

**Interfaces:**
- Consumes: `intake_labels`, `norm.artist_label_decisions.promote`.
- Produces: `const int ArtistListing.ShowsToListPromoted = 5`. The threshold is 5 when an active `promote` decision names the artist (its `artist_uuid`, or the artist its `intake_labels` row records), otherwise 20. "Only a new crossing lists it again" still holds.

- [ ] **Step 1: Write the failing tests.** `PromotedNewArtistIsListedAtFiveShows`: a promoted artist going from 4 to 5 shows is listed; an unpromoted one isn't; a promoted one a moderator unlisted at 6 stays unlisted at 7. `PromotedExistingArtistIsListedAtFiveShows`.
- [ ] **Step 2: Run** and expect FAIL. **Step 3: Implement.** **Step 4: Run** and expect PASS.
- [ ] **Step 5: Commit** `List promoted intake artists at five shows`.

### Task 6: The first label pass

**Files:**
- Create: `Relisten.Normalization/Artists/ArtistLabelProposals.cs`, `Relisten.Normalization/Artists/ArtistLabelLlm.cs`, `Relisten.Normalization/Temporal/ArtistLabelWorkflow.cs`
- Modify: worker registration, `RelistenIngestionWorker/IngestionOperatorCommands.cs:65-115`, `docs/ingestion/operations.md:93-105`
- Test: `RelistenApiTests/Normalization/TestArtistLabelProposals.cs`

**Interfaces:**
- Consumes: open `artist` review items; `OpenAiCatalogueModel` (`Songs/CatalogueModel.cs:33`); `ModelCalls.WriteAsync`; the run pattern in `CatalogueLlm.cs:34-44, 186-245`.
- Produces: command `--norm-artist-labels` with `--max-chunks` and `--reask`. `PromptVersion = "artist-labels@1"`. Proposal JSON uses the answer shapes the admin writes: `{"action":"artist","artist":"<uuid>"}`, `{"action":"new_artist","name":"<clean name>"}` or `{"action":"not_a_performer"}`, plus `"promote"` and `"reason"`.
- Exact pass (`algorithm`, confidence 1): a label equal to the normalized name of exactly one artist without its own Archive collection proposes that artist.
- Promotion sheet: parsed from the checked-in markdown (D8).
- Reviewed labels: `--norm-artist-labels --from-decisions=<path>` reads Task 9's export and writes each row whose label has an open item as an `algorithm` proposal with confidence 1 and reason `reviewed locally by <author_ref>: <reason>`. An `artist` row resolves its artist by slug; a row whose slug doesn't resolve is skipped and reported.
- Model pass (`llm`): for the rest, in chunks of 50, each label goes with its `refs.items` and up to 8 candidates by `similarity(lower(name), label)` (`pg_trgm`), excluding artists with their own Archive collection. Candidates also include the names of other labels' `new_artist` proposals and decisions. The prompt asks for the act's canonical name, with typos and singular/plural slips corrected, so variants of one act propose the same name. A reply naming an artist outside the label's candidates is discarded and recorded in the call's outcome.

- [ ] **Step 1: Write the failing tests** with a fake implementation of the model interface `OpenAiCatalogueModel` implements, as the song matcher's tests do. `ExactNameProposesThatArtistWithFullConfidence`. `ModelProposalOutsideTheCandidatesIsDiscarded`. `ProposalsNeverWriteDecisions`. `ArchiveArtistIsNeverACandidate`. `SheetPromotionsCarryPromote`. `ReviewedLabelsBecomeFullConfidenceProposals`, including a skipped row with an unknown slug. `VariantLabelProposesThePendingNewArtist`: with "The Allman Brothers Band" proposed as `new_artist` for `allman brothers band`, the fake model's reply for `allman brother band` may name it, and the proposal keeps that name. `LateModelReplyLeavesTheAnswerAlone`: a moderator answers while the model call is in flight; the item keeps the moderator's answer.
- [ ] **Step 2: Run** and expect FAIL. **Step 3: Implement.** **Step 4: Run** and expect PASS.
- [ ] **Step 5: Commit** `Propose artists for intake labels`.

## Part 2 · Admin (`../relisten-admin`)

### Task 7: Artist questions in the review queue

**Files:**
- Modify: `src/lib/norm/questions.ts:4-27`, `src/app/(admin)/review/search-params.ts:6`, `review/page.tsx:25-51`, `review/queries.ts`, `review/[itemUuid]/page.tsx:34`, `review/[itemUuid]/actions.ts:20-33`, `src/lib/norm/run.ts:96-124`, `src/lib/norm/review.ts:91-227`, `sql/relisten_admin_roles.sql`, `src/app/(admin)/layout.tsx:22-28`
- Create: `review/[itemUuid]/artist-question.tsx`, `src/lib/norm/artist-labels.ts`
- Test: `tests/unit/norm-writes.test.ts`, `tests/e2e/review.spec.ts`

**Interfaces:**
- Consumes: Task 1's tables, after `pnpm db:types`.
- Produces:
  - `SUBJECTS = ['venue','song','artist']`. `ACTIONS.artist.label = ['artist','new_artist','not_a_performer','dismiss']`.
  - `applyArtistAnswer(run, item, answer: { action, artist?, name?, promote? })` in `artist-labels.ts`. It writes the answer and, except for `dismiss`, inserts a decision. Promoting an existing artist with 5 or more shows also sets `artists.listed` in the same run (D7). Choosing an artist with its own Archive collection is refused with a `NormRefusal` naming the rule.
  - Reopening an artist item sets `ended_at` on its decision.
  - Grants: `INSERT, UPDATE ON norm.artist_label_decisions`; `SELECT` on the new tables through the existing all-tables grant, rerun after migration 32.
- The page shows the label and its raw creators, the waiting count, `refs.items` (identifier, date, venue, title, coverage), the proposal with its confidence and reason, and candidate artists with show counts, marking any with their own Archive collection. A "same as another label" picker searches other labels by trigram similarity: decided ones, and undecided ones with a `new_artist` proposal. Picking one copies its target into this label's answer: the same `artist_uuid`, or the same `new_artist_name`, which the sync turns into the same artist (D2). The copy doesn't follow later changes to the other label's decision.

- [ ] **Step 1: Write the failing tests.** Unit: `answerArtistWritesOneDecisionInTheRun`, `promotingAnArtistWithFiveShowsListsItNow`, `answerToArchiveArtistIsRefused`, `reopenEndsTheDecision`, `sameAsLabelCopiesItsTarget` (for an `artist` and a `new_artist` target), `dismissWritesNoDecision`. E2E: a moderator answers a seeded item with `new_artist` "Tyler Childers & the Food Stamps" and promote, sees "Saved in run …", and the item leaves the open queue.
- [ ] **Step 2: Run** `pnpm db:test && pnpm test` and `pnpm test:e2e` and expect FAIL.
- [ ] **Step 3: Implement.** Add Review's artist tab; leave the default subject `venue`.
- [ ] **Step 4: Run** the tests, `pnpm check`, `pnpm lint` and `pnpm format:check`.
- [ ] **Step 5: Commit** `Review artist labels in the admin`.

### Task 8: Bulk accept

**Files:**
- Create: `src/app/(admin)/review/accept/page.tsx`, `queries.ts`, `search-params.ts`, `actions.ts`
- Modify: `src/lib/norm/artist-labels.ts`
- Test: `tests/unit/norm-writes.test.ts`, `tests/e2e/review.spec.ts`

**Interfaces:**
- Consumes: Task 7's `applyArtistAnswer`.
- Produces: a filter over open `artist` items with a proposal: minimum confidence, proposal action, and author type. The confirm step (`needsConfirm`) lists every item with its proposal and `updated_at`. `acceptProposals(run, items: { uuid, updatedAt }[])` answers each with its own proposal in one run. It locks the items with `SELECT … FOR UPDATE` and aborts the whole run, naming the rows, if any item's `updated_at` changed, any item was resolved, or any proposal targets an artist with its own Archive collection.

- [ ] **Step 1: Write the failing tests.** `bulkAcceptWritesEveryProposalInOneRun`. `bulkAcceptAbortsWhenAProposalChanged`: change one item's proposal between confirm and submit; nothing is written and the error names it. `bulkAcceptAbortsOnArchiveArtist`.
- [ ] **Step 2: Run** and expect FAIL. **Step 3: Implement.** **Step 4: Run** the tests and checks.
- [ ] **Step 5: Commit** `Accept artist proposals in bulk`.

## Part 3 · Local proof

### Task 9: Import real labels locally and export the review

This task runs against real archive.org listings and metadata and a real model, into the local database. It's an exception to the AGENTS.md rule against importing real provider catalogs locally, made for this proof only. Tests still use synthetic responses.

**Files:**
- Create: `RelistenApi/Services/Ingestion/Intake/ArtistLabelExport.cs`, `docs/ingestion/artist-label-decisions.csv`, `docs/ingestion/intake-local-proof.md`
- Modify: `RelistenIngestionWorker/IngestionOperatorCommands.cs`
- Test: `RelistenApiTests/Ingestion/Intake/TestArtistLabelExport.cs`

**Interfaces:**
- Produces: command `--export-artist-labels=<path>`, writing every active decision as CSV with columns `normalized_label, label, action, artist_slug, new_artist_name, promote, author_ref, reason`. It never writes Archive item fields. Task 6's `--from-decisions` reads this format.

- [ ] **Step 1: Write the failing test.** `ExportRoundTripsThroughFromDecisions`: export three decisions (an alias, a new artist, `not_a_performer`) and read them back with Task 6's reader; the rows match.
- [ ] **Step 2: Run** and expect FAIL. **Step 3: Implement.** **Step 4: Run** and expect PASS. **Step 5: Commit** `Export artist label decisions`.
- [ ] **Step 6: Load.** Check free disk space and record it. Migrate the local database, then run the worker's `--intake` against real archive.org. Record listed tapes, labels and waiting counts per collection.
- [ ] **Step 7: Propose.** Run `--norm-artist-labels` with the real model, `--max-chunks 2` first, then the rest. Record the model cost.
- [ ] **Step 8: Review as moderator.** Run the admin locally with `DEV_ADMIN_LOGIN=codex`. Bulk accept the exact-name and promotion-sheet proposals after spot-checking 20 of them. Judge every model proposal yourself; use "same as another label" for variants. Leave a label open when you can't decide from its tapes and the candidates, and list it for Alec.
- [ ] **Step 9: Import a sample.** Run `--intake`, then refresh about 100 artists by command, covering an alias to an existing artist, a new artist, two variant labels sharing one new artist, a promoted artist reaching 5 shows, and an Aadam-only label (which must import nothing). Check, with SQL kept in the proof notes:
  - every refreshed artist's source count equals its labels' tape count in the listing, minus tapes skipped as already imported;
  - no Archive identifier is a source under two artists;
  - every new source has tracks;
  - the v4 API returns the new artists, and the promoted one is listed.
- [ ] **Step 10: Import the rest.** If free space is still above 10 GB, refresh every artist with labels. Record the time taken, the database growth and any failed imports with their errors.
- [ ] **Step 11: Prove reruns.** A second `--intake` and refresh import nothing new. Ending one decision and refreshing keeps its tapes.
- [ ] **Step 12: Export and report.** Run `--export-artist-labels=docs/ingestion/artist-label-decisions.csv`. Write `intake-local-proof.md`: the counts, cost and time from each step, the decisions by action, the labels left for Alec, the judgment calls worth a second look, and how to browse the result (`yarn start:local` in relisten-mobile, the local admin).
- [ ] **Step 13: Commit** `Record the local intake proof and reviewed labels`.

## Release order

One creator can stand for several bands. A refresh under the Jerry Garcia label can import a Jerry Garcia Band tape under Jerry's name. A later assignment records the intended credit but leaves the recording where it is. Moving it changes public IDs.

1. **Pause imports and migrate to 34.** Pause `relisten-ingest-discover`, `relisten-ingest-full` and `relisten-ingest-thin`. Drain active imports. Prepare a rollback build that recognizes migration 34 because the old API checks the schema at startup. Run the new ingestion worker with `--migrate` once. Deploy the API, Hangfire worker and ingestion worker from the same revision.
2. **Enable admin review.** Run the updated `sql/relisten_admin_roles.sql` from relisten-admin on the primary, then deploy admin. Run `--intake` to reconcile existing source memberships and fill the review queue.
3. **Review a small batch.** Treat the checked-in CSVs as local evidence. Compare them with current artist mappings and Archive IDs. Exclude labels that now have their own Archive collection. Include Phish in this release after the pilot. Mount a file with about ten reviewed labels that need no individual exceptions. Run `--norm-artist-labels --from-decisions=<pilot.csv>`. Confirm every proposal in the admin batch before accepting. The preview shows only the first 25. Other proposal methods can match the same filters, so leave the ordinary proposal pass until after the reviewed batches.
4. **Assign recording credits before refresh.** Run `--intake` after each approval batch to sync labels. Verify existing artist slugs and check for IDs already in the catalog. Hold Aadam IDs already present for separate review. If any Garcia ID is already present, verify its owner before proceeding. Use [the worker commands](../../ingestion/operations.md#operator-commands) with `--assign-archive-items=<credits.csv> --as=<reviewer>` for reviewed exceptions. This writes decisions immediately. Before the first Jerry refresh, verify all 1,520 individual Garcia credits, including any already imported. Resolve ownership conflicts separately. The two label rows in the Garcia file also appear in the label export. Propose them only once.
5. **Check the repeat import.** Refresh only the pilot artists by slug. Verify the workflow results, credits, playable tracks and absence of unexpected deletions. On an unchanged listing a second refresh should add no sources. For Phish, complete the checks below before any artist refresh.
6. **Check Phish before resuming schedules.** After approving the Phish label, run `--intake` and verify that `features.multiple_sources` is true and the phish.in and Phish.net mappings remain. Apply approved performer exceptions before refreshing. For [dates the importer cannot corroborate](../../ingestion/phish-archive-normalization-audit.md#show-dates-and-venues), either accept the upstream dates and possible split shows or wait for upstream corrections. Record the existing phish.in source IDs. Run `--import=phish --provider=archive.org`, then verify that every original ID remains and that the July 9, 1997 show offers both providers with automatic selection off. Repeat the pilot checks for every enabled batch. Resolve unexpected ownership or deletion reports before resuming schedules.

If a batch fails, leave schedules paused. Check which decisions and recordings committed, correct the input and rerun the affected batch. Rolling back the applications leaves imported recordings and decisions in place. Review any move separately against saved references.
