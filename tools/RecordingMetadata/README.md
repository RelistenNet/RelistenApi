# Inspect one archive.org recording or seed the recording cache

To see the provider JSON, decoded notes and parser result together, run

```sh
dotnet run --project tools/RecordingMetadata -- extract IDENTIFIER --include-input
```

The default parser makes no model request. Adding `--method combined` uses `OPENAI_API_KEY` and optionally `OPENAI_MODEL`. An incomplete download stops the combined run before it can incur a charge. This inspection command has no catalog context. Only [ingestion](../../docs/ingestion/recording-notes.md) applies publication rules and existing song matches.

## Seed the extraction cache before the first refresh

Obtain the private `recordings-v1.gz` and `recordings-v1.gz.sha256` from the operator who prepared the backfill. The initial bundle uses `gpt-6-luna`. It contains recording evidence and model replies. Keep both files outside the repository. With migrations 35–37 applied, set `DATABASE_URL` to the destination catalog and `CACHE_DIR` to the directory containing the two files. From the repository root run

```sh
(cd "${CACHE_DIR:?Set the cache directory}" && shasum -a 256 -c recordings-v1.gz.sha256) &&
  dotnet run --project tools/RecordingMetadata -- import-cache "$CACHE_DIR/recordings-v1.gz"
```

The command streams gzip-compressed JSON Lines. Each entry identifies an artist slug, provider name and upstream recording identifier. It carries a fingerprint and complete proposal, a request key and paid reply, or both. The importer looks up the destination source UUID. It never transfers publication receipts or retry state, changes listener rows or calls the model.

Compare the number matched with the destination catalog size. Missing matches can be new recordings or changed identifiers. A restart preserves committed batches of 500. Existing results, failures and publication receipts win. An existing reply can gain a proposal only if both the request key and the reply text match.

[Queue the recordings for the normal refresh](../../docs/ingestion/recording-notes.md). The worker verifies each proposal against the current provider input and extraction settings before using it.

## Load paid replies when no extraction cache is available

Set `DATABASE_URL` to the destination catalog after migration 35. Run each command with its own private cache directory and one or more manifests, oldest first.

```sh
dotnet run --project tools/RecordingMetadata -- import-replies archive.org "$ARCHIVE_CACHE" "$ARCHIVE_MANIFEST"
dotnet run --project tools/RecordingMetadata -- import-replies phish.in "$PHISH_CACHE" "$PHISH_MANIFEST"
```

Each manifest is JSON Lines with an `identifier` and a 64-digit hexadecimal `key` or `requestKey`. The last key for an identifier wins. The cache holds serialized model replies in `replies/<key>.json`. The loader resolves the provider and identifier in the destination catalog, skips existing replies and leaves listener fields alone. Only a matching request key lets ingestion reuse a reply.
