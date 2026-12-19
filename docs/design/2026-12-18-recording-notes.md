# What changes when Relisten reads recording notes?

December 19, 2026 · Local review

**Review the 34 changes specific to the revised matcher before resuming ingestion work. Keep automatic fills off.** The revised matcher retained a song on every previously linked track in the local catalog. It changed which songs appear on 118 tracks. Separately, the recording extractor can place a set heading on the exact file the taper intended and still send a listener to the wrong song.

## Which song links would change locally?

The read-only replay covered 5,366,722 eligible tracks. It compared stored song IDs in order with the previous matcher at `515cff61b` and the revision at `c5d14c4cd`. Both received the same local vocabulary, including [64 reviewed Phish aliases](../../tools/ImportSongAliases/README.md). This isolates the matcher change. Production can have a different vocabulary.

| Compared with stored song links | Tracks | What changed |
|---|---:|---|
| Lost every song | 0 of 856,701 | The unrepaired draft lost 56, including 11 Grateful Dead disc and track prefixes. |
| Replaced one song with another | 107 | Both versions switch 80 Phish files from Simple to Sample in a Jar. The revision also corrects 27 apparent mismatches such as Tube for First Tube. |
| Added a part | 8 | Both versions add Emergency on four JRAD tracks. The revision also restores four medley parts, including a return to Mail Package. |
| Removed a repeated part | 3 | Three Goose files say All I Need once as a reprise. Each stored it twice. |
| Gained a first song | 1,972 | Both versions link 91. The revision alone links 1,881. |

The 118 changed sequences comprise 84 shared changes and 34 specific to the revision. The assessment uses file labels. We did not listen to the audio. Separately, 4,007 tracks change part metadata without changing their song sequence. Seven lose a non-song classification and 125,114 gain one.

The revised matcher requires an exact normalized key for the reviewed aliases. That leaves 78 blank Phish tracks and two incomplete medleys where approximate matching would add a song. Some omissions look real, including “Weekapaugh” after I Am Hydrogen. Review those spellings as artist aliases before broadening fuzzy matching. No stored song disappeared on these 80 tracks.

## What does the extractor return?

[RecordingExtractor](../../Relisten.Normalization/Recordings/RecordingExtractor.cs) returns a proposal for one transfer. The [RecordingResult contract](../../Relisten.Normalization/Recordings/RecordingResult.cs) identifies the item, date, place, recording details, ordered files, set starts, printed songs and conflicts. New results carry `extractorVersion` set to `recording/1`. An older unversioned export remains unversioned when read.

1. **Read the source.** For archive.org, keep the JSON tags, playback order, filenames and original titles. Read prose in the description and validated text attachments separately. For Phish.in, extract recording details from taper notes and preserve native titles, file order and sets.
2. **Place claims on files.** The parser aligns printed lists. The optional model supplies cited claims. The same resolver produces parser, model and combined results. A tie can leave a song in printed order without a file. Preserve a meaningful tag and flag a conflict. A supported medley can display the full chain while retaining the original title.
3. **Compare with Relisten.** A taper found in prose can fill an empty recording field. A venue already known on the show can still be new evidence on this recording. Keep existing structured values and show disagreements. Only the separate [show comparison](../../Relisten.Normalization/Recordings/ShowEnricher.cs) may use other recordings, with their identifiers attached.

## Can listeners trust a set jump?

**A numbered heading alone is insufficient.** On [Hartford, June 18, 2010](https://archive.org/details/phish2010-06-18.108313.hartford.mk41.murray.flac1644), the sheet starts disc 2 and Set 2 together. File 11 is Cavern, file 12 is an intro and file 13 is Halley’s Comet. Phish.in closes Set 1 with Cavern. The parser, Luna with checks and the combined result all choose file 11 without flagging a conflict. The sheet supports the file mapping, but the jump would play a song from the previous set.

We compared one archive.org recording from each of 350 shows with a single Phish.in counterpart. The reference was supplied to the scorer only. After excluding 21 openings on 10 recordings with unreliable dates, 718 later openings remained. The [offline comparison](../../tools/RecordingMetadata/README.md) reused cached replies and the local song vocabulary.

| First song in each later set or encore | Parser | Luna with checks | Combined |
|---|---:|---:|---:|
| Same song after normalization | 595 | 565 | 613 |
| Different wording or song | 44 | 45 | 46 |
| Jump exists but opener is unnamed | 2 | 5 | 2 |
| No jump | 77 | 103 | 57 |

Parser and combined each proposed one additional jump outside those references. Combining evidence kept all 595 matches and added 18. With the earlier exported vocabulary, the counts were 580 and 598. The local vocabulary improved recognition without moving a combined jump.

The two new mismatches both look correctly placed. [Vancouver](https://archive.org/details/phish1993-04-03.089543.vancouver.nak300.flac1644) names file 11 “Suzie” and file 21 “Good Times Bad Times (ENC.)[”. The sheet marks Set 2 and the encore at those files. Both durations agree within one second. Song agreement can miss a correct jump and cannot tell whether a preceding intro belongs in the set.

A second check hid native boundaries on all 1,893 Phish.in recordings and used neutral filenames. With titles visible, the parser recovered 2,351 of 3,642 later starts by exact label and file, with 71 unmatched proposals. With titles hidden it recovered 823, with 74 unmatched proposals. It proposed 16,089 names on 37,805 files, of which 14,666 agreed after normalization. These tests measure recovery from Phish.in notes. They do not estimate accuracy on archive.org blanks.

## How many archive.org gaps are in reach?

The December 18 export had 321,552 recordings. File and catalog checks admitted 318,203, held 2,954 for edits or file differences, flagged 318 with input warnings and failed on 77. These are historical proposal counts. A successful playback check establishes file identity only.

Independent Codex readers examining written evidence agreed on 159 of 160 sampled heading placements. For 100 jumps added by Luna they agreed on 91, disagreed on eight and could not place one. For 82 additional title proposals they agreed on 62, disagreed on six and could not place 14. These samples do not establish catalog-wide precision. The Hartford case illustrates what a reader relying on the same sheet can miss.

| Proposals on 318,203 recordings | Parser | Luna with checks | Combined | Added to a parser gap |
| --- | ---: | ---: | ---: | ---: |
| Track titles filled | 482,905 | 503,666 | 512,218 | 29,324 |
| Jumps after file 1 | 244,143 | 232,193 | 256,117 | 11,976 |
| Recording types | 277,177 | 264,797 | 278,452 | 1,361 |
| Missing taper credits | 16,097 | 17,040 | 18,464 | 2,367 |
| Missing recording venues | 20,579 | 23,676 | 21,240 | 1,232 |
| Missing recording locations | 29,847 | 33,594 | 31,796 | 2,318 |
| Recording equipment | 241,683 | 173,088 | 244,426 | 2,743 |
| Mic positions | 101,767 | 113,512 | 121,071 | 19,304 |

“Added” counts gaps filled when Luna joins the parser. The other columns include titles read from filenames and types inferred from existing source tags. Comparing the same files shows what the totals hide.

- **Titles.** Luna fills 29,324 blanks and reopens seven. Blank files fall from 263,505 to 234,188. Four titles that the parser read from filenames count as medley expansions instead, so total fills rise by 29,313. Of 2,681 changes between nonempty names, Relisten recognizes 886 as the same music. The other 1,795 need review. They can include missing aliases.
- **Jumps.** The combined result adds 11,976 jumps and drops two, for a net gain of 11,974. Another 76 change the file where playback starts. The two drops involve encores on [Phish](https://archive.org/details/phish2024-12-29.akg461.duro.flac16) and [Billy Strings](https://archive.org/details/BMFS2022-06-15) recordings.
- **Types.** The combined result classifies 1,361 more recordings, withdraws 86 classifications and revises 94, for a net gain of 1,275.

The combined result fills 225,655 gaps beyond filenames on 20,291 recordings. Of those recordings, 4,716 still have unnamed files. Keep the complete printed list in order, with optional links to files. A later pass can use other transfers of the same Relisten show, preserving the first result and citing the other identifier. It adds another 11,897 titles and 6,586 jumps. Don’t merge shows on date alone.

<details>
<summary>Where the earlier precision and recall figures came from</summary>

The retired Python prototype tested 332 recordings with model reviewers. Across mixed tasks it accepted 129 correct and nine wrong answers against 198 supported answers (93.5% precision, 65.2% recall). Its separate set test accepted 94 right and five wrong against 118 starts (94.9% precision, 79.7% recall). The original hidden-set test recovered 19 of 38 multi-set recordings with three wrong divisions. The C# comparisons above use different samples and units.

</details>

## What blocks ingestion and publication?

- **Before resuming ingestion work**, review the changed links and held suggestions. Keep the duration fix, alias import and extraction independently reversible. Undoing a new alias import requires its recorded before-images. Reverting code cannot restore changed catalog rows.
- **Before enabling storage**, stage proposals without applying them. Require matching input, playback, vocabulary and extractor versions. Preserve prior good results on a partial fetch, schedule a retry and verify that a reimport cannot erase a published repair. Keep Luna opt-in with parser fallback. The worker cannot reuse the private command-line cache automatically.
- **Before publication**, test each listener change separately. Hold incomplete items and conflicts. The current ingestion draft checks for conflicts starting with `set`, while the extractor reports `section`. Use the same identifier and prove a disputed jump stays unpublished. Check structured credits against fresh recordings, especially patches credited to someone other than the taper. For archive.org, inspect a fresh sample of proposed title changes and verify jump positions against independent playback evidence. Retain explicit intros when warranted. A heading with corroborating file evidence is a candidate for review. It does not authorize publication.
