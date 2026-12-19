# Preview recording metadata

## Phish.in taper notes

Phish.in already supplies the track titles, order, sets and venue. The `phishin` command reads only the recording notes for each source and emits recording details and citations. It never rewrites a catalog. The soundboard and remaster flags belong to the importer.

From the repository root, connect `psql` to the intended Relisten catalog and choose a private working directory. Keep the export private because the original notes may include contact details.

```sh
umask 077
work=$(mktemp -d)
dotnet build tools/RecordingMetadata &&
  psql -XqAt -v ON_ERROR_STOP=1 -f tools/RecordingMetadata/phishin.sql > "$work/sources.jsonl" &&
  dotnet run --no-build --project tools/RecordingMetadata --no-launch-profile -- \
    phishin "$work/sources.jsonl" > "$work/results.jsonl"
```

For a combined preview add `--method combined --cache "$work/cache" --budget-usd AMOUNT` to the command after the input filename. Use the cumulative ceiling for that directory. Replace the budget option with `--offline` for a replay. Each complete combined row contains both `parser` and `recording` (the combined proposal). A field repeated in both counts once. Check each citation against the original notes. Existing structured credits take precedence over an extracted alternative.

Check the exit status and match source UUIDs against the export before using any results. A `noNotes` row needs no request. A `filtered` or `longLine` row needs input review. A `parserOnly` row lacks a usable model reply. The latter three conditions return a nonzero exit. A budget stop or interrupted run can leave a partial file. Retry with the same cache and a new output file. Keep results tied to the exported revision, especially when two catalogs have different notes for the same ID.

## An archive.org recording

Give the tool one archive.org identifier. It returns one [RecordingResult](../../Relisten.Normalization/Recordings/RecordingResult.cs) in playback order. Neither extraction nor comparison writes to a catalog. Run the examples from the repository root with .NET 10.

For a backfill, [build a portable preview and check it against a fresh target export](catalog-preview.md). This lets you run locally and keep the result for production.

## Inspect one tape

```sh
dotnet build tools/RecordingMetadata
dotnet run --no-build --project tools/RecordingMetadata -- \
  extract wsp2000-08-06.481.m248.hhb --include-input --cache /tmp/recording-cache \
  > /tmp/panic.json
```

`--include-input` puts the result next to the identifier, relevant archive.org metadata and files, decoded documents and any warnings. The input view omits unrelated fields and filters contact details. Keep the cache private. It contains raw responses.

Check file 4. The archive.org description lists “This Part Of Town” after “Ophelia.” Line 9 of `wsp2000-08-06.1569.txt` puts “Blackout Blues” between them. This disc has eight files and the same number of songs in the sheet. The parser proposes this change, shown here with selected fields.

```json
{
  "position": 4,
  "file": "wsp00-08-06d1t4.mp3",
  "originalTitle": "wsp00-08-06d1t4.mp3",
  "title": "Blackout Blues",
  "action": "FillGap",
  "support": {
    "confidence": "Likely",
    "reason": "This set or disc has the same numbered files in the same order."
  }
}
```

- `tracks` shows what would play. Positions start at 1. `parts` keeps individual songs and transitions within one file. `ReadFilename` extracts an existing name. `FillGap` supplies a missing one. `ExpandMedley` replaces a generic medley label with its full chain.
- `sets` gives the file where each section starts. `setlist` preserves printed order even when a song has no safe file link. `review` holds conflicts with meaningful titles or other source fields.
- `venue` and `location` are candidates for normalization. `recording` holds credits, equipment, location within the venue, signal chain and reported issues. Follow `evidence.source` to the named document or metadata field. `Exact` and `Likely` describe what supports an inference. Neither gives a measured probability.

The default `parser` needs only archive.org access. `--method combined` adds one structured Luna response. `--method luna` uses that same response with the evidence checks and without the deterministic sheet proposals. Both send the selected material to the configured provider. Set `OPENAI_API_KEY` for live requests. `OPENAI_MODEL` defaults to `gpt-6-luna`. `--metadata-only` omits attachments.

## Use Relisten’s artist catalog

With `DATABASE_URL` set to the intended catalog, export the current song IDs and [artist aliases](../ImportSongAliases/README.md). Re-export after a curator changes a name.

```sh
dotnet run --no-build --project tools/RecordingMetadata -- export-artists > /tmp/songs.jsonl
dotnet run --no-build --project tools/RecordingMetadata -- \
  extract wsp2000-08-06.481.m248.hhb --cache /tmp/recording-cache \
  --artists /tmp/songs.jsonl --offline
```

Single-item extraction needs one unambiguous artist name match. Batch comparison uses Relisten artist IDs. With no match, text extraction still works, but the tool cannot attach canonical song IDs. Keep the vocabulary and IDs from the same database.

## Compare the same files with and without sheets

Save this one-line example as `/tmp/tapes.jsonl`. Use one row per distinct archive.org identifier. The optional `reference` records what a reviewer found before seeing the predictions.

```json
{"identifier":"wsp2000-08-06.481.m248.hhb","artistId":5,"showId":195303316,"reference":{"sample":"Panic","titles":{"4":"Blackout Blues"},"starts":[10,21],"completeSets":true}}
```

To see what would change in Relisten, replace the example manifest with a read-only export. Connect `psql` to the catalog you want to check. Select one recording UUID per archive.org identifier. Add `-v production=true` only for a production export. It labels the snapshot and does not select the database.

```sh
psql -XqAt -v ON_ERROR_STOP=1 -v sources='{UUID1,UUID2}' \
  -f tools/RecordingMetadata/review-context.sql > /tmp/tapes.jsonl
```

Run the comparison with either manifest. Keep the export and the served review private.

```sh
dotnet run --no-build --project tools/RecordingMetadata -- \
  compare /tmp/tapes.jsonl --artists /tmp/songs.jsonl --pair \
  --cache /tmp/recording-cache --out /tmp/recording-review
```

**Changes** compares the selected result with the recording at export time. Open a track to compare the MP3 title, original file title and filename with the saved label. A filename cleanup changes the display title only. **Source** shows each structured archive.org tag, the text each method read and the values on the recording, show and normalized venue. When playback cannot be verified, inputs have warnings or the export is missing, inspect the item evidence separately. Refresh the export and replay with `--offline` before relying on a comparison.

**Inputs and methods** separates where a fact appears from how we found it. The JSON includes free text in `metadata.description` and `metadata.notes`. The parser can find a credit there even with text attachments turned off. Luna can read the same line. Agreement on that line counts as one new credit.

A recording that supplies its own venue or location can fill a recording gap even if the show already has that value. **Matches the show** includes these cases. **Place missing from show** finds recording proposals where the show also lacks that value. The show stays unchanged. Neither filter includes disputed values. The comparison never supplies missing facts to extraction or authorizes a catalog update.

Serve the output directory over HTTP and open `index.html`. Use **JSON** for the structured result. The [reference fields](Benchmark.cs) let you distinguish genuine gaps from names already present in filenames (`filenameTitles`), cases to leave unnamed (`keepUnnamed`), later set starts (`starts`) and native openers (`native`). Mark `completeSets` only after checking every later jump. An empty complete list means the tape has none. `hideTitles` adds a separate trial with file titles and identifying filename text hidden.

**Comparing transfers.** Give recordings of one performance the same positive `artistId` and `showId`. [ShowEnricher](../../Relisten.Normalization/Recordings/ShowEnricher.cs) compares their independent combined results. The fourth result cites the other identifier when it adds evidence. Further transfers cannot inherit those additions. Native sections such as Phish.in stay outside the matcher.

**Replay and failures.** A paired run uses at most two different model inputs per recording, four with hidden titles. Use `--offline` to replay the same cached inputs and responses with no network. Keep the same model name and cache, and give each comparison a new empty `--out`. Use a new cache to fetch a newer archive.org revision.

Missing or unreadable sheets produce warnings and allow partial extraction. A missing required response, invalid item or failed trial exits nonzero. Check `failures` in each generated `catalog.json` before interpreting totals. A one-sided success stays visible but cannot act as a comparison tape in either half. Retry with the same cache and a new output directory to request only missing or invalid responses. Keep the cache outside the served directory.

See the [evaluation and proposed rollout](../../docs/design/2026-12-18-recording-notes.md) for results and the limits of these checks.
