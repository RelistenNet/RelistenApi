# Phish Archive normalization audit

Open Phish on July 9, 1997 to check the local recording picker. The local API serves five Archive tapes and one phish.in recording, with Le Transbordeur normalized to Villeurbanne. The song matcher wrote 2,845 additional matches to the same local database, raising the Archive match rate from **72.84% to 74.08%**.

Most Archive-only rows are concerts already in phish.in under different dates. The branch corrects corroborated dates on future imports and refreshes. The existing local show assignments still reflect the audit snapshot.

## Song matching

A match is an active recording track with at least one resolved song. Stage noise counts separately. The rerun left all stored phish.in track-song rows identical, including their provenance.

| Provider | Tracks | Songs before | Songs after | Non-song before → after | Unassigned after |
| --- | ---: | ---: | ---: | ---: | ---: |
| Archive | 229,988 | 167,527 (72.84%) | 170,372 (74.08%) | 3,786 → 10,211 | 49,405 |
| phish.in | 37,805 | 36,934 (97.70%) | 36,934 (97.70%) | 574 → 574 | 297 |

The local catalog gives 97.70% for phish.in on this denominator. The previous 76% estimate could not be reproduced. The old matcher, replayed over all active tracks, reproduced both stored song counts and found zero additional songs. It writes no row for a title it cannot resolve, so missing rows cannot distinguish an unattempted match from a miss.

| Change or cause | What the replay found |
| --- | --- |
| Leading article | **2,057 new matches** in the replay with the `2001` alias disabled. That includes 429 for the parsed key `the divided sky`, 401 for `lizards`, and 288 for `moma dance`, as well as other exact counterparts such as `Squirming Coil` and `Oh Kee Pa Ceremony`. Exact existing catalogue names and aliases take precedence. |
| Missing alias | `2001` → Also Sprach Zarathustra added **788 more matches**. Bare `2001` accounts for 304 and `2001 >` for 279. The single parsed key accounts for 787 across the Archive variants. |
| Case, punctuation and segue | The old parser already folded case and trailing punctuation and carried `>` separately as a segue. The variants share the same lookup key, so separate case or punctuation rules would add zero matches for the named misses. |
| Stage noise | The new rules classify `Intro`, `Encore Break` and `rowdy wooks` as non-song. The existing parser handles `crowd/tuning`. All 82 exact `crowd/tuning` tracks, ignoring case, resolved as non-song. |
| Big Ball Jam | All 100 phish.in tracks with this parsed key were already classified as non-song. The Archive rerun follows that classification. It creates no song for the audience game. |
| No usable title | 32,884 tracks produced no title parts. At least 32,156 match filename or recording-ID patterns, and 31,907 of those share a show with phish.in. There is no title-only gain for these tracks. |

Eighteen Archive medley tracks that already had a song gained a missing part, including `Moma Dance > Lawn Boy`. The original song parts were retained. The matcher gained 6,425 wholly non-song tracks in total.

A separate, read-only replay tested whether file-only titles can inherit matches from phish.in. It required the Archive item ID and both catalog dates to agree, then looked for six consecutive tracks whose durations each differed by at most two seconds and aligned to a unique phish.in track with one resolved song. It found **7,045 candidates** with no usable title, equivalent to at most **3.06 percentage points** on the current denominator. The same rule agreed with 40,417 of 40,756 existing single-song Archive assignments (99.17%). The 339 disagreements could come from either the alignment or the existing labels, and the check used tracks with song titles. The candidate count estimates the reviewable gain for filenames.

## Show dates and venues

Of the **126 Archive-only rows**, 96 point to a different date already in phish.in. One more duplicates an existing show on the same date. Four appear to be regular concerts absent from the local phish.in catalog and two document special performances. Two dates remain unresolved.

| Finding | Rows | Example |
| --- | ---: | --- |
| Wrong date, existing phish.in show | 96 | `1966-10-22` is the October 22, 1996 Madison Square Garden concert. On the 1988 Nectar’s tape dated May 25 in Archive’s notes and May 24 in its ID, the 23-track order and durations favor phish.in’s May 24 date. |
| Duplicate on the same calendar date | 1 | The Pearl Street Ballroom tape filed as `1989-05-XX` matches the May 1, 1989 show, with ten ordered title and duration matches. |
| Regular concert absent from local phish.in | 4 | April 19, 1985 at Hunt’s, May 4, 1986 at Goddard College, May 21, 1988 at Nectar’s, and February 11, 1989 at Sheehan’s. |
| Special performance | 2 | Zenzile with Phish on February 21, 1986, and Page’s birthday party on May 15, 1993. |
| Compilation, demo, studio session or undated material | 8 | January 1, 1987 groups thesis demos and tapes without a known show date. |
| Soundcheck | 3 | The May 28, 1993 Laguna Seca soundcheck is the one Archive-only row that already had a normalized venue. |
| Other artist or side project | 3 | The Phones on December 8, 1986, and two Trey Anastasio recordings. |
| Interview | 3 | The March 22, 1994 Modern Rock Live interview with Trey and Fishman. |
| Archival radio compilation | 2 | From the Archives from Curveball, August 16, 2018. |
| Performance fragment | 2 | Only a six-minute jam supports the December 25, 1983 row. |
| Date unresolved | 2 | June 18/19, 1988 and February 5/6, 1989. The tape headers and IDs disagree, and the track evidence is too weak to establish that either pair is the same performance. |

The importer previously used Archive’s date field even when the item ID and recording header agreed on a different date. For Phish, it now uses that corroborated date and uses the same check during discovery to avoid fetching a corrected item on every refresh. The first full date in the recording header must agree with the dated Phish identifier. A date in the transfer notes or a conflicting header cannot trigger the correction.

Replaying the rule on all 191 audited items, including the 14 tapes on shared shows, found **116 tapes on 87 rows** it would re-date. That is 86 of the 96 wrong-date rows plus the same-day duplicate. Only one of the two Camden tapes qualifies. Ten wrong-date rows get no automatic correction, including the three phish.in tiebreakers for May 24, 1988, August 5, 1988, and October 10, 1989.

The original venue gap was **130 of 1,883** shows with Archive tapes. Of those, 125 were Archive-only rows with `Unknown Venue` in the structured catalog. Their tape notes sometimes name a venue. Extracting it safely depends on identifying the show date and distinguishing venue text from source and location notes. The five shared shows had usable phish.in venue names and no corresponding normalized venues:

| phish.in date | Venue | Local result |
| --- | --- | --- |
| 1993-02-23 and 1994-04-30 | The Edge Night Club, Orlando | Tape headers and phish.in support the Night Club. The matcher groups this candidate with the Concert Field, so the venue identity needs a separate decision. |
| 1993-03-19 | The Greek Theatre, Redlands | Both providers support Redlands. The normalized catalogue has namesakes in Los Angeles and Berkeley. |
| 1994-10-22 | The Edge Concert Field, Orlando | Both providers say Concert Field. Keep this distinct from the Night Club unless there is evidence for a shared venue relationship. |
| 1997-07-09 | Le Transbordeur, Villeurbanne | The parser discarded France after the slash in `Lyon/Villeurbanne, France`. The exact locality now resolves to Villeurbanne, France. The local venue count is **1,754 matched, 129 missing**. |

## Per-show evidence

The table covers every Archive-only row and the five shared rows missing a venue at the start of the audit. It uses the stored display date, so `XX` shows where Archive supplied a partial date. The item column names one representative recording. For multi-tape rows, the item count includes all recordings reviewed. “Date repair” counts tapes the importer would re-date, out of all tapes in the row. Title and duration counts come from comparing sequences with the local phish.in recording. A phish.in date breaks a tie only when the evidence connects the recordings to the same performance.

| Imported display date | Archive item | Items | Finding | Date repair |
| --- | --- | ---: | --- | ---: |
| 1966-10-22 | `phish1996-10-22.124485.newyork.mk41.lobitz.flac1644` | 1 | Prefer 1996-10-22, Madison Square Garden. 20 ordered titles, 5 close lengths | 1/1 |
| 1966-11-07 | `phish1996-11-07.089994.lexington.nak300.holtz.flac1644` | 1 | Prefer 1996-11-07, Rupp Arena. 0 ordered titles, 9 close lengths | 1/1 |
| 1966-12-04 | `phish1996-12-04.012010.sandiego.km140.flac1644` | 1 | Prefer 1996-12-04, Sports Arena. 20 ordered titles, 16 close lengths | 1/1 |
| 1980-01-01 | `phish198x-xx-xx.109884.compilation.flac16` | 1 | Undated 1980s compilation | — |
| 1983-12-25 | `phish1983-12-25.027073.aud.flac16` | 2 | Six-minute jam, no concert identified | — |
| 1985-04-19 | `phish1985-04-19.114467.burlington.unk.flac16` | 1 | Regular concert at Hunt’s, Burlington | — |
| 1985-05-13 | `phish1985-05-03.015025.burlington.unk.flac16` | 1 | Prefer 1985-05-03, University of Vermont. 7 ordered titles, 7 close lengths | 1/1 |
| 1986-02-21 | `phish1986-02-21.170460.burlington.ayer.clark.vadnais.flac1644` | 2 | Zenzile with Phish at Memorial Auditorium, Burlington | — |
| 1986-04-15 | `phish1986-04-25.124038.burlington.unk.flac16` | 1 | Prefer 1986-04-25, University of Vermont. 11 ordered titles, 4 close lengths. Tape header date conflicts | 0/1 |
| 1986-05-04 | `phish1986-05-04.142034.plainfield.sbd.flac1648` | 1 | Regular concert at Goddard College, Plainfield | — |
| 1986-12-08 | `phish1986-12-08.102488.shelburne.aud.flac16` | 1 | The Phones side project | — |
| 1987-xx-xx | `phish1987-06-xx.081004.burlington.sbd.flac1644` | 11 | Compilation, thesis demos and undated live material | — |
| 1987-02-27 | `phish1987-02-21.000386.burlington.aud.flac1644` | 1 | Prefer 1987-02-21, Slade Hall, University of Vermont. 12 ordered titles, 15 close lengths. Tape header date conflicts | 0/1 |
| 1987-08-xx | `phish1987-08-xx.141747.fm.flac1648` | 1 | Single track from a radio broadcast with unknown day | — |
| 1988-xx-xx | `phish1988-xx-xx.149551.unk.flac1644` | 2 | Two undated items grouped at the start of 1988 | — |
| 1988-05-21 | `phish1988-05-21.025310.burlington.unk.set1.set2.flac16` | 3 | Regular concert at Nectar’s, Burlington | — |
| 1988-05-25 | `phish1988-05-24.000407.burlington.sbd.flac1644` | 1 | Prefer 1988-05-24, Nectar’s. Same 23-track sequence and closely matching lengths | 0/1 |
| 1988-06-18 | `phish1988-06-19.001320.burlington.sbd.flac1644` | 1 | Unresolved June 18/19 date. ID says June 19, tape header and file names say June 18 | — |
| 1988-07-02 | `phish1998-07-02.138722.copengagen.ecmt140.flac1644` | 1 | Prefer 1998-07-02, The Grey Hall. Identifier and header date agree | 1/1 |
| 1988-08-01 | `phish1998-08-01.125308.easttroy.nak300.cp4.flac1648` | 1 | Prefer 1998-08-01, Alpine Valley Music Theatre. 21 ordered titles, 16 close lengths | 1/1 |
| 1988-08-06 | `phish1988-08-05.005937.telluride.sbd.flac1644` | 1 | Prefer 1988-08-05, The Roma. Eight close lengths in order and a longer aligned fragment | 0/1 |
| 1988-10-03 | `phish1998-10-03.126724.tinleypark.broadcast.flac1644` | 2 | Prefer 1998-10-03, World Music Theatre. 10 ordered titles, 2 close lengths | 2/2 |
| 1988-12-31 | `phish1998-12-31.147703.newyork.akg460.ck61.sullivan.flac1644` | 1 | Prefer 1998-12-31, Madison Square Garden. 20 ordered titles, 5 close lengths | 1/1 |
| 1989-xx-xx | `phish1989-xx-xx.149910.unk.flac16` | 3 | Undated tapes and fragments grouped at the start of 1989 | — |
| 1989-02-05 | `phish1989-02-06.092544.burlington.unk.flac16` | 1 | Unresolved February 5/6 date. ID says February 6, header and file names say February 5 | — |
| 1989-02-11 | `phish1989-02-11.109794.northhampton.aud.flac16` | 1 | Regular concert at Sheehan’s, Northampton | — |
| 1989-05-XX | `phish1989-05-01.110743.northhampton.sbd.set1.flac16` | 1 | Duplicate of 1989-05-01, Pearl Street Ballroom. Ten ordered titles and lengths agree | 1/1 |
| 1989-05-xx | `phish1989-05-xx.095822.fm.int.flac16` | 1 | Undated May radio interview | — |
| 1989-10-xx | `phish1989-10-10.113795.burlington.flac1644` | 1 | Prefer 1989-10-10, The Front. ID, distinctive length sequence and equal track count. Header says October, day unknown | 0/1 |
| 1990-04-01 | `phish1990-04-04.030844.boulder.sbd.set1.flac16` | 1 | Prefer 1990-04-04, Quigley's, University of Colorado. 7 ordered titles, 2 close lengths | 1/1 |
| 1992-xx-xx | `phish1992-xx-xx.138739.sbd.flac1644` | 1 | Elektra demo sessions recorded across several days | — |
| 1992-01-29 | `phish1992-01-29.100434.int.flac1644` | 1 | Jon Fishman interview | — |
| 1992-11-03 | `phish1996-11-03.176371.gainesville.brettr.flac2448` | 1 | Prefer 1996-11-03, O'Connell Center, University of Florida. 15 ordered titles, 13 close lengths | 1/1 |
| 1993-xx-xx | `phish1993-xx-xx.075955.sbd.sndchk.flac16` | 2 | Soundcheck compilation and undated 1993 soundcheck | — |
| 1993-02-23 | `phish1993-02-23.110701.orlando.aud.flac1644` | 1 | Shared show, The Edge Night Club, Orlando | — |
| 1993-03-19 | `phish1993-03-19.076461.redlands.aud.flac1644` | 2 | Shared show, The Greek Theatre, Redlands. One tape is a soundcheck | — |
| 1993-05-15 | `phish1993-05-15.122781.underhill.sonyecm909.flac1644` | 2 | Page’s birthday party at Fishman’s Geodome, Underhill | — |
| 1993-05-23 | `phish1993-05-29.002623.monterey.km54.flac1644` | 1 | Prefer 1993-05-29, Laguna Seca Raceway. 12 ordered titles, 7 close lengths | 1/1 |
| 1993-05-28 | `Phish1993-05-28-LSD-Soundcheck` | 1 | Laguna Seca soundcheck. Already has a normalized venue | — |
| 1993-10-01 | `phish1993-10-xx.165378.woodlandhills.hoistouttakes.flac1648` | 1 | Hoist studio outtakes | — |
| 1994-03-22 | `phish1994-03-22.105932.chicago.fm.interview.flac1644` | 1 | Modern Rock Live interview | — |
| 1994-04-30 | `phish1994-04-30.012604.orlando.aud.flac1644` | 4 | Shared show, The Edge Night Club, Orlando | — |
| 1994-10-22 | `phish1994-10-22.007072.orlando.mk4.flac1644` | 2 | Shared show, The Edge Concert Field, Orlando | — |
| 1996-05-30 | `phish1993-05-30.029251.monterey.mk2.flac1644` | 1 | Prefer 1993-05-30, Laguna Seca Raceway. 12 ordered titles, 8 close lengths | 1/1 |
| 1996-12-21 | `phish1996-10-21.112406.newyork.cmc64.flac1644` | 1 | Prefer 1996-10-21, Madison Square Garden. 17 ordered titles, 11 close lengths | 1/1 |
| 1997-07-09 | `phish1997-07-09.121304.lyon.nak300.hance.flac16` | 5 | Shared show, Le Transbordeur, Villeurbanne. Venue repaired locally | — |
| 1997-08-15 | `phish1997-08-15.005625.limestone.prefm.flac1644` | 1 | From the Archives radio broadcast at The Great Went | — |
| 1998-01-01 | `phish1998-xx-xx.140688.covers-compliation.flac1644` | 1 | Covers compilation | — |
| 1998-05-07 | `phish1998-05-07.011516.bearsville.studio.flac1644` | 3 | Bearsville Studios outtakes and studio material | — |
| 2001-06-13 | `phish2010-06-13.108200.hershey.ck63.akg460.brown.flac1644` | 1 | Prefer 2010-06-13, Hersheypark Stadium. 18 ordered titles, 19 close lengths | 1/1 |
| 2003-03-19 | `phish2003-07-19.018566.easttroy.mg300.sax.flac1644` | 1 | Prefer 2003-07-19, Alpine Valley Music Theatre. 11 ordered titles, 13 close lengths | 1/1 |
| 2003-03-27 | `phish2003-07-27.167315.raleigh.mk4.flac1648` | 1 | Prefer 2003-07-27, Walnut Creek Amphitheater. 15 ordered titles, 7 close lengths | 1/1 |
| 2008-08-02 | `phish2009-08-02.100678.morrison.u89.baustin.flac1644` | 1 | Prefer 2009-08-02, Red Rocks Amphitheatre. 23 ordered titles, 16 close lengths | 1/1 |
| 2009-06-22 | `phish2010-06-22.108990.mansfield.senn441.kutik.flac1644` | 1 | Prefer 2010-06-22, Great Woods Center for the Performing Arts. 19 ordered titles, 13 close lengths | 1/1 |
| 2009-06-25 | `phish2010-06-25.108663.camden.ck63.akg480.king.flac1644` | 1 | Prefer 2010-06-25, E Centre. 17 ordered titles, 14 close lengths | 1/1 |
| 2010-06-23 | `phish2010-06-26.108577.columbia.sptfb2.seventyvoltz.flac1644` | 1 | Prefer 2010-06-26, Merriweather Post Pavilion. 0 ordered titles, 20 close lengths | 1/1 |
| 2010-07-10 | `phish2010-07-02.108609.charlotte.bk4022.davis.flac2448` | 1 | Prefer 2010-07-02, Blockbuster Pavilion. 0 ordered titles, 17 close lengths | 1/1 |
| 2014-10-14 | `phish2016-10-14.peluso.flac16` | 1 | Prefer 2016-10-14, North Charleston Coliseum. 19 ordered titles, 15 close lengths | 1/1 |
| 2016-06-11 | `phish2019-06-11.146865.stlouis.mk4v.m222.king.flac1644` | 1 | Prefer 2019-06-11, Chaifetz Arena, Saint Louis University. 19 ordered titles, 14 close lengths | 1/1 |
| 2016-10-13 | `phish2016-10-14.137049.northcharleston.mk41v.m222.king.flac1644` | 1 | Prefer 2016-10-14, North Charleston Coliseum. 18 ordered titles, 18 close lengths | 1/1 |
| 2017-07-09 | `phish2016-07-09.136452.hartford.mk22.murray.flac1644` | 1 | Prefer 2016-07-09, The Meadows. 19 ordered titles, 16 close lengths | 1/1 |
| 2018-06-28 | `phish2019-06-28.147021.camden.tlm170.bartol.flac2496` | 2 | Prefer 2019-06-28, E Centre. Same track sequence on both Camden tapes | 1/2 |
| 2018-08-16 | `phish2018-08-16.146835.watkinsglen.fta.phishbeatles.cleantones.flac1644` | 1 | From the Archives broadcast from Curveball | — |
| 2018-08-21 | `phish2018-08-12.142939.columbia.usm69.evans.flac1644` | 1 | Prefer 2018-08-12, Merriweather Post Pavilion. 17 ordered titles, 13 close lengths | 1/1 |
| 2018-09-03 | `phish2018-09-02.143295.commercecity.mk41v.mk21.mk8.phishrabbi.flac1644` | 1 | Prefer 2018-09-02, Dick's Sporting Goods Park. 23 ordered titles, 20 close lengths | 1/1 |
| 2018-10-29 | `phish2018-10-28.143466.rosemont.mk4v.phishrabbi.flac2448` | 1 | Prefer 2018-10-28, Rosemont Horizon. 19 ordered titles, 16 close lengths | 1/1 |
| 2018-11-13 | `phish2018-11-03.144309.lasvegas.ck63.akg460.miller.flac16` | 1 | Prefer 2018-11-03, MGM Grand Garden Arena. 18 ordered titles, 14 close lengths | 1/1 |
| 2018-12-18 | `phish2018-12-30.149479.newyork.ck61.stearns.flac1648` | 1 | Prefer 2018-12-30, Madison Square Garden. 18 ordered titles, 15 close lengths | 1/1 |
| 2019-04-19 | `phish2024-04-19.167638.lasvegas.kk185.oldham.flac2496` | 1 | Prefer 2024-04-19, Sphere. 16 ordered titles, 8 close lengths | 1/1 |
| 2019-09-02 | `phish2018-09-02.143293.commercecity.st450.flac1644` | 1 | Prefer 2018-09-02, Dick's Sporting Goods Park. 0 ordered titles, 19 close lengths | 1/1 |
| 2019-09-03 | `phish2018-09-02.143294.commercecity.mk41v.mk21.mk8.phishrabbi.flac2496` | 1 | Prefer 2018-09-02, Dick's Sporting Goods Park. 23 ordered titles, 20 close lengths | 1/1 |
| 2020-08-16 | `phish2024-08-16.Munda.mk4v.PSP2.flac24` | 1 | Prefer 2024-08-16, The Woodlands. 21 ordered titles, 13 close lengths | 1/1 |
| 2020-10-02 | `phish2026-10-02.179707.atlanticcity.akg460.ck61.miller.flac2496` | 1 | Prefer 2026-10-02, Boardwalk Hall. 13 ordered titles, 6 close lengths | 1/1 |
| 2022-02-21 | `phish2020-02-21.149130.quintanaroo.ck61.stearns.flac1648` | 1 | Prefer 2020-02-21, Moon Palace. 22 ordered titles, 19 close lengths | 1/1 |
| 2022-05-25 | `phish2022-02-25.155952.cancun.ck61.ck63.stearns.flac1648` | 1 | Prefer 2022-02-25, Moon Palace. 14 ordered titles, 12 close lengths | 1/1 |
| 2022-06-02 | `phish2022-06-03.158762.noblesville.cmc141vl.durham.flac2496` | 1 | Prefer 2022-06-03, Deer Creek. 17 ordered titles, 13 close lengths | 0/1 |
| 2022-06-24 | `phish2025-06-24.akg63.akg568.smith.logrippo.flac24` | 1 | Prefer 2025-06-24, Petersen Events Center. 14 ordered titles, 13 close lengths | 0/1 |
| 2022-11-19 | `TreyAnastasio11192022ReadingPa` | 1 | Trey Anastasio, Reading, Pennsylvania | — |
| 2023-01-11 | `phish2023-10-13.165977.chicago.ccm4v.zman.flac1644` | 1 | Prefer 2023-10-13, United Center. 21 ordered titles, 14 close lengths | 1/1 |
| 2023-04-01 | `ph2023-04-14.Seattle.WA.AKGc414xls.CardHyper.Hernandez.flac2448` | 1 | Prefer 2023-04-14, Key Arena. 18 ordered titles, 11 close lengths | 1/1 |
| 2023-07-31 | `phish2021-07-31.152917.alpharetta.oc818.flac1644` | 1 | Prefer 2021-07-31, Verizon Wireless Amphitheatre at Encore Park. 15 ordered titles, 16 close lengths | 1/1 |
| 2023-11-13 | `phish2023-10-13.165982.chicago.mk22.king.flac2496` | 1 | Prefer 2023-10-13, United Center. 19 ordered titles, 14 close lengths | 1/1 |
| 2024-04-25 | `Ph2026-04-25mgm300` | 1 | Prefer 2026-04-25, Sphere. 17 ordered titles, 9 close lengths | 0/1 |
| 2024-08-01 | `2024-08-30-phish-fob` | 1 | Prefer 2024-08-30, Dick's Sporting Goods Park. 17 ordered titles, 1 close lengths | 0/1 |
| 2024-08-24 | `phish2024-08-04.168351.noblesville.akg483.djphrayz.flac1648` | 1 | Prefer 2024-08-04, Deer Creek. 16 ordered titles, 12 close lengths | 1/1 |
| 2024-08-28 | `phish2024-08-29_202408` | 1 | Prefer 2024-08-29, Dick's Sporting Goods Park. 16 ordered titles, 11 close lengths | 1/1 |
| 2024-10-24 | `phish2024-10-27.169011.albany.mk4.cmc6.miller.flac2496` | 2 | Prefer 2024-10-27, Knickerbocker Arena. 18 ordered titles, 15 close lengths | 2/2 |
| 2025-04-18; climate pledge; seattle; akg; ck-61; nbob; naiant; sound devices; mixpre 6 ii; stearns; flac24 | `phish2025-04-18.171066.seattle.ck61.stearns.flac2448` | 1 | Prefer 2025-04-18, Key Arena. 15 ordered titles, 12 close lengths | 1/1 |
| 2025-01-04 | `ph2025-12-29.mk41v.cmc1k.sxr4.2496` | 2 | Prefer 2025-12-29, Madison Square Garden. 19 ordered titles, 14 close lengths | 2/2 |
| 2025-01-05 | `ph2025-12-30.mk41v.cmc1k.sxr4.2496` | 1 | Prefer 2025-12-30, Madison Square Garden. 18 ordered titles, 15 close lengths | 1/1 |
| 2025-02-01 | `ph2025-12-29.mk22.cmc1k.sxr4.2496` | 1 | Prefer 2025-12-29, Madison Square Garden. 19 ordered titles, 14 close lengths | 1/1 |
| 2025-03-08 | `trey2025-03-08.mk41v.sxm2d2` | 1 | Trey Anastasio, Springfield, Massachusetts | — |
| 2025-04-17 | `ph2026-04-17.mk41v.cmc1k.f3.2448.s2t02` | 1 | Prefer 2026-04-17, Sphere. 19 ordered titles, 13 close lengths | 1/1 |
| 2025-08-17 | `ph2025-07-16.mk4v.kc5.cmc6.ad8.sxr4.2496` | 2 | Prefer 2025-07-16, The Mann Center for the Performing Arts. 19 ordered titles, 14 close lengths | 2/2 |
| 2025-08-29 | `ph2025-07-15.mk21.cmc1k.ad8.sxr4.2496` | 2 | Prefer 2025-07-15, The Mann Center for the Performing Arts. 17 ordered titles, 11 close lengths | 2/2 |
| 2025-08-30 | `ph2025-07-16.mk21.cmc1k.ad8.sxr4.2496` | 2 | Prefer 2025-07-16, The Mann Center for the Performing Arts. 19 ordered titles, 14 close lengths | 2/2 |
| 2025-08-31 | `ph2025-07-18.mk41v.cmc1k.sxr4.2496` | 3 | Prefer 2025-07-18, United Center. 18 ordered titles, 14 close lengths | 3/3 |
| 2025-09-01 | `ph2025-07-18.mk4mk8ms.cmc1k.ad8.sxr4.2496` | 1 | Prefer 2025-07-18, United Center. 18 ordered titles, 14 close lengths | 1/1 |
| 2025-09-06 | `ph2025-07-19.mk4mk8ms.cmc1k.ad8.sxr4.2496` | 3 | Prefer 2025-07-19, United Center. 20 ordered titles, 12 close lengths | 3/3 |
| 2025-09-23 | `ph2025-07-19.mk21.cmc1k.ad8.sxr4.2496` | 1 | Prefer 2025-07-19, United Center. 20 ordered titles, 12 close lengths | 1/1 |
| 2025-09-24 | `ph2025-09-21.kk185.gakables.m2d2.sd702.2496` | 1 | Prefer 2025-09-21, Hampton Coliseum. 21 ordered titles, 13 close lengths | 1/1 |
| 2025-09-25 | `ph2025-07-19.mk41v.cmc1k.ad8.sxr4.2496.fob` | 1 | Prefer 2025-07-19, United Center. 20 ordered titles, 12 close lengths | 1/1 |
| 2025-09-26 | `ph2025-09-20.km150.lc3.sdmp10Tii.2448` | 1 | Prefer 2025-09-20, Hampton Coliseum. 19 ordered titles, 13 close lengths | 1/1 |
| 2025-09-27 | `ph2025-09-21.ak50.lc3.sdmixpre10tii.2448_OTS` | 3 | Prefer 2025-09-21, Hampton Coliseum. 21 ordered titles, 14 close lengths | 3/3 |
| 2025-09-28 | `ph2025-09-21.u89.sdmixpre10Tii.2448` | 1 | Prefer 2025-09-21, Hampton Coliseum. 21 ordered titles, 14 close lengths | 1/1 |
| 2025-09-29 | `ph2025-09-19.ak40.lc3.pfa.mixpre10Tii.2448` | 3 | Prefer 2025-09-19, Hampton Coliseum. 20 ordered titles, 12 close lengths | 3/3 |
| 2025-09-30 | `ph2025-07-20.mk21.cmc1k.ad8.sxr4.2496` | 2 | Prefer 2025-07-20, United Center. 21 ordered titles, 15 close lengths | 2/2 |
| 2025-10-01 | `ph2025-07-20.mk4v.kc5.cmc6.ad8.sxr4.2496` | 1 | Prefer 2025-07-20, United Center. 21 ordered titles, 15 close lengths | 1/1 |
| 2025-10-02 | `ph2025-07-20.mk41v.cmc1k.sxr4.2496` | 2 | Prefer 2025-07-20, United Center. 21 ordered titles, 15 close lengths | 2/2 |
| 2025-10-03 | `ph2025-07-22.mk4mk8ms.cmc1k.ad8.sxr4.2496` | 2 | Prefer 2025-07-22, Forest Hills Stadium. 17 ordered titles, 11 close lengths | 2/2 |
| 2025-10-04 | `ph2025-07-22.mk41v.cmc1k.sxr4.2496` | 2 | Prefer 2025-07-22, Forest Hills Stadium. 17 ordered titles, 11 close lengths | 2/2 |
| 2025-10-05 | `ph2025-07-23.mk41v.cmc1k.sxr4.2496` | 1 | Prefer 2025-07-23, Forest Hills Stadium. 18 ordered titles, 13 close lengths | 1/1 |
| 2025-10-06 | `ph2025-07-23.mk4v.kc5.cmc6.ad8.sxr4.2496` | 2 | Prefer 2025-07-23, Forest Hills Stadium. 18 ordered titles, 13 close lengths | 2/2 |
| 2025-10-07 | `ph2025-07-23.mk4mk8ms.cmc1k.ad8.sxr4.2496` | 1 | Prefer 2025-07-23, Forest Hills Stadium. 18 ordered titles, 13 close lengths | 1/1 |
| 2025-10-08 | `ph2025-07-25.mk4v.kc5.cmc6.ad8.sxr4.2496` | 1 | Prefer 2025-07-25, Saratoga Performing Arts Center. 17 ordered titles, 12 close lengths | 1/1 |
| 2025-10-09 | `ph2025-07-25.mk22.cmc1k.sxr4.2496` | 1 | Prefer 2025-07-25, Saratoga Performing Arts Center. 17 ordered titles, 12 close lengths | 1/1 |
| 2025-10-10 | `ph2025-07-25.mk21.cmc1k.ad8.sxr4.2496` | 1 | Prefer 2025-07-25, Saratoga Performing Arts Center. 17 ordered titles, 12 close lengths | 1/1 |
| 2025-10-11 | `ph2025-07-25.mk4mk8ms.cmc1k.ad8.sxr4.2496` | 2 | Prefer 2025-07-25, Saratoga Performing Arts Center. 17 ordered titles, 12 close lengths | 2/2 |
| 2025-10-12 | `ph2025-07-26.mk22.cmc1k.sxr4.2496` | 3 | Prefer 2025-07-26, Saratoga Performing Arts Center. 17 ordered titles, 11 close lengths | 3/3 |
| 2025-10-13 | `ph2025-07-27.mk4mk8ms.cmc1k.sxr4.2496` | 1 | Prefer 2025-07-27, Saratoga Performing Arts Center. 20 ordered titles, 9 close lengths | 1/1 |
| 2025-10-14 | `ph2025-07-27.mk21.cmc1k.ad8.sxr4.2496` | 2 | Prefer 2025-07-27, Saratoga Performing Arts Center. 20 ordered titles, 9 close lengths | 2/2 |
| 2025-10-15 | `ph2025-09-19.mk4v.kcy.aki.m222.nt222.sxr4.2496` | 1 | Prefer 2025-09-19, Hampton Coliseum. 20 ordered titles, 12 close lengths | 1/1 |
| 2025-10-16 | `ph2025-09-19.mk21.kcy.aki.cmc6xt.sxr4.2496` | 2 | Prefer 2025-09-19, Hampton Coliseum. 20 ordered titles, 12 close lengths | 2/2 |
| 2025-10-17 | `ph2025-09-19.m20.nbobactives.60vpfa.m2d2.sxr4.2496` | 2 | Prefer 2025-09-19, Hampton Coliseum. 20 ordered titles, 12 close lengths | 2/2 |
| 2025-10-18 | `ph2025-09-20.m20.nbobactives.60vpfa.m2d2.sxr4.2496` | 3 | Prefer 2025-09-20, Hampton Coliseum. 19 ordered titles, 12 close lengths | 3/3 |
| 2025-10-19 | `ph2025-09-21.mk21.kcy.aki.cmc6xt.sxr4.2496` | 3 | Prefer 2025-09-21, Hampton Coliseum. 21 ordered titles, 12 close lengths | 3/3 |
| 2025-12-07 | `phishhampshirecollegesoundcheck19901207` | 1 | Hampshire College soundcheck. Header gives December 7, 1990 | — |
| 2026-01-11 | `ph2025-12-31.mk41v.cmc1k.sxr4.2496` | 1 | Prefer 2025-12-31, Madison Square Garden. 26 ordered titles, 18 close lengths | 1/1 |
| 2026-04-26 | `phish2026-04-25.chase.akgc34.flac24` | 1 | Prefer 2026-04-25, Sphere. 17 ordered titles, 12 close lengths | 1/1 |
| 2026-06-26 | `phish2010-06-26.108880.columbia.senn441.kutik.flac1644` | 1 | Prefer 2010-06-26, Merriweather Post Pavilion. 23 ordered titles, 15 close lengths | 1/1 |
| 2026-08-06 | `phish-7.31.2026-fenway-park` | 1 | Prefer 2026-07-31, Fenway Park. 0 ordered titles, 7 close lengths | 0/1 |
