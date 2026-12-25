# Show Finder v4 contract and query plan

**Use the median across recordings to decide whether a show matches. Recommend one recording for the entire show or none.** A show can pass every median without any one tape satisfying the request. Keep that show in the results and explain why there are no files to add.

This contract serves mobile and MCP `search_shows`. The [request](../../api/examples/show-finder/request.json) and [response](../../api/examples/show-finder/response.json) combine captured Phish data with proposed Finder fields. See `relisten-mobile/docs/plans/active/2026-12-24-show-finder.md` for the inline mobile selection flow.

## What counts as a long performance

For “20-minute Tweezers in 1997,” take the longest reliably timed standalone Tweezer on each eligible tape of each show. Include a show if the median of those lengths is at least 1,200 seconds. **Total** answers a different question, how much time the band spent on the song across all its appearances.

On local Phish data, 892 show/song pairs had at least one standalone file lasting 20 minutes or more. Only 700 met the median threshold. Of the 192 pairs accepted only by the per-file rule, 78 (41%) had medians below 15 minutes.

**1994-04-13, Stash.** Eight of nine tapes put Stash at 681–682 seconds. The ninth file lasts 2,337 seconds (38:57) and its filename names a different show date, 1995-11-14. That apparently mislabeled file alone qualifies the show under the per-file rule. The median is 682 seconds (11:22), so Finder excludes it from a 20-minute search.

**With two tapes, one bad file can decide the result in either direction.** The median is their average. A truncated file can exclude a real 20-minute performance, and an overlong file can admit a shorter one. Ten of those 192 pairs had only two tapes. The counts measure disagreement between the rules, not how often either rule was right.

Use `norm.song_recording_stats` as the catalog source for performance filters. Keep the existing song-detail fields in `CatalogSongMatchReader` compatible so callers can still inspect file lengths.

| Field | One sample per tape | What the value tells the caller |
| --- | --- | --- |
| `timings.single_song` | Longest positive, fully resolved file containing only the requested canonical song | File length. It agrees with unscoped `longest_seconds` when both use the same tapes and all appearances have reliable standalone timing. |
| `timings.multi_song` | Longest positive file also containing another identified song | Entire file length. It cannot establish the requested song’s duration. |
| `longest_seconds` | Longest standalone appearance after the rule’s set, position and segue filters | Length of one performance. A tape with an untimed in-scope return has no sample, even if it contributed a single-song file above. |
| `total_seconds` | Sum of all reliably timed appearances in that scope, provided every one is timed | Cumulative time. Adding medians across tapes would combine different performances. |

Each field reports the distribution of its own samples. Reuse the file classification and canonical song mapping in the refresh. Retain the two legacy distributions for song detail only. Neither is a substitute for a missing performance measurement.

## Request fields

`POST /api/v4/artists/{artistId}/shows/search` takes JSON and has no side effects. Send the same request with the returned cursor to advance. No client-specific response mode. Use v4 typed IDs. Omit unset fields. Empty filters browse the artist by descending date. Require `features.norm_catalogue` for Finder reads and builds. Like `CatalogPerformances`, return an empty page for an unapproved artist even if stale rows exist. Ordinary artist browsing remains available.

| JSON field | Meaning |
| --- | --- |
| `years` | Inclusive integer range with optional `min` and `max`. |
| `date_from`, `date_to`, `month` | Local show calendar dates as YYYY-MM-DD and month 1–12. Intersect with the year range. |
| `q`, `city`, `region`, `country` | Require every case-insensitive whitespace token of q in date, venue, alias or location. Structured fields match normalized venue values. |
| `venue_id`, `tour_id` | Use performance search's accepted venue IDs and the artist's tour ID. |
| `soundboard_only` | Boolean, default false. Restrict eligible recordings before matching. |
| `songs` | Array of required rules. AND all of them. A song may appear twice with different rule keys, such as once per set. |
| `exclude_song_ids` | Exclude a show with any matching canonical song anywhere in the concert, regardless of selected recording. Missing evidence cannot establish what was actually played. |
| `long_jams` | Object with positive integers `min_songs` and `min_seconds`. Count distinct songs whose median longest standalone occurrence meets the threshold. Apply in addition to named rules. |
| `sort` | Object with `by`, optional `direction` (asc or desc, default desc), and a rule `key` only for song sorts. Default by date. |
| `seed` | Required for random sort. Generate once per shuffle and retain for all pages in this traversal. |
| `limit`, `cursor` | First page omits cursor. Default 25 shows, allowed 1–50. Opaque continuation string. |

Each song rule needs a unique client `key` and canonical `song_id`. Keys beginning with `jam:` are reserved. Optional fields follow.

| Rule field | Meaning |
| --- | --- |
| `set` | Omit for any concert set including encores. Use exactly one of `{"number":2}` or `{"encore":true}`. |
| `occurrences` | Inclusive positive integer range over the median number of appearances within scope. |
| `duration` | `measure` is `longest` or `total`. Provide at least one of `min_seconds` or `max_seconds`, inclusive nonnegative integers. |
| `position` | `opener` or `closer` of the selected set, or any set if unscoped. Requires known boundaries. |
| `segued_from`, `segued_into` | Canonical neighboring song IDs. Require a recorded segue on the same occurrence. Adjacency alone is insufficient. |

Show sorts are `date`, `venue`, `duration` (average show seconds), `tapes`, `rating`, `review_count` (sum over visible sources), `plays_1y`, `plays_30d`, `trending` (momentum score), `jam_count` (requires long_jams) and `random`. Rule sorts are `occurrence_count`, `longest_seconds`, `total_seconds`, `song_plays_1y` and `song_plays_30d`. Use the existing song-at-show popularity, shared by all rules for that song. Filtering the set or tape never changes the population of listeners. No rating or review cutoffs.

To rank Tweezer by recent plays where YEM also appeared, require both songs and supply `{"by":"song_plays_30d","key":"tw"}` for the Tweezer rule keyed `tw`.

Defer both `set_count` and `complete_only` until we can distinguish complete recordings from partial tapes. Reject either field as unsupported. A labeled Set 2 can support a song rule even when the number of sets is unknown.

## How a concert qualifies

1. **Scope the evidence first.** Ignore sets explicitly labeled Filler because bonus tracks may belong to another concert. Start with live, visible shows and recordings using the merge, invalid-file and orphan rules of `norm.song_recording_matches`. Exclusions inspect the entire concert because a missing song on one tape cannot establish absence. Apply recording restrictions such as soundboard to the positive rules before measurement.
2. **Require one appearance to satisfy all its musical conditions.** Apply set, position and both segue directions together. If Tweezer opens the set and a later Tweezer leads into YEM, neither proves that the opener led into YEM. The [appearance function](#derive-appearances-from-existing-recording-matches) defines these boundaries for both matching and playback.
3. **Count appearances independently of files.** Within a file, collapse consecutive matches for the same canonical song, even when noise separates them. Otherwise one file can contribute its full duration twice. A return after another identified song counts again. A separately identified reprise keeps its own ID. Use resolved catalog matches, including those tagged as teases. A title substring alone cannot prove an appearance. Compare the last identified song of a file with the first of the next file in that set, ignoring noise parts. When consecutive files could be a split, preserve presence and mark count and timing unknown because a file boundary alone cannot prove a return.

   **1993-03-16, Set 2.** One tape has a 715-second Tweezer. Another labels parts 1 and 3 of a 714-second file as Tweezer around Sweet Emotion Jam. Counts 1 and 2 yield a median of 1.5, which fails a minimum of two. Only the 715-second standalone file supplies timing. The shared file proves two appearances without telling us how long either lasted.

4. **Measure each tape before comparing tapes.** Use positive standalone lengths. If any in-scope appearance lacks precise timing, omit that tape from both duration distributions because either its maximum or its sum could be wrong. It may still contribute a known count. A tape with no matching evidence contributes no sample. Partial recordings would otherwise introduce artificial zeros.
5. **Apply bounds to the continuous median.** Include samples outside the requested range when computing it. Filtering those out first would make the remaining recordings vote for the requested answer. Report source count, min, average, median and max separately for each measure. Compare unrounded values inclusively. Missing measures fail explicit bounds and sort last.

   **2021-10-24, Set 2 Tweezer.** Eight tapes report two appearances, one reports four and four report five. The median count is 2. The median longest is 7:21 and the median total is 13:38. A 12-minute Total search passes, a 12-minute Longest search fails and requiring three appearances also fails.

6. **Count distinct long songs.** Discovery uses the unscoped median longest for each canonical song. Two ten-minute returns cannot make a twenty-minute jam, and two qualifying Tweezers fill only one song slot. Require every named rule as well as the requested jam count.

## Choose one recording after the show qualifies

For each show on the page, use the same stored per-tape rows that produced the medians to test every named rule against each recording’s scoped counts and durations. For `long_jams`, the same tape must clear the threshold for at least `min_songs` distinct songs that passed the show median. Extra qualifying songs beyond that minimum are optional. For example, when three songs pass the medians and the listener requests two jams, a tape with any two qualifies.

Of the eligible recordings with MP3 coverage at refresh time, choose the first in `CatalogSourceRanking.OrderBy` order. For a show-only request, use the catalog’s source ranking and recording filters directly. The show link, inline tracks and playlist all refer to that one recording.

Stored statistics decide membership, order and tape choice until the next refresh. The page query can read all tapes for those shows, but only the chosen tape supplies playable occurrences.

- **Files changed.** Return the current appearances and lengths. Do not compare file identities or counts with the refresh, rerun the search bounds or try another recording. Use current lengths for playlist flags. If a 21-minute file now runs 19 minutes, the show stays in a 20-minute search and that file starts unchecked.
- **Required audio is unavailable.** If the chosen tape has disappeared, a required song has no remaining scoped appearance or the required files lack MP3s, keep the show and its statistics. Clear the recommendation and return `no_playable_file`. A later refresh can select a different recording.

| Result | `recommended` | `unavailable_reason` | Occurrences |
| --- | --- | --- | --- |
| A playable recording meets the request | `{source_id}` | null | All scoped appearances for each required rule, plus qualifying discoveries on this recording |
| No recording meets every bound | null | `no_tape_meets_all_bounds` | Empty for every song |
| Bounds passed but MP3 coverage is missing at refresh or the chosen tape can no longer supply the required files | null | `no_playable_file` | Empty for every song |

**1994-12-30, Tweezer and Chalk Dust Torture.** In the demo snapshot, Tweezer and Chalk Dust Torture appear on separate tapes. A search requiring both keeps the show and both song statistics. The empty occurrence arrays tell clients there is nothing to queue. The listener can still browse the show.

## Response and failure handling

```ts
type Stats = SourceStatisticsResource // source_count, min, avg, median, max
type ShowSearchPage = {
  items: {
    show: ShowSummaryResource
    matched_songs: {
      key: string
      song_id: SongId
      name: string
      occurrence_count: Stats | null
      longest_seconds: Stats | null
      total_seconds: Stats | null
      popularity: PopularityResource | null
      occurrences: {
        set: { name: string, number: number | null, is_encore: boolean } | null
        track: { id: TrackId, title: string, track_position: number, duration: number | null }
        shared_file: boolean
        selected_by_default: boolean
        is_longest: boolean
      }[]
    }[]
    recommended: { source_id: SourceId } | null
    unavailable_reason: "no_playable_file" | "no_tape_meets_all_bounds" | null
  }[]
  total: number
  years: { year: number, count: number }[]
  next_cursor: string | null
}
```

- Project a full `ShowSummaryResource` via `V4CatalogProjection.ShowSummary`. Never embed the complete sources collection. Return a single item for each show. Echo named rules in request order, then discovered songs ordered by longest descending and song ID. Use `jam:<song_id>` for discovery. Keep named and jam keys separate even for the same song. Count each canonical jam once.
- Preserve v4 statistics precision and return null for missing samples. Each song’s occurrences belong to the item’s recommended source and follow track and part order. A median-qualified discovery with no qualifying audio on that tape retains its statistics and an empty array. This keeps the reported jam count independent of playback availability.
- `total` counts distinct shows after every filter. `years` counts distinct shows after all filters except `years`. Keep explicit date restrictions. Return ascending nonempty bins, including when the selected range has no hits. A last page has null cursor. An empty search succeeds with zero items.
- Return v4 ProblemDetails for 400 malformed JSON, 404 unknown artist, 413 oversized body and 422 invalid filters or cursors (code `invalid_cursor` for a malformed or mismatched cursor). Reject inverted ranges, unknown sort keys, unsupported filters, duplicate rule keys, mixed set selectors and artist mismatches. Return 503 on timeout. A failed refresh alone does not make existing results unavailable. Never return a partial answer as a successful empty page.
- Proposed starting guards are 32 KiB body, eight required rules, 16 exclusions, 128 characters of text and 100 characters of seed. Validate under load. Use the same replica-preferred read route as performance searches. Keep each page in one repeatable-read snapshot so all rules see the same recordings. Use one 15-second budget for Finder, including pool checkout, catalog queries and the popularity freshness check. Cancel immediately when the client disconnects. Complex searches may take several seconds.

## From occurrences to playlist files

Use the occurrence flags from the API so a sort change never changes which files a listener gets. Mobile and MCP apply these rules to the selected shows and song keys.

- **Longest and Long jams.** Set `selected_by_default` on each standalone appearance whose own length meets the bounds. On **2025-09-17**, Carini’s 26:29 clears 20 minutes. Its 1:43 return remains visible and unchecked because the listener asked for long performances.
- **Total.** Check every contribution to the sum. On **2021-10-24**, #11 (6:17) and #16 (7:21) together supply 13:38. Checking each against 12 minutes would lose both files. Keep them as separate entries because tracks 12–15 intervene. Linking the returns would imply an uninterrupted segue.
- **No duration bounds.** Check every scoped appearance. For the **1993-03-16** shared tape, two Tweezer occurrences refer to the same 11:54 file. Warn that it includes Sweet Emotion Jam and offer the whole file once because there are no reliable segment boundaries.
- **Longest only.** Set `is_longest` on the first longest precisely timed appearance per rule. The first breaks ties in performance order. Leave `is_longest` false on every occurrence for an unreliable maximum so the client can explain the omission.

Use result order between shows and track order within each recording. Select by rule before collapsing duplicate track IDs so an unchecked rule cannot hide another rule’s selection. When redirects resolve two IDs to one file, retain its earliest selected position to preserve the listener’s order. Show real file lengths and any omissions. If resolution changes the proposed files, obtain approval for the revised list before writing.

## Expose Show Finder through MCP

Register read-only `search_shows(artist, query)` in `RelistenUserService/Mcp/CatalogEvidenceTools.cs` with `OpenWorld = false` and `McpSecuritySchemes.NoAuth`. Put the duration distinction in both tool descriptions and the routing example in `McpGuidance.cs`. Clients may see only the descriptions.

- **`search_shows`** — “Find concerts by song, set, count or duration. Duration filters use the median across recordings of the longest standalone appearance or the total time per recording. Each show has at most one recommended recording.”
- **`list_performances` during migration** — “List song/show pairs. Duration bounds currently match any qualifying whole file, including medleys. Use search_shows for performance lengths, even for one song.” Preserve the existing guidance on popularity, ordering and library filters.
- **Routing example.** For “20-minute Tweezers in 1997,” resolve the song with `find`, call `search_shows` with years 1997–1997 and one Longest rule of at least 1,200 seconds. Do not retry an empty result with the more permissive file filter.

### Transport and playlist handoff

- Require a v4 artist ID and typed snake_case body with discoverable bounds and enums. In `McpCatalogClient.SearchShows`, default an omitted limit to **5** because `McpResults.Data` carries both text and structured content. Honor explicit limits. Encode artist with `Segment`, POST only the query once, propagate cancellation and omit account credentials. Return the complete page unchanged.
- Request another page only when asked. The caller combining pages keeps the first result per show ID. Report invalid inputs, retry guidance and timeouts as tool errors. A tool error must be distinguishable from zero matches.
- For playlist requests, skip shows with null recommendations and explain the item’s reason. Preview only the returned occurrences from the one chosen recording. Never search for replacement files by song. Resolve up to 500 references per `get_tracks` call. For an existing playlist, use `read_playlist` with `library.read`. Check remaining capacity (5,000 entries total) and the separate **500-operation limit per edit_playlist request**. If an edit exceeds it, ask for a narrower selection before any write.
- After approval, use `library.write` and exact `track_id` entries with `create_playlist` or `edit_playlist`. Supply the read revision as `expected_revision` for edits. Re-read and review on conflict. Reuse an `idempotency_key` only for retries of the approved write.

## Performance evidence

The [reproducible PostgreSQL experiment](../../experiments/2026-12-24-show-finder.sql) uses the repo's actual four-argument normalization function via its live-only overload and synthetic minimal tables. Execute from the API root in a **fresh empty local database** with `psql -X -v ON_ERROR_STOP=1 -f docs/experiments/2026-12-24-show-finder.sql`. It rolls back. No provider import or production writes are required.

PostgreSQL 18.7, 4 MB work_mem, JIT and parallelism off, one connection. The fixture uses observed Phish scale (1,930 shows and 13,030 tapes) with invented distribution, 500 songs, 20 files per tape and one return per tape. This yields 260,600 tracks and 36,670 show/song pairs. The script compares both directions of the full raw and stored median sets. For each query it runs six rounds ordered by view name (live, stored, tape), discarding the first. Values below are **median execution milliseconds of five warm runs**, including distinct show counting and the first 25 ranked IDs.

| Query | Raw matching | Stored per-tape observations | Stored show/song medians |
| --- | ---: | ---: | ---: |
| One song by longest | 24.48 | 0.15 | 0.03 |
| Two distinct songs at least 1,200 seconds each | 1,307.78 | 43.20 | 2.11 |

The broad raw path spilled to temporary storage. LIMIT comes after measuring and ranking the candidate songs, so a smaller page will not remove that cost. Results exclude observation builds, joins for real set or shared-file evidence, year facets, popularity, full summaries, JSON and concurrent traffic. Temporary tables were session-local. These timings compare designs on synthetic data. They cannot predict endpoint latency. Measure the full request on a production-sized copy before rollout.

## Derive appearances from existing recording matches

Implement `norm.song_appearances(artist_uuid, show_uuids, source_uuids DEFAULT NULL)` in `Relisten.Normalization/Sql`. Both the artist refresh and the page reader call it. Start with the existing live-only [`norm.song_recording_matches`](../../../Relisten.Normalization/Sql/027_song_recording_match_history.sql) overload. It owns canonical merges, cycle detection, the 32-node limit, invalid-file rejection and orphan handling. Reimplementing those rules would let Finder disagree with search and performances.

| Caller | Resolved matches inside `norm.song_appearances` | Consumer |
| --- | --- | --- |
| Artist refresh | `norm.song_recording_matches(artist_uuid, NULL, NULL)` | Aggregate appearances across all recordings for the artist. |
| Page reader | `norm.song_recording_matches(artist_uuid, NULL, show_uuids)` | Match all recordings for the page’s shows in one batch. Restrict the output to the chosen `(show_uuid, source_uuid)` pairs before deriving appearances. A date correction can move a tape to another show on the same page. |

The matcher’s canonical song filter stays null because other songs establish returns and set boundaries. An empty show array returns no matches. Never turn it into null, which would scan the artist. The existing show scope is sufficient for a 25-show page. No source-specific matcher is needed.

Use the matcher’s canonical song IDs and `matching_part_ordinals` for resolved parts. Read `norm.track_songs` directly only to fill gaps in that evidence, including unresolved parts and the full sequence needed for boundaries and transitions. An unresolved part can block a segue but cannot supply a new song match.

Collapse adjacent parts of the same song, identify returns and ambiguous splits, and derive standalone timing in `norm.song_appearances`. Establish `is_opener` and `is_closer` from the first and last musical appearances of the complete set before applying song filters. Skip sets labeled as soundchecks or pre-show material. A soundcheck tag on an individual track in a regular set does not exclude it. Unknown boundaries fail position filters. A generic “Set” can have a known opener without establishing Set 1. Keep encores separate.

Emit one row per appearance with show, source, song and set identity, track and part order, file identity and duration, timing and count validity, MP3 availability, position and segue facts. Separate appearances can share a file.

### Share segue edges with /performances

Move the edge calculation from the C# `CatalogPerformances.NeighborsSql` template into `norm.song_segue_edges` in `Relisten.Normalization/Sql`. Both `norm.song_appearances` and `CatalogPerformances` call this SQL function. Return one row per matching part, with its ordinal, canonical previous and next song IDs and separate `segue_from` and `segue_into` flags. Keeping IDs separate from flags lets the representative report a neighbor even when the songs did not segue.

Look within the file first, then at the immediately adjacent live file on the same tape in the same set. The preceding part’s `segue_after` determines the incoming edge and the current part’s flag determines the outgoing edge. Never bridge an unresolved part, missing evidence or a set boundary.

- **Finder** stores `segued_from_song_id` and `segued_into_song_id` only for confirmed transitions. Both filters must hold on the same appearance.
- **Performances** uses the function for both eligibility and representative neighbors. Preserve the existing predicate on a single edge row and select the first matching part in ordinal order. Remove the C# template once both call sites use the function.

### Store the facts needed to choose a recording

The refresh groups rows from `norm.song_appearances` by artist, show, source, canonical song, set and the plain fact columns above. Store source rank and soundboard status with the recording so a stale read cannot silently switch tapes. Store count, longest, total, validity and whether all required files in the group had playable MP3s. Keep track IDs and part references out of the table. The MP3 flag lets the reader rank eligible tapes without opening every recording. It does not change which tapes contribute timing evidence.

Group by the **combination** of facts so opposite edges on different returns cannot satisfy one rule. For a query, filter groups first, then sum counts and totals and take the maximum length per tape. Carry any unknowns through that reduction. A whole-show rule groups across sets. This gives each tape one vote without storing a second whole-show copy. Index by artist/song/show and artist/show. Measure this grouped shape separately from the synthetic experiment. Keep popularity on its existing refresh cycle so a change in plays never requires song matching.

## Refresh alongside catalog search

Use one best-effort artist rebuild for imports, standalone normalization, initial backfill and daily repair. Check `features.norm_catalogue` in the activity before starting the artist matcher. The local review counted 12 approved artists and about five seconds for the Phish matcher alone. Measure the full rebuild separately before sizing the daily run.

1. **Imports.** `CatalogSteps.RebuildArtist` starts `ArtistSearchReindexWorkflow` after `MatchImportedCatalogue`. Put the Finder step beside `SearchReindexStep.BestEffort` in that child so thin and ordinary full imports retain their existing scheduling. Scheduled full imports that defer indexing use the daily path below.
2. **Standalone normalization.** Run the same step beside `SearchReindexStep.BestEffort` after `MatchTracks` in `SongCatalogueWorkflow`. Use Temporal patch guards for existing histories. As in `SearchReindexStep.BestEffort`, log activity failures and propagate cancellation. Failure of either refresh must leave the other free to run.
3. **Daily repair.** In `ScheduledSearchBuildWorkflow`, run a best-effort pass over every currently approved artist alongside daily search maintenance. Cover the active `SearchReconcileWorkflow` branch as well as the legacy full build. Isolate artist failures so one bad refresh cannot strand the remaining artists. Verify the schedule is enabled in the target environment because registration starts paused.
4. **Read committed catalog data.** `CatalogSteps.TryMatch` can log a failure and continue. Still rebuild from the current `norm.track_songs`, just as performance search does. This keeps Finder consistent with the other catalog readers when only some normalization work commits.
5. **Replace one artist atomically.** Serialize same-artist rebuilds with a transaction-scoped advisory lock before reading inputs. Call `norm.song_appearances` once in artist-wide mode, aggregate its output, delete the old artist rows and insert the replacement in one transaction. An empty successful build clears obsolete matches. On failure roll back and log the artist. Readers can use the last committed rows until a later run succeeds.

## Find page IDs before reading tracks

For unscoped discovery, the refresh also writes `norm.show_song_lengths`. It holds each show/song pair’s median longest for all recordings and for soundboards alone. The query counts qualifying songs from these medians and loads tape details only for the selected page. Named rules still need the grouped tape facts because a listener can change the set, position and segue scope.

Use one `CatalogReadSession` per request. Split the work at the page boundary so exact file selection costs scale with the number of shows returned.

1. **Find qualifying shows.** Apply text, date and place filters to catalog tables. For song rules, filter the stored groups by recording, set, position and segue, then compute per-tape values and medians. Reduce to one row per show before counting. This prevents multiple rules or tapes from inflating the year chart.
2. **Rank IDs.** Compute year bins and the filtered total before paging. Join popularity before sorting only when it affects order. A date sort should not pay for listener metrics on every candidate.
3. **Choose one source per page show.** Apply the [recording rules](#choose-one-recording-after-the-show-qualifies) to stored rows for the page IDs. Keep the selected source and qualifying rule keys together. A show with no eligible source contributes no playback rows.
4. **Resolve the page in one batch.** Pass the page’s show UUIDs to `norm.song_appearances`. Filter the returned rows to the chosen show/source pairs, then associate occurrences with rule keys and check MP3 availability. Restore page order after joining summaries and metrics. Skip this read when there are no recommendations.

Use keyset pagination. The opaque cursor carries the last sort position (null rank, raw value, date and immutable show ID) and identifies the query, including artist, sort and shuffle seed. Break ties by descending date and ID. Random order uses the same seed and show ID on every page. Reject malformed or mismatched cursors with 422 `invalid_cursor`.

A valid cursor continues after a catalog or popularity refresh. Each page sees the current data. Counts and year bins can drift, and a show that changes position may repeat or be missed. Mobile deduplicates by show ID. A fresh search starts from page one. No cross-request snapshot, revision check or automatic restart is needed.

## Backfill after migration 40

1. Run the new ingestion worker image once with `--migrate` against catalog migration 40. Verify migration 41 on the replica before serving API traffic because `/performances` also uses the new segue function. The migration creates empty tables.
2. Deploy the ingestion worker and API components from the same revision. The default `./deploy` updates the API and Hangfire worker only.
3. Trigger the backfill with `temporal schedule trigger --namespace relisten --schedule-id relisten-search-build`. The manual `--search-build` command skips Finder.
4. Run the query below on the replica. A successful workflow can still have failed artists. Release User Service and mobile only after this query returns no rows and the API smoke tests pass. Both clients expose Finder immediately for artists with normalized catalogs.

Until an artist’s first successful build, song filters, exclusions and jam searches return 503. Show-only browsing remains available. A successful build with zero matches counts as ready.

```sql
SELECT a.slug
FROM artists a JOIN features f ON f.artist_id=a.id
LEFT JOIN norm.show_finder_artists built ON built.artist_uuid=a.uuid
WHERE f.norm_catalogue AND built.artist_uuid IS NULL;
```

For a failed artist, run `SELECT norm.refresh_song_recording_stats(uuid) FROM artists WHERE slug = 'phish'` on the primary with the affected slug, then repeat the replica check. The stats, discovery medians and `refreshed_at` commit together. On failure the previous build remains readable. Keep migration 41 in the rollback build. An older API image can fail startup when the database is ahead of its migrations.

## Release checks

1. **Prove the contract.** Add v4 DTOs, controller, reader registration and OpenAPI examples. Run `dotnet build RelistenApi.sln`, `./start-local-databases.sh` and `./test-local.sh`. Compare HTTP results on PostgreSQL with direct evidence for the cases above, ambiguous parts, duplicate joins, unknown scope, exclusions, disjoint recordings and tied rows across pages. Verify a swallowed matching error still rebuilds from committed rows, a failed replacement preserves prior rows and the next daily run repairs them. Test the approval gate on reads and writes, deferred imports and Temporal replay. A successful rerun must remove obsolete rows, leave another artist intact and accept existing cursors.

   On unchanged data, compare the artist-wide result restricted to a page with the result for that show array. Verify that only the chosen tape supplies occurrences even when the matcher returns several recordings. Include a shared file, a return, a boundary and a cross-file segue. Then change the chosen tape after refresh. A duration edit changes the displayed file length while the stored match and ranking stand. Removing its required MP3 leaves the show visible without a recommendation, even when a second tape could qualify.

   Run the HTTP segue tests in `RelistenApiTests/V4/TestMcpCatalogHttp.cs` before and after extracting `norm.song_segue_edges`. The incoming filter must still find Fire on the Mountain after Scarlet Begonias. The outgoing filter must report Fire as Scarlet’s next song and stop matching when only the segue flag is cleared.

2. **Measure the full request.** On a production-sized copy compare observations with direct reads. Exercise named intersections and broad discovery across dense and sparse artists, set and soundboard filters, year ranges and deep pages. Include all three distributions, evidence filtering, year bins, totals, popularity ordering, page recommendations, projection and serialization. Record cold and warm p50/p95, response bytes, commands and `EXPLAIN (ANALYZE, BUFFERS)` including spills. Inspect the page plan on a many-tape artist. Confirm the matcher stays within the page’s shows even when it reads all their tapes. Check for an artist-wide scan, repeated matcher calls and per-show round trips. Repeat during thin and full refreshes. Measure rebuild time, WAL, lock waits and pool pressure. Measure concurrent Finder and performance searches alongside ordinary catalog traffic. Check cancellation and recovery at deployment replica count.
3. **Check performance.** Target warm HTTP p95 below 500 ms for 25 results and at most 5% regression in unrelated catalog p95 against identical traffic. Never fall back to unrestricted live matching.
4. **Verify MCP separately.** Extend `RelistenUserServiceTests/TestMcpHttp.cs` inventory and schema coverage. Call anonymously and linked against a recording stub. Check one credential-free POST, omitted and explicit limits, page parity, serialized size, invalid cursor, throttling and cancellation. In a disposable account verify preview makes no writes, an oversized edit leaves the playlist untouched and retrying an approved edit creates no duplicates.
5. **Deploy additively.** After backfill, verify a song intersection, long jams and performance segues from User Service before advertising the tool. Release mobile and MCP independently. Retain the route and rows for installed clients. Pause faulty refreshes and rerun affected artists after repair.

## Follow-up to align /performances

After backfill, migrate the date fast path and ranked query in `CatalogPerformances.cs` together. Replace both per-file duration predicates with the shared median longest bounds and make duration ordering use that value. Keep the representative file’s actual duration separate. Apply track exclusions before measurement, using the same appearance function to recompute affected tape samples when needed because a grouped statistic cannot subtract an excluded maximum. Preserve existing transport units, library filtering and pagination.

Compare show/song membership on fixed data across both HTTP endpoints and both MCP tools for equivalent filters. Include one long outlier, a medley, a short return, a soundboard restriction, a segue and a maximum bound. Review the observed membership change with existing consumers before switching. Publish the semantics change in the API documentation and update both tool descriptions and `McpGuidance.cs` together. After parity, route by desired result shape. If the migration rolls back, restore the whole-file warning and route duration questions to Finder again.
