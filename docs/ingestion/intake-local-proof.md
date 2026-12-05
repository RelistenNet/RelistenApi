# Archive label intake on the local catalog

The local proof imported **24,807 Archive sources** across the sample and full refresh. Every new source has a show and at least one active track. No new identifier appears under another artist. A repeat refresh added zero sources, and ending one label decision kept both of its tapes. Of the 10,250 labels in the review snapshot, 49 multi-tape labels remain open for Alec and 6,403 single-tape labels fell below the review cutoff.

## Browse the local result

Keep using the normal development catalog, `relisten_db` on `127.0.0.1:15432`. With the local API at `http://localhost:3823`, run `yarn start:local` in `relisten-mobile` and open the development build in the iOS Simulator. In Artists, try Ani DiFranco or Wyrmwood. I checked both in the local v4 Artists list and in their direct artist responses. The proof used HTTP for those checks. [v4 Artists](http://localhost:3823/api/v4/artists) · [Ani DiFranco](http://localhost:3823/api/v4/artists/artist_0q9rew06fh7z47z882dqgxx735) · [Wyrmwood](http://localhost:3823/api/v4/artists/artist_1chbhkrbga7030yvwnt81tnwcm)

New intake artists become browsable at 20 shows, or five with promotion. The Knights of Shwang is absent from the Artists list. Its direct response reports one show and two sources. [The Knights of Shwang](http://localhost:3823/api/v4/artists/artist_6t4y8vmk4bh1edqb1j20b021vb)

To start the API again, run these commands from the RelistenApi repository root.

```sh
./start-local-databases.sh
DATABASE_URL=postgresql://relisten:local_dev_password@127.0.0.1:15432/relisten_db \
  REDIS_URL=redis://127.0.0.1:16379 ENABLE_HANGFIRE_SERVER=false \
  ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://localhost:3823 \
  dotnet run --project RelistenApi/RelistenApi.csproj --no-launch-profile
```

For the review queue, run this from `relisten-admin` with Node 26 active, then open the artist review page. [Artist label review](http://localhost:3000/review?subject=artist)

```sh
proof_db=postgresql://relisten:local_dev_password@127.0.0.1:15432/relisten_db
PORT=3000 ADMIN_LOGINS=codex DEV_ADMIN_LOGIN=codex \
  DATABASE_URL_RO="$proof_db" DATABASE_URL_RW="$proof_db" pnpm dev
```

## What the scan found

| Collection | Tapes listed | Tapes waiting | Labels with waiting tapes |
| --- | ---: | ---: | ---: |
| Taper's Section | 31,625 | 31,234 | 8,607 |
| Aadam Jacobs | 3,807 | 3,329 | 1,823 |
| Both collections | 35,432 | 34,563 | 10,250 |

Tape totals sum the two listings. The label total counts 180 shared labels once. Postgres independently returned 10,250 open artist questions and 34,563 waiting tapes. The first `--intake` command took 49 seconds in the temporary catalog and grew it from 1.013 GB to 1.035 GB. Sync had zero decisions to apply.

The first migration attempt stopped because the local database had recorded catalog popularity as migration 24. I verified that its four popularity tables matched the current migration 26, applied the missing playlist migrations 24 and 25, then ran the worker migrations through 32. The review queue transferred from the temporary catalog with matching UUIDs, evidence, and author metadata. The temporary database was then removed. The existing local data stays in `relisten_db`.

OrbStack removed 2.3 GB of unused cache from the Phase 3 validation build. Cleaning the ignored test build outputs removed about 1.0 GB. The host had 13.8 GB free after the transfer and cleanup and 14.4 GB immediately before the full refresh, above the 10 GB cutoff.

## Model proposals

The `--max-chunks 2` run wrote 158 algorithm proposals and 96 model proposals. GPT-6 Luna processed 29,627 input tokens and generated 6,446 output tokens, about $0.0062 at published standard rates. Both chunks completed. One proposal was rejected because its suggested name matched a native Archive artist and three labels received no model answer. The pilot recorded zero moderator decisions. [GPT-6 Luna rates](https://developers.openai.com/api/docs/models/gpt-6-luna)

The proposal pass covered all 10,250 labels in 202 successful model calls and the algorithm pass. The model handled 10,092 distinct labels and wrote 9,995 proposals. The remaining 97 labels have no model proposal. Total model usage was 2,519,998 input and 624,702 output tokens, about $0.564 at published standard rates. The ordinary pass took 52 minutes. [GPT-6 Luna rates](https://developers.openai.com/api/docs/models/gpt-6-luna)

## Moderator review cutoff

I spot-checked both exact-name aliases, eight promotion-sheet non-performer proposals, and ten promotion-sheet artist proposals. The two bulk moderator runs accepted 1,369 decisions. The review cutoff is two waiting tapes for an individual decision. Bulk acceptance reduced the queue from 3,095 multi-tape labels to 2,478, and from 7,155 single-tape labels to 6,403. The remaining single-tape labels stay open and outside the export.

Of the 2,478 labels read individually, 2,429 were answered or dismissed and 49 remained open. Before the second scan, the local catalog held 3,792 active answers and six dismissals.

| Answer | Labels |
| --- | ---: |
| Use an existing artist | 4 |
| Use a new artist name | 3,604 |
| Mark as non-performer | 184 |
| Dismiss | 6 |

The 3,604 new-artist answers include 1,227 promotions. The four aliases comprise one Phish label and three Trey Anastasio labels. The second scan saw eight more tapes in the upstream listings. Sync created 3,522 artists and materialized 3,608 approved performer labels in 36 seconds for the combined scan and sync.

## The 100-artist sample

The refresh took 98 seconds. For all 100 artists, I compared the identifiers in the Archive provider workflow's observed listing with their Archive-linked sources in Postgres. All 552 listed tapes became new sources. The refresh reported zero skips and zero failures. Every new source has tracks. Zero new identifiers appear under another artist. The catalog already had 988 Archive identifiers shared across artists before the sample.

| Artist | What the refresh verified | Archive sources added | v4 result |
| --- | --- | ---: | --- |
| Trey Anastasio | Three labels attached to the existing artist | 236 | Existing artist returned with 700 sources across providers |
| The Knights of Shwang | A newly created artist imported two tapes of the same show | 2 | Artist returned directly with one show |
| Wyrmwood | Both labels went to one new artist, with 23 `Wyrmwood` and seven `Wyrmwøød` tapes | 30 | Listed with 27 shows |
| Ani DiFranco | Promotion listed the artist when the fifth show arrived | 5 | Appears in Artists with five shows |
| A Minor Forest | Both reviewed tapes are in Aadam Jacobs. The Taper's Section refresh found nothing. | 0 | Artist returned directly with zero shows |

For each sample artist, this query returned the Archive source identifiers for comparison with the workflow listing. For new sources, every `has_tracks` value was true. Use that artist's slug for `artist_slug`. The ID bounds come from immediately before and after the sample.

```sql
SELECT s.upstream_identifier, s.id > 4307826 AS new_source,
       EXISTS (
         SELECT FROM source_tracks t
         WHERE t.source_id = s.id AND NOT COALESCE(t.is_orphaned, false)
       ) AS has_tracks
FROM sources s JOIN artists a ON a.id = s.artist_id
WHERE a.slug = :'artist_slug'
  AND s.id <= 4308454
  AND EXISTS (
    SELECT FROM links l WHERE l.source_id = s.id AND l.upstream_source_id = 1
  )
ORDER BY s.upstream_identifier;
```

The cross-artist check returned zero during the sample. Use the same ID bounds to identify sample sources after the full refresh.

```sql
SELECT count(*)
FROM sources s
WHERE s.id BETWEEN 4307827 AND 4308454
  AND EXISTS (
    SELECT FROM links l WHERE l.source_id = s.id AND l.upstream_source_id = 1
  )
  AND EXISTS (
    SELECT FROM sources other
    WHERE other.upstream_identifier = s.upstream_identifier
      AND other.artist_id <> s.artist_id
  );
```

## Creator names with literal quotes

Archive accepted the plain `Bonnie Prince Billy` phrase and returned 10 matches. With the importer’s escaped `Bonnie "Prince" Billy` phrase in the query, Archive returned `[BACKEND_ERROR] Invalid or no response from Elasticsearch`. The escaped phrase also failed by itself, and the artist refresh exhausted its retries before it could import any tape. Eight approved artists have a creator variant with literal double quotes. The review snapshot counted 10 waiting Taper's Section tapes under this label.

The unquoted phrase returned all 10 Bonnie Prince Billy identifiers from the scan, including seven with literal quotes in the creator field. Aaron “Woody” Wood returned all five expected tapes, each with a literally quoted creator. I compared identifiers for all eight affected artists against the scan. The stripped phrases returned exactly the same 26 tapes, including 21 with literal quotes. All 26 imported with tracks after the fix. The fix replaces literal quotes with spaces and collapses whitespace in creator search terms. The importer still checks the original creator values against the approved normalized labels after listing. [Archive search client](../../RelistenApi/Vendor/ArchiveOrg/ArchiveOrgSearchClient.cs)

## The full refresh

All 3,524 artists with approved labels finished an Archive refresh. The first run completed 232 artists before the quoted-name failure. I stopped it after about 10 minutes and canceled 20 attempts, including the retry. By then the catalog had gained 5,868 sources, including sources committed by canceled workflows. After the quote fix, a standalone rebuild finished for all 20 canceled artists. These 20 were part of the 3,292 artists in the resumed refresh, which took 59 minutes 29 seconds and added 18,387 sources.

The two runs added 24,255 sources after the sample and grew Postgres by 509 MB, from 7.518 GB to 8.027 GB. Free space was 14.8 GB at restart. Phish accounted for 11,127 Archive sources. I repeated the show, active track, and cross-artist identifier checks on all 24,807 new sources, including the recordings from the canceled attempts.

The only failed artist workflow was the initial quoted-name search. All 3,524 completed artist results reported zero item failures. They reported 11 tape skips before the pause and 38 after restart. The resumed run logged 15 with missing or invalid metadata, 15 without a VBR MP3, and eight with dates the importer could not repair.

## Repeat refresh and ended decision

The next intake scan and sync took 36 seconds and created zero artists or label mappings. A repeat refresh took 101 seconds across 110 artists, including the original sample, Phish, Jerry Garcia, and the eight quoted-creator artists. It processed 50 existing items and added zero source rows. Postgres still had the same maximum source ID of `4332721`.

I reopened the Trey Anastasio with the National Symphony Orchestra label in the local admin. Sync removed one mapping, and the next Trey refresh saw both tapes still on Archive and returned `Present` / `Keep` for each. The tapes kept their source IDs, UUIDs, and track counts of 13 and 26. I copied back the original Trey answer and verified that the next sync restored its mapping before export.

## What the CSV carries

The CSV contains the 3,792 active moderator answers, with one row per normalized label. I checked the exported keys, actions, targets, and promotion flags against Postgres. The 49 open multi-tape questions and the 6,403 single-tape questions below the cutoff stay in the local review queue. The six dismissals stay closed locally and are outside the CSV format. They are DJ Nigel Hall, Eddie 9 Volt, Greg Hall & The Wrecking Ball, Rock And Roll Playhouse Band, Rusted Melody, and Rythym Inc. [Reviewed decisions](artist-label-decisions.csv)

The final `./test-local.sh` run passed 1,008 API tests, 484 User Service tests, and 366 normalization tests. It skipped 20 opt-in tests. The quoted-creator regression used a local HTTP fixture that reproduced Archive's error for the old query.

## Decisions worth a second look

- **Jerry Garcia.** I approved one artist for the 1,649 waiting tapes under the Jerry Garcia label. Some sample titles credit collaborators or projects. This is the largest review judgment I made by hand, and those titles are a good place to start if you revisit it.
- **Trey Anastasio.** I copied the existing artist answer to the band and National Symphony Orchestra labels. Both NSO tapes are from the June 25, 2024 Trey show at Wolf Trap. [Trey's show archive](https://trey.com/tour/tue-2024-06-25-wolf-trap/)
- **Duane Betts & Palmetto Motel.** I corrected two approved spellings that said “Hotel” and applied the official “Motel” spelling to another variant. The two corrected promotions still apply. [Duane Betts](https://www.duanebetts.com/)
- **Don Was and the Pan-Detroit Ensemble.** I corrected the approved “Detroit Pan Ensemble” and gave the variants the corrected answer. The bare Don Was label included the October 16 show billed with the ensemble. [Jefferson Theater](https://www.jeffersontheater.com/events/detail/don-was-and-the-pan-detroit-ensemble)
- **Magū and Magoo.** I kept the Nebraska act Magū separate from the existing Colorado bluegrass act Magoo.
- **Javier Matos.** I approved the label after finding four titles that credit Matos at the 331 Club. An older tape has only a HUD title. That tape is the one to check if these show credits are reviewed again.

## Before release

Browse the local imports and decide which of the 49 multi-tape labels can be resolved before deployment. Leave any still lacking evidence open. The 6,403 deferred single-tape labels can wait. If you add answers locally, regenerate the CSV from the RelistenApi repository root.

```sh
DATABASE_URL=postgresql://relisten:local_dev_password@127.0.0.1:15432/relisten_db \
  REDIS_URL=redis://127.0.0.1:16379 \
  dotnet run --project RelistenIngestionWorker -- \
  --export-artist-labels=docs/ingestion/artist-label-decisions.csv
```

Deploy the API and worker together, apply migration 32 and the admin grants, then deploy admin. Run `--intake` to fill the queue. [Release order](../plans/active/2026-12-03-archive-long-tail-phase-3.md#release-order)

For the bulk pilot on a fresh queue, seed a copy of the CSV with its header and about ten decision rows. Use `--norm-artist-labels --from-decisions=<pilot CSV>` and confirm that the preview contains the intended proposals. The bulk form accepts its entire filtered preview, so loading only the pilot file at first keeps the batch at about ten. Sync the accepted labels, refresh their artists, and check that the tapes appear in the app. A second refresh should add zero sources.

Once the pilot passes, load the full CSV with `--norm-artist-labels --from-decisions=docs/ingestion/artist-label-decisions.csv`. Confirm that every proposal in the bulk preview represents a reviewed decision. CSV-backed proposals have a `reviewed locally by` reason. Accept the reviewed set and let the nightly jobs sync and refresh it. Run the ordinary proposal pass for uncovered labels afterward.

The plan puts the ordinary proposal pass before the pilot. Staging the reviewed CSV first lets you use the existing bulk filter safely. An ordinary exact-name proposal can share the same author type and confidence as a CSV-backed proposal, and the bulk filter cannot distinguish them.

## Implementation differences from the plan

- The final normalizer lives in `Relisten.Normalization/Artists` because both the proposal worker and importer need it. Its array ordering follows the plan's Garcia and Grisman example. [Artist label normalizer](../../Relisten.Normalization/Artists/ArtistLabel.cs)
- The refresh entrypoints live in the `ArchiveOrgImporter.Ingestion.cs` partial, and deletion queries use `SourceService`. The scan passes newly observed creator variants to the first sync so a label approved during discovery receives those variants on that run. [Archive refresh](../../RelistenApi/Services/Importers/ArchiveOrgImporter.Ingestion.cs) · [Intake sync](../../RelistenApi/Services/Ingestion/Intake/IntakeLabelSync.cs)
- The proposal pass refuses new names that would bypass the native-collection rule. The bundled promotion sheet excludes one contact address. The admin uses the existing moderation transaction and adds a promotion filter for accepting the sheet-backed proposals. The existing importer continues to preserve public taper credits and recording notes.
- The sample exposed a startup failure in the API development host. The follow-up commit moves intake services into the worker registration, where their transaction dependency is already registered. The sample's v4 checks ran after that fix. [Worker registration](../../RelistenApi/Services/Ingestion/TemporalIngestionRegistration.cs)

## Labels left for Alec

All 49 individually reviewed open labels and the evidence that kept each open are below. The [artist review queue](http://localhost:3000/review?subject=artist) also includes the 6,403 single-tape questions that were below the review cutoff. These counts describe the review snapshot. Later scans can add to the queue.

- **Album Covers.** The tapes are presented as full-album tributes to three different acts. No lineup is named to distinguish a recurring band from an event series. [Review label](http://localhost:3000/review/01a2436d-ac5f-7d10-9ffa-d2571d9f11ac)
- **Andy Bell.** Both tapes give Andy Bell without a band or identifying credit. The name is shared by multiple musicians. [Review label](http://localhost:3000/review/01a2436d-ac5e-743d-9c8b-4c2aac1c992e)
- **Andy Thomas.** The older Denver solo bill and the later Richmond Andy Thomas Band bill do not establish that these acts share a performer. [Review label](http://localhost:3000/review/01a2436d-ac5f-7878-831a-3d07375eda2f)
- **Brett Hughes.** Several bills name separate bands, including Chrome Cowboys, Dead Cowboys, Ramble Dove and Bar Brides. One Brett Hughes bill does not identify every performer under this label. [Review label](http://localhost:3000/review/01a2436d-ac5f-787b-8e4b-30997eea8131)
- **Bronco and the Space Cowboys.** The Terminal West recordings on the same date are billed separately to Bronco and the Space Cowboys and Mustang McGee. [Review label](http://localhost:3000/review/01a2436d-ac5e-7ee7-a9c1-a6caebe1b228)
- **CBH.** Both titles use only CBH and Original Files. The tapes and catalog candidates do not identify a performer. [Review label](http://localhost:3000/review/01a2436d-ac5f-7e1e-a187-0f70fd83a0a3)
- **CBPCB3.** The two mixes use the identifier-like string CBPCB3 without a full performer credit or a matching catalog artist. [Review label](http://localhost:3000/review/01a2436d-ac5e-7b79-942b-9e6982751fd4)
- **Christmas Jam Band.** The two Warren Haynes shows are six years apart and offer only a generic Christmas Jam Band bill without a lineup. [Review label](http://localhost:3000/review/01a2436d-ac60-7826-9d9c-2837fe61d032)
- **Daniel Rodriguez.** The tapes give only Daniel Rodriguez. They do not distinguish that name from the native Archive artist Daniel Edward Rodriguez. [Review label](http://localhost:3000/review/01a2436d-ac5f-79fe-9794-cbd6b90f3ec9)
- **Danny Miller.** Two recordings bill Danny Miller Trio and one bills Danny Miller Band, which already has its own Archive collection. [Review label](http://localhost:3000/review/01a2436d-ac5f-76eb-ac74-ffb4f2ee12f0)
- **Direwolves.** The Lincoln recordings use Direwolves as one word. The tape evidence does not identify a lineup or distinguish it from the native Archive artist Dire Wolves. [Review label](http://localhost:3000/review/01a2436d-ac5e-7a03-85d3-39e605bd546c)
- **DJ Williams.** Neither Nebraska recording identifies a lineup. The name could be the artist recorded under the native The DJ Williams Projekt collection. [Review label](http://localhost:3000/review/01a2436d-ac5f-7ab0-a2df-e8615c553976)
- **Drew Matulich.** Both Jack of the Wood tapes credit Drew Matulich's recurring jam title without naming the performers. [Review label](http://localhost:3000/review/01a2436d-ac5f-7d4a-b129-1611fcef60d7)
- **E.** The two 2015 Brooklyn bills use only E. There is no full name, lineup, or matching local artist to disambiguate the credit. [Review label](http://localhost:3000/review/01a2436d-ac5f-72b8-8d48-54df0fd4521d)
- **Family Band.** The wedding and the Portland pub tapes use a generic Family Band name with no lineup connecting the two. [Review label](http://localhost:3000/review/01a2436d-ac5e-7c7b-a9d4-4e1666c6e30d)
- **Flowers.** The 2018 London and 2023 Den tapes use a generic Flowers bill without lineup details tying them together. [Review label](http://localhost:3000/review/01a2436d-ac5f-7e0b-a783-aba1166ee162)
- **GMAC.** The originals give only GMAC and dates, with no performer or matching candidate. [Review label](http://localhost:3000/review/01a2436d-ac5f-71b8-898f-0dae690264fe)
- **Guitarkestra.** The two Chicago shows list Guitarkestra without the full name or a lineup that distinguishes it from Plastic Crimewave Vision Celestial Guitarkestra. [Review label](http://localhost:3000/review/01a2436d-ac60-7edc-9315-dab87a7c3da4)
- **Jesse Daniel.** The Hi-Dive taper identifies Jesse Daniel and the Reckoning in 2010 while the Reno show is billed Jesse Daniel in 2022. The recordings do not establish a shared artist. [Review label](http://localhost:3000/review/01a2436d-ac5f-78e0-aca6-005112e6623b)
- **Kevin Caslow.** Two titles directly credit Kevin Caslow. The third names Deep Cuts and does not establish whether he performs on that tape. [Review label](http://localhost:3000/review/01a2436d-ac5f-760b-9b23-86141d5375cf)
- **Kingfish.** The 1975 to 1991 Kingfish band tapes share a label with 2017 blues recordings credited to Christone Kingfish Ingram. [Review label](http://localhost:3000/review/01a2436d-ac5e-7111-8aad-e359109ba63d)
- **Little Brother.** Backline billed the Water Valley and Oxford, Mississippi trio. The Mancos, Colorado tape does not establish that it was the same Little Brother. [Review label](http://localhost:3000/review/01a2436d-ac5f-73fe-9159-06e20dbd9dc9)
- **Louis Cato Presents: Nothin' But The Funk.** All three Brooklyn Bowl tapes name Louis Cato as presenter. Their titles do not establish whether Nothin' But The Funk names the performer. [Review label](http://localhost:3000/review/01a2436d-ac5e-781f-93d7-0db28a362d16)
- **Manzanita.** The 2006 RockyGrass set was a special performance of Tony Rice's album Manzanita. The 2023 Tahoe City recording does not identify that group. [Review label](http://localhost:3000/review/01a2436d-ac5f-77e1-8e23-78266bfe4908)
- **Minglewood Mondaze.** Four Mondays at the same venue are titled as a Minglewood Mondaze jam. The billing does not establish a stable performing act. [Review label](http://localhost:3000/review/01a2436d-ac5e-7d74-b94f-2fc4745f9e7c)
- **Motorhome.** The 1995 Sound Opinions recording is consistent with the Chicago MotorHome trio. The 2009 Denver recording opened for Cracker and the billing does not settle whether it is that group. [Review label](http://localhost:3000/review/01a2436d-ac60-79e9-9253-31a79e06b042)
- **Sandra Wright.** All five tapes are titled It’s A Beautiful Thing. The evidence does not establish whether Sandra Wright performs on these tapes or is the source of a series. [Review label](http://localhost:3000/review/01a2436d-ac5f-79b0-96a9-b70e4bed57a9)
- **SHB.** The two original files supply only initials, with no performer name or candidate matching both. [Review label](http://localhost:3000/review/01a2436d-ac60-7dcf-80a1-8e026a04091e)
- **SIMO.** SIMO was JD Simo's earlier band. The dates bracket his first solo tour in 2018. The titles leave the lineup and native catalog match unclear. [Review label](http://localhost:3000/review/01a2436d-ac5e-72f5-b541-a1025a4e69c9)
- **Spectre Folk.** One tape credits Spectre Folk alone and the other credits four acts. The evidence does not show whether the second tape contains only Spectre Folk. [Review label](http://localhost:3000/review/01a2436d-ac5f-760e-a8cd-1584aaacf3bf)
- **Spoonful.** The Buellton and VibeTime sets provide no common lineup and Spoonful is also used by unrelated blues acts. [Review label](http://localhost:3000/review/01a2436d-ac60-778c-a0f2-2e134c4c9085)
- **ST.** All three recordings say ST and Original Files without a full performer name or a matching catalog candidate. [Review label](http://localhost:3000/review/01a2436d-ac5e-7a4e-beba-5743b27cad9b)
- **The Bagmen.** The 2013 Gratitude Harvest Festival and 2024 Atlanta tapes use different spellings a decade apart. The evidence does not establish the same lineup. [Review label](http://localhost:3000/review/01a2436d-ac5f-712b-9070-4f2e30b48f6a)
- **The Brain.** A 1996 Metro tape names The Brain. The 2017 Dayton tape is billed as a tribute to Jerry Gilloti and does not identify the same band. [Review label](http://localhost:3000/review/01a2436d-ac5e-7ee6-a652-4dfa0c04db89)
- **The Family Jam.** Weekly Wednesday tapes establish a series at the Mousetrap. The titles do not establish the performing lineup. [Review label](http://localhost:3000/review/01a2436d-ac5e-72c0-bff4-0f09aaedffe9)
- **The Floyd.** The Crystal Bay and Lincoln recordings are six years apart and use different Floyd bills without names connecting the lineups. [Review label](http://localhost:3000/review/01a2436d-ac5f-7058-968d-e4135627847c)
- **The Looms.** The 2009 recording is The Loom from Brooklyn, which the band's own bio says ended in 2016. The 2025 Compost Heap recording credits The Looms separately. [Review label](http://localhost:3000/review/01a2436d-ac5e-72ad-8a33-8427bf3d323c)
- **The Mangos.** A 1986 Chicago Metro set and a 2008 show at The Brick Moose Lodge offer no shared lineup beyond the name. [Review label](http://localhost:3000/review/01a2436d-ac5f-7362-b4c0-dc49023dfd6d)
- **The Shivers.** The Links Club in 1996 and The Shew in 2024 could be different acts. The name alone does not link the bands. [Review label](http://localhost:3000/review/01a2436d-ac5f-7c7c-80e4-57950d5162de)
- **The Space Heaters.** The Florida and Tahoe recordings are not tied to each other or to the native Spaceheaters artist by lineup or date. [Review label](http://localhost:3000/review/01a2436d-ac60-7a74-abc6-11a43fc89a0c)
- **The Spare Tire Band.** Two recordings are billed to Spare Tire Band and two to The Spare Waltz. The evidence does not connect the lineups. [Review label](http://localhost:3000/review/01a2436d-ac60-7644-a0b6-3a6826ca4c18)
- **The Tubs.** The 2016 New York tape predates the formation of the Welsh band that appears on the 2025 Midlands recording. [Review label](http://localhost:3000/review/01a2436d-ac60-7475-86c8-7cc866a13cca)
- **Time.** Both venues fit the Denver rapper called Time, but the titles do not identify him or link the two dates. [Review label](http://localhost:3000/review/01a2436d-ac60-7215-82ff-9b0293978424)
- **Tom Paxton, Arlo Guthrie, Peter Paul & Mary.** Both titles credit multiple performers at a Dave Van Ronk tribute. The titles do not establish one billed ensemble or which performers appear on each tape. [Review label](http://localhost:3000/review/01a2436d-ac5f-7f6c-97c1-5abb83cfa778)
- **Tommy the Beard.** The titles describe Kitzbuhel Sessions, without identifying Tommy the Beard as the act or establishing a different shared performer. [Review label](http://localhost:3000/review/01a2436d-ac5f-7d6b-a91b-0f346e673576)
- **Walrus.** The Garcia's and Prescott Park bookings do not establish the same Walrus. The recordings have no shared lineup evidence. [Review label](http://localhost:3000/review/01a2436d-ac60-73e9-9dc5-15df8b4c5ba7)
- **Z-Man.** The name is used on a Tahoe tape, a recurring Georgia jam, and a recording explicitly billed to Mutant County Line. [Review label](http://localhost:3000/review/01a2436d-ac5f-7259-b3de-a20303a04d0d)
- **Z-Man Jam.** The Sandy Springs and Roswell recordings use the title of a home jam without identifying a stable lineup. The related possessive label remains open for the same reason. [Review label](http://localhost:3000/review/01a2436d-ac60-7ffc-be96-b0aa4d8005fd)
- **Z-Man's Jam.** The private-home series uses a recurring jam title. The tapes do not establish whether that names a stable act. [Review label](http://localhost:3000/review/01a2436d-ac60-7dcc-ba51-56652f0ca2e4)
