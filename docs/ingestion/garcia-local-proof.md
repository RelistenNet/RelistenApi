# Jerry Garcia in the development catalog

Use the [same Metro connection](collections-local-proof.md#local-setup) as Aadam and Taper’s Section. Open **Artists → View All → Jerry Garcia Collection → 1975**. Legion of Mary and Jerry Garcia Band each have 29 shows that year.

Turn off **Relisten → Settings → Autoselect Primary Source**. Try [Legion of Mary on February 14](http://127.0.0.1:3823/api/v4/shows/show_73qbdg3m115gze4zarfax7q9za) with one source and [Jerry Garcia Band on September 20](http://127.0.0.1:3823/api/v4/shows/show_1vdwrw02f6mw95zdjs3ah4b209) with two. Switch to **2026** for [JGB on February 27](http://127.0.0.1:3823/api/v4/shows/show_5yp378arsh4r1bkdd0c56dardh). Tap JGB in the collection’s artist list to reach its own page. JGB retains its existing search-only visibility in the main catalog.

The first track of each recording in those three examples returned MP3 audio. The picker and playback still need a simulator check.

## Which recordings went to each artist?

The family has **1,291 shows and 2,134 sources with active tracks** across 54 years. Its nine artist slugs select shows. Archive tags play no part in that selection. The API hides the family when a catalog lacks a member or a slug resolves to multiple artists.

| Performing artist slug | From the Jerry label | Other sources | Distinct shows |
| --- | ---: | ---: | ---: |
| `jerry-garcia-band` | 1,117 | 0 | 579 |
| `jgb` | 0 | 483 | 377 |
| `jerry-garcia` | 228 | 0 | 158 |
| `merl-saunders-jerry-garcia` | 112 | 0 | 74 |
| `legion-of-mary` | 82 | 0 | 33 |
| `reconstruction` | 35 | 0 | 27 |
| `old-and-in-the-way` | 31 | 6 | 19 |
| `garcia-grisman` | 33 | 0 | 17 |
| `jerry-garcia-acoustic-band` | 7 | 0 | 7 |
| **Total** | **1,645** | **489** | **1,291** |

Of 1,649 Archive IDs labeled Jerry Garcia on December 16, 2026, 1,645 imported once each under the intended local credit. Three had no VBR MP3 and one had an incomplete date. JGB’s own listing supplied 483 recordings with active tracks out of 489. The [ten skipped items](garcia-skips.csv) include the six JGB items without a VBR MP3.

An active track in the catalog does not guarantee that Archive will serve it. On December 16, Archive still listed two Jerry Garcia Band recordings whose first tracks returned HTTP 404 and whose metadata responses were empty. Both remain in the catalog. They are `jg75-09-18.108270` and `jg75-12-31.008664` (identifier prefixes).

## Where the Jerry Garcia label is provisional

The Jerry Garcia row includes **78 Garcia and Kahn tapes and 27 New Riders of the Purple Sage tapes**. Those acts fall outside the nine selected artists. Another 23 items have mixed or conflicting acoustic and electric credits. The number of solo performances is unknown.

The [local credits](garcia-recording-credits.csv) contain the two approved label answers and 1,418 item assignments. The [other 231 IDs](garcia-default-credits.csv) retain the Jerry label, with a reason per tape. These are local judgments based on billing, notes, lineups and corroborating recordings. An identifier alone can conflict with the notes. Before a production import, decide whether to give the duo and New Riders their own credits and which of their shows belong on this page.

## What changed in `relisten_db`

The development catalog already credited all 1,645 imported Jerry tapes to Jerry himself. A normal refresh leaves existing recordings with their original artist. A separate first import into `relisten_garcia_proof` established the intended credits before the local move. That database is no longer needed to browse.

The one-time local move reassigned 1,417 recordings, kept 228 under Jerry, and added two JGB recordings from October 30 and 31, 2026. The combined catalog matches the first import for all 2,134 recording IDs from Archive, including the performer, date, venue and active track count for each.

The move preserved numeric database IDs. Public IDs depend on the artist, so the affected recordings, sets, tracks and shows have new IDs. The local database had no saved favorites, playlist entries or plays referencing the affected Jerry recordings. A targeted refresh of the February 14 Legion of Mary tape preserved the updated IDs. The Aadam and Phish recordings, show associations and track IDs matched the pre-move snapshot.
