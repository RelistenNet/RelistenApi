# Stage recording metadata without publishing

Apply migration 35 before enabling extraction. Set `RecordingMetadata__Mode=Parser` on the importing host and leave all publishing switches off. The default mode is off. Each selected recording gets a proposal in `source_recording_metadata.result`. To check what listeners actually get, read `sources`, `source_tracks` and `source_sets`. A proposal can contain changes that never publish.

Temporal and the legacy importer share these rules. Ordinary archive.org discovery still selects changed items and due retries. Enabling a switch does not scan historical recordings. Target the recordings you want to revisit. Phish.in checks the notes when processing each listed show.

## Reuse paid replies

Set `DATABASE_URL` to the intended catalog. Run each command with its own reply directory and manifests, oldest first.

```sh
dotnet run --project tools/RecordingMetadata -- import-replies archive.org "$ARCHIVE_CACHE" "$ARCHIVE_MANIFEST"
dotnet run --project tools/RecordingMetadata -- import-replies phish.in "$PHISH_CACHE" "$PHISH_MANIFEST"
```

The loader resolves each provider and identifier in the target catalog. It leaves existing replies and listener fields alone. Keep the original cache and manifests private for reuse on another catalog.

`RecordingMetadata__Mode=Combined` checks the saved proposal first. The fingerprint covers the input, completeness, extractor and title parser versions, vocabulary and model. If the proposal is stale, ingestion can still reuse a reply for the exact model request. A miss can spend money when the host has a model key. Leave the key unset for a local cache-only check. A model failure falls back to the parser.

## Choose listener changes independently

| Switch | What can change |
|---|---|
| `RecordingMetadata__PublishCredits=true` | Both providers can fill missing taper, transfer credit, audio source and lineage. |
| `RecordingMetadata__PublishTitles=true` | archive.org can fill gaps, recover a name from a filename or expand a supported medley. |
| `RecordingMetadata__PublishSets=true` | archive.org can split a recording at headings linked to its files. |

Human song rulings hold back new playback edits for the recording. Phish.in owns all its titles and sets. A disagreement with another recording never vetoes a heading on archive.org. See the [set audit](../design/2026-12-18-recording-notes.md#step-5-does-the-jump-follow-this-recordings-notes).

## Freeze or roll back

Turning off publication or extraction keeps published changes on unchanged recordings. Changed audio or notes can invalidate them. The importer compares playback identity and rechecks new evidence before applying a replacement.

To withdraw all three kinds of fills, isolate the importing host from unrelated imports, set `RecordingMetadata__Rollback=true`, reimport only the affected recordings and unset it. Rollback takes precedence over the other settings for **every recording the host processes**. It withdraws owned changes, preserves later edits and leaves cached results available. There is no per-field rollback. Check the catalog rows after the import.

## Diagnose a missing enhancement

```sql
SELECT s.upstream_identifier, m.failure, m.attempts, m.retry_at,
       m.result IS NOT NULL AS has_proposal, m.applied
FROM sources s LEFT JOIN source_recording_metadata m ON m.source_uuid = s.uuid
WHERE s.uuid = :source_uuid;
```

`applied` records ownership and the native credit baseline. A nonempty receipt alone does not imply a listener change. Incomplete sheets withhold new edits. The first failure schedules another attempt after 15 minutes, the second after two hours. After the third failure, the same failed model request remains on hold. A changed fingerprint can start a new series. For a corrected key with unchanged input, reset the affected row’s attempts to zero and retry time to now before reimporting.

A missing table or rejected metadata write leaves the provider import running. Check worker warnings because a failed write cannot record its own retry. Repair storage and reselect the item. A transaction that never commits can lose a newly purchased reply.

## What the notes could tell us

Readers saw the notes before seeing the proposals. Each provider contributed 100 recordings and four fields per recording. Phish.in had 400 gaps. On archive.org, 315 fields already had structured tags, leaving 85 gaps. A useful answer could be partial. A reader could verify what the notes said, but could not independently verify the taper's account.

| Provider and field | Gaps before extraction | Useful proposals | Misleading or uncertain | Still blank, answer in notes | Still blank, no clear answer |
|---|---:|---:|---:|---:|---:|
| Phish.in taper | 100 | 51 | 2 | 7 | 40 |
| Phish.in transfer credit | 100 | 45 | 1 | 9 | 45 |
| Phish.in audio source | 100 | 89 | 2 | 8 | 1 |
| Phish.in lineage | 100 | 85 | 4 | 9 | 2 |
| archive.org taper | 16 | 3 | 1 | 1 | 11 |
| archive.org transfer credit | 29 | 2 | 0 | 1 | 26 |
| archive.org audio source | 16 | 8 | 0 | 4 | 4 |
| archive.org lineage | 24 | 7 | 1 | 7 | 9 |

The next place to improve is signal paths. Readers found evidence in 17 of 20 remaining Phish.in source and lineage gaps and 11 of 24 on archive.org. For credits those counts were 16 of 101 and 2 of 39.

Of 301 initial proposals from the parser and Luna together, readers marked eight misleading and three uncertain. On Phish.in recording 448, a credit after the patch instructions identified the taper of the repair. On [this archive.org recording](https://archive.org/details/phish1998-11-25.cm300cp4), the credit included “Official Taper Section.”

Replaying the same examples through the revised field checks retained 261 useful Phish.in values and 21 archive.org values, including the cleaned credit. The checks withheld the other seven misleading values, all three uncertain ones and nine useful ones. These examples guided the fixes. Use a new sample to estimate accuracy.
