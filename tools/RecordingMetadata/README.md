# Inspect one archive.org recording or seed the reply cache

To see the provider JSON, decoded notes and parser result together, run

```sh
dotnet run --project tools/RecordingMetadata -- extract IDENTIFIER --include-input
```

The default parser makes no model request. Adding `--method combined` uses `OPENAI_API_KEY` and optionally `OPENAI_MODEL`. An incomplete download stops the combined run before it can incur a charge. This inspection command has no catalog context. Only [ingestion](../../docs/ingestion/recording-notes.md) applies publication rules and existing song matches.

## Load paid replies before a combined import

Set `DATABASE_URL` to the destination catalog after migration 35. Run each command with its own private cache directory and one or more manifests, oldest first.

```sh
dotnet run --project tools/RecordingMetadata -- import-replies archive.org "$ARCHIVE_CACHE" "$ARCHIVE_MANIFEST"
dotnet run --project tools/RecordingMetadata -- import-replies phish.in "$PHISH_CACHE" "$PHISH_MANIFEST"
```

Each manifest is JSON Lines with an `identifier` and a 64-digit hexadecimal `key` or `requestKey`. The last key for an identifier wins. The cache holds serialized model replies in `replies/<key>.json`. The loader resolves the provider and identifier in the destination catalog, skips existing replies and leaves listener fields alone. Only a matching request key lets ingestion reuse a reply.
