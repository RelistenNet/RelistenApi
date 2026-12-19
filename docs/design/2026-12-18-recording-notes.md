# What changes when Relisten reads recording notes?

December 19, 2026 · Local review

**Local ingestion now supports separate switches for credits, titles and sets. Keep production publishing off while reviewing the 34 changes specific to the revised matcher.** The revised matcher retained a song on every previously linked track in the local catalog. It changed which songs appear on 118 tracks. For archive.org set jumps, success means placing the heading where this recording’s notes put it. Phish.in’s native divisions remain authoritative on Phish.in.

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

[RecordingExtractor](../../Relisten.Normalization/Recordings/RecordingExtractor.cs) returns a proposal for one transfer. The [RecordingResult contract](../../Relisten.Normalization/Recordings/RecordingResult.cs) identifies the item, date, place, recording details, ordered files, set starts, printed songs and conflicts. New results carry `extractorVersion` set to `recording/3`. An older unversioned export remains unversioned when read.

1. **Read the source.** For archive.org, keep the JSON tags, playback order, filenames and original titles. Read prose in the description and validated text attachments separately. For Phish.in, extract recording details from taper notes and preserve native titles, file order and sets.
2. **Place claims on files.** The parser aligns printed lists. The optional model supplies cited claims. The same resolver produces parser, model and combined results. A tie can leave a song in printed order without a file. Preserve a meaningful tag and flag a conflict. A supported medley can display the full chain while retaining the original title.
3. **Compare with Relisten.** A taper found in prose can fill an empty recording field. A venue already known on the show can still be new evidence on this recording. Keep existing structured values and show disagreements. Only the separate [show comparison](../../Relisten.Normalization/Recordings/ShowEnricher.cs) may use other recordings, with their identifiers attached.

## Step 3. Publish the divisions this recording supports

For [Hartford, June 18, 2010](https://archive.org/details/phish2010-06-18.108313.hartford.mk41.murray.flac1644), the archive.org sheet puts Set 2 immediately before Cavern on file 11. The parser, Luna and the combined result all chose file 11. **That is a correct jump.** Phish.in closes Set 1 with Cavern on its recording. Both sources keep their own divisions.

- Require a heading in the recording’s own notes and evidence linking it to the playable file. Disagreements with other transfers, Phish.in or a catalog setlist have no publication role.
- Keep the stronger placement when two readings disagree. Show the losing reading in review. If equally supported headings point to different openers, omit that jump and retain other supported starts. Two labels for one file do not veto the chosen label.
- Fold an opening stretch of tuning, crowd or introductions into Set 1 instead of inferring a separate soundcheck. Preserve explicitly identified preceding sections. If the preceding files contain music, the inferred Soundcheck label remains available.
- Give credits, titles and sets separate publishing switches. A failed or disabled extraction must preserve prior enhancements. Rollback is explicit.

Every start after file 1 needs a match and a citation from this recording. A missing match holds all set changes on that recording. An audio tag can win the position and retain a printed citation when both identify the same section on the same file. A summary or break marker with equal support for different songs stays unresolved.

## Step 5. Does the jump follow this recording’s notes?

**All 20 Luna-only jumps on the 350 archive.org Phish recordings now pass the local proposal check. No previously eligible jump moved or disappeared in either replay.** These counts exclude the opening label on file 1 and precede curator and catalog checks. Nothing was applied.

### How much did Luna add?

| Placement | Phish before | Phish now | Fresh before | Fresh now |
|---|---:|---:|---:|---:|
| Duration | 46 | 81 | 29 | 32 |
| FileCode | 102 | 106 | 20 | 25 |
| NumberedSequence | 217 | 310 | 304 | 349 |
| ExistingTitle | 71 | 109 | 78 | 118 |
| Model | 0 | 38 | 0 | 48 |
| **Eligible jumps** | **436** | **644** | **431** | **572** |
| Recordings with jumps | 227 | 331 | 234 | 314 |

The comparison uses the same cached replies and local vocabulary before and after the changes. The 208 additional Phish jumps include 20 sections the parser missed. The fresh sample gained 141 jumps, including another 20 Luna-only sections. Luna chose a different file from the parser three times and confirmed the parser’s position 15 times, accounting for the other 18 Model placements. Keeping the evidence for one jump can also release every other jump on the recording. With the old extractor, allowing Model alone would have raised 436 to 464.

### How often did previously eligible non-Phish jumps follow the notes?

Blind Codex readers placed **50 of 60 on the same file**. Nine more included one extra file of crowd, introduction or banter before the same music. That gives 59 acceptable placements under the agreed rule, with one unresolved. Readers used notes and file details without seeing the suggested position. They did not listen to audio.

| Evidence | Same file | Extra lead-in | Unclear |
|---|---:|---:|---:|
| Numbered sequence | 32 | 9 | 1 |
| Duration | 6 | 0 | 0 |
| File code | 6 | 0 | 0 |
| Existing title | 6 | 0 | 0 |

Of the 572 fresh jumps, 387 were outside Phish and already eligible before the gate changed. Of the 349 fresh numbered sequences, 282 were in that subset. We checked 42 of those and six of each other type across ten artists. [Check the 60 grades](2026-12-19-existing-jumps.tsv). On [Umphrey’s McGee, October 31, 2012](https://archive.org/details/um2012-10-31.mk41.flac24), file 22 says “encore” and runs 5:36 before Ophelia. The notes leave its contents unclear.

### What happened to the three blocked recordings?

- **March 18, 1997**. The Set 2 summary names Taste on file 11. Retaining the title match releases Luna’s encore at 21.
- **Hampton, October 20, 2018**. File 18 says “Encore Gap.” Luna cited “ENCORE: Shine a Light” at that same position. Keeping the citation releases Set 2 at 9.
- **New York, July 30, 2023**. The printed “08. encore break” matches the title on file 15. Retaining the match releases Set 2 at 8.

Toronto keeps crowd on file 19 with the acoustic encore. Burgettstown starts Set 2 on the 29-second unnamed file 11 at a recorder restart. Knoxville opens Set 2 on 2001 at file 11. The parser now reads “(~80 min.)” as a running time.

### Fresh check across 12 artists

We selected 35 distinct shows per artist from the local archive.org export, excluding the 350 benchmark shows. Within each artist we sorted by SHA-256 of `fresh-jumps-02:` plus identifier and took the first recording per show. One Umphrey’s McGee recording lacked a cached reply. Both columns cover the same 419 recordings. One incomplete Billy Strings item was held back in both runs.

Three independent Codex readers each graded 20 newly eligible jumps from the notes, filenames, durations and original titles before seeing predictions. The [60 grades](2026-12-19-fresh-jumps.tsv) span 11 artists and include all 20 Luna-only jumps. The other 40 cover 20 newly classified parser placements, 10 model confirmations and 10 jumps released by another match on their recording.

**The notes supported 57 of 60 jumps under the listener rule.** Readers chose the identical file 41 times. We accept the 16 differences that cross only crowd, intro or break audio. The notes put crowd on one file tagged with a duplicate song name. We counted that as a lead-in difference. The three unclear jumps remain eligible under the source-notes rule and are excluded from the count of supported placements. The two Lotus recordings blur the transition from a DJ set into the band. On one Umphrey’s McGee recording, the printed disc numbering and tags disagree about Bridgeless. Among the 20 Luna-only jumps, 18 matched exactly, one differed by crowd and one remained unclear. This targeted sample checks newly admitted jumps and cannot estimate catalog-wide accuracy.

<details>
<summary>Initial Phish audit before the publication change</summary>

**The earlier gain of 18 Phish.in opener matches measures something different.** Sixteen came from the 20 new jumps. On August 16, 1998, the other two came from naming the openers of sets 2 and 3 at files 12 and 20, where the parser already had jumps. Of those 16 new jumps with matching openers, 14 also agreed with the blind reader and 13 would clear the whole-recording check if Model were allowed.

### What the blind readers found

Four independent Codex readers each received a different batch of original notes, ordered files, durations and tags. Each chose a file before seeing predictions or Phish.in answers. The [134 individual grades](2026-12-19-set-jumps.tsv) include one reading per jump. A question mark means the reader could not place it, X means the reader found no separate division, and a blank prediction means that method omitted the section.

| Source of placement | Same file | Different file | Unsupported split | Unclear |
|---|---:|---:|---:|---:|
| Duration | 16 / 16 | 0 | 0 | 0 |
| FileCode | 26 / 27 | 0 | 0 | 1 |
| NumberedSequence | 39 / 40 | 0 | 1 | 0 |
| ExistingTitle | 18 / 19 | 1 | 0 | 0 |
| Model, new jumps only | 18 / 20 | 2 | 0 | 0 |

The first four rows include all 34 position differences on eligible tapes plus 68 other jumps sampled by sorting SHA-256 of `notes01:` followed by identifier and label. We took the first 32 numbered sequences and 12 of each remaining type. The fifth row covers every model addition. The remaining 12 grades cover three model selections, two same-position model placements and seven other disagreements on held recordings. Across all 25 placements classified Model, 22 matched the reader.

The observed difference rates were 10% for model additions and 2.5% for numbered sequences. One more disagreement changes those rates by five and 2.5 percentage points respectively. The groups differ in difficulty, several jumps share a tape and the sample deliberately overrepresents disagreements. These rates do not establish a catalog-wide difference or equivalence.

- **[Toronto, April 6, 1994](https://archive.org/details/phish1994-04-06.005629.toronto.aud.flac1644)**. The acoustic encore footnote marks Ginseng Sullivan on file 20. Luna included 84 seconds of unstarred crowd on 19. The reader began with the first starred song.
- **[Burgettstown, July 21, 2023](https://archive.org/details/phish2023-07-21.166036.burgettstown.ck8.akg460.smith.flac2448)**. The reader included a 29-second file at the recorder restart on 11. Luna started at the likely first song on 12. Neither file has a title. Both differences remain in the table even though the notes do not settle every lead-in.

### Can Luna correct the parser?

Yes. `StartBasis` ranks the evidence. `HeadingMatch` records how the winning position was located for publication. The original 34 comparisons selected only recordings already passing the four-type check. That excludes every model winner. Combined used the parser’s position on all 34. Readers agreed with 32, preferred the model path once and could not resolve one. These are differences between method outputs. Case 98 compares an inferred Set 1 default and case 96 includes a lead-in adjustment made after the model reply.

Across all 350 tapes the methods chose different positions for 44 sections where Combined proposed a jump after file 1. This excludes one disputed opening label on file 1 in Miami on December 29, 2009. Combined selected the parser’s file 41 times and Luna’s three times. Readers preferred two of the three model selections, both after a dedicated encore break. On the third they included crowd before Hey Stranger. The seven further parser selections included five agreements, one different file and one unclear placement.

[ModelAlignment](../../Relisten.Normalization/Recordings/ModelAlignment.Sections.cs) can promote an inline heading linked to a named opener to `Heading`. It can beat a parser summary or an audio tag. Ordinary `Model` and `ModelHeading` claims rank below those parser claims. None outranks a located parser heading. [SetPlacement](../../Relisten.Normalization/Recordings/SetPlacement.cs) ranks the evidence before choosing a position.

</details>

<details>
<summary>Historical comparison with Phish.in</summary>

Phish.in opener agreement measures how two recordings describe a show. It does not measure fidelity to the archive.org notes.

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

</details>

## How many archive.org gaps are in reach?

The December 18 export had 321,552 recordings. File and catalog checks admitted 318,203, held 2,954 for edits or file differences, flagged 318 with input warnings and failed on 77. These are historical proposal counts. A successful playback check establishes file identity only.

Independent Codex readers examining written evidence agreed on 159 of 160 sampled heading placements. For 100 jumps added by Luna they agreed on 91, disagreed on eight and could not place one. For 82 additional title proposals they agreed on 62, disagreed on six and could not place 14. These samples do not establish catalog-wide precision.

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

## What remains before rollout?

Use the [ingestion runbook](../ingestion/recording-notes.md) to stage proposals and check catalog changes. Review the changed song links separately. Reverting code cannot undo an alias import. Keep the recorded before-images. Check credits on fresh recordings, especially when a patch has a different taper, and inspect changed track names before enabling publication.
