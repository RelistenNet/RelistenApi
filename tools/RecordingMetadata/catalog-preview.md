# Prepare a recording preview for a destination catalog

Build the preview locally from a read-only export. For production, use the production source UUIDs, track order and song vocabulary. Two catalogs can share an archive.org download and a Luna response even when they need different proposals. Only the compressed preview needs to travel. Nothing here changes a catalog.

## Export one group of complete shows

From the repo root, set `DATABASE_URL` for the tool and the usual libpq settings for `psql` to the **same read-only catalog**. Use a private directory with space for archive.org downloads, the response cache and the package. For scale, the private cache used 5.8 GiB after roughly 294,000 identifiers. A compressed preview of 87,678 sources took 125 MiB. Allow extra space for exports and retries. Live collection and backfill check periodically for less than 2 GiB free.

```bash
set -o pipefail
umask 077
dotnet build tools/RecordingMetadata
recordings() { dotnet run --no-build --project tools/RecordingMetadata -- "$@"; }
export_recordings() {
  psql -XqAt -v ON_ERROR_STOP=1 -v buckets=100 -v bucket="$1" \
    -f tools/RecordingMetadata/catalog.sql | gzip > "$2.tmp" || return 1
  mv "$2.tmp" "$2"
}
mkdir -p "$HOME/recording-preview"
work="$HOME/recording-preview"
export_recordings 0 "$work/0.jsonl.gz" &&
  recordings export-artists > "$work/songs.jsonl"
```

[The export](catalog.sql) assigns shows to buckets by show ID. Start with bucket 0. To cover the catalog, use 0 through 99 with the same bucket count, one at a time. Each contains all archive.org transfers of its shows. For one tape you can instead pass `-v identifiers='{wsp2000-08-06.481.m248.hhb}'` to `psql` without either bucket option. That limits the other transfers available for comparison.

## Collect once per archive.org identifier

For a parser-only preview, skip to [Build the preview](#build-the-preview). For a large combined run, collect the JSON and text files while Luna processes completed items. The commands below require Bash, `jq`, `OPENAI_API_KEY` and a cumulative dollar limit in `LUNA_BUDGET_USD`. To process two catalogs, pass both compressed exports to `gzip -dc` in the first command. Keep the original, separate exports for the preview.

```bash
gzip -dc "$work/0.jsonl.gz" | jq -r '.identifier' | LC_ALL=C sort -u > "$work/ids"
attempts=$(mktemp -d "$work/snapshot.XXXXXX")
export OPENAI_MODEL=gpt-6-luna
export RELISTEN_COLLECTOR_AGENT='(gpt-6-luna)'
: "${LUNA_BUDGET_USD:?Set the approved limit for this cache}"
process_recordings() {
  local run
  run=$(mktemp -d "$attempts/run.XXXXXX") || return 1
  recordings collect "$1" --cache "$work/cache" --items-per-second 20 \
      2>"$run/collection.log" |
    tee "$run/collection.jsonl" |
    jq -r --unbuffered 'select(.ready) | .identifier' |
    recordings backfill - --cache "$work/cache" --workers 160 \
      --budget-usd "$LUNA_BUDGET_USD" >"$run/replies.jsonl" 2>"$run/model.log"
}
process_recordings "$work/ids"
```

The example targets up to 20 **new item downloads started** per second. The default is five. The collector ramps up, slows down on server errors and honors provider cooldowns. A public, checksummed attachment can come directly from a file server listed in the item's archive.org metadata. The collector checks the bytes before caching them. See [archive.org’s guidance for automated clients](https://archive.org/developers/bots.html).

Measure completions in `replies.jsonl`. Each successful row has `problem: null`. A row with `reused: true` needed no paid call. The 160 workers are a concurrency ceiling for a high-throughput account. Start with the default 12 when the model limit is unknown. Cached downloads can feed the workers much faster than the collection target.

**If Luna refuses a request or the budget runs out**, the command stops taking new work. Requests already admitted can finish and save replies. Ctrl+C cancels live requests. An incomplete `preview` won’t publish a package. A timeout or cancellation can leave an attempt billable. Keep `cache/luna-usage.jsonl` with the replies so the cap includes outstanding reservations. Run one paid process per cache.

**To resume the backfill**, check both logs and resolve the cause of the stop. Either process can stop before every item gets a row. Use the same cache and `attempts` directory for this snapshot and model configuration. The command below starts a new run for the identifiers without a recorded success. It reuses saved replies even if the process stopped before writing their rows.

```bash
jq -r 'select(.problem == null) | .identifier' "$attempts"/run.*/replies.jsonl |
  LC_ALL=C sort -u > "$work/completed"
LC_ALL=C comm -23 "$work/ids" "$work/completed" > "$work/missing"
if test -s "$work/missing"; then process_recordings "$work/missing"; fi
```

## Build the preview

```bash
recordings preview "$work/0.jsonl.gz" --artists "$work/songs.jsonl" \
  --cache "$work/cache" --method combined --offline --out "$work/0-preview.jsonl.gz"
```

For a parser-only run omit `--method combined`. Omit `--offline` too if the archive.org inputs have yet to be collected. Each preview needs a fresh output name. A complete file appears only after compression finishes. Keep every part of a single catalog together in its own directory.

- **Partial input** — Missing sheets defer the model request. The package retains the parser result and warnings. Failed extractions also give the command a nonzero exit. Recover the inputs and rebuild the affected shows.
- **Parser or normalization changes** — Re-export the vocabulary and replay offline. A changed model, prompt, schema or selected input generates a new request key. Only those cache misses need another call.

### Refresh one archive.org revision

A cache intentionally freezes the inputs. Start the affected shows in a new directory on the same volume. With both commands stopped, hard-link the existing usage journal so both snapshots share one cumulative limit. Reuse only the replies. The example uses Info-ZIP to exclude stale archive.org metadata from the private packs.

```bash
previous="$work"
work=$(mktemp -d "$previous/revision.XXXXXX")
mkdir -p "$work/cache/packs"
ln "$previous/cache/luna-usage.jsonl" "$work/cache/luna-usage.jsonl" || exit 1
if test -d "$previous/cache/replies"; then
  cp -R "$previous/cache/replies" "$work/cache/"
fi
for pack in "$previous"/cache/packs/*.zip; do
  test -f "$pack" || continue
  if unzip -Z1 "$pack" 'replies/*' >/dev/null; then
    zip -q -U "$pack" 'replies/*' --out "$work/cache/packs/${pack##*/}"
  fi
done
```

Use a new export and attempts directory. A matching reply is reusable even if a different field in archive.org changed. Run the same offline preview and destination checks.

## Check a fresh export

Copy the compressed package to a private staging location when ready. Check the transfer checksum and rerun the export for the same bucket on the destination. Verification needs the package and fresh exports only. The raw archive.org cache and API credentials stay on the workstation.

```bash
export_recordings 0 "$work/0-current.jsonl.gz" &&
  recordings export-artists > "$work/current-songs.jsonl" &&
  recordings verify "$work/0-preview.jsonl.gz" --against "$work/0-current.jsonl.gz" \
    --artists "$work/current-songs.jsonl" > "$work/0-checks.jsonl"
status=$?
printf 'Check exit %s\n' "$status"
```

Use one build, extraction method and model across all parts of a package. The verifier rejects mixed runs. An incomplete recording can still have a parser result with warnings in a combined run.

A zero exit means the entire scope matched. For a nonzero exit, read stderr before using the report. A damaged package, invalid export or unexpected error can interrupt the report. A completed check prints totals to stderr and one JSON line per source to stdout.

| Status | What to do |
| --- | --- |
| `current` | The recorded inputs still match the exported catalog. Check the proposed changes separately. |
| `changed` or `missing` | Preserve the destination. Inspect the source, track order, edits and grouping before retrying. |
| `absentFromPackage` | A destination source lacks a result. Check the bucket and export dates and regenerate that bucket. |
| `rematch` | The artist’s song catalog changed. Rebuild locally with the new vocabulary. |
| `held` | Read `problem`. The transfer differs from archive.org or has a human track decision. |
| `partial` or `failed` | Inspect `warnings` on the package row or the private error log. Recover the input before using the proposal. |
| `otherRecordings: recheck` | The comparison group changed. Recompute the show even if the previous pass added nothing from other recordings. An otherwise current item can still be reviewed independently. |

## Review individual proposals

Each compressed JSON line describes a show. Each entry in `sources` has a `sourceUuid` and an archive.org `identifier`. For playback file 4, `trackUuids[3]` identifies the destination track and `item.tracks[3]` gives the old and proposed names. `withOtherRecordings` is optional and records the separate result when another recording contributed. Use [the review command](README.md#compare-the-same-files-with-and-without-sheets) with the same cache and vocabulary to inspect the underlying inputs.

The preflight compares two catalog snapshots. It cannot see a later archive.org edit that Relisten has yet to ingest, or a write after the check. A future importer must repeat the relevant comparisons in the transaction that stages each result, preserve human choices and skip stale evidence. Keep the [alias import](../ImportSongAliases/README.md) separate.
