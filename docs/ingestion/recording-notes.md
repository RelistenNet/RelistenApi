# Enrich recordings before matching songs and venues

The importer reads the provider response, fills eligible gaps from this recording’s notes and saves the result through the usual source, venue and playback services. Normalization then identifies songs and venues for artists with matching enabled. An unmatched venue can still appear by its imported name.

## Stage the first import

Apply migrations 35–37 before enabling extraction. On the importing host, set `RecordingMetadata__Mode=Parser` or `Combined` and leave publication off. **Use store-only mode on unpublished sources.** On a previously enriched source, reimport with a field off restores the provider value for that field.

Temporal and Hangfire use the same policy. archive.org discovery selects changed items and due retries. A switch change alone does not select historical items. Phish.in checks the notes of listed shows. Inspect `source_recording_metadata.result` for proposals and evidence. Compare `sources`, `source_tracks` and `source_sets` to see what listeners get.

Combined mode can spend money. To reuse paid replies, first follow the [cache import instructions](../../tools/RecordingMetadata/README.md). A matching proposal skips extraction. Changes to the input, completeness, extractor, title parser, vocabulary or model invalidate it. A saved reply can still serve an identical model request.

## Choose fields to publish

Each switch defaults to off. Prefix a field below with `RecordingMetadata__Publish`, for example `RecordingMetadata__PublishVenue=true`.

| Field | What changes on reimport |
| --- | --- |
| Taper, Transfer, Source, Lineage | Fill blank credits and signal paths with cited values. Credits enables all four unless an individual switch overrides it. |
| Venue, Location | For archive.org artists with per-source venues, fill blanks and Unknown values. A venue identical to coverage also counts as missing. The importer looks up or creates the ordinary artist venue. |
| Titles, Sets | For archive.org only, use supported file placements and divisions from the recording. Keep moderator and user song rulings, and protect existing song matches. The printed setlist stays in the proposal. |
| RecordingType | Expose SBD, AUD, FM, Matrix or unknown. |
| Soundboard | SBD sets the flag. AUD and FM clear it. A Matrix with a board feed sets it, an audience-only mix clears it and an unspecified mix retains the provider flag. |
| Equipment, MicPosition, Mix, Issues | Include each detail with its citation in the API’s recording_details. |

Phish.in owns its venues, titles and sets. A show uses a known venue in preference to Unknown. Curator rulings, Phish.in and setlist venues take precedence over a tape majority. Mapped spellings vote together for artists with venue matching. Otherwise each name and location pair gets one vote per tape. Ties favor a location, then the current venue, then the lowest venue ID.

## Recover or roll back

A failed model request falls back to the parser. When a sheet download fails, a prior complete reading can still serve the same provider input. Check `failure`, `attempts` and `retry_at` for the retry state. Discovery retries after 15 minutes and two hours, then stops for that fingerprint. A storage failure rolls back the optional write and lets the provider import continue.

Before rollback, save the target identifiers from the publication receipts.

```sql
SELECT s.artist_id, s.upstream_identifier, m.applied
FROM source_recording_metadata m JOIN sources s ON s.uuid = m.source_uuid
WHERE m.applied IS NOT NULL;
```

Snapshot the listener rows first if you need an exact historical restore. To keep venue fills and remove locations, leave extraction and `RecordingMetadata__PublishVenue=true` enabled and set `RecordingMetadata__PublishLocation=false`. Turn off extraction to restore all provider fields.

Target an archive.org item by artist slug and upstream identifier. The Phish.in job processes the artist, so check **all** publication settings on that host before starting it.

```sh
dotnet run --project RelistenIngestionWorker -- --import=ARTIST_SLUG --item=UPSTREAM_IDENTIFIER
dotnet run --project RelistenIngestionWorker -- --import=phish --provider=phish.in
```

Check listener rows and run the usual rebuild and matching steps if the job skipped them.

Reimport uses the current upstream response. It can pick up newer provider data. It preserves later manual edits to published credits and moderated tracks. It does not delete unused venue rows, cached replies or curator rulings.
