# Jerry Garcia in the development catalog

The Jerry Garcia Collection includes Jerry Garcia & John Kahn. New Riders of the Purple Sage have their own artist page. Adding that band to the collection would include its entire catalog, including shows without Garcia.

- **Jerry Garcia Collection → 1984**. [August 28](http://127.0.0.1:3823/api/v4/shows/show_4p6tgb9dcetphkkdk1rs9fd376) has both recordings of Garcia and Kahn at Wolfgang’s.
- **New Riders of the Purple Sage → 1971**. [February 18](http://127.0.0.1:3823/api/v4/shows/show_3r8jh4napmevh8tbq2c92f37jb) has four sources at the Capitol Theatre, including two formerly credited to Garcia.

Use the [same Metro connection](collections-local-proof.md#local-setup) as Aadam and Taper’s Section. Open **Artists → View All → Jerry Garcia Collection → 1975**. Legion of Mary and Jerry Garcia Band each have 29 shows that year.

Turn off **Relisten → Settings → Autoselect Primary Source**. Try [Legion of Mary on February 14](http://127.0.0.1:3823/api/v4/shows/show_73qbdg3m115gze4zarfax7q9za) with one source and [Jerry Garcia Band on September 20](http://127.0.0.1:3823/api/v4/shows/show_1vdwrw02f6mw95zdjs3ah4b209) with two. Open the separate JGB artist page for [February 27, 2026](http://127.0.0.1:3823/api/v4/shows/show_5yp378arsh4r1bkdd0c56dardh). The Jerry Garcia Collection includes Jerry Garcia Band and excludes Melvin Seals’ JGB.

The first track of each recording in those three examples returned MP3 audio.

## Which recordings went to each artist?

The collection now has **895 shows across 30 years** in the local catalog. It selects shows by nine artist slugs. The original import below also covered JGB. All 377 of its shows remain on its artist page. The API hides the family when a catalog lacks a member or a slug resolves to multiple artists.

| Performing artist slug | From the Jerry label | Other sources | Distinct shows |
| --- | ---: | ---: | ---: |
| `jerry-garcia-band` | 1,117 | 0 | 579 |
| `jgb` | 0 | 483 | 377 |
| `jerry-garcia` | 126 | 0 | 95 |
| `merl-saunders-jerry-garcia` | 112 | 0 | 74 |
| `jerry-garcia-john-kahn` | 76 | 0 | 44 |
| `legion-of-mary` | 82 | 0 | 33 |
| `reconstruction` | 35 | 0 | 27 |
| `old-and-in-the-way` | 31 | 6 | 19 |
| `garcia-grisman` | 33 | 0 | 17 |
| `jerry-garcia-acoustic-band` | 7 | 0 | 7 |
| **Original import including JGB** | **1,619** | **489** | **1,272** |

Of 1,649 Archive IDs labeled Jerry Garcia on December 16, 2026, 1,619 belong to the family and 26 went to New Riders. Three had no VBR MP3 and one had an incomplete date. JGB’s own listing supplied 483 recordings with active tracks out of 489. The [ten skipped items](garcia-skips.csv) include the six JGB items without a VBR MP3.

An active track in the catalog does not guarantee that Archive will serve it. On December 16, Archive still listed two Jerry Garcia Band recordings whose first tracks returned HTTP 404 and whose metadata responses were empty. Both remain in the catalog. They are `jg75-09-18.108270` and `jg75-12-31.008664` (identifier prefixes).

## Which IDs need review?

The [credit export](garcia-recording-credits.csv) contains two label decisions and 1,520 individual recording credits. The [remaining 129 identifiers](garcia-default-credits.csv) retain the Jerry Garcia label, with a reason for each. Of those, 126 imported. They include interviews, collaborations and 23 tapes with mixed or conflicting acoustic and electric credits. The solo show count is unknown.

Four recordings in the latest review stayed under Jerry. The March 5, 1972 notes list New Riders as another act on the bill. December 17, 1987 credits Garcia, Weir and Kahn. Both April 26, 1988 recordings also name David Nelson and Sandy Rothman.

## Applying the credits

On a fresh catalog, run Archive discovery first so `jgb` and `new-riders-of-the-purple-sage` have their own Archive mappings. Follow the [operator instructions](operations.md#operator-commands) to load the credit export as label proposals, approve the two labels and run `--intake` to sync them. Before refreshing any artist, apply the same file with `--assign-archive-items`. The command creates missing performers for `new_artist` rows. Verify the nine collection slugs in the table, including `jerry-garcia-john-kahn`. Check `jgb` separately.

A credit decision cannot move an existing recording. In `relisten_db` the command reported 102 recordings under Jerry that needed a separate move. Changing artist changes public show, source, set and track IDs. Check saved references before moving anything. No local favorites, plays or playlist entries referenced the affected IDs.

The local move preserved numeric source and track IDs. Rebuilding the three artists yielded 44 duo shows and 19 New Riders dates. Eleven dates matched existing New Riders shows by date and venue, so the band gained eight shows, from 411 to 419. The 19 dates left the Garcia collection. The 44 duo dates stayed.

The local API returned all 102 recordings under their new artists. Rerunning the assignment found no changed decisions or recordings still under the wrong artist. The 126 recordings left under Garcia kept their source, show and track IDs.
