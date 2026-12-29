# NYCTaper recording credits

The API can show 853 shows by 336 artists before the worker imports anything.
The [Archive collection](https://archive.org/details/NYCTaper) snapshot contained
1,331 audio items and one video. Of the audio items, 879 already had an Archive
link and active tracks in Relisten. This leaves 452 missing recordings.

## Account for the 452 missing recordings

| How the artist was identified | Recordings | What to apply |
| --- | ---: | --- |
| Approved creator, dated | 83 | Existing decisions |
| Approved creator, missing date | 2 | Existing decisions and reviewed dates for JEFF the Brotherhood and These Are Powers |
| Existing artist, individual credit | 45 | Artist slug in the CSV |
| New artist, individual credit | 320 | 264 performer names in the CSV |
| Multiple concerts on one item | 2 | Leave out of the batch |

The [365 credits](nyctaper-recording-credits.csv) apply only to the specified
Archive IDs. They neither approve a creator across collections nor promote an
artist. For example, the notes identify Bear in Heaven on a tape credited to
“Bear In Mind”. The Blasters and The Hi-Risers share one credit because their
two sets share one item.

[The wrestling compilation](https://archive.org/details/this-is-a-comp-about-professional-wrestling)
and [the Matt Douglas compilation](https://archive.org/details/10-years-in-the-bone-zone-the-best-of-matt-douglas-vol-2)
combine Mountain Goats performances from different dates. Assigning either to
a single show would misdate the tracks.

## Check the date exceptions

[ReviewedArchiveDates](../../RelistenApi/Services/Importers/ReviewedArchiveDates.cs)
supplies three missing dates and corrects 22 other dates. Each entry matches
both the ID and the observed date so a later upstream edit takes precedence.
Compare the Archive title, recording header and track filenames. For four
disputed shows, see [NYCTaper’s 2010 index](https://www.nyctaper.com/2015/12/list-of-all-available-nyctaper-recordings-2010-posts/).
It places The Vandelles on February 26, Wild Beasts on February 28 and both
Brit & The Cavalry and Common Prayer at the October 21 CMJ party. The two
CMJ identifiers and titles say October 10.

## Apply the credits and refresh artists

Deploy the worker first. Confirm the target database and compare the CSV
with current artist names, decisions and recording owners. Set aside disputed
rows before applying the batch. Assignment saves the decision immediately
even if the recording belongs to someone else. It leaves that recording in
place, but a scheduled refresh can use the new decision.

Replace REVIEWER with the operator’s identity. Check the assignment report
for outstanding moves before running intake. To correct a mistaken credit,
use the [single-item assignment command](operations.md#operator-commands)
with the correct artist and update the CSV before reapplying it.

```sh
dotnet run --project RelistenIngestionWorker -- --assign-archive-items=docs/ingestion/nyctaper-recording-credits.csv --as=REVIEWER
dotnet run --project RelistenIngestionWorker -- --intake
```

Reapplying unchanged credits leaves the decisions intact. If a listing ends
early, the scan preserves memberships and the review queue until a complete retry.

Let the next full Archive refresh run or refresh an affected artist with
`dotnet run --project RelistenIngestionWorker -- --import=SLUG --provider=archive.org`.
A year filter can miss items whose upstream year is absent or incorrect.
Check the skipped and failed counts, then check each ID against its artist,
show date, NYCTaper tag and active tracks. Reverting the worker leaves saved
credits, artists and recordings in the database.

## Local verification

The worker replay used captured Archive metadata in a disposable catalog with
local search responses limited to the selected IDs. The first 83 recordings
produced 81 shows and 1,446 active tracks. The expanded run included those 83.
It imported 450 distinct IDs with 5,436 active tracks and no skips or failures.
The collection returned 447 shows by 350 artists. Cap’n Jazz, Deer Tick and
Oneida each had two recordings on the same day. Applying the CSV twice
changed 365 decisions on the first pass and zero on the second.

Fifteen of those 447 shows matched existing NYCTaper shows by artist slug and
date. If live discovery returns all 450 recordings and those matches hold,
the collection should reach 1,285 shows (853 + 447 − 15).
