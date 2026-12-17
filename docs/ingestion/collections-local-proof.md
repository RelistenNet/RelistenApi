# Aadam Jacobs, Jerry Garcia and Taper’s Section on one local catalog

Open the development build on Metro **8081** with the [API on 3823](http://127.0.0.1:3823/api/v4/collections). The Aadam Jacobs Collection and the [Jerry Garcia Collection](garcia-local-proof.md) appear in **Featured Artists**. To find both together, tap **View All** and type `Collection`. All three use `relisten_db`.

Taper’s Section recordings appear on ordinary artist pages. Try **Artists → View All → Wyrmwood → 2026 → [October 30](http://127.0.0.1:3823/api/v4/shows/show_66ze219m4g7cjm2anb7qm02wyd)**. The show’s only source belongs to Taper’s Section. Its first track is “Intro.”

## Find a collection in Search

Tap **Search** twice to open the tab and focus the field. Type `Collection` in **All**. Open the Aadam Jacobs Collection and the Jerry Garcia Collection from the results. Both links should work even if the app offers to retry because the local search indexes are unavailable. If either link is missing, check `collections` in the [merged search response](https://accounts.relisten.localhost:5443/v1/search?q=Collection).

The magnifying glass on an artist page limits results to that artist. Remove the artist chip to run the same query across Relisten. Collection pages have no equivalent filter.

## Three Aadam shows to try

A recording gets its show onto Aadam’s page. Opening that show gives the listener every source. I checked the counts and ordinary show responses through the API. In **Relisten → Settings**, turn **Autoselect Primary Source** off. Compare these shows from the collection and the artist’s page.

| Show | Aadam sources | All sources | Expected tap |
| --- | ---: | ---: | --- |
| [Alejandro Escovedo, March 4, 2002](http://127.0.0.1:3823/api/v4/shows/show_5y754yqejyp4npk5wnbb0xy759) | 1 | 1 | Opens the recording directly |
| [Andrew Bird, September 6, 2003](http://127.0.0.1:3823/api/v4/shows/show_7thee3x3ftv141d8h1dhvj97xw) | 1 | 2 | Offers both recordings |
| [Mekons, September 13, 2002](http://127.0.0.1:3823/api/v4/shows/show_74epdkvvdj2qgk9qt4am50p539) | 2 | 3 | Lists the show once and offers all three recordings |

A Minor Forest went from zero to two recordings. Califone has 39 Aadam recordings plus its original two from Taper’s Section. Wyrmwood and Wyrmwøød still open one artist with 27 shows. Ani DiFranco remains listed with five. I requested the first bytes of one track from each of those four artists and the three shows above. All seven returned MP3 audio. Device playback still needs a listen.

## How many Archive IDs have active tracks?

The December 16, 2026 check counted an Archive identifier once if at least one linked source had a show and an active track. The scan can remove a collection tag without removing the recording.

| Archive listing | Listed IDs | With tracks before | With tracks after | Without a local match |
| --- | ---: | ---: | ---: | ---: |
| Aadam Jacobs | 3,868 | 457 | 3,868 | 0 |
| Taper’s Section | 31,798 | 24,773 | 24,776 | 7,022 |

Aadam’s 3,868 IDs correspond to **3,885 sources on 3,818 shows by 1,947 artists**. Sixteen IDs already had copies under multiple artists. Eleven appeared under Jon Langford and Sally Timms, four under Langford and Mekons, and one under Langford, Timms and Waco Brothers. This import created no such duplicates.

Taper’s Section keeps the existing label review cutoff. Refreshing artists with missing Aadam tapes also picked up two new Taper’s Section recordings for Phish and one for The New Pornographers.

The [existing label decisions](artist-label-decisions.csv) are unchanged. The [1,243 local recording credits](aadam-recording-credits.csv) fill gaps without assigning an entire label. Two “Various Artists” tapes went to The Paper Machete and Chicago’s Finest Hour. I kept Green and the 2000 Abilene tape separate from similarly named native artists. The credits reflect local readings of the billing. Check those matches before any wider use.

## What the repeat confirmed before the Garcia credits changed

Across the 1,857 artists refreshed, the repeat added zero sources and preserved the same 16,758 Archive source IDs and 308,535 active track IDs. The comparison covers Archive recordings with active tracks for those artists. Eight refresh requests timed out and succeeded on retry.

The combined creator search and the union of separate searches returned the same IDs for both samples. Califone had 42 candidates and A Minor Forest had two. Relisten checks the full normalized creator after Archive’s loose match.

Aadam’s 39 yearly show counts sum to 3,818. I checked the performer filter for each example above. Every linked source for a listed ID had its tag, and no linked source kept a tag for an absent ID. The 1,243 recording decisions matched their stored owners and reapplying the export changed zero decisions.

For the bulk checks, temporary local workers grouped Archive searches by creator or identifier and reused the results in memory. Individual metadata requests went to Archive. The regular worker searches directly on refresh.

The deletion guard preserved all Phish recordings when two searches omitted different IDs. Four later searches each found all 11,131 stored Archive IDs. No Aadam tape was missing from the final comparison.

## Local setup

To restart Metro for all three, use Node 22 in the mobile worktree.

```sh
cd ~/.codex/worktrees/long-tail-collections/relisten-mobile
NODE_OPTIONS=--dns-result-order=ipv4first EXPO_PUBLIC_RELISTEN_CATALOG_ORIGIN=http://127.0.0.1:3823 yarn start:local --localhost --port 8081
```

The development API uses `relisten_db` on `127.0.0.1:15432` and Redis on `127.0.0.1:16379`. The proof used Temporal on `127.0.0.1:7233` with no schedules. To restart the development API, use the [local launch command](intake-local-proof.md#browse-the-local-result).

For global search, follow the [local certificate setup](../../local-dev/README.md#run-the-net-services), then start the User Service from the API repository root.

```sh
Accounts__CatalogBaseUrl=http://localhost:3823/ local-dev/accounts.sh dummy
```
