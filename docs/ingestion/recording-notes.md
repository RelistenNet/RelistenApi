# Stage recording metadata without publishing

Apply migrations 35–37 before enabling extraction. Set `RecordingMetadata__Mode=Parser` on the importing host and leave all publishing switches off. The default mode is off. Each selected recording gets a proposal in `source_recording_metadata.result`. To check what listeners actually get, read `sources`, `source_tracks` and `source_sets`. A proposal can contain changes that never publish.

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

Each switch defaults to off. Prefix the field below with `RecordingMetadata__Publish` to enable it, for example `RecordingMetadata__PublishTitles=true`.

| Field | Publication rule |
|---|---|
| `Taper`, `Transfer`, `Source`, `Lineage` | Fill blank credits and signal paths with cited readings. `PublishCredits` supplies the default for all four. An individual setting wins. |
| `Titles` | On archive.org, fill placeholders, clean filenames and expand supported medleys. Keep a song already named unless the sheet places it elsewhere and file codes or durations support the correction. Run the song matcher before publication. Protect the order and multiplicity of existing song links. |
| `Sets` | On archive.org, jump to headings linked to files by duration, file code, numbering, title or a model placement. The source notes decide. Another recording can disagree. |
| `Venue`, `Location` | Resolve a missing name or location to an existing venue for this artist. Require a unique identity in a recognized locality. Preserve known values. When both fields are missing, both switches must be on because the source has one venue reference. |
| `RecordingType` | Set an unknown type to a cited SBD, AUD, Matrix or FM reading. |
| `Soundboard` | Correct the flag in either direction. SBD and Matrix count because a board feed contributes to the recording. AUD and FM do not. An unknown type leaves the flag alone. |
| `Equipment`, `MicPosition`, `Mix`, `Issues` | Publish each supported detail with its source, line and excerpt. |

Phish.in owns its titles and sets. A human song ruling holds back new playback edits for the recording. The printed setlist stays in the proposal. See the [set audit](../design/2026-12-18-recording-notes.md#step-5-does-the-jump-follow-this-recordings-notes).

The source API exposes `recording_type` and `recording_details`. Each of `equipment`, `mic_position` and `mix` contains a value and evidence. Each entry in `issues` contains a kind, description and evidence. A line number of zero identifies structured metadata. The existing soundboard filter still uses `is_soundboard`. Microphones near the soundboard are audience audio. An all-audience blend remains AUD. A short audience patch on a board tape leaves it SBD.

## Freeze or roll back

Turning off publication or extraction keeps published changes on unchanged recordings. Changed audio or notes can invalidate them. Isolate the importing host from unrelated work before rolling anything back. Set `RecordingMetadata__RollbackEquipment=true` to withdraw equipment, for example. Use the same pattern for any field above. Rolling back either half of a jointly filled venue reference restores the original reference. `RecordingMetadata__Rollback=true` withdraws all owned changes. Rollback wins for **every recording the host processes**. Reimport only the affected items, check their rows and unset the rollback flags. Retain the paid replies.

A cited venue alias can confirm the artist’s existing show venue when the alias resolves to exactly one canonical venue in the same town. The source then displays the show’s name, which can differ from the name at the time of the recording. When only the location is missing, a cited town can resolve rows with the same literal venue name and different spellings of that town, provided none has a conflicting canonical identity. Neither rule creates a venue or borrows another artist’s row.

A source venue can change which venue the show displays. Rebuilding groups by artist and date. It chooses the setlist venue first, then the highest source venue ID. Compare those choices before publishing. After a direct backfill, refresh the affected shows and run venue matching for their artists and song matching for the artists with song lists. A direct write skips the normal workflow steps.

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
