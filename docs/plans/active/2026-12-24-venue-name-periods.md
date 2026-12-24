# Show the venue name in use on the concert date

The API and one-time correction are ready for local review. Production is unchanged. **Deploy migration 39 and update every venue worker before importing.** Older workers can turn a historical sponsor into the venue title or merge unrelated venues.

## What listeners see

Once clients select from `name_periods`, a fully dated 1995 show at MVP Arena reads “Knickerbocker Arena” and links to the same Albany venue. The venue page keeps its current title. Treat estimated boundaries as approximate years when displaying history.

## Reuse the normalized history

Keep [norm.venue_names](../../../Relisten.Normalization/Sql/013_norm.sql) as the sole history store and the existing admin venue page as the editor. Reuse the merged venue traversal in [norm.venue_name_on](../../../Relisten.Normalization/Sql/014_norm_ids.sql). Migration 39 shares [one selection rule](../../../Relisten.Normalization/Sql/039_venue_name_periods.sql) between admin and the API. No new history table, scheduled research or show column is needed.

For each surviving ID, collect official rows with at least one finite boundary. Split at every boundary. Prefer the surviving venue, then the closest merged record, then the most recent valid start. If distinct names still tie, leave that span empty. Coalesce adjacent equal labels and preserve returns to earlier names. Keep entirely undated aliases in discovery only.

Load periods in batches in [CatalogVenueMetadataReader](../../../RelistenApi/Services/Catalog/CatalogVenueMetadataReader.cs). Preserve the existing distinct discovery names. Expose sorted REST `name_periods` and GraphQL `namePeriods` through [V4CatalogProjection](../../../RelistenApi/Models/Api/V4/V4CatalogProjection.cs), including embedded venues. Document the rule in the [catalog contract](../../api/README.md).

Clients select from `artist_venue.venue.name_periods` using the complete local show date. Include `valid_from` and exclude `valid_to`. Null means open in that direction. Use `venue.name` for an incomplete date, gap or empty list. Show approximate years in venue history. Keep the venue page title, IDs, imported data and show schema stable. Apply the same rule to normalized [performance results](../../../RelistenApi/Services/Catalog/CatalogPerformances.cs) after pagination, where clients receive only a venue string.

## Backfill scope and unresolved assignments

The December 24 snapshot covers 13,581 shows at 3,544 active venues. Using the existing dated names changes 1,241 labels compared with the canonical titles. After the import, 1,378 differ from those titles. **310 shows change between the two versions** because some corrections restore the canonical title and others replace one historical name with another.

| Local replay | Shows | Decision |
| --- | ---: | --- |
| Original historical corrections | 173 | Adjust 61 timelines, including Deer Creek in 2011 and 2019 and Denver before Ball Arena. Keep all 31 Albany dates as they are. |
| Oakland Auditorium and Kaiser | 56 | Preserve the room and parent IDs. Group them when browsing the complex. Use Oakland Auditorium Arena for 22 earlier shows and Henry J. Kaiser Convention Center for 34 later shows. |
| Electric Factory and Lupo’s | 4 | Keep each club’s history together across moves. Leave a gap between the original Electric Factory and its revival. Extend Lupo’s through 2016. |
| Oakland Arena | 66 | Move the Dead’s indoor shows to the arena. Keep the stadium dates on June 8, 1974, October 9–10, 1976, July 24, 1987 and May 27, 1989. |
| Philadelphia Spectrum | 9 | Move Phish’s 1995–2003 Spectrum shows. Use First Union in February 2003 and Wachovia in November. Leave the 2009 Wachovia Center shows alone. |
| Palace Theatre | 2 | Move the two JRAD shows from Salt Shed to St. Paul. |

The [period edits](../../../tools/VenueHistory/periods.tsv) cover 67 venues. [Research links](../../../tools/VenueHistory/research.tsv) support the estimates. The [77 assignments](../../../tools/VenueHistory/moves.tsv) use existing IDs and explicit show rulings. Imported observations stay intact.

The [review list](../../../tools/VenueHistory/review.tsv) is excluded from the import. Create or verify destinations for 16 shows (nine Highline, three Hippodrome, three New World and one Grandview). Investigate eight unsupported Dead attributions before clearing them so the matcher cannot recreate them. Have a moderator merge Daniel Island’s Credit One Stadium into Charleston’s record and verify Family Circle Stadium on all four 2013 shows.

For the 39 site reviews, keep festival browsing together at Infinity Downs/Oak Ridge and retain Compton Terrace. Keep the Charlotte Coliseums and Spokane’s old and new arenas distinct. Check Charlotte’s three pre-1988 dates and Spokane’s 1980 show before moving them. Leave Moody and Terminal West alone. Track the six dates with multiple performances separately. This import makes no assignments for them.

## Rehearse, apply and undo

1. Set `DATABASE_URL` to a writable local catalog copy. Run `dotnet run --project tools/VenueHistory -- preview`. Preview can load the migration inside its transaction and always rolls back. On the original snapshot expect 201 period inserts/deletes, 41 retained spellings and 77 moves. The tool checks [concert labels](../../../tools/VenueHistory/targets.tsv) and every destination name and simulates title refresh and twin merging before and after the edits. It also checks that the matcher recognizes the same spellings for each edited venue.
2. Deploy the migration, API and all normalizers. Verify venue detail and embedded responses, GraphQL, performance strings, cache validation and venue list latency. Workers exclude official names written by `concert-history@1` from automatic matching and prevent them becoming canonical titles. The first rehearsal exposed six additional merges without this protection.
3. Preview again on the target. Each command takes and releases the `norm-venues` lock independently. After approval, run `dotnet run --project tools/VenueHistory -- apply` with the target connection. Save the printed run UUID. One transaction includes the audit trail, edits and artist-venue refresh. A stale timeline, protected edit, wrong destination label or additional simulated merge or rename aborts the batch. Review conflicts and retry. Already applied changes are skipped.
4. To undo, run `dotnet run --project tools/VenueHistory -- revert RUN_UUID MODERATOR_UUID` with the actual moderator ID. Any skipped reversal aborts the whole rollback to protect later edits. Reconcile those conflicts manually before retrying. Keep worker protections deployed while the data remains. Clients can independently return to displaying `venue.name`.
