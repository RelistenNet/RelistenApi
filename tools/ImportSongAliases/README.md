# Import reviewed song names for an artist

Use [phish.json](phish.json) to teach Relisten that `PYITE` means “Punch You in the Eye” and `BTG` means “Bathtub Gin.” The file contains 64 spellings. It identifies songs by canonical name under the artist slug, so a different database can resolve its own IDs.

This is a one-time data change. [Recording analysis](../RecordingMetadata/README.md) can use the result independently of any rollout of track or set suggestions.

## Preview the destination

From the repository root, set `DATABASE_URL` through your normal secret provider. Confirm the target database before running the commands. Preview uses a read-only transaction.

```sh
dotnet run --project tools/ImportSongAliases -- preview tools/ImportSongAliases/phish.json
```

Check the target song for each alias. `tracks` counts distinct tracks with an open part to fill. A medley can appear under two spellings, so the individual counts may sum to more. `setlistSongs` counts unmapped imported songs. `reviewClosures` counts machine questions the batch can close. Previewing a replica can miss recent edits.

**Stop on a disagreement.** A missing or ambiguous target, a hold, or an alias assigned to a different song blocks the batch. Check the artist's current catalog before changing the file. For example, “Axilla II” follows Relisten's existing “Axilla (Part II)” mapping to “Axilla.” `SOAM` could mean either “Split Open and Melt” or “Scent of a Mule” and is deliberately absent.

## Apply once and verify

Deploy the shared matcher to all writers before importing. Older matchers can treat the new short names as candidates for typo correction. The new matcher uses the reviewed aliases only for exact normalized matches. Preview again on the writer and check the counts before applying.

```sh
dotnet run --project tools/ImportSongAliases -- apply tools/ImportSongAliases/phish.json
dotnet run --project tools/ImportSongAliases -- preview tools/ImportSongAliases/phish.json
```

Keep the apply report and its `run` UUID. Apply recomputes the plan under the artist lock and commits aliases, open track parts, imported song links, machine review closures and refreshed counts together. It leaves human decisions, resolved parts, raw titles and native sets alone. New tracks that arrive between preview and apply can change the totals.

After a timeout, preview again. With no intervening changes all four counts should be zero. A repeat apply then returns `run: null`. A transaction error rolls the batch back. A later curator edit takes precedence. Re-export the vocabulary for saved recording reviews. Catalog search picks up aliases on its next projection rebuild.

## Undo a batch

Run this on the same database. Supply the import run UUID and the UUID of the moderator performing the correction.

```sh
dotnet run --project tools/ImportSongAliases -- revert "$RUN_UUID" "$MODERATOR_UUID"
dotnet run --project tools/ImportSongAliases -- preview tools/ImportSongAliases/phish.json
```

The importer keeps the previous values of the track parts it fills because ordinary rematches omit derived rows from the change log. Revert restores those parts, aliases, imported song links and review decisions together, then refreshes song counts. If a later edit prevents restoration, the transaction rolls back. Review that edit before retrying. Never remove just the alias or delete every track that used it.

After an ambiguous timeout, find the completed run in `norm.runs`. The import note is `reviewed aliases for ARTIST_UUID` and a completed undo has the note `Revert reviewed aliases from RUN_UUID`. Verify the actor, timestamp and affected spellings in `norm.changes` before choosing a run. A second undo of the same run is refused.

Only batches with these receipts support the command. Older local experiments require a separate review. After undo, compare a fresh artist rematch for links made by subsequent runs and rebuild the catalog search projection.
