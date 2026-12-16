# Jerry Garcia and his bands in the local app

[Local results, provisional credits and simulator examples](../../ingestion/garcia-local-proof.md)

Select Jerry’s shows by performing artist. Include every catalog show by a member band, regardless of where its recordings came from. Reuse Aadam’s show list screen and navigation, with the performing band on each row.

Archive’s collection names cannot identify the family. On December 16, all 1,645 recordings filed locally under [Jerry Garcia](https://archive.org/metadata/jg71-05-20.100855.GEMS.debbiestash.smith.flac24/metadata/collection) shared the same two tags after excluding personal favorites, `taperssection` and `audio_music`. [Califone](https://archive.org/metadata/califone2024-11-13/metadata/collection) has a recording with exactly those tags. [JGB](https://archive.org/details/JGB) has its own collection, but filtering on `JGB` alone would miss those 1,645 recordings.

Use a separate database to verify a first import. For simulator review, [browse all three in the development catalog](../../ingestion/collections-local-proof.md). A normal refresh preserves the existing owner, so the main catalog needed a one-time local move for the tapes already filed under Jerry Garcia.

## 1. Classify the tapes before import

Start review in parallel with Aadam. The import depends on [combined search and item assignments](2026-12-05-curated-collections.md#4-resolve-exceptions-one-recording-at-a-time). The page reuses the [shared show list and navigation](2026-12-05-curated-collections.md#2-list-shows-and-reuse-normal-show-navigation). Neither depends on completing Aadam review.

- [x] Collect the distinct IDs for the reviewed Jerry Garcia label across Taper’s Section and Aadam. Classify the current set, including IDs already imported locally. The earlier 1,649 waiting tapes and the 1,645 stored sources describe different stages. Reconcile them by identifier.
- [x] Use the title, recording notes, date and lineup to identify the act. A date can narrow the possibilities. Require supporting evidence where bands overlap. A model may suggest ambiguous cases for moderator review. Keep uploader data and email addresses out of review materials.
- [x] Keep the Jerry Garcia label as the default for solo performances and recordings whose band cannot be established. Record why each uncertain tape stayed there. Assign each confirmed band recording by Archive ID. Keep the evidence and reviewed decisions with the export.

The family includes Jerry Garcia, Jerry Garcia Band, Jerry Garcia & John Kahn, Legion of Mary, Reconstruction, Old and in the Way, Garcia/Grisman, Jerry Garcia Acoustic Band, Merl Saunders & Jerry Garcia, and JGB. Keep JGB distinct from Jerry Garcia Band and accessible through its own artist page. Credit the 26 New Riders recordings to `new-riders-of-the-purple-sage` and keep that band outside the family. Exclude tribute acts, including Garcia Birthday Band, Sans Souci and Rosebud.

## 2. Import into an isolated local catalog

- [x] Create an empty `relisten_garcia_proof` database on the local PostgreSQL server at `127.0.0.1:15432`. Pass that name explicitly to [load-seed.sh](../../../local-dev/seed/README.md#files-and-loading) and set the worker’s `DATABASE_URL` to that database for `--migrate`. Never reset or restore over `relisten_db`. Check disk space before starting and stop below 10 GB free.
- [x] The five-artist seed omits JGB. Use [ArchiveOrgArtistIndexer.ApplyCollectionsAsync](../../../RelistenApi/Services/Indexing/ArchiveOrgArtistIndexer.cs) with the single JGB collection record in the local setup. Verify slug `jgb` and mapping `JGB`. A fresh seed also needs the native New Riders mapping (`NewRidersofthePurpleSage`) before applying the current credits. Include the existing Old and in the Way label in the review subset so assigned tapes join the same artist. Verify none of the Garcia test IDs already has an owner.
- [x] Follow [local worker setup](../../../local-dev/README.md#run-an-ingestion-worker-manually) with a dedicated local Temporal dev server on different ports, an isolated Redis instance and the proof database URL in **every** worker, CLI, admin and API process. Confirm the active database and namespace before writes. Do not register schedules.
- [x] Run `--intake` to populate the queue. Apply just the reviewed Garcia labels and item assignments, resolve artist names and slugs against this catalog, then sync again. Verify the intended owner for each ID before refreshing any artist. A normal label proposal still requires moderator acceptance.
- [x] Refresh each affected artist with `dotnet run --project RelistenIngestionWorker -- --import=<slug> --provider=archive.org`, including bands with only item assignments. Verify each eligible ID appears once under its chosen artist with a show and active tracks. Report skips and conflicts by ID. Inspect partial results, rebuild after cancellation and retry failures. A second pass over unchanged input must add zero sources and preserve source and track IDs.

## 3. Browse the family by year and performer

- [x] Register the family in the existing v4 collection routes with a stable ID and slug `jerry-garcia-family`. Define the reviewed member list by artist slug for this local proof. Resolve the artists and report missing or ambiguous members.
- [x] Select show IDs by member artist and pass them to the same reader as Aadam. Keep the family list in the API. Never write Relisten’s family membership into `sources.upstream_collections`. The shared query handles counts, filtering, ordering and show summaries. The same mobile row opens each show with `ShowLink`.
- [x] Test a show with several recordings, a member show outside Taper’s Section, two members on the same date and an excluded tribute. Include an unrelated artist with the same Archive tags as a member and verify only the member’s show appears. Verify the performer filter preserves distinct shows and the year response has the same shape as Aadam’s.
- [x] Alec verified playback and source selection from both collection and artist pages.

## 4. Browse all three in one local catalog

- [x] Record counts per band, ambiguous credits, missing recordings and repeat results in `docs/ingestion/garcia-local-proof.md`. Include the exact database, local ports, artist slugs and sample shows used. Reconcile the reviewed IDs separately from family show counts.
- [x] Back up `relisten_db`, apply the recording credits, move the affected tapes and rebuild the artists. Check each recording against the first import and verify that refreshing a moved recording preserves its new IDs. Use the main API on port 3823 and Metro on port 8081 for all three. Leave the simulator checks to Alec.
- [x] Stop at local review. No production import, deployment, OTA, merge or push.
